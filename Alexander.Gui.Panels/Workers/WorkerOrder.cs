namespace Alexander.Gui.Panels.Workers;

// Where a worker is in its folder's list (the saved state "workers.order", WorkerOrderState: the file names, top
// first; a worker it doesn't name follows them in name order). The Workers list and the command window's workers
// table both read it. A worker made in Alexander goes to the bottom of the list: AppendLast saves the order the
// list shows now - so the workers that were only "in name order" keep their places - with the new one last.
internal static class WorkerOrder {
	private const string Key = "workers.order";

	public static string KeyOf(string folder) {
		return Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
	}

	// The folder's workers (file names) as the list shows them: the saved order, then the rest by name.
	public static List<string> Names(IPanelHost host, string folder, IEnumerable<string> files) {
		var order = host.LoadState<WorkerOrderState>(Key).Folders.TryGetValue(KeyOf(folder), out var saved) ? saved : [];
		var place = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

		for (var index = 0; index < order.Count; index++) {
			place.TryAdd(order[index], index);
		}

		return files
			.Select(Path.GetFileName)
			.OfType<string>()
			.OrderBy(name => place.TryGetValue(name, out var index) ? index : int.MaxValue)
			.ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	// A worker was just made (newPath, in its folder): it is the last in the list.
	public static void AppendLast(IPanelHost host, string newPath) {
		try {
			var folder = Path.GetDirectoryName(Path.GetFullPath(newPath))!;
			var newName = Path.GetFileName(newPath);

			var names = Names(host, folder, Directory.EnumerateFiles(folder, "*" + WorkerFile.Extension)
				.Where(file => !string.Equals(Path.GetFileName(file), newName, StringComparison.OrdinalIgnoreCase)));

			names.Add(newName);

			var state = host.LoadState<WorkerOrderState>(Key);
			state.Folders[KeyOf(folder)] = names;
			host.SaveState(Key, state);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// The list keeps its name order: the new worker is where its name puts it.
		}
	}
}
