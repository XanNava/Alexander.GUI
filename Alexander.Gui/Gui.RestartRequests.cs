namespace Alexander.Gui;

// "Rebuild and restart GUI" from outside: write (or touch) restart-request
// beside the settings (%AppData%\Alexander\Gui), and every GUI running
// does what the menu item does - a trial build first, then save, close,
// rebuild and open again (or stay open and show the errors). The file's
// text, if any, is the reason (shown in restart-status.txt).
//
// The file isn't deleted - other GUIs may be reading it - so each GUI acts
// on a request written after it started, once: the GUI it relaunches
// starts after the request, and so leaves it alone.
//
// restart-status.txt says how it went: "checking", "restarting", or "not
// restarted" with why (the trial build's errors). After the relaunch,
// app-state.json's lastRestart says whether the real rebuild worked.
internal sealed class RestartRequests : IDisposable {
	private static readonly DateTime StartedUtc = DateTime.UtcNow;

	private readonly FileSystemWatcher watcher;
	private readonly Func<string, Task> restart;
	private DateTime handledUpTo = StartedUtc;
	private int pending;

	public RestartRequests(Func<string, Task> restart) {
		this.restart = restart;
		GuiStore.EnsureFolder();

		watcher = new FileSystemWatcher(GuiStore.Folder, Path.GetFileName(RequestFile)) {
			NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
		};

		watcher.Created += (_, _) => Notice();
		watcher.Changed += (_, _) => Notice();
		watcher.Renamed += (_, _) => Notice();
		watcher.EnableRaisingEvents = true;
	}

	public static string RequestFile => Path.Combine(GuiStore.Folder, "restart-request");

	public static string StatusFile => Path.Combine(GuiStore.Folder, "restart-status.txt");

	// Best effort: the status is for whoever asked.
	public static void Say(string status) {
		try {
			File.WriteAllText(StatusFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} (process {Environment.ProcessId}) {status}{Environment.NewLine}");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	public void Dispose() {
		watcher.Dispose();
	}

	// One answer per burst of events (a save is several).
	private void Notice() {
		if (Interlocked.Exchange(ref pending, 1) == 1) {
			return;
		}

		Task.Delay(300).ContinueWith(_ => UiThread.Post(Respond), TaskScheduler.Default);
	}

	// UI thread.
	private void Respond() {
		Volatile.Write(ref pending, 0);

		DateTime written;
		string reason;

		try {
			written = File.GetLastWriteTimeUtc(RequestFile);
			reason = File.ReadAllText(RequestFile).Trim().TrimStart('﻿');
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return;
		}

		// From before this GUI started (the one that relaunched it), or done already.
		if (written <= handledUpTo) {
			return;
		}

		handledUpTo = written;
		restart(reason.Length > 0 ? reason : "requested").Forget("Restarting on request");
	}
}
