using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using WorkerCommand = Alexander.Gui.Panels.Workers.WorkerCommand;
using WorkerFile = Alexander.Gui.Panels.Workers.WorkerFile;
using WorkerRunner = Alexander.Gui.Panels.Workers.WorkerRunner;
using WorkerSummary = Alexander.Gui.Panels.Workers.WorkerSummary;

namespace Alexander.Gui.Panels.Explorer;

// Folders - workers. A worker file (.wrk) is a grouping of information - its steps, its versions, what it asks and what is left to
// do - so it shows in every folder (whether or not "Show files" is on), as a database does, and opens into those groups:
//
//   <worker> ▸ Steps      its commands in order, each with how its last run went
//            ▸ Versions   the versions it keeps, and the current one
//            ▸ Asking     questions an AI step asked that nobody has answered (only when there are some)
//            ▸ To do      what an AI step said was left to do (only when there are some)
//            ▸ File       size, when it changed, off / sub-worker / repeats / who it is shown to, its last whole run
//
// Read straight from the file, and only when a worker is opened: nothing is run and nothing is written. The row itself says what the
// top of the file says (off, version, failed, asking, to do) - read when the folder is listed, within a time budget.
// Text in a worker (what the AI asked, what is to do) is shown as plain text, one line, cut short.
public sealed partial class FoldersPanel {
	private const string WorkerSymbol = "⚙";

	private static bool IsWorkerPath(string path) => path.EndsWith(WorkerFile.Extension, StringComparison.OrdinalIgnoreCase);

	// Whether the folder itself holds a worker (Windows' wildcard also matches longer extensions that start with it: the name has to end with it).
	private static bool HasWorkerFiles(DirectoryInfo directory, EnumerationOptions options) {
		return directory.EnumerateFiles("*" + WorkerFile.Extension, options).Any(file => IsWorkerPath(file.Name));
	}

	// What the listing of a folder learns of a worker at once: the top of its file (name, off, parent, counts).
	private sealed record WorkerRow(string Path, string Name, bool Disabled, string? Parent, WorkerSummary? Summary);

	// The workers directly in a folder, by file name. The top of each file is read within a time budget, so a slow disk still lists at
	// once: the ones left over are named by their file and say nothing more until opened.
	private static List<WorkerRow> ListWorkers(DirectoryInfo directory, EnumerationOptions options) {
		var budget = System.Diagnostics.Stopwatch.StartNew();
		var rows = new List<WorkerRow>();

		var files = directory.EnumerateFiles("*" + WorkerFile.Extension, options)
			.Where(file => IsWorkerPath(file.Name))
			.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
			.Take(MaxFilesPerFolder);

		foreach (var file in files) {
			var plain = System.IO.Path.GetFileNameWithoutExtension(file.Name);

			if (budget.ElapsedMilliseconds < 250 && WorkerFile.ReadSummary(file.FullName) is { } read) {
				rows.Add(new WorkerRow(file.FullName, read.Name.Length > 0 ? read.Name : plain, read.Disabled, read.Parent, read.Summary));
			}
			else {
				rows.Add(new WorkerRow(file.FullName, plain, false, null, null));
			}
		}

		return rows;
	}

	private static string WorkerInfo(WorkerRow row) {
		var parts = new List<string>();

		if (row.Disabled) {
			parts.Add("off");
		}

		if (!string.IsNullOrEmpty(row.Parent)) {
			parts.Add("sub-worker");
		}

		if (row.Summary is { } summary) {
			if (summary.Version is { } version) {
				parts.Add($"v{version}");
			}

			if (summary.Errors > 0) {
				parts.Add($"{summary.Errors:N0} failed");
			}

			if (summary.Questions > 0) {
				parts.Add($"{summary.Questions:N0} asking");
			}

			if (summary.Todos > 0) {
				parts.Add($"{summary.Todos:N0} to do");
			}
		}

		return parts.Count > 0 ? string.Join(" · ", parts) : "worker";
	}

	// A worker as a row; its groups are read when it is first opened.
	private TreeViewNode CreateWorkerNode(WorkerRow row) {
		var tip = row.Summary?.LastRun is { } ran ? $"{row.Path}\nLast ran {ran.ToLocalTime():g}" : row.Path;

		var entry = new DbEntry(DbPart.Worker, row.Name, row.Path) {
			Symbol = WorkerSymbol,
			Tip = tip,
			Info = WorkerInfo(row)
		};

		return new TreeViewNode { Content = entry, HasUnrealizedChildren = true };
	}

