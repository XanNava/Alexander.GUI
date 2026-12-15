using Alexander.Gui.Panels.Database;
using Alexander.Gui.Panels.Projects;

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Alexander.Gui.Panels.Explorer;

// Folders - databases. A database file (.adb) is a storage folder: what it holds - its tables, and what they are
// made of - is what it expands into, the way a folder expands into its subfolders. They show wherever they are
// (in every folder, whether or not "Show files" is on), can be made filters like a folder (and the Alexander
// database always is one - the application's own state, see AlexanderStateDb), and picking one (or a table of it)
// shows it in the Database panel.
//
//   Alexander ▸ Keys              the root: every table of the database, with its group
//             ▸ <group> ▸ <table> ▸ <column>
//             ▸ Panel databases ▸ <one database per panel, expandable the same way>
//             ▸ Relations, Key links, Attachments   what ties the tables together
//             ▸ File              kind, when it was made, how big
public sealed partial class FoldersPanel {
	private const string DatabasePanelId = "database";
	private const string ProjectsPanelId = "projects";

	private const string DbSymbol = "🗄";
	private const string GroupSymbol = "❖";
	private const string TableSymbol = "▦";
	private const string ProjectSymbol = "📋";
	private const string KeysSymbol = "🔑";
	private const string ColumnSymbol = "▫";
	private const string DetailSymbol = "·";

	// --- which paths are databases ------------------------------------------------------------

	private static bool IsDbPath(string path) {
		return DbSummary.Extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
	}

	// A project file: a database of its own kind (tasks, users, workers) that opens in the Projects panel.
	private static bool IsProjectFile(string path) => ProjectFile.IsProjectPath(path);

	private static bool IsAlexanderFile(string path) {
		try {
			return IsDbPath(path) && AlexanderStateDb.IsAlexander(path);
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			return false;
		}
	}

	private static bool IsDbFile(string path) => IsDbPath(path) && System.IO.File.Exists(path);

	// A filter's place is there to show: a folder, a database file - or the Alexander database, which is made the
	// first time it is opened, so it is always there.
	private static bool FilterExists(string path) {
		return IsDbPath(path) ? IsAlexanderFile(path) || System.IO.File.Exists(path) : Directory.Exists(path);
	}

	// "Only show filtered folders" hides the rest of the tree - unless the Alexander database is the only filter
	// there is: it is always one, so on its own it doesn't empty the tree.
	private bool FiltersOnlyApply(List<(string Path, string Label)> filters) {
		return saved.FiltersOnly && ShowFilters && filters.Any(filter => !IsAlexanderFile(filter.Path));
	}

	private static string DbLabel(string file) {
		return IsAlexanderFile(file) ? "Alexander" : Path.GetFileNameWithoutExtension(file);
	}

	// What a filter chip and a filter row are called.
	private static string FilterLabel(string path) {
		return IsDbPath(path) ? DbLabel(path) : PanelKit.DisplayName(path);
	}

	private static string? KindOfFile(string file) {
		if (IsAlexanderFile(file)) {
			return AlexanderStateDb.AlexanderKind;
		}

		if (IsProjectFile(file)) {
			return ProjectFile.Kind;
		}

		try {
			return AlexanderStateDb.IsPanelDatabase(file) ? AlexanderStateDb.PanelKind : AlexanderStateDb.IsWorkerDatabase(file) ? AlexanderStateDb.WorkerKind : null;
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			return null;
		}
	}

	// --- nodes ------------------------------------------------------------------------------------

	// A database as a row; its contents are read when it is first opened.
	private TreeViewNode CreateDbNode(string file, string? label = null, string? kind = null) {
		var entry = new DbEntry(DbPart.Database, label ?? DbLabel(file), file) {
			Kind = kind ?? KindOfFile(file),
			Symbol = IsProjectFile(file) ? ProjectSymbol : DbSymbol,
			Tip = file
		};

		entry.Info = entry.Kind switch {
			AlexanderStateDb.AlexanderKind => "app state",
			AlexanderStateDb.PanelKind => "panel",
			AlexanderStateDb.WorkerKind => "worker",
			ProjectFile.Kind => "project",
			_ => ""
		};

		UpdateDbMark(entry);
		return new TreeViewNode { Content = entry, HasUnrealizedChildren = true };
	}

