using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Alexander.Gui.Panels.Hardware;

// How the sound devices are read and changed on this operating system. Each one calls the system's own command
// line tool and reads what it prints (the panels never link against an audio library):
//   * Windows: PowerShell with a small compiled Core Audio helper (AudioBackend.Windows.cs) - nothing to install.
//   * Linux:   pactl (PulseAudio, and PipeWire through pipewire-pulse) - AudioBackend.Linux.cs.
//   * macOS:   osascript, system_profiler and, when it is installed, SwitchAudioSource - AudioBackend.Mac.cs.
// A backend takes no part in the screen, and its calls are one at a time (a second panel waits for the first), so
// the Playback and Recording panels can ask together.
internal interface IAudioBackend {
	// "Windows (Core Audio)", "Linux (pactl)", ... - shown under the table.
	string Name { get; }

	// The devices of this kind with their values. Throws InvalidOperationException with the reason when the
	// system's tool isn't there or doesn't answer.
	Task<IReadOnlyList<AudioDevice>> ListAsync(AudioKind kind, CancellationToken cancellationToken);

	// Changes one value of one device (value is the canonical text of AudioValue.Value). Throws
	// InvalidOperationException with the system's reason when it can't be done.
	Task SetAsync(AudioKind kind, string deviceId, string key, string value, CancellationToken cancellationToken);
}

internal static class AudioBackends {
	private static IAudioBackend? current;

	public static IAudioBackend Current => current ??= Make();

	private static IAudioBackend Make() {
		if (OperatingSystem.IsWindows()) {
			return new WindowsAudio();
		}

		if (OperatingSystem.IsMacOS()) {
			return new MacAudio();
		}

		return new LinuxAudio();
	}
}

// Runs a command line tool and waits for it: no window, arguments passed one by one (a device name is never
// read as part of a command).
internal static class AudioProcess {
	public sealed record Result(int ExitCode, string Output, string Error) {
		public bool Ok => ExitCode == 0;

		// The tool's own complaint, in a line.
		public string Reason => (Error.Trim().Length > 0 ? Error : Output).Trim().Split('\n')[0].Trim();
	}

	public static async Task<Result> RunAsync(string file, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) {
		var start = new ProcessStartInfo(file) {
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8
		};

		foreach (var argument in arguments) {
			start.ArgumentList.Add(argument);
		}

		using var process = new Process { StartInfo = start };

		try {
			process.Start();
		}
		catch (Exception exception) when (exception is Win32Exception or FileNotFoundException or InvalidOperationException) {
			throw new InvalidOperationException($"'{file}' couldn't be run: {exception.Message}");
		}

		// Looking at the sound settings is never urgent: it yields to whatever else is running (a game, a build).
		try {
			process.PriorityClass = ProcessPriorityClass.BelowNormal;
		}
		catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or PlatformNotSupportedException) {
			// Keeps its own priority.
		}

		using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		limit.CancelAfter(timeout);

		try {
			var output = process.StandardOutput.ReadToEndAsync(limit.Token);
			var error = process.StandardError.ReadToEndAsync(limit.Token);
			await process.WaitForExitAsync(limit.Token);
			return new Result(process.ExitCode, await output, await error);
		}
		catch (OperationCanceledException) {
			try {
				process.Kill(entireProcessTree: true);
			}
			catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) {
				// Already gone.
			}

			cancellationToken.ThrowIfCancellationRequested();
			throw new InvalidOperationException($"'{Path.GetFileName(file)}' didn't answer within {timeout.TotalSeconds:0} seconds.");
		}
	}

	// Whether a command is on the PATH (or at one of the extra places a GUI program's PATH leaves out).
	public static string? Find(string command, params string[] also) {
		var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Concat(also);

		foreach (var folder in folders) {
			try {
				var full = Path.Combine(folder.Trim(), command);

				if (File.Exists(full)) {
					return full;
				}
			}
			catch (ArgumentException) {
				// A folder that isn't a path.
			}
		}

		return null;
	}
}