	// --- reading one -------------------------------------------------------------------------------

	private Task EnsureWorkerLoadedAsync(TreeViewNode node, DbEntry entry) {
		return entry.Loading ??= LoadWorkerAsync(node, entry);
	}

	// A click opens a worker once its groups are there (they fill in after the click, which would fold it again).
	private async Task ExpandWorkerWhenLoadedAsync(TreeViewNode node, DbEntry entry) {
		await EnsureWorkerLoadedAsync(node, entry);

		if (!disposed) {
			node.IsExpanded = true;
		}
	}

	// Read again, open.
	private async Task ReloadWorkerAsync(TreeViewNode node, DbEntry entry) {
		node.Children.Clear();
		node.HasUnrealizedChildren = true;
		entry.Loading = LoadWorkerAsync(node, entry);
		await entry.Loading;

		if (!disposed) {
			node.IsExpanded = true;
		}
	}

	private async Task LoadWorkerAsync(TreeViewNode node, DbEntry entry) {
		var path = entry.File;

		var (file, bytes, changed, failure) = await Task.Run<(WorkerFile? File, long Bytes, DateTime Changed, string? Failure)>(() => {
			try {
				var info = new FileInfo(path);
				return (WorkerFile.Load(path), info.Length, info.LastWriteTime, null);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or NotSupportedException) {
				return (null, 0, default, exception is System.Text.Json.JsonException ? "(not a worker file)" : "(couldn't read it)");
			}
		});

		if (disposed) {
			return;
		}

		node.Children.Clear();
		node.HasUnrealizedChildren = false;

		if (file is null) {
			node.Children.Add(DbNode(DbPart.Detail, failure ?? "(couldn't read it)", path, null, DetailSymbol));
			QueueArrows();
			return;
		}

		foreach (var child in WorkerChildren(entry, file, bytes, changed)) {
			node.Children.Add(child);
		}

		QueueArrows();
	}

	private static string ShortLine(string? text, int max) {
		var line = string.Join(' ', (text ?? "").Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
		return line.Length == 0 ? "(empty)" : line.Length <= max ? line : line[..max].TrimEnd() + "…";
	}

	private static string StepLine(WorkerCommand command) {
		try {
			return (command.IsAi ? "AI: " : "") + ShortLine(command.Render(), 110);
		}
		catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or NullReferenceException) {
			return "(a step that can't be shown)";
		}
	}

	private static string StepResult(WorkerCommand command) {
		if (command.LastExitCode is not { } code) {
			return command.LastRun is null ? "not run" : "";
		}

		return code switch {
			0 => "ok",
			WorkerRunner.NeedsAnswersExitCode => "asking",
			WorkerRunner.UsageStoppedExitCode => "paused",
			_ => $"exit {code}"
		};
	}