	private static TreeViewNode DbNode(DbPart part, string label, string file, string? table, string symbol, string info = "", string? tip = null) {
		return new TreeViewNode { Content = new DbEntry(part, label, file, table) { Symbol = symbol, Info = info, Tip = tip } };
	}

	// The search mark of a database that is a filter (the Alexander one, while its chip is ticked).
	private void UpdateDbMark(DbEntry entry) {
		entry.HasFilter = IsAlexanderFile(entry.File)
			? !saved.AlexanderDbHidden
			: saved.Filters.Any(filter => SamePath(filter.Path, entry.File));
	}

	private static string Counted(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";

	// --- reading a database --------------------------------------------------------------------

	private Task EnsureDbLoadedAsync(TreeViewNode node, DbEntry entry) {
		return entry.Loading ??= LoadDbAsync(node, entry, force: false);
	}

	// A click opens a database once its rows are there (they fill in after the click, which would fold it again).
	private async Task ExpandDbWhenLoadedAsync(TreeViewNode node, DbEntry entry) {
		await EnsureDbLoadedAsync(node, entry);

		if (!disposed) {
			node.IsExpanded = true;
		}
	}

	// The application's own databases are made from its state first (not again within a few seconds unless forced);
	// then the file is read - not through a Shell, just the file, rows only counted.
	private async Task LoadDbAsync(TreeViewNode node, DbEntry entry, bool force) {
		var note = "";

		if (AlexanderStateDb.IsSpecial(entry.File)) {
			status.Text = "Rebuilding the Alexander databases from the app's state…";

			try {
				await AlexanderStateDb.SyncAsync(Host, force);
			}
			catch (Exception exception) when (exception is not OperationCanceledException) {
				note = exception.Message;
			}

			if (!disposed) {
				status.Text = "";
			}
		}

		var summary = await Task.Run(() => DbSummary.Read(entry.File));

		if (disposed) {
			return;
		}

		node.Children.Clear();
		node.HasUnrealizedChildren = false;
		entry.Summary = summary;

		if (summary is null) {
			entry.Info = "";
			node.Children.Add(DbNode(DbPart.Detail, note.Length > 0 ? note : IsDbFile(entry.File) ? "(not a database)" : "(not made yet)", entry.File, null, DetailSymbol));
			QueueArrows();
			return;
		}

		entry.Info = Counted(summary.Tables.Count, "table");
		entry.Tip = $"{entry.File}\n{Counted(summary.Tables.Count, "table")}, {Counted(summary.TotalRows, "row")}, {Size(summary.Bytes)}";

		// A project says what is open in it, rather than how many tables it has.
		if (IsProjectFile(entry.File) && ProjectFile.Read(entry.File) is { } project) {
			var open = project.Tasks.Count(task => task.Status != "done");
			entry.Info = $"{open} open · {Counted(project.Users.Count, "user")}";
			entry.Tip = $"{entry.File}\n{Counted(project.Tasks.Count, "task")} ({open} open), {Counted(project.Users.Count, "user")}, {Counted(project.Workers.Count, "worker")}";
		}

		foreach (var child in DbChildren(entry, summary)) {
			node.Children.Add(child);
		}

		if (note.Length > 0) {
			node.Children.Add(DbNode(DbPart.Detail, $"Couldn't rebuild it just now: {note}", entry.File, null, DetailSymbol));
		}

		QueueArrows();
	}

	private List<TreeViewNode> DbChildren(DbEntry entry, DbSummary summary) {
		var file = entry.File;
		var nodes = new List<TreeViewNode>();

		static bool IsKeys(DbTableSummary table) => table.Name.Equals(AlexanderStateDb.KeysTable, StringComparison.OrdinalIgnoreCase);

		// The root first, then the groups (each with its tables), then the tables that belong to none.
		if (summary.Tables.FirstOrDefault(IsKeys) is { } keys) {
			nodes.Add(TableNode(file, keys));
		}

		foreach (var group in summary.Groups) {
			if (group.Length == 0 || group.Equals(AlexanderStateDb.KeysGroup, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			var members = summary.Tables.Where(table => !IsKeys(table) && string.Equals(table.Group ?? "", group, StringComparison.OrdinalIgnoreCase)).ToList();

			if (members.Count == 0) {
				continue;
			}

			var groupNode = DbNode(DbPart.Group, group, file, null, GroupSymbol, Counted(members.Count, "table"), $"The tables of the {group} group");

			foreach (var table in members) {
				groupNode.Children.Add(TableNode(file, table));
			}

			nodes.Add(groupNode);
		}

		foreach (var table in summary.Tables.Where(table => !IsKeys(table) && string.IsNullOrEmpty(table.Group))) {
			nodes.Add(TableNode(file, table));
		}

		// The Alexander database lists the databases of the panels.
		if (summary.PanelDatabases.Count > 0) {
			var panels = DbNode(DbPart.Group, "Panel databases", file, null, GroupSymbol, summary.PanelDatabases.Count.ToString("N0"),
				"One database for each panel: made when it opens, kept when it closes or moves");

			foreach (var link in summary.PanelDatabases) {
				var title = string.IsNullOrWhiteSpace(link.Title) ? DbLabel(link.File) : link.Title;
				var node = CreateDbNode(link.File, link.Open ? title : $"{title} (closed)", AlexanderStateDb.PanelKind);
				((DbEntry)node.Content).Info = link.Kind;
				panels.Children.Add(node);
			}

			nodes.Add(panels);
		}

		// ... and of the workers: one each, with its versions, steps and what the steps returned.
		if (summary.WorkerDatabases.Count > 0) {
			var workerGroup = DbNode(DbPart.Group, "Worker databases", file, null, GroupSymbol, summary.WorkerDatabases.Count.ToString("N0"),
				"One database for each worker (.wrk): its versions, its steps and what they returned in each version");

			foreach (var link in summary.WorkerDatabases) {
				var title = string.IsNullOrWhiteSpace(link.Name) ? DbLabel(link.File) : link.Name;
				var node = CreateDbNode(link.File, link.Disabled ? $"{title} (off)" : title, AlexanderStateDb.WorkerKind);
				((DbEntry)node.Content).Info = link.Versions > 1 ? $"v{link.Version} of {link.Versions}" : link.Version > 0 ? $"v{link.Version}" : "";
				workerGroup.Children.Add(node);
			}

			nodes.Add(workerGroup);
		}

		// What ties the tables together. Every table pointing at its own Keys row is the rule, not news: said once.
		var references = summary.References.ToList();
		var keyed = references.Count(reference => reference.Column.Equals("key", StringComparison.OrdinalIgnoreCase) && reference.To.Equals(AlexanderStateDb.KeysTable, StringComparison.OrdinalIgnoreCase));
		var others = references.Where(reference => !(reference.Column.Equals("key", StringComparison.OrdinalIgnoreCase) && reference.To.Equals(AlexanderStateDb.KeysTable, StringComparison.OrdinalIgnoreCase))).ToList();

		if (others.Count > 0 || keyed > 0) {
			var relations = DbNode(DbPart.Group, "Relations", file, null, GroupSymbol, (others.Count + (keyed > 0 ? 1 : 0)).ToString("N0"), "Columns that point at a row of another table");

			if (keyed > 0) {
				relations.Children.Add(DbNode(DbPart.Detail, $"key → {AlexanderStateDb.KeysTable}  ({Counted(keyed, "table")} point at their own row)", file, null, DetailSymbol));
			}

			foreach (var (source, column, to) in others) {
				relations.Children.Add(DbNode(DbPart.Detail, $"{source}.{column} → {to}", file, source, DetailSymbol));
			}

			nodes.Add(relations);
		}

		if (summary.KeyLinks.Count > 0) {
			var links = DbNode(DbPart.Group, "Key links", file, null, GroupSymbol, summary.KeyLinks.Count.ToString("N0"), "Fields linked to a field of another table by value");

			foreach (var link in summary.KeyLinks) {
				links.Children.Add(DbNode(DbPart.Detail, $"{link.Table}.{link.Field} → {link.Target}.{link.TargetField}", file, link.Table, DetailSymbol));
			}

			nodes.Add(links);
		}

		// The file itself.
		var about = DbNode(DbPart.Group, "File", file, null, GroupSymbol, Size(summary.Bytes), file);

		void About(string text) => about.Children.Add(DbNode(DbPart.Detail, text, file, null, DetailSymbol));

		if (summary.Kind is { Length: > 0 } kind) {
			About(kind switch {
				AlexanderStateDb.AlexanderKind => "Kind: the application's state (rebuilt from it; edits here are not kept)",
				AlexanderStateDb.PanelKind => "Kind: one panel's state (rebuilt from it; edits here are not kept)",
				AlexanderStateDb.WorkerKind => "Kind: one worker's versions, steps and returns (rebuilt from its .wrk file; edits here are not kept)",
				ProjectFile.Kind => "Kind: a project - tasks, users and workers (open it in the Projects panel; these tables are the same data)",
				_ => $"Kind: {kind}"
			});
		}

		About($"{Counted(summary.Tables.Count, "table")}, {Counted(summary.TotalRows, "row")}");

		if (summary.Attachments > 0) {
			About($"{Counted(summary.Attachments, "attachment")}");
		}

		if (summary.Created != default) {
			About($"Made {summary.Created.ToLocalTime():g}");
		}

		if (summary.Modified != default) {
			About($"Changed {summary.Modified.ToLocalTime():g}");
		}

		nodes.Add(about);
		return nodes;
	}

	private static TreeViewNode TableNode(string file, DbTableSummary table) {
		var isKeys = table.Name.Equals(AlexanderStateDb.KeysTable, StringComparison.OrdinalIgnoreCase);
		var group = string.IsNullOrEmpty(table.Group) ? "No group" : $"Group: {table.Group}";
		var shown = table.Display is { Length: > 0 } display ? $"\nA row is named by its \"{display}\" column" : "";
		var node = DbNode(DbPart.Table, table.Name, file, table.Name, isKeys ? KeysSymbol : TableSymbol, Counted(table.Rows, "row"), isKeys ? $"The root: every table of the database. {group}{shown}" : $"{group}{shown}");

		foreach (var column in table.Columns) {
			var info = column.Type;

			if (column.References is { Length: > 0 } target) {
				info += $" → {target}";
			}

			if (column.Required) {
				info += " · required";
			}

			if (column.Unique) {
				info += " · unique";
			}

			node.Children.Add(DbNode(DbPart.Column, column.Name, file, table.Name, ColumnSymbol, info));
		}

		return node;
	}

	// --- picking ---------------------------------------------------------------------------------

	// A click on a row of a database: shown in the Database panel (a database, a table, a column), and opened or
	// folded like a folder.
	private void OnDbInvoked(TreeViewNode node, DbEntry entry) {
		if (entry.IsWorker) {
			OnWorkerInvoked(node, entry);
			return;
		}

		lastPicked = node;
		tree.SelectedNode = node;
		pathBox.Text = entry.File;
		status.Text = "";

		// A project opens in the Projects panel; its tables and columns (under it) are shown as data in the Database panel, like any database.
		if (entry.IsDatabase && IsProjectFile(entry.File)) {
			ShowInProjectsPanel(entry);
		}
		else if (entry.Part is DbPart.Database or DbPart.Table or DbPart.Column) {
			ShowInDatabasePanel(entry);
		}

		if (entry.IsDatabase) {
			if (node.IsExpanded) {
				node.IsExpanded = false;
			} else {
				ExpandDbWhenLoadedAsync(node, entry).Forget(Host, "Reading a database");
			}

			return;
		}

		if (node.HasChildren) {
			node.IsExpanded = !node.IsExpanded;
		}
	}

	private void ShowInDatabasePanel(DbEntry entry) {
		trace?.Log($"Show in the Database panel '{entry.File}' table '{entry.Table}'");
		Host.Shared.Post(PanelKeys.OpenDatabase, new DatabaseRequest(entry.File, entry.Table, DateTime.UtcNow));
		Host.ShowPanel(DatabasePanelId);
	}

	private void ShowInProjectsPanel(DbEntry entry) {
		trace?.Log($"Show in the Projects panel '{entry.File}'");
		Host.Shared.Post(PanelKeys.OpenProject, new ProjectRequest(entry.File, DateTime.UtcNow));
		Host.ShowPanel(ProjectsPanelId);
	}

	// The database file of the selected row (for the Add-filter button).
	private string? SelectedDbFile => !selecting && tree.SelectedNode?.Content is DbEntry { IsDatabase: true } entry ? entry.File : null;

	// Read again, open: for a database made from the app's state, rebuilt first (force).
	private async Task ReloadDbAsync(TreeViewNode node, DbEntry entry, bool force) {
		node.Children.Clear();
		node.HasUnrealizedChildren = true;
		entry.Loading = LoadDbAsync(node, entry, force);
		await entry.Loading;

		if (!disposed) {
			node.IsExpanded = true;
		}
	}

	// --- context menu ---------------------------------------------------------------------------

	private void ShowDbMenu(TreeViewItem item, RightTappedRoutedEventArgs e, TreeViewNode node, DbEntry entry) {
		if (entry.IsWorker) {
			ShowWorkerMenu(item, e, node, entry);
			return;
		}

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

		if (entry.IsDatabase && IsProjectFile(entry.File)) {
			Add("Show in the Projects panel", () => ShowInProjectsPanel(entry));
		}

		if (entry.Part is DbPart.Database or DbPart.Table or DbPart.Column) {
			Add(entry.Part switch {
				DbPart.Database => "Show in the Database panel",
				DbPart.Table => "Show this table in the Database panel",
				_ => "Show its table in the Database panel"
			}, () => ShowInDatabasePanel(entry));
		}

		if (entry.IsDatabase) {
			menu.Items.Add(new MenuFlyoutSeparator());

			if (IsAlexanderFile(entry.File)) {
				Add(saved.AlexanderDbHidden ? "Show as a filter" : "Hide from the filters", () => {
					saved.AlexanderDbHidden = !saved.AlexanderDbHidden;
					FiltersChanged();
				});
			} else if (saved.Filters.Any(filter => SamePath(filter.Path, entry.File))) {
				Add("Remove filter", () => RemoveFilter(entry.File));
			} else {
				Add("Add as filter", () => AddFilter(entry.File));
			}

			if (AlexanderStateDb.IsSpecial(entry.File)) {
				Add("Rebuild from the app's state", () => ReloadDbAsync(node, entry, force: true).Forget(Host, "Rebuilding a database"));
			}

			Add("Read again", () => ReloadDbAsync(node, entry, force: false).Forget(Host, "Reading a database"));
			Add("Copy path", () => Host.CopyText(entry.File));
			Add($"Show in {Host.FileManagerName}", () => PanelActions.RevealFile(Host, entry.File));
		} else if (entry.Part == DbPart.Table && entry.Table is { } table) {
			menu.Items.Add(new MenuFlyoutSeparator());
			Add("Copy table name", () => Host.CopyText(table));
		}

		if (menu.Items.Count > 0) {
			menu.ShowAt(item, e.GetPosition(item));
		}
	}
}
