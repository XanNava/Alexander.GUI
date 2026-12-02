using System.Diagnostics;

namespace Alexander.Gui;

// Keeps the Shells up to date with their own code, the way the GUI keeps
// itself up to date with the panel interface: it watches the sources of
// everything a Shell runs - the Shell, Hosting, Contracts, Shared, Core and
// the services (the folder holding Platform\ and Services\) - and says when
// one was saved (Changed, UI thread). MainWindow then checks the change
// builds (TrialBuildAsync, into a scratch folder: never over the running
// Shells' files), waits until nothing is running, counts down and restarts
// every Shell - which rebuilds them ("dotnet run").
internal sealed class ShellUpdates : IDisposable {
	private readonly FileSystemWatcher? watcher;
	private int version;

	public ShellUpdates() {
		if (SourceRoot is not { } root || !Directory.Exists(root)) {
			return;
		}

		watcher = new FileSystemWatcher(root) {
			IncludeSubdirectories = true,
			NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
		};

		watcher.Changed += OnFileEvent;
		watcher.Created += OnFileEvent;
		watcher.Renamed += OnFileEvent;
		watcher.Deleted += OnFileEvent;
		watcher.EnableRaisingEvents = true;
	}

	// A Shell source was saved (UI thread), once a burst of saves settles.
	public event Action? Changed;

	// The folder holding Platform\ (Shell, Hosting, Contracts, Shared, Core,
	// Graphics) and Services\: three up from the Shell project file.
	public static string? SourceRoot =>
		BuildDefaults.ShellProject is { } shell && File.Exists(shell)
			? Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(shell))))
			: null;

	public void Dispose() {
		watcher?.Dispose();
	}

	// The newest saved source (.cs, .csproj, .props, .targets - not build
	// output) and when; (MinValue, null) when there's nothing to look at.
	public static (DateTime SavedUtc, string? File) NewestSource() {
		if (SourceRoot is not { } root || !Directory.Exists(root)) {
			return (DateTime.MinValue, null);
		}

		var newest = (SavedUtc: DateTime.MinValue, File: (string?)null);
		var pending = new Stack<string>([root]);

		while (pending.TryPop(out var folder)) {
			try {
				foreach (var file in Directory.EnumerateFiles(folder)) {
					if (IsSource(file) && File.GetLastWriteTimeUtc(file) is var saved && saved > newest.SavedUtc) {
						newest = (saved, file);
					}
				}

				foreach (var child in Directory.EnumerateDirectories(folder)) {
					if (!IsSkipped(Path.GetFileName(child))) {
						pending.Push(child);
					}
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// A folder that went while looking: skip it.
			}
		}

		return newest;
	}

	// Builds the Shell (and with it Core and the services) into a scratch
	// folder while the Shells keep running. Only a change that builds
	// restarts them; one that doesn't leaves them as they are.
	public static async Task<(bool Succeeded, string Errors)> TrialBuildAsync(CancellationToken cancellation) {
		if (BuildDefaults.ShellProject is not { } project || !File.Exists(project)) {
			return (false, "The Shell project wasn't found (AlexanderShellProject in Directory.Build.props).");
		}

		var output = Path.Combine(Path.GetTempPath(), "Alexander", "shell-trial-build");
		var start = new ProcessStartInfo("dotnet") {
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true,
			WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(project))!
		};

		foreach (var argument in new[] { "build", project, "-c", "Debug", "-o", output, "-nologo", "-v:q", "-clp:ErrorsOnly;NoSummary" }) {
			start.ArgumentList.Add(argument);
		}

		DotnetBuild.CleanEnvironment(start);

		using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start dotnet.");

		try {
			var text = process.StandardOutput.ReadToEndAsync(cancellation);
			var error = process.StandardError.ReadToEndAsync(cancellation);
			await process.WaitForExitAsync(cancellation);
			return (process.ExitCode == 0, DotnetBuild.Errors(await text + "\n" + await error, SourceRoot));
		}
		catch (OperationCanceledException) {
			try {
				process.Kill(entireProcessTree: true);
			}
			catch (InvalidOperationException) {
				// Already finished.
			}

			throw;
		}
	}

	private static bool IsSource(string path) {
		return Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".csproj" or ".props" or ".targets";
	}

	private static bool IsSkipped(string folderName) {
		return folderName.Equals("bin", StringComparison.OrdinalIgnoreCase)
			|| folderName.Equals("obj", StringComparison.OrdinalIgnoreCase)
			|| folderName.StartsWith('.');
	}

	private void OnFileEvent(object sender, FileSystemEventArgs e) {
		if (!IsSource(e.FullPath) || SourceRoot is not { } root) {
			return;
		}

		var relative = Path.GetRelativePath(root, e.FullPath);

		if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(IsSkipped)) {
			return;
		}

		SettleAsync().Forget("Watching the Shell's sources");
	}

	// Saving several files at once is one change.
	private async Task SettleAsync() {
		var mine = Interlocked.Increment(ref version);
		await Task.Delay(TimeSpan.FromSeconds(1));

		if (mine == Volatile.Read(ref version)) {
			UiThread.Post(() => Changed?.Invoke());
		}
	}
}
