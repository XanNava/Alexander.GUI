using System.Diagnostics;
using System.IO.Pipes;

namespace Alexander.Gui;

// Restarting without a gap: the new GUI starts before the old one closes.
//
//   * The trial build (GuiRestart.TrialBuildAsync) builds the whole GUI into
//     one of two folders (%LocalAppData%\Alexander\gui-builds\a or b) - the
//     one this GUI isn't running from, so its files aren't in use. That
//     build is what the new GUI runs from.
//   * The old GUI saves the layout, then starts the new one with
//     "--handover <pipe>" and listens on that named pipe.
//   * The new GUI, once its window and layout are up, connects and says
//     "ready <process id>" (SignalReady).
//   * The old GUI then closes (without saving the layout again). No answer
//     in time, or the new one exits: the old GUI ends it, stays open and
//     usable, and says why.
internal static class GuiHandover {
	public const string Argument = "--handover";
	public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

	private static string BuildsRoot => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Alexander", "gui-builds");

	// Where the next build goes: the slot this GUI isn't running from.
	public static string NextBuildFolder {
		get {
			var running = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "";
			var a = Path.Combine(BuildsRoot, "a");
			var b = Path.Combine(BuildsRoot, "b");
			return Same(running, a) ? b : a;
		}
	}

	// The built GUI to start, if the last build left one there.
	public static string? BuiltExe {
		get {
			if (Environment.ProcessPath is not { Length: > 0 } path) {
				return null;
			}

			var exe = Path.Combine(NextBuildFolder, Path.GetFileName(path));
			return File.Exists(exe) ? exe : null;
		}
	}

	// This GUI's own arguments, without a "--handover <pipe>" it was started with.
	public static List<string> ArgumentsToPassOn() {
		var given = Environment.GetCommandLineArgs().Skip(1).ToList();
		var kept = new List<string>();

		for (var index = 0; index < given.Count; index++) {
			if (string.Equals(given[index], Argument, StringComparison.OrdinalIgnoreCase)) {
				index++;
				continue;
			}

			kept.Add(given[index]);
		}

		return kept;
	}

	// The pipe the old GUI is waiting on, when this one was started by a handover.
	private static string? PipeName {
		get {
			var given = Environment.GetCommandLineArgs();

			for (var index = 1; index < given.Length - 1; index++) {
				if (string.Equals(given[index], Argument, StringComparison.OrdinalIgnoreCase)) {
					return given[index + 1];
				}
			}

			return null;
		}
	}

	// The new GUI: its window is up - tell the old one (once; quietly if it's gone).
	public static void SignalReady() {
		if (PipeName is not { Length: > 0 } name) {
			return;
		}

		Task.Run(async () => {
			try {
				await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
				await client.ConnectAsync(10_000);
				await using var writer = new StreamWriter(client) { AutoFlush = true };
				await writer.WriteLineAsync($"ready {Environment.ProcessId}");
			}
			catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException) {
				// The old GUI isn't waiting any more (it gave up, or was closed).
			}
		});
	}

	// The old GUI: starts the new one and waits for its "ready". Ok: it's up
	// (this one can close). Otherwise why not - and the new one is ended.
	public static async Task<(bool Ok, string Message, int? ProcessId)> StartAndWaitAsync(TimeSpan timeout, CancellationToken cancellation) {
		if (BuiltExe is not { } exe) {
			return (false, $"there's no built GUI in {NextBuildFolder} to start", null);
		}

		var name = $"Alexander.Gui.Handover.{Environment.ProcessId}.{Guid.NewGuid():N}";
		await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

		var start = new ProcessStartInfo(exe) {
			UseShellExecute = false,
			WorkingDirectory = Environment.CurrentDirectory
		};

		foreach (var argument in ArgumentsToPassOn()) {
			start.ArgumentList.Add(argument);
		}

		start.ArgumentList.Add(Argument);
		start.ArgumentList.Add(name);
		DotnetBuild.CleanEnvironment(start);

		Process process;

		try {
			process = Process.Start(start) ?? throw new InvalidOperationException("it didn't start");
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
			return (false, $"the new GUI couldn't be started: {exception.Message}", null);
		}

		using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
		waiting.CancelAfter(timeout);

		try {
			var connected = server.WaitForConnectionAsync(waiting.Token);
			var exited = process.WaitForExitAsync(waiting.Token);

			if (await Task.WhenAny(connected, exited) == exited && !connected.IsCompletedSuccessfully) {
				return (false, $"the new GUI closed before it was ready (exit code {Exit(process)})", process.Id);
			}

			await connected;
			using var reader = new StreamReader(server);
			var line = await reader.ReadLineAsync(waiting.Token);

			if (line?.StartsWith("ready", StringComparison.Ordinal) == true) {
				return (true, $"the new GUI (process {process.Id}) is up", process.Id);
			}

			End(process);
			return (false, $"the new GUI answered \"{line}\" instead of ready", process.Id);
		}
		catch (OperationCanceledException) {
			End(process);
			return (false, cancellation.IsCancellationRequested
				? "cancelled"
				: $"the new GUI didn't say it was ready within {timeout.TotalSeconds:0} s", process.Id);
		}
		catch (IOException exception) {
			End(process);
			return (false, $"talking to the new GUI failed: {exception.Message}", process.Id);
		}
		finally {
			process.Dispose();
		}
	}

	private static string Exit(Process process) {
		try {
			return process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
		}
		catch (InvalidOperationException) {
			return "?";
		}
	}

	// A new GUI that didn't make it: ended, so there aren't two.
	private static void End(Process process) {
		try {
			if (!process.HasExited) {
				process.Kill(entireProcessTree: true);
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
			// Gone already.
		}
	}

	private static bool Same(string left, string right) {
		return string.Equals(
			Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
			Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
			StringComparison.OrdinalIgnoreCase);
	}
}
