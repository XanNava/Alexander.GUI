using System.Globalization;
using System.Text.Json.Nodes;

using Alexander.Gui.Panels.Phone;
using Alexander.Gui.Panels.Relay;
using Alexander.Gui.Panels.Workers;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Projects;

// Projects - the three tabs: Tasks, Users, Workers. One table (TableView, the Database panel's) is reused for all of them.
public sealed partial class ProjectsPanel {
	private static readonly TableColumn[] TaskColumns = [
		new() { Key = "title", Header = "Task", Width = 280 },
		new() { Key = "status", Header = "Status", Width = 80 },
		new() { Key = "who", Header = "Who", Width = 130 },
		new() { Key = "worker", Header = "Worker", Width = 150 },
		new() { Key = "due", Header = "Due", Width = 110 },
		new() { Key = "notes", Header = "Notes", Width = 260 }
	];

	private static readonly TableColumn[] UserColumns = [
		new() { Key = "user", Header = "User", Width = 190 },
		new() { Key = "id", Header = "Token id", Width = 100 },
		new() { Key = "added", Header = "Added", Width = 90 },
		new() { Key = "state", Header = "State", Width = 170 },
		new() { Key = "tasks", Header = "Their tasks", Width = 90, Right = true },
		new() { Key = "sees", Header = "Sees", Width = 150 }
	];

	private static readonly TableColumn[] WorkerColumns = [
		new() { Key = "worker", Header = "Worker", Width = 190 },
		new() { Key = "path", Header = "File", Width = 290, Muted = true },
		new() { Key = "shared", Header = "Shared", Width = 70 },
		new() { Key = "status", Header = "On the web app", Width = 270 },
		new() { Key = "tasks", Header = "Tasks", Width = 60, Right = true }
	];

