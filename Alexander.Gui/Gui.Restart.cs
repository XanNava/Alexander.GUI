using System.Diagnostics;
using System.Text.Json;

namespace Alexander.Gui;

// A source of the shared panel interface (Alexander.Gui.Abstractions)
// saved after this GUI loaded it.
internal sealed record InterfaceChange(string File, DateTime SavedUtc);

// What the last "rebuild and restart" did, left for the GUI it relaunched
// (restart-result.json beside the settings). AttemptedFor is the newest
// interface change it was for, so a build that fails doesn't restart again
// and again for the same change.
internal sealed class RestartResult {
	public DateTime StartedUtc { get; set; }

	public DateTime? AttemptedForUtc { get; set; }

	public bool Succeeded { get; set; }

	public string Output { get; set; } = "";
}

// Rebuilds the GUI and starts it again - the fallback when there's no built
// GUI to hand over to (GuiHandover starts the new one first, normally). The
// GUI's own files are in use while it runs, so a small detached PowerShell
// script does the work: it waits for
// this process to exit, runs "dotnet build" on the GUI project (which builds
// Abstractions and Panels with it), writes restart-result.json, and launches
// the GUI again with the same arguments - whether or not the build worked,
// so a failed build never leaves you without the GUI.
internal static class GuiRestart {
	private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

	public static string ResultFile => Path.Combine(GuiStore.Folder, "restart-result.json");

	// The GUI project to rebuild: baked in at build time, else beside Panels.
	public static string? Project {
		get {
			if (BuildDefaults.GuiProject is { } baked && File.Exists(baked)) {
				return Path.GetFullPath(baked);
			}

			if (BuildDefaults.PanelsProject is { } panels && Path.GetDirectoryName(panels) is { } folder) {
				var beside = Path.GetFullPath(Path.Combine(folder, "..", "Alexander.Gui", "Alexander.Gui.csproj"));
				return File.Exists(beside) ? beside : null;
			}

			return null;
		}
	}

	// Why a restart can't be done here, or null.
	public static string? Unavailable =>
		Project is null ? "The GUI project wasn't found, so it can't be rebuilt from here."
		: Environment.ProcessPath is not { Length: > 0 } ? "This GUI's executable path isn't known."
		: null;

	// Starts the helper. Call it last, just before exiting: the helper waits
	// for this process to end before it builds.
	public static void Launch(InterfaceChange? attemptedFor) {
		if (Unavailable is { } reason) {
			throw new InvalidOperationException(reason);
		}

		GuiStore.EnsureFolder();
		var script = Path.Combine(GuiStore.Folder, "restart-gui.ps1");
		File.WriteAllText(script, Script);

		var start = new ProcessStartInfo("powershell.exe") {
			UseShellExecute = false,
			CreateNoWindow = true,
			WorkingDirectory = Environment.CurrentDirectory
		};

		foreach (var argument in new[] {
			"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden",
			"-File", script,
			"-WaitFor", Environment.ProcessId.ToString(),
			"-Project", Project!,
			"-Exe", Environment.ProcessPath!,
			"-WorkingFolder", Environment.CurrentDirectory,
			"-ResultFile", ResultFile,
			"-AttemptedFor", attemptedFor?.SavedUtc.ToString("o") ?? "",
			"-Arguments", string.Join('\u001f', GuiHandover.ArgumentsToPassOn())
		}) {
			start.ArgumentList.Add(argument);
		}

		DotnetBuild.CleanEnvironment(start);
		Process.Start(start)?.Dispose();
	}

	// The folder holding the GUI, Abstractions and Panels projects.
	public static string? SourceRoot =>
		Project is { } project ? Path.GetDirectoryName(Path.GetDirectoryName(project)) : null;

	// When a source of the GUI, Abstractions or Panels (or a shared .props)
	// was last saved. A restart waits for this to sit still, so it doesn't
	// build files that are halfway through being changed.
	public static DateTime NewestSourceUtc() {
		if (SourceRoot is not { } root || !Directory.Exists(root)) {
			return DateTime.MinValue;
		}

		var newest = DateTime.MinValue;
		var pending = new Stack<string>([root]);

		while (pending.TryPop(out var folder)) {
			try {
				foreach (var file in Directory.EnumerateFiles(folder)) {
					var extension = Path.GetExtension(file);

					if (extension.ToLowerInvariant() is ".cs" or ".csproj" or ".props" or ".targets"
						&& File.GetLastWriteTimeUtc(file) is var saved && saved > newest) {
						newest = saved;
					}
				}

				foreach (var child in Directory.EnumerateDirectories(folder)) {
					var name = Path.GetFileName(child);

					if (!name.Equals("bin", StringComparison.OrdinalIgnoreCase) && !name.Equals("obj", StringComparison.OrdinalIgnoreCase) && !name.StartsWith('.')) {
						pending.Push(child);
					}
				}
			}
			catch (IOException) {
				// A folder that went while looking: skip it.
			}
			catch (UnauthorizedAccessException) {
			}
		}

		return newest;
	}

