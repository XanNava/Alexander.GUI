namespace Alexander.Gui.Panels;

// Shared values (IPanelHost.Shared) the panels in this project post to
// each other - kept here rather than in Abstractions' SharedKeys so adding
// one never needs a GUI restart.
internal static class PanelKeys {
	// PathRequest: a file to open in the Text editor (a tab of its own, or
	// the one it's already in).
	public const string EditorOpen = "editor.open";

	// PathRequest: a file or folder to show in Folders (its folder, selected)
	// and Files (the file, selected).
	public const string Reveal = "explorer.reveal";

	// DatabaseRequest: a database (and maybe a table of it) to show in the Database panel - what picking a
	// database in Folders posts.
	public const string OpenDatabase = "database.open";

	// ProjectRequest: a project file (.apj) to show in the Projects panel - what picking one in Folders posts.
	public const string OpenProject = "project.open";

	// string[] of paths: files something just made (the screen recorder's video, playlist and input log). Every
	// unlocked Files panel shows their folder, picks them and tints their rows. Any code may post it for any
	// file it creates; the GUI host posts it too (MainWindow.CreatedKey - the same text). Post CreatedAt first
	// (long, UTC ticks) so a Files panel that is only being opened can tell the news is fresh.
	public const string Created = "explorer.created";
	public const string CreatedAt = "explorer.created.at";
}

// A request to show a database file, and a table of it, in the Database panel (posted under PanelKeys.OpenDatabase).
// Like PathRequest, every post is a new one, and the panel opened by it picks it up when it starts, if recent.
internal sealed record DatabaseRequest(string File, string? Table, DateTime When) {
	public bool IsFresh => DateTime.UtcNow - When < TimeSpan.FromSeconds(5);

	public static DatabaseRequest? Read(IPanelHost host, bool freshOnly = false) {
		return host.Shared.Read<DatabaseRequest>(PanelKeys.OpenDatabase) is { File.Length: > 0 } request && (!freshOnly || request.IsFresh)
			? request
			: null;
	}
}

// A request to show a project file in the Projects panel (posted under PanelKeys.OpenProject). Every post is a new one, and the panel opened by it
// picks it up when it starts, if recent - the same as DatabaseRequest.
internal sealed record ProjectRequest(string File, DateTime When) {
	public bool IsFresh => DateTime.UtcNow - When < TimeSpan.FromSeconds(5);

	public static ProjectRequest? Read(IPanelHost host, bool freshOnly = false) {
		return host.Shared.Read<ProjectRequest>(PanelKeys.OpenProject) is { File.Length: > 0 } request && (!freshOnly || request.IsFresh)
			? request
			: null;
	}
}

// Groups the command window shows folded: a worker run's output, sent to
// the terminal it ran through ("terminal.group" - the heading starts with
// WorkerPrefix). The command window folds each one when it first shows it.
internal static class TerminalGroups {
	public const string WorkerPrefix = "[wrk] ";

	// A response to a worker's AI thread, under its Output in the worker list.
	public const string ResponsePrefix = "[rsp] ";

	// Groups sent before "[wrk]" (still in a window's output) fold too.
	private const string OldWorkerPrefix = "Worker ▸ ";

	// The GUI shows an echo as "cmd> <heading>".
	public static bool IsAutoFolded(string heading) {
		var text = heading.StartsWith("cmd> ", StringComparison.Ordinal) ? heading[5..] : heading;
		return text.StartsWith(WorkerPrefix, StringComparison.Ordinal) || text.StartsWith(OldWorkerPrefix, StringComparison.Ordinal);
	}
}

// A request to act on a path, posted under one of the keys above. Panels are
// told of a post later (on the UI thread, after the poster's code finishes),
// so it stays posted - never cleared straight after, which would leave them
// reading nothing - and every post is a new one, so asking for the same path
// again still counts. When says how fresh it is: a panel opened by the
// request (it wasn't there to be told) picks it up when it starts, if recent.
internal sealed record PathRequest(string Path, DateTime When) {
	private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

	public bool IsFresh => DateTime.UtcNow - When < Fresh;

	// The path posted under key, if there's a request (fresh only: freshOnly).
	public static string? Read(IPanelHost host, string key, bool freshOnly = false) {
		return host.Shared.Read<PathRequest>(key) is { Path.Length: > 0 } request && (!freshOnly || request.IsFresh)
			? request.Path
			: null;
	}
}

internal static class PanelActions {
	public const string EditorId = "editor";
	public const string FoldersId = "folders";
	public const string FilesId = "files";

	// Opens path in the Text editor panel (opening the panel if needed).
	public static void OpenInEditor(IPanelHost host, string path) {
		// The document service for the extension (the Text editor takes any
		// file no other service claims): its own window, in its group of tabs.
		if (!host.OpenDocument(path)) {
			host.Report($"No service opens {System.IO.Path.GetFileName(path)}.", isError: true);
		}
	}

	// Shows path in Folders and Files (opening them if needed): its folder
	// selected in Folders, and - for a file - the file selected in Files.
	public static void ShowInFoldersAndFiles(IPanelHost host, string path) {
		host.Shared.Post(PanelKeys.Reveal, new PathRequest(path, DateTime.UtcNow));
		host.ShowPanel(FoldersId);
		host.ShowPanel(FilesId);
	}

	// Explorer with the file selected (Windows); elsewhere, its folder.
	public static void RevealFile(IPanelHost host, string path) {
		if (OperatingSystem.IsWindows() && File.Exists(path)) {
			System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") {
				ArgumentList = { $"/select,{path}" },
				UseShellExecute = false
			})?.Dispose();

			return;
		}

		host.RevealInFileManager(Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path);
	}
}