	private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "bin", "obj", ".vs", ".idea", ".alexander" };

	private TableView? view;
	private TableLook? look;
	private string drawnTab = "";

	// Whether the web app can find a worker, by full path (asked of the phone side, a little at a time).
	private readonly Dictionary<string, (DateTime At, bool? Known)> webKnown = new(StringComparer.OrdinalIgnoreCase);

	private TableView TableFor() {
		if (view is { } existing) {
			return existing;
		}

		var made = new TableView(look ??= new TableLook(Host.Theme)) { Mode = TableSelect.Multiple };
		made.AddRequested += () => Do(AddAsync, "Adding");
		made.CellDoubleTapped += OnDoubleTap;
		made.ContextRequested += OnContext;
		made.AddLineContextRequested += OnAddLineContext;
		made.SelectionChanged += UpdateRemove;
		view = made;
		return made;
	}

	private void ShowTable(string tabName, TableColumn[] columns, List<TableRow> rows, string addTip) {
		var table = TableFor();
		table.AddLine = true;
		table.AddTip = addTip;
		table.Set(columns, rows, keepState: drawnTab == tabName);
		drawnTab = tabName;

		if (!ReferenceEquals(tableHost.Child, table)) {
			tableHost.Child = table;
		}

		UpdateRemove();
	}

	private void UpdateRemove() {
		removeItem.IsEnabled = project is not null && view is { Selected.Count: > 0 };
	}

	private static string Plural(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count.ToString(CultureInfo.InvariantCulture)} {many}";

	private static Dictionary<long, T> Index<T>(IEnumerable<T> items, Func<T, long> id) {
		var found = new Dictionary<long, T>();

		foreach (var item in items) {
			found.TryAdd(id(item), item);
		}

		return found;
	}

	private static string OneLine(string text) => text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();

	private static string NameOf(FriendRecord friend) => friend.Display.Length > 0 ? friend.Display : friend.Label;

	private static string NameOf(ProjectUser user) => user.Name.Length > 0 ? user.Name : user.User;

	private static string NameOf(ProjectWorker worker) => worker.Name.Length > 0 ? worker.Name : Path.GetFileNameWithoutExtension(worker.Path);

	// --- Tasks -------------------------------------------------------------------------------------------------------------------

	private static int Rank(string status) => status switch {
		"doing" => 0,
		"blocked" => 1,
		"todo" => 2,
		_ => 3
	};

	private void DrawTasks() {
		var data = project!;
		addItem.Content = "+ Task";
		var users = Index(data.Users, user => user.Id);
		var workers = Index(data.Workers, worker => worker.Id);
		var today = ProjectFile.Today();
		var rows = new List<TableRow>();

		foreach (var task in data.Tasks
			.Where(task => !state.HideDone || task.Status != "done")
			.OrderBy(task => Rank(task.Status))
			.ThenBy(task => task.Due is { Length: > 0 } due ? due : "9999", StringComparer.Ordinal)
			.ThenBy(task => task.Id)) {

			var done = task.Status == "done";
			var late = !done && task.Due is { Length: 10 } due && string.CompareOrdinal(due, today) < 0;

			rows.Add(new TableRow(task.Id, [
				new(task.Title.Length > 0 ? task.Title : "(no title)", done || task.Title.Length == 0),
				new(task.Status, done),
				task.Assignee is { } who ? users.TryGetValue(who, out var user) ? NameOf(user) : new TableCell("(gone)", true) : new TableCell("", true),
				task.Worker is { } which ? workers.TryGetValue(which, out var worker) ? NameOf(worker) : new TableCell("(gone)", true) : new TableCell("", true),
				new(task.Due is { Length: > 0 } text ? late ? $"{text} · late" : text : "", done || task.Due is not { Length: > 0 }),
				new(OneLine(task.Notes), true, task.Notes.Length > 0 ? task.Notes : null)
			]));
		}

		var hidden = data.Tasks.Count - rows.Count;
		itemHint.Text = data.Tasks.Count == 0
			? "No tasks yet. + Task adds one."
			: $"Double-click a task to change it; right-click for status, who and worker.{(hidden > 0 ? $" {Plural(hidden, "done task is", "done tasks are")} hidden." : "")}";

		ShowTable("tasks", TaskColumns, rows, "Add a task");
	}

	private async Task TaskDialogAsync(ProjectTask? task) {
		var data = project ?? throw new InvalidOperationException("No project is open.");
		var title = new TextBox { Text = task?.Title ?? "", PlaceholderText = "What needs doing", MinWidth = 400 };
		var status = new ComboBox { MinWidth = 150 };

		foreach (var name in ProjectFile.Statuses) {
			status.Items.Add(name);
		}

		status.SelectedItem = task?.Status ?? ProjectFile.Statuses[0];

		var whoIds = new List<long?> { null };
		var who = new ComboBox { MinWidth = 260 };
		who.Items.Add("(nobody)");

		foreach (var user in data.Users) {
			whoIds.Add(user.Id);
			who.Items.Add(NameOf(user));
		}

		who.SelectedIndex = Math.Max(0, whoIds.IndexOf(task?.Assignee));

		var workerIds = new List<long?> { null };
		var worker = new ComboBox { MinWidth = 260 };
		worker.Items.Add("(none)");

		foreach (var item in data.Workers) {
			workerIds.Add(item.Id);
			worker.Items.Add(NameOf(item));
		}

		worker.SelectedIndex = Math.Max(0, workerIds.IndexOf(task?.Worker));

		var due = new TextBox { Text = task?.Due ?? "", PlaceholderText = "yyyy-mm-dd, or empty", MinWidth = 150 };
		var notes = new TextBox { Text = task?.Notes ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80, MaxHeight = 160, MinWidth = 400 };
		var problemText = new TextBlock { Foreground = Host.Theme.Danger, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, MaxWidth = 420 };

		var body = new StackPanel { Spacing = 6 };
		body.Children.Add(Labelled("Task", title));
		body.Children.Add(Labelled("Status", status));
		body.Children.Add(Labelled(data.Users.Count == 0 ? "Who (add users first)" : "Who", who));
		body.Children.Add(Labelled(data.Workers.Count == 0 ? "Worker (add workers first)" : "Worker", worker));
		body.Children.Add(Labelled("Due", due));
		body.Children.Add(Labelled("Notes (only you see these; the web app never gets them)", notes));
		body.Children.Add(problemText);

		string? dueText = null;

		// False keeps the dialog open, with what is wrong shown in it.
		bool Accept() {
			var typed = due.Text.Trim();
			var parsed = DateTime.MinValue;

			if (title.Text.Trim().Length == 0) {
				problemText.Text = "A task needs a title.";
				problemText.Visibility = Visibility.Visible;
				return false;
			}

			if (typed.Length > 0 && !DateTime.TryParse(typed, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) {
				problemText.Text = "The due date isn't a date: write it like 2026-12-31, or leave it empty.";
				problemText.Visibility = Visibility.Visible;
				return false;
			}

			dueText = typed.Length == 0 ? null : parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
			return true;
		}

		if (!await DialogAsync(task is null ? "New task" : "Change the task", body, task is null ? "Add" : "Save", Accept, () => title.Focus(FocusState.Programmatic))) {
			return;
		}

		JsonObject Values() => new() {
			["title"] = title.Text.Trim(),
			["status"] = status.SelectedItem as string ?? ProjectFile.Statuses[0],
			["assignee"] = who.SelectedIndex > 0 ? whoIds[who.SelectedIndex] : null,
			["worker"] = worker.SelectedIndex > 0 ? workerIds[worker.SelectedIndex] : null,
			["due"] = dueText,
			["notes"] = notes.Text.Trim().Length > 0 ? notes.Text.Trim() : null
		};

		if (task is null) {
			await AddRowAsync(ProjectFile.TasksTable, Values());
			Reload();
			Say($"Added the task \"{title.Text.Trim()}\".");
		}
		else {
			await UpdateRowAsync(ProjectFile.TasksTable, task.Id, Values());
			Reload();
			Say($"Saved the task \"{title.Text.Trim()}\".");
		}
	}

	private static StackPanel Labelled(string label, FrameworkElement control) {
		var stack = new StackPanel { Spacing = 2 };
		stack.Children.Add(new TextBlock { Text = label, FontSize = 12, Opacity = 0.75 });
		stack.Children.Add(control);
		return stack;
	}

	// The same change on every task in ids (a fresh set of values for each: a JSON node belongs to one object only).
	private async Task SetTasksAsync(IReadOnlyList<long> ids, Func<JsonObject> values, string said) {
		foreach (var id in ids) {
			await UpdateRowAsync(ProjectFile.TasksTable, id, values());
		}

		Reload();
		Say($"{said}: {Plural(ids.Count, "task", "tasks")}.");
	}

	private async Task DeleteTasksAsync(IReadOnlyList<long> ids) {
		if (!await ConfirmAsync("Delete the tasks?", $"{Plural(ids.Count, "task is", "tasks are")} deleted from the project. This can't be undone.", "Delete")) {
			return;
		}

		await DeleteRowsAsync(ProjectFile.TasksTable, ids);
		Reload();
		Say($"Deleted {Plural(ids.Count, "task", "tasks")}.");
	}

	private void TaskMenu(TableHit hit, ProjectTask task, IReadOnlyList<long> ids) {
		var data = project!;
		var menu = new MenuFlyout();

		AddItem(menu, "Edit…", () => Do(() => TaskDialogAsync(task), "Changing the task"));

		var statusMenu = new MenuFlyoutSubItem { Text = "Status" };

		foreach (var name in ProjectFile.Statuses) {
			var item = new ToggleMenuFlyoutItem { Text = name, IsChecked = ids.Count == 1 && task.Status == name };
			item.Click += (_, _) => Do(() => SetTasksAsync(ids, () => new JsonObject { ["status"] = name }, $"Marked {name}"), "Changing the status");
			statusMenu.Items.Add(item);
		}

		menu.Items.Add(statusMenu);

		var whoMenu = new MenuFlyoutSubItem { Text = "Who" };
		AddItem(whoMenu, "(nobody)", () => Do(() => SetTasksAsync(ids, () => new JsonObject { ["assignee"] = null }, "Gave to nobody"), "Changing who"));

		foreach (var user in data.Users) {
			var id = user.Id;
			AddItem(whoMenu, NameOf(user), () => Do(() => SetTasksAsync(ids, () => new JsonObject { ["assignee"] = id }, $"Gave to {NameOf(user)}"), "Changing who"));
		}

		menu.Items.Add(whoMenu);

		var workerMenu = new MenuFlyoutSubItem { Text = "Worker" };
		AddItem(workerMenu, "(none)", () => Do(() => SetTasksAsync(ids, () => new JsonObject { ["worker"] = null }, "Linked to no worker"), "Changing the worker"));

		foreach (var worker in data.Workers) {
			var id = worker.Id;
			AddItem(workerMenu, NameOf(worker), () => Do(() => SetTasksAsync(ids, () => new JsonObject { ["worker"] = id }, $"Linked to {NameOf(worker)}"), "Changing the worker"));
		}

		menu.Items.Add(workerMenu);
		menu.Items.Add(new MenuFlyoutSeparator());
		AddItem(menu, ids.Count == 1 ? "Delete" : $"Delete {ids.Count} tasks", () => Do(() => DeleteTasksAsync(ids), "Deleting"));
		menu.ShowAt(hit.Cell, hit.Position);
	}

	// --- Users -------------------------------------------------------------------------------------------------------------------

	private void DrawUsers() {
		var data = project!;
		addItem.Content = "+ User";
		var friends = RelayAgent.Current?.Friends.List() ?? [];
		var now = DateTimeOffset.UtcNow;
		var sharing = data.Workers.Count(worker => worker.Share);
		var rows = new List<TableRow>();

		foreach (var user in data.Users) {
			var friend = friends.FirstOrDefault(item => item.Id == user.User);
			var tasks = data.Tasks.Count(task => task.Assignee == user.Id && task.Status != "done");

			var stateCell = friend is null
				? new TableCell("token gone", true, "This token was revoked in the Relay panel (or the relay agent hasn't loaded it yet): they see nothing. Remove them from the project when you like.")
				: !friend.Active(now)
					? new TableCell("ran out", true, "The token's time is up: they see nothing until you extend it in the Relay panel.")
					: new TableCell(friend.Expires is { } end ? $"active, ends {end.ToLocalTime():MMM d}" : "active");

			rows.Add(new TableRow(user.Id, [
				new(NameOf(friend is null ? user : new ProjectUser(user.Id, user.User, user.Name.Length > 0 ? user.Name : NameOf(friend), user.Added)), false, "The name they were given when added."),
				new(user.User, true, "The id of their token (the Users panel's and the Relay panel's). The token itself is never kept here."),
				new(user.Added ?? "", true),
				stateCell,
				tasks == 0 ? new TableCell("", true) : tasks.ToString(CultureInfo.InvariantCulture),
				new(sharing == 0 && data.Tasks.Count == 0 ? "nothing yet" : $"{Plural(sharing, "worker", "workers")}, tasks", sharing == 0 && data.Tasks.Count == 0,
					"What this project shows them on the web app: the workers marked Shared (and their sub-workers), and the tasks - title, status, due date, and which are theirs. Never the notes, never who else is in the project.")
			]));
		}

		itemHint.Text = data.Users.Count == 0
			? friends.Count == 0
				? "No users yet. Make a token for someone in the Relay panel (Add a user…); then add them here."
				: "No users in this project yet. + User picks from the Users panel."
			: "Everyone listed sees the project's tasks and shared workers on the web app. Right-click to remove someone.";

		ShowTable("users", UserColumns, rows, "Add users");
	}

	private async Task AddUsersAsync() {
		var data = project ?? throw new InvalidOperationException("No project is open.");
		var friends = RelayAgent.Current?.Friends.List() ?? [];
		var have = new HashSet<string>(data.Users.Select(user => user.User), StringComparer.Ordinal);
		var candidates = friends.Where(friend => !have.Contains(friend.Id)).ToList();

		if (candidates.Count == 0) {
			Say(friends.Count == 0
				? "There are no users yet: make a token for someone in the Relay panel (Add a user…), then add them here."
				: "Everyone in the Users panel is in this project already.");

			return;
		}

		var now = DateTimeOffset.UtcNow;
		var body = new StackPanel { Spacing = 4, MinWidth = 420 };

		body.Children.Add(new TextBlock {
			Text = "The people you tick see this project on the web app: its tasks (title, status, due date, and which are theirs) and the workers marked Shared, with their sub-workers. They can't change anything unless you let them answer in the Relay panel.",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 12,
			Opacity = 0.8,
			Margin = new Thickness(0, 0, 0, 6)
		});

		var boxes = new List<(CheckBox Box, FriendRecord Friend)>();

		foreach (var friend in candidates) {
			var box = new CheckBox { Content = $"{NameOf(friend)} · {friend.Id}{(friend.Active(now) ? "" : " (ran out)")}", MinWidth = 0 };
			boxes.Add((box, friend));
			body.Children.Add(box);
		}

		if (!await DialogAsync("Add users to the project", body, "Add")) {
			return;
		}

		var chosen = boxes.Where(item => item.Box.IsChecked == true).Select(item => item.Friend).ToList();

		if (chosen.Count == 0) {
			return;
		}

		var added = 0;
		string? failure = null;

		foreach (var friend in chosen) {
			try {
				await AddRowAsync(ProjectFile.UsersTable, new JsonObject { ["user"] = friend.Id, ["name"] = NameOf(friend), ["added"] = ProjectFile.Today() });
				added++;
			}
			catch (InvalidOperationException exception) {
				failure = exception.Message;
			}
		}

		Reload();

		if (failure is not null) {
			Fail(failure);
		}
		else {
			Say($"Added {Plural(added, "user", "users")} to the project.");
		}
	}

	private async Task RemoveUsersAsync(IReadOnlyList<long> ids) {
		var data = project ?? throw new InvalidOperationException("No project is open.");
		var tasks = data.Tasks.Count(task => task.Assignee is { } who && ids.Contains(who));

		var message = $"{Plural(ids.Count, "user is", "users are")} taken out of the project, and stop seeing it on the web app (what the workers' own user lists give them stays)."
			+ (tasks > 0 ? $" {Plural(tasks, "task stays", "tasks stay")}, but with nobody on {(tasks == 1 ? "it" : "them")}." : "");

		if (!await ConfirmAsync("Remove from the project?", message, "Remove")) {
			return;
		}

		await DeleteRowsAsync(ProjectFile.UsersTable, ids);
		Reload();
		Say($"Removed {Plural(ids.Count, "user", "users")} from the project.");
	}

	private void UserMenu(TableHit hit, IReadOnlyList<long> ids) {
		var menu = new MenuFlyout();
		AddItem(menu, "Show in the Users panel", () => Host.ShowPanel("users"));
		menu.Items.Add(new MenuFlyoutSeparator());
		AddItem(menu, ids.Count == 1 ? "Remove from the project" : $"Remove {ids.Count} users from the project", () => Do(() => RemoveUsersAsync(ids), "Removing"));
		menu.ShowAt(hit.Cell, hit.Position);
	}

	// --- Workers -----------------------------------------------------------------------------------------------------------------

	private void DrawWorkers() {
		var data = project!;
		addItem.Content = "+ Worker";
		var rows = new List<TableRow>();

		foreach (var worker in data.Workers) {
			var full = ProjectFile.ResolvePath(data.Folder, worker.Path);
			var exists = full.Length > 0 && File.Exists(full);
			var known = webKnown.TryGetValue(full, out var kept) ? kept.Known : null;
			var tasks = data.Tasks.Count(task => task.Worker == worker.Id && task.Status != "done");

			var status = !exists
				? new TableCell("file missing", true, "This worker's file isn't there: it was moved, renamed or deleted. Remove it from the project and add it again.")
				: !worker.Share
					? new TableCell("private: not shown", true, "Marked private: the project doesn't show this worker to its users (the worker's own user list still can).")
					: known == false
						? new TableCell("the web app can't find it", true, "The web app lists workers by folder (a Storage filter, or a folder the Workers panel has an order for). Open this worker's folder there and it will show.")
						: data.Users.Count == 0
							? new TableCell("no users yet", true, "Add users on the Users tab: they will see this worker, and its sub-workers.")
							: new TableCell($"shown to {Plural(data.Users.Count, "user", "users")}, and its sub-workers", false, "Shown the way a friend always saw a worker: its name, state, the end of its last output. They can't start it, and answer only if you let them.");

			rows.Add(new TableRow(worker.Id, [
				new(NameOf(worker)),
				new(worker.Path, true, full.Length > 0 && !SameFile(full, worker.Path) ? full : null),
				new(worker.Share ? "yes" : "private", !worker.Share),
				status,
				tasks == 0 ? new TableCell("", true) : tasks.ToString(CultureInfo.InvariantCulture)
			]));
		}

		itemHint.Text = data.Workers.Count == 0
			? "No workers yet. + Worker makes a new one here (or adds ones that exist); Paste worker adds one you copied."
			: "Everyone in Users sees the workers marked Shared, and their sub-workers. Right-click a worker to hide it or give it users of its own.";

		ShowTable("workers", WorkerColumns, rows, "Add workers");
		CheckWebAsync().Forget(Host, "Asking the web app");
	}

	// Asks the phone side which workers it can find (it needs its project list, which it keeps 5 s), then draws again if an answer changed.
	private async Task CheckWebAsync() {
		var data = project;

		if (data is null || data.Workers.Count == 0) {
			return;
		}

		var changed = false;

		foreach (var path in data.WorkerPaths(sharingOnly: true).Take(60)) {
			if (webKnown.TryGetValue(path, out var kept) && DateTime.UtcNow - kept.At < TimeSpan.FromSeconds(20)) {
				continue;
			}

			var known = await PhoneApi.KnowsWorkerAsync(path, CancellationToken.None);

			if (!webKnown.TryGetValue(path, out var before) || before.Known != known) {
				changed = true;
			}

			webKnown[path] = (DateTime.UtcNow, known);
		}

		if (changed && !disposed && tab == "workers" && ReferenceEquals(project, data)) {
			DrawWorkers();
		}
	}

	private async Task AddWorkersAsync() {
		var data = project ?? throw new InvalidOperationException("No project is open.");
		var have = new HashSet<string>(data.WorkerPaths(sharingOnly: false), StringComparer.OrdinalIgnoreCase);
		var boxes = new List<(CheckBox Box, string Path)>();
		var list = new StackPanel { Spacing = 2 };

		var empty = new TextBlock { Text = "There are no other workers in the project's folder. Other file… adds one from anywhere.", TextWrapping = TextWrapping.Wrap, Opacity = 0.75, MaxWidth = 440 };

		void AddBox(string path, bool check) {
			if (have.Contains(path) || boxes.Any(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) {
				return;
			}

			var box = new CheckBox { Content = ProjectFile.StorePath(data.Folder, path), IsChecked = check, MinWidth = 0 };
			boxes.Add((box, path));
			list.Children.Add(box);
			empty.Visibility = Visibility.Collapsed;
		}

		foreach (var path in WorkersUnder(data.Folder)) {
			AddBox(path, false);
		}

		var other = new Button { Content = "Other file…", Margin = new Thickness(0, 6, 0, 0) };

		other.Click += async (_, _) => {
			if (await FilePicker.PickFilesAsync("Add workers to the project (.wrk)", data.Folder) is not { } picked) {
				return;
			}

			foreach (var path in picked.Where(path => path.EndsWith(WorkerFile.Extension, StringComparison.OrdinalIgnoreCase))) {
				AddBox(Path.GetFullPath(path), true);
			}
		};

		var body = new StackPanel { Spacing = 6, MinWidth = 420 };

		body.Children.Add(new TextBlock {
			Text = "Add makes a new worker in the project's folder, and opens it. To add workers that exist already instead, tick them first (Other file… finds more).",
			TextWrapping = TextWrapping.Wrap
		});

		body.Children.Add(new TextBlock {
			Text = "Everyone in the project's Users sees the workers in it, and each one's sub-workers. Untick Shared later on a worker to keep it private.",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 12,
			Opacity = 0.8
		});

		body.Children.Add(empty);
		body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 300 });
		body.Children.Add(other);

		if (!await DialogAsync("Add workers to the project", body, "Add")) {
			return;
		}

		var chosen = boxes.Where(item => item.Box.IsChecked == true).Select(item => item.Path).ToList();

		if (chosen.Count == 0) {
			await CreateWorkerAsync(data);
			return;
		}

		await AddWorkerPathsAsync(data, chosen);
	}

	// Puts these workers (full paths of .wrk files) in the project - by reference: the files stay where they are - then draws the
	// list again with them picked. Says what happened; returns the ones that went in.
	private async Task<List<string>> AddWorkerPathsAsync(ProjectData data, IReadOnlyList<string> paths) {
		var added = new List<string>();
		string? failure = null;

		foreach (var path in paths) {
			try {
				await AddRowAsync(ProjectFile.WorkersTable, new JsonObject {
					["path"] = ProjectFile.StorePath(data.Folder, path),
					["name"] = Path.GetFileNameWithoutExtension(path),
					["share"] = true,
					["added"] = ProjectFile.Today()
				});

				added.Add(path);
			}
			catch (InvalidOperationException exception) {
				failure = exception.Message;
			}
		}

		Reload();
		PickWorkers(added);

		if (failure is not null) {
			Fail(failure);
		}
		else {
			Say(added.Count == 1
				? $"Added the worker \"{Path.GetFileNameWithoutExtension(added[0])}\" to the project."
				: $"Added {Plural(added.Count, "worker", "workers")} to the project.");
		}

		return added;
	}

	// The project's Workers table with these workers (full paths) picked and in view.
	private void PickWorkers(IReadOnlyList<string> paths) {
		if (project is not { } data || view is null || tab != "workers") {
			return;
		}

		var ids = data.Workers
			.Where(worker => paths.Any(path => SameFile(ProjectFile.ResolvePath(data.Folder, worker.Path), path)))
			.Select(worker => (object)worker.Id)
			.ToList();

		if (ids.Count == 0) {
			return;
		}

		view.SetSelected(ids);
		view.ScrollTo(ids[^1]);
		UpdateRemove();
	}

	// Add with nothing ticked: a new worker (.wrk) in the project's folder, put in the project, and shown - in the project's list,
	// in the Workers list (which lists the active command window's folder: that goes to the project's) and in the Worker window.
	private async Task CreateWorkerAsync(ProjectData data) {
		if (!Directory.Exists(data.Folder)) {
			throw new InvalidOperationException("The project's folder isn't there any more, so there is nowhere to make a worker.");
		}

		string path;

		try {
			path = WorkerFile.CreateIn(data.Folder);
			WorkerOrder.AppendLast(Host, path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			throw new InvalidOperationException($"Couldn't make a worker in {data.Folder}: {exception.Message}");
		}

		if ((await AddWorkerPathsAsync(data, [path])).Count > 0) {
			await ShowWorkerAsync(path);
		}
	}

	// The worker picked in the Workers list and open in the Worker window. The Workers list shows the folder of the active command
	// window, so that window goes to the worker's folder when it is somewhere else (a window is opened there when there is none).
	private async Task ShowWorkerAsync(string path) {
		var folder = Path.GetDirectoryName(path) ?? "";

		try {
			if (Host.ActiveCommandWindowId is { } window) {
				if (!(Host.ActiveFolder is { } active && PanelKit.SamePath(active, folder, Host.PathComparison))) {
					await Host.WhenReadyAsync(window).WaitAsync(TimeSpan.FromSeconds(10));
					await Host.SetFolderAsync(window, folder);
				}
			}
			else {
				await Host.WhenReadyAsync(Host.OpenCommandWindow(folder)).WaitAsync(TimeSpan.FromSeconds(10));
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException) {
			Host.Report($"The Workers list couldn't be taken to {folder}: {exception.Message}", isError: true);
		}

		Host.Shared.Post(WorkerKeys.Selected, path);
		Host.ShowPanel("workers");
		Host.ShowPanel("worker");
	}

	// Paste worker: the worker last copied (Copy worker in the terminal, the Workers list or the Worker window), else the path of a
	// .wrk file on the system clipboard - put in the project by reference.
	private async Task PasteWorkerAsync() {
		var data = project ?? throw new InvalidOperationException("No project is open.");

		if (tab != "workers") {
			ShowTab("workers");
		}

		var path = WorkerClipboard.Reference(Host) ?? await WorkerPathOnClipboardAsync();

		if (path is null) {
			Say("There is no worker to paste: right-click a worker (in the terminal, the Workers list or the Worker window) and pick Copy worker first.");
			return;
		}

		if (data.WorkerPaths(sharingOnly: false).Any(have => SameFile(have, path))) {
			PickWorkers([path]);
			Say($"\"{Path.GetFileNameWithoutExtension(path)}\" is in the project already.");
			return;
		}

		await AddWorkerPathsAsync(data, [path]);
	}

	// A .wrk file's full path, when that is what the system clipboard holds as text (Copy worker path does that).
	private static async Task<string?> WorkerPathOnClipboardAsync() {
		try {
			var held = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();

			if (!held.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)) {
				return null;
			}

			var text = (await held.GetTextAsync()).Trim().Trim('"');

			return text.EndsWith(WorkerFile.Extension, StringComparison.OrdinalIgnoreCase) && Path.IsPathRooted(text) && File.Exists(text)
				? Path.GetFullPath(text)
				: null;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			// The clipboard was busy or held something else: nothing to paste from it.
			return null;
		}
	}

	// A worker file was renamed (in the Worker window, or the terminal): the project's row for it follows, so it isn't left "file missing".
	private void OnWorkerRenamed(string oldPath, string newPath) {
		if (disposed || project is not { } data) {
			return;
		}

		var rows = data.Workers.Where(worker => SameFile(ProjectFile.ResolvePath(data.Folder, worker.Path), oldPath)).ToList();

		if (rows.Count == 0) {
			return;
		}

		Do(async () => {
			foreach (var row in rows) {
				var values = new JsonObject { ["path"] = ProjectFile.StorePath(data.Folder, newPath) };

				if (row.Name.Length == 0 || row.Name == Path.GetFileNameWithoutExtension(oldPath)) {
					values["name"] = Path.GetFileNameWithoutExtension(newPath);
				}

				await UpdateRowAsync(ProjectFile.WorkersTable, row.Id, values);
			}

			Reload();
		}, "Following a renamed worker");
	}

	// The tooltip of Paste worker: which worker it would add.
	private void ShowPasteTip() {
		if (pasteItem is null) {
			return;
		}

		ToolTipService.SetToolTip(pasteItem, WorkerClipboard.Reference(Host) is { } held
			? $"Adds {Path.GetFileNameWithoutExtension(held)}, the worker you copied, to the project. Ctrl+V does the same after a click in this panel."
			: "Adds the worker you copied to the project: right-click a worker (terminal, Workers list, Worker window) and pick Copy worker first. A worker file's path on the clipboard works too. Ctrl+V does the same after a click in this panel.");
	}

	// Right-click on the blank + line: Paste worker.
	private void OnAddLineContext(TableHit hit) {
		if (project is null || tab != "workers") {
			return;
		}

		var menu = new MenuFlyout();
		var held = WorkerClipboard.Reference(Host);
		var paste = new MenuFlyoutItem { Text = held is null ? "Paste worker" : $"Paste worker \"{Path.GetFileNameWithoutExtension(held)}\"" };
		ToolTipService.SetToolTip(paste, "Adds the worker you copied (Copy worker) to this project: the worker itself, by its file, not a clone. Ctrl+V does the same.");
		paste.Click += (_, _) => Do(PasteWorkerAsync, "Pasting a worker");
		menu.Items.Add(paste);
		AddItem(menu, "Add workers…", () => Do(AddWorkersAsync, "Adding"));
		menu.ShowAt(hit.Cell, hit.Position);
	}

	// The .wrk files in a folder and a few levels down (not into build output, repositories or links).
	private static List<string> WorkersUnder(string folder) {
		var found = new List<string>();
		var budget = 300;
		Walk(folder, 0);
		return found;

		void Walk(string directory, int depth) {
			if (budget-- <= 0 || found.Count >= 200) {
				return;
			}

			try {
				found.AddRange(Directory.EnumerateFiles(directory, "*" + WorkerFile.Extension)
					.Where(path => path.EndsWith(WorkerFile.Extension, StringComparison.OrdinalIgnoreCase))
					.Order(StringComparer.OrdinalIgnoreCase));

				if (depth >= 3) {
					return;
				}

				foreach (var sub in Directory.EnumerateDirectories(directory).Order(StringComparer.OrdinalIgnoreCase)) {
					if (SkippedFolders.Contains(Path.GetFileName(sub)) || (File.GetAttributes(sub) & System.IO.FileAttributes.ReparsePoint) != 0) {
						continue;
					}

					Walk(sub, depth + 1);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// A folder that can't be read has no workers to offer.
			}
		}
	}

	private async Task RemoveWorkersAsync(IReadOnlyList<long> ids) {
		var data = project ?? throw new InvalidOperationException("No project is open.");
		var tasks = data.Tasks.Count(task => task.Worker is { } which && ids.Contains(which));

		var message = $"{Plural(ids.Count, "worker is", "workers are")} taken out of the project (the files stay where they are), and the project stops showing {(ids.Count == 1 ? "it" : "them")} to its users."
			+ (tasks > 0 ? $" {Plural(tasks, "task stays", "tasks stay")}, linked to no worker." : "");

		if (!await ConfirmAsync("Remove from the project?", message, "Remove")) {
			return;
		}

		await DeleteRowsAsync(ProjectFile.WorkersTable, ids);
		Reload();
		Say($"Removed {Plural(ids.Count, "worker", "workers")} from the project.");
	}

	private async Task SetSharedAsync(IReadOnlyList<long> ids, bool share) {
		foreach (var id in ids) {
			await UpdateRowAsync(ProjectFile.WorkersTable, id, new JsonObject { ["share"] = share });
		}

		Reload();
		Say(share ? $"{Plural(ids.Count, "worker is", "workers are")} shown to the project's users." : $"{Plural(ids.Count, "worker is", "workers are")} kept private.");
	}

	private void WorkerMenu(TableHit hit, ProjectWorker worker, IReadOnlyList<long> ids) {
		var data = project!;
		var menu = new MenuFlyout();
		var chosen = data.Workers.Where(item => ids.Contains(item.Id)).ToList();
		var allShared = chosen.All(item => item.Share);

		var toggle = new ToggleMenuFlyoutItem { Text = "Shown to the project's users", IsChecked = allShared };
		toggle.Click += (_, _) => Do(() => SetSharedAsync(ids, !allShared), "Changing what is shown");
		menu.Items.Add(toggle);

		var full = ProjectFile.ResolvePath(data.Folder, worker.Path);

		// Copy worker (to paste in another project, or a Workers list) and Paste worker (the one copied, into this project).
		if (ids.Count == 1 && full.Length > 0 && File.Exists(full)) {
			AddItem(menu, WorkerClipboard.Label(full), () => WorkerClipboard.Copy(Host, full));
		}

		AddItem(menu, "Paste worker", () => Do(PasteWorkerAsync, "Pasting a worker"));
		menu.Items.Add(new MenuFlyoutSeparator());

		if (ids.Count == 1 && full.Length > 0 && File.Exists(full)) {
			AddItem(menu, "Users of this worker…", () => Do(async () => {
				await WorkerUsers.EditAsync(View.XamlRoot, full, text => SetStatus(text));
				Reload();
			}, "Worker users"));
		}

		menu.Items.Add(new MenuFlyoutSeparator());
		AddItem(menu, ids.Count == 1 ? "Remove from the project" : $"Remove {ids.Count} workers from the project", () => Do(() => RemoveWorkersAsync(ids), "Removing"));
		menu.ShowAt(hit.Cell, hit.Position);
	}

	// --- what the buttons and the table's events do ---------------------------------------------------------------------------

	private Task AddAsync() => tab switch {
		"users" => AddUsersAsync(),
		"workers" => AddWorkersAsync(),
		_ => TaskDialogAsync(null)
	};

	private Task RemoveSelectedAsync() {
		var ids = view?.Selected.OfType<long>().ToList() ?? [];

		if (project is null || ids.Count == 0) {
			return Task.CompletedTask;
		}

		return tab switch {
			"users" => RemoveUsersAsync(ids),
			"workers" => RemoveWorkersAsync(ids),
			_ => DeleteTasksAsync(ids)
		};
	}

	private void OnDoubleTap(TableHit hit) {
		if (project is null || tab != "tasks" || hit.Row?.Key is not long id || project.Tasks.FirstOrDefault(task => task.Id == id) is not { } task) {
			return;
		}

		Do(() => TaskDialogAsync(task), "Changing the task");
	}

	private void OnContext(TableHit hit) {
		if (project is null || hit.Row?.Key is not long id || view is null) {
			return;
		}

		// A row inside the selection acts on the whole selection; any other row, on itself.
		IReadOnlyList<long> ids = view.Selected.Contains(id) ? [.. view.Selected.OfType<long>()] : [id];

		switch (tab) {
			case "users":
				UserMenu(hit, ids);
				break;

			case "workers":
				if (project.Workers.FirstOrDefault(worker => worker.Id == id) is { } worker) {
					WorkerMenu(hit, worker, ids);
				}

				break;

			default:
				if (project.Tasks.FirstOrDefault(task => task.Id == id) is { } task) {
					TaskMenu(hit, task, ids);
				}

				break;
		}
	}

	private static void AddItem(MenuFlyout menu, string text, Action click) {
		var item = new MenuFlyoutItem { Text = text };
		item.Click += (_, _) => click();
		menu.Items.Add(item);
	}

	private static void AddItem(MenuFlyoutSubItem menu, string text, Action click) {
		var item = new MenuFlyoutItem { Text = text };
		item.Click += (_, _) => click();
		menu.Items.Add(item);
	}
}
