namespace Alexander.Gui.Panels.Workers;

// The worker last copied, kept in the shared values (so every panel sees it, and a panels rebuild keeps it).
// "Copy worker" is on a worker in the Workers list, in the terminal and in the Worker window; one value serves
// both ways of pasting it:
//   * the Workers list makes a CLONE in its folder: "top" = the copied worker's file name, "wrk:<file name>" =
//     each .wrk's text, "log:<file name>" = its run log (a snapshot from when Copy was clicked);
//   * the Projects panel adds a REFERENCE to the worker it still is: "ref" = the full path of its .wrk.
internal static class WorkerClipboard {
	public const string Key = "workers.clipboard";

	private const string ReferenceEntry = "ref";

	// What is held, or null when nothing was copied (or what was is not a worker).
	public static Dictionary<string, string>? Read(IPanelHost host) {
		return host.Shared.Read<Dictionary<string, string>>(Key) is { } copied && copied.ContainsKey("top") ? copied : null;
	}

	// The full path of the copied worker, while its file is there; null otherwise.
	public static string? Reference(IPanelHost host) {
		return Read(host) is { } copied && copied.TryGetValue(ReferenceEntry, out var path) && File.Exists(path) ? path : null;
	}

	// Copies the worker and its sub-workers. Says so in the panel's status line; false when a file could not be read.
	public static bool Copy(IPanelHost host, string path) {
		try {
			var full = Path.GetFullPath(path);
			var copied = new Dictionary<string, string> { ["top"] = Path.GetFileName(full), [ReferenceEntry] = full };
			var all = WorkerTree.WithSubWorkers(full);

			foreach (var worker in all) {
				copied["wrk:" + Path.GetFileName(worker)] = File.ReadAllText(worker);

				if (File.Exists(WorkerLog.PathOf(worker))) {
					copied["log:" + Path.GetFileName(worker)] = File.ReadAllText(WorkerLog.PathOf(worker));
				}
			}

			host.Shared.Post(Key, copied);

			host.Report($"Copied {Path.GetFileNameWithoutExtension(full)}{(all.Count > 1 ? $" and {all.Count - 1} sub-worker{(all.Count == 2 ? "" : "s")}" : "")} - "
				+ "right-click a Workers list to paste a clone of it, or a project's workers (the + line, or Ctrl+V) to add it there", isError: false);

			return true;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			host.Report($"Couldn't copy {Path.GetFileNameWithoutExtension(path)}: {exception.Message}", isError: true);
			return false;
		}
	}

	// "Copy worker" as a menu line: the sub-workers it takes along are counted in its label.
	public static string Label(string path) {
		var under = WorkerTree.WithSubWorkers(path).Count - 1;
		return under > 0 ? $"Copy worker (+ {under} sub-worker{(under == 1 ? "" : "s")})" : "Copy worker";
	}
}
