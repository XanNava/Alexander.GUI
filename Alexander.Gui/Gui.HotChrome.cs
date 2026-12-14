using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;

using Alexander.Gui.Chrome;

namespace Alexander.Gui;

// The tab bar (the Alexander.Gui.Chrome project): how a group's strip of tabs, its group bar, the list
// of every tab and the showing panel's buttons look. Hot-loaded the way the panels are (PanelCatalog):
//
//   * the last build is loaded at once (and a rebuild starts in the background when the sources are
//     newer than it, or it was never built);
//   * a saved .cs (or the .csproj) rebuilds the project with "dotnet build" and the new assembly is
//     loaded from bytes into a fresh collectible load context (Reloaded) - every tab bar is made again
//     from it; the previous context goes once nothing uses it;
//   * a build that fails keeps the last good tab bar running and says why (Error). With no tab bar at
//     all (never built, or it won't load) the GUI draws BasicTabBar, so there are always tabs.
//
// Watcher events and builds run off the UI thread; what is raised here arrives on it. Nothing here
// touches the panels: saving a tab bar file reloads the tab bars, not the panels.
internal sealed class ChromeCatalog : IDisposable {
	private readonly string? project;
	private readonly string? folder;
	private readonly Func<bool> interfaceChanged;
	private readonly SemaphoreSlim buildGate = new(1, 1);
	private FileSystemWatcher? watcher;
	private PanelsLoadContext? context;
	private int sourceVersion;
	private bool disposed;

	// interfaceChanged: Abstractions was saved after this GUI loaded it (then no hot build can match it,
	// and the GUI restarts for it anyway - see PanelCatalog.InterfaceChangedSinceStart).
	public ChromeCatalog(string? projectPath, Func<bool> interfaceChanged) {
		this.interfaceChanged = interfaceChanged;

		if (projectPath is { Length: > 0 } && File.Exists(projectPath)) {
			project = Path.GetFullPath(projectPath);
			folder = Path.GetDirectoryName(project);
		}
	}

	// The tab bar in use; null until one has loaded.
	public ITabBarFactory? Factory { get; private set; }

	// How many tab bars have loaded (each reload is one more).
	public int Generation { get; private set; }

	// Where the running one was loaded from.
	public string? LoadedFrom { get; private set; }

	public bool IsBuilding { get; private set; }

	// Why the tab bar may be stale or missing; null when all's well.
	public string? Error { get; private set; }

	// A new tab bar loaded (UI thread): make every bar again.
	public event Action? Reloaded;

	// Building started or finished, or Error changed (UI thread).
	public event Action? StatusChanged;

	// UI thread. Loads the last build at once, and rebuilds in the background if the sources have changed since.
	public void Start() {
		if (project is null || folder is null) {
			Error = "The tab bar project (Alexander.Gui.Chrome) wasn't found, so the GUI draws plain tabs. It's set in Directory.Build.props (AlexanderChromeProject).";
			StatusChanged?.Invoke();
			return;
		}

		watcher = new FileSystemWatcher(folder) {
			IncludeSubdirectories = true,
			NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
		};

		watcher.Changed += OnFileEvent;
		watcher.Created += OnFileEvent;
		watcher.Renamed += OnFileEvent;
		watcher.Deleted += OnFileEvent;
		watcher.EnableRaisingEvents = true;

		var output = OutputPath();

		// The last hot build, else the copy the GUI's own build put beside it (a first start, or a clean checkout).
		var existing = new[] { output, Path.Combine(AppContext.BaseDirectory, Path.GetFileName(output)) }
			.Where(File.Exists)
			.OrderByDescending(File.GetLastWriteTimeUtc)
			.FirstOrDefault();

		if (existing is not null) {
			Load(existing);
		}

		if (!File.Exists(output) || SourcesNewerThan(output)) {
			RebuildAsync().Forget("Building the tab bar");
		}
	}

	// Safe from any thread; builds queue up one at a time.
	public async Task RebuildAsync() {
		if (project is null) {
			return;
		}

		await buildGate.WaitAsync();

		try {
			UiThread.Post(() => {
				IsBuilding = true;
				StatusChanged?.Invoke();
			});

			// Built against the Abstractions this GUI has loaded; once its sources move on, no hot build can
			// match - the GUI restarts for that, and builds everything then.
			if (interfaceChanged()) {
				UiThread.Post(() => {
					IsBuilding = false;
					Error = "The shared panel interface changed after the GUI started: the tab bar is built again when the GUI restarts.";
					StatusChanged?.Invoke();
				});

				return;
			}

			var (succeeded, errors) = await Task.Run(BuildAsync);

			UiThread.Post(() => {
				IsBuilding = false;

				if (succeeded) {
					Load(OutputPath());
				} else {
					Error = Factory is not null
						? $"The tab bar failed to build - the last good one is still running.\n{errors}"
						: $"The tab bar failed to build - plain tabs are showing.\n{errors}";
				}

				StatusChanged?.Invoke();
			});
		}
		finally {
			buildGate.Release();
		}
	}

