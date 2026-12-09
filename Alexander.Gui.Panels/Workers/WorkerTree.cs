namespace Alexander.Gui.Panels.Workers;

// A worker and the workers under it (its sub-workers, at every level), and what they printed, as one text.
// The Workers list and the terminal both copy a worker's output from here.
internal static class WorkerTree {
	// The worker and all its sub-workers (at every level), parent first.
	public static List<string> WithSubWorkers(string path) {
		var folder = Path.GetDirectoryName(path)!;
		var all = Directory.EnumerateFiles(folder, "*" + WorkerFile.Extension)
			.Select(file => (Path: file, Parent: ParentOf(file)))
			.ToList();

		var result = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		void Walk(string current) {
			if (!seen.Add(current)) {
				return;
			}

			result.Add(current);

			foreach (var child in all.Where(item => string.Equals(item.Parent, Path.GetFileName(current), StringComparison.OrdinalIgnoreCase))) {
				Walk(child.Path);
			}
		}

		Walk(path);
		return result;
	}

	public static string? ParentOf(string path) {
		try {
			return WorkerFile.Load(path).Parent;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return null;
		}
	}

	// Every run's output (all of History, not just since Clear) of this worker and its sub-workers, each
	// under a heading. What the AI answered and what was said back to it is part of a run's output, so it
	// comes with it.
	public static string AllOutput(string path) {
		var text = new System.Text.StringBuilder();

		foreach (var worker in WithSubWorkers(path)) {
			var entries = WorkerLog.Read(worker);
			var runs = entries.Where(entry => entry.Type == WorkerLogEntry.RunType).ToList();
			var shown = runs.Count > 0 ? runs : entries;
			var parent = ParentOf(worker);

			text.AppendLine($"########## {Path.GetFileNameWithoutExtension(worker)}{(parent is null ? "" : $"  (sub-worker of {Path.GetFileNameWithoutExtension(parent)})")}")
				.AppendLine(worker)
				.AppendLine();

			if (shown.Count == 0) {
				text.AppendLine("(no runs yet)");
			}

			foreach (var entry in shown) {
				text.AppendLine(entry.Describe()).AppendLine();
			}

			text.AppendLine();
		}

		return text.ToString().TrimEnd() + Environment.NewLine;
	}
}