	private List<TreeViewNode> WorkerChildren(DbEntry entry, WorkerFile file, long bytes, DateTime changed) {
		var path = entry.File;
		var commands = file.Commands ?? [];
		var nodes = new List<TreeViewNode>();

		// What it does, in order.
		var steps = DbNode(DbPart.Group, "Steps", path, null, GroupSymbol, Counted(commands.Count, "step"), "What the worker does, in order");

		for (var index = 0; index < commands.Count; index++) {
			var command = commands[index];
			var tip = command.LastRun is { } ran ? $"Last ran {ran.ToLocalTime():g}" : "Not run yet";
			steps.Children.Add(DbNode(DbPart.Detail, $"{index + 1}. {StepLine(command)}", path, null, DetailSymbol, StepResult(command), tip));
		}

		nodes.Add(steps);

		// The versions it keeps.
		var versions = file.Versions ?? [];
		var current = file.Version ?? 1;
		var versionGroup = DbNode(DbPart.Group, "Versions", path, null, GroupSymbol, $"current v{current}", "The versions of the worker: the current one is where its steps are now");

		if (versions.Count == 0) {
			versionGroup.Children.Add(DbNode(DbPart.Detail, $"v{current}  (no earlier version is kept)", path, null, DetailSymbol, "current"));
		}

		foreach (var version in versions.OrderBy(kept => kept.Number)) {
			versionGroup.Children.Add(DbNode(DbPart.Detail, $"v{version.Number}  {(string.IsNullOrWhiteSpace(version.From) ? "first" : ShortLine(version.From, 60))}", path, null, DetailSymbol,
				version.Number == current ? "current" : "", $"Made {version.Created.ToLocalTime():g}"));
		}

		nodes.Add(versionGroup);

		// What an AI step asked that nobody has answered.
		var asking = commands
			.SelectMany((command, index) => (command.Questions ?? []).Where(question => !question.IsAnswered).Select(question => (Step: index + 1, question.Text)))
			.ToList();

		if (asking.Count > 0) {
			var group = DbNode(DbPart.Group, "Asking", path, null, GroupSymbol, asking.Count.ToString("N0"), "Questions an AI step asked that have no answer yet");

			foreach (var (step, text) in asking.Take(50)) {
				group.Children.Add(DbNode(DbPart.Detail, $"step {step}: {ShortLine(text, 110)}", path, null, DetailSymbol));
			}

			nodes.Add(group);
		}

		// What an AI step said was left to do.
		var todos = commands
			.SelectMany((command, index) => (command.Todos ?? []).Where(todo => !todo.Done).Select(todo => (Step: index + 1, todo.Text)))
			.ToList();

		if (todos.Count > 0) {
			var group = DbNode(DbPart.Group, "To do", path, null, GroupSymbol, todos.Count.ToString("N0"), "What an AI step said was left to do, not ticked yet");

			foreach (var (step, text) in todos.Take(50)) {
				group.Children.Add(DbNode(DbPart.Detail, $"step {step}: {ShortLine(text, 110)}", path, null, DetailSymbol));
			}

			nodes.Add(group);
		}

		// The file itself.
		var about = DbNode(DbPart.Group, "File", path, null, GroupSymbol, Size(bytes), path);

		void About(string text) => about.Children.Add(DbNode(DbPart.Detail, text, path, null, DetailSymbol));

		if (file.Disabled) {
			About("Off: it doesn't run");
		}

		if (!string.IsNullOrEmpty(file.Parent)) {
			About($"A sub-worker of {file.Parent}");
		}

		if (file.RepeatMinutes is int minutes && minutes > 0) {
			About($"Runs by itself every {minutes:N0} minutes");
		}

		if (file.Users is { Count: > 0 } users) {
			About($"Shown to {Counted(users.Count, "user")} on the web app");
		}

		if (file.LastResult is { } result) {
			About($"Last whole run: {(result == 0 ? "ok" : $"exit {result}")}{(file.LastResultAt is { } at ? $" · {at.ToLocalTime():g}" : "")}");
		}

		About($"Changed {changed:g}");
		nodes.Add(about);
		return nodes;
	}

	// --- picking and the menu ------------------------------------------------------------------------

	// A click on a worker opens it and folds an open one, like a database.
	private void OnWorkerInvoked(TreeViewNode node, DbEntry entry) {
		lastPicked = node;
		tree.SelectedNode = node;
		pathBox.Text = entry.File;
		status.Text = "";

		if (node.IsExpanded) {
			node.IsExpanded = false;
		}
		else {
			ExpandWorkerWhenLoadedAsync(node, entry).Forget(Host, "Reading a worker");
		}
	}

	private void ShowWorkerMenu(TreeViewItem item, RightTappedRoutedEventArgs e, TreeViewNode node, DbEntry entry) {
		if (!selecting) {
			tree.SelectedNode = node;
			pathBox.Text = entry.File;
		}

		var menu = new MenuFlyout();

		void Add(string text, Action action) {
			var menuItem = new MenuFlyoutItem { Text = text };
			menuItem.Click += (_, _) => action();
			menu.Items.Add(menuItem);
		}

		Add("Open in the Text editor", () => PanelActions.OpenInEditor(Host, entry.File));
		Add("Read again", () => ReloadWorkerAsync(node, entry).Forget(Host, "Reading a worker"));
		menu.Items.Add(new MenuFlyoutSeparator());
		Add("Copy path", () => Host.CopyText(entry.File));
		Add($"Show in {Host.FileManagerName}", () => PanelActions.RevealFile(Host, entry.File));
		menu.ShowAt(item, e.GetPosition(item));
	}
}