	// Work that mustn't overlap a build of this project (they write its obj folder): the GUI's trial build
	// before a restart.
	public async Task<T> WhileNotBuildingAsync<T>(Func<Task<T>> work) {
		await buildGate.WaitAsync();

		try {
			return await work();
		}
		finally {
			buildGate.Release();
		}
	}

	public void Dispose() {
		disposed = true;
		watcher?.Dispose();
	}

	// --- watching ----------------------------------------------------------

	private void OnFileEvent(object sender, FileSystemEventArgs e) {
		if (disposed || IsBuildOutput(e.FullPath)) {
			return;
		}

		var extension = Path.GetExtension(e.FullPath);

		if (extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) || extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)) {
			SourceSavedAsync().Forget("Rebuilding the tab bar");
		}
	}

	// Saving several files at once is one rebuild.
	private async Task SourceSavedAsync() {
		var version = Interlocked.Increment(ref sourceVersion);
		await Task.Delay(500);

		if (version == Volatile.Read(ref sourceVersion)) {
			await RebuildAsync();
		}
	}

	private bool IsBuildOutput(string path) {
		var relative = Path.GetRelativePath(folder!, path);
		var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
		return first.Equals("bin", StringComparison.OrdinalIgnoreCase) || first.Equals("obj", StringComparison.OrdinalIgnoreCase);
	}

	// --- building ------------------------------------------------------------

	private string OutputPath() {
		return Path.Combine(folder!, "bin", "Debug", "net10.0-desktop", Path.GetFileNameWithoutExtension(project) + ".dll");
	}

	private bool SourcesNewerThan(string output) {
		var built = File.GetLastWriteTimeUtc(output);

		return Directory
			.EnumerateFiles(folder!, "*.*", SearchOption.AllDirectories)
			.Where(path => !IsBuildOutput(path))
			.Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
			.Any(path => File.GetLastWriteTimeUtc(path) > built);
	}

	// Only this project: Abstractions is the GUI's own, already loaded and in use.
	private async Task<(bool Succeeded, string Errors)> BuildAsync() {
		var start = new ProcessStartInfo("dotnet") {
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true,
			WorkingDirectory = folder
		};

		foreach (var argument in new[] {
			"build", project!, "-c", "Debug", "-f", "net10.0-desktop",
			"-p:BuildProjectReferences=false", "-nologo", "-v:q", "-clp:ErrorsOnly;NoSummary"
		}) {
			start.ArgumentList.Add(argument);
		}

		DotnetBuild.CleanEnvironment(start);

		using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start dotnet.");
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();
		await process.WaitForExitAsync();

		var lines = (await output + "\n" + await error)
			.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(Tidy)
			.Distinct()
			.ToList();

		// Just the errors, without MSBuild's summary - unless there are none (a restore or SDK problem).
		var errors = lines.Where(line => line.Contains(": error ", StringComparison.Ordinal)).ToList();

		return (process.ExitCode == 0, string.Join('\n', (errors.Count > 0 ? errors : lines).Take(20)));
	}

	// "C:\...\Chrome\TabBar.cs(12,5): error CS1002: ; expected [C:\...\csproj]" becomes "TabBar.cs(12,5): error CS1002: ; expected".
	private string Tidy(string line) {
		line = Regex.Replace(line, @"\s*\[[^\]]+\.csproj[^\]]*\]$", "");
		return line.Replace(folder! + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
	}

	// --- loading ---------------------------------------------------------------

	// UI thread. A tab bar that won't load leaves the one running as it is.
	private void Load(string path) {
		PanelsLoadContext? next = null;

		try {
			next = new PanelsLoadContext(Path.GetDirectoryName(path)!);
			var assembly = next.LoadUnlocked(path);

			var type = assembly.GetTypes().FirstOrDefault(found => !found.IsAbstract && typeof(ITabBarFactory).IsAssignableFrom(found))
				?? throw new InvalidOperationException("No class in the tab bar project implements ITabBarFactory.");

			var factory = (ITabBarFactory)(Activator.CreateInstance(type) ?? throw new InvalidOperationException($"{type.Name} couldn't be created."));

			var previous = context;
			context = next;
			Factory = factory;
			LoadedFrom = path;
			Generation++;
			Error = null;

			// Every tab bar is made again from the new one; the old generation goes once the last reference does.
			Reloaded?.Invoke();
			previous?.Unload();
		}
		catch (Exception exception) when (exception is IOException or BadImageFormatException or ReflectionTypeLoadException or FileLoadException or TypeLoadException or InvalidOperationException or MissingMethodException) {
			next?.Unload();
			Error = $"Couldn't load the tab bar: {exception.Message}";
		}
	}
}