	// Builds the whole GUI while this one keeps running - into the build
	// folder it isn't running from (GuiHandover.NextBuildFolder), so its own
	// files aren't touched, and the build is what a restart starts. Only a
	// restart whose trial build works goes ahead; one that doesn't leaves the
	// GUI running and says why.
	public static async Task<(bool Succeeded, string Errors)> TrialBuildAsync(CancellationToken cancellation) {
		if (Unavailable is { } reason) {
			return (false, reason);
		}

		var output = GuiHandover.NextBuildFolder;
		Directory.CreateDirectory(output);
		var start = new ProcessStartInfo("dotnet") {
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true,
			WorkingDirectory = Path.GetDirectoryName(Project!)!
		};

		foreach (var argument in new[] {
			"build", Project!, "-c", "Debug", "-f", "net10.0-desktop", "-o", output,
			"-nologo", "-v:q", "-clp:ErrorsOnly;NoSummary"
		}) {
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

	// The last restart's result, removed once read (it's shown once).
	public static RestartResult? TakeResult() {
		try {
			if (!File.Exists(ResultFile)) {
				return null;
			}

			var result = JsonSerializer.Deserialize<RestartResult>(File.ReadAllText(ResultFile));
			File.Delete(ResultFile);
			return result;
		}
		catch {
			return null;
		}
	}

	private const string Script = """
		# Written by Alexander.Gui (Gui.Restart.cs) - rebuilds the GUI once it
		# has exited, then starts it again. Safe to delete; it's rewritten.
		param(
			[int]$WaitFor,
			[string]$Project,
			[string]$Exe,
			[string]$WorkingFolder,
			[string]$ResultFile,
			[string]$AttemptedFor,
			[string]$Arguments
		)

		$started = (Get-Date).ToUniversalTime()

		# Up to a minute for the GUI (and its Shells) to finish closing.
		try { Wait-Process -Id $WaitFor -Timeout 60 -ErrorAction Stop } catch { }
		Start-Sleep -Milliseconds 300

		$output = & dotnet build $Project -c Debug -f net10.0-desktop -nologo -v:q "-clp:ErrorsOnly;NoSummary" 2>&1 | Out-String
		$succeeded = $LASTEXITCODE -eq 0

		$result = [ordered]@{
			StartedUtc = $started.ToString("o")
			AttemptedForUtc = $(if ($AttemptedFor) { $AttemptedFor } else { $null })
			Succeeded = $succeeded
			Output = $output.Trim()
		}

		$result | ConvertTo-Json | Set-Content -LiteralPath $ResultFile -Encoding UTF8

		# Start-Process joins arguments with spaces without quoting them.
		$list = @($Arguments -split [char]0x1f | Where-Object { $_ -ne "" } | ForEach-Object {
			if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
		})

		if ($list.Count -gt 0) {
			Start-Process -FilePath $Exe -WorkingDirectory $WorkingFolder -ArgumentList ($list -join ' ')
		} else {
			Start-Process -FilePath $Exe -WorkingDirectory $WorkingFolder
		}
		""";
}

internal static class DotnetBuild {
	// Started from Visual Studio or "dotnet run", the GUI inherits MSBuild
	// settings that would point a child build at the wrong MSBuild.
	public static void CleanEnvironment(ProcessStartInfo start) {
		foreach (var variable in new[] { "MSBuildExtensionsPath", "MSBuildSDKsPath", "MSBUILD_EXE_PATH", "MSBuildLoadMicrosoftTargetsReadOnly" }) {
			start.Environment.Remove(variable);
		}
	}

	// Just the compiler errors, once each, with paths shortened to the
	// source folder and without MSBuild's "[...csproj]" tail. Everything
	// when there are none (a restore or SDK problem).
	public static string Errors(string output, string? root, int limit = 20) {
		var lines = output
			.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(line => System.Text.RegularExpressions.Regex.Replace(line, @"\s*\[[^\]]+\.csproj[^\]]*\]$", ""))
			.Select(line => root is null ? line : line.Replace(root + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase))
			.Distinct()
			.ToList();

		var errors = lines.Where(line => line.Contains(": error ", StringComparison.Ordinal)).ToList();
		return string.Join('\n', (errors.Count > 0 ? errors : lines).Take(limit));
	}
}
