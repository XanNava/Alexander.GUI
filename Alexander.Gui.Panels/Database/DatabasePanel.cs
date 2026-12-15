using System.Text.Json.Nodes;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Database;

// Database - logic. Shows the database in the folder picked in Storage (the Folders panel): a folder
// holds its databases as .adb files, and picking another folder shows the one there (when there is
// one - else what was open stays, and New makes one in that folder). The database is kept by the Core's database module (Services\Database, in a
// Shell) and changes it through its "db.*" named calls - nothing of the data lives here, so a
// panel reload or a Shell restart loses nothing: the file is the truth and every change is
// saved the moment it's made.
//   * The tabs (Table, Search, Graphics, References, Visualizer) are on top, in groups the user can rearrange:
//     drag a tab along its strip to reorder it, onto another group's strip to move it, onto the edge of a
//     group to split the panel, so two or more tabs show at once (Shared\MiniDock.cs - it stays inside this
//     panel; right-click a strip to put them back together). The layout is kept in the state (DatabaseState.Dock).
//   * Top row, under the first group's strip: New / Open / Save / Save as, + Table / Columns / Drop table,
//     + Row / Edit row / Delete row, reload. The Table box says which table the tabs show.
//   * Table: the rows, each one selectable (Ctrl / Shift for several); double-click a cell to
//     change it; its Active / Selected toggle says whether a bubble clicked in the Visualizer changes the table
//     it shows (DatabaseState.FollowSelected). Search: words across every table (scored, Elasticsearch-style) or SQL.
//     Graphics: bar, pie, line, histogram and scatter charts of a table. References: which
//     columns point at which tables, and what the selected row is joined to. Visualizer: the
//     tables as bubbles fanned round a root (FanLayout, which uses RadialLayout).
//   Files: DatabasePanel.cs (this), .Table.cs, .RowForm.cs, .Design.cs, .Search.cs, .Graphics.cs,
//   .References.cs, .Visualizer.cs; DatabaseGrid.cs (the plain lists' rows), FanLayout.cs, DatabaseModels.cs; the
// tables are Shared\TableView.cs.
[Panel("database", "Database", Xaml = "Database/DatabasePanel.xaml", IsTool = false, Icon = 0xE80A, Group = PanelGroup.Application)]
public sealed partial class DatabasePanel : PanelLogic {
	private const string StateKey = "database";
	private static readonly string[] TabNames = ["table", "search", "graphics", "references", "visualizer"];

	private DatabaseState state = new();
	private DatabaseInfo? info;
	private string? file;
	private string? currentTable;
	private string? pickedFolder;   // the folder picked in Storage (SharedKeys.ExplorerFolder)
	private MiniDock? dock;
	private PanelTheme? dockTheme;
	private HashSet<string> shownTabs = [];
	private bool updatingBox;
	private bool retryOpen;
	private PanelStyle style = new();
	private readonly List<Control> controls = [];

	private Grid root = null!;
	private Button newDb = null!;
	private Button openDb = null!;
	private Button saveDb = null!;
	private Button saveDbAs = null!;
	private Button addTable = null!;
	private Button editColumns = null!;
	private Button dropTable = null!;
	private Button addRow = null!;
	private Button editRow = null!;
	private Button deleteRow = null!;
	private Button reloadDb = null!;
	private TextBlock dbTitle = null!;
	private ComboBox tableBox = null!;
	private TextBlock statusText = null!;
	private StackPanel emptyPage = null!;
	private TextBlock emptyText = null!;
	private FrameworkElement tablePage = null!;
	private FrameworkElement searchPage = null!;
	private FrameworkElement graphicsPage = null!;
	private FrameworkElement referencesPage = null!;
	private FrameworkElement visualizerPage = null!;

	// --- the gear: what the panel lets you choose --------------------------------------

	public override PanelSettingsPage? SettingsPage => new("Database", PanelIcon.List, [
		new PanelSetting("pageSize", "Rows per page", "100", [new("50", "50"), new("100", "100"), new("250", "250"), new("500", "500")],
			"How many rows the Table tab shows at once."),
		new PanelSetting("stagger", "Visualizer: turn every second branch", "on", [new("on", "On"), new("off", "Off")],
			"On: the 2nd, 4th... table of a parent turns its own fan by 180° / n (n = how many tables it fans), so neighbouring branches don't line their spokes up.")
	]);

	protected override void OnSettingChanged(string key) {
		if (key == "pageSize") {
			rowOffset = 0;

			if (IsShown("table") && info?.Exists == true) {
				Do(LoadRowsAsync, "Showing the rows");
			}
		}
		else if (key == "stagger" && IsShown("visualizer")) {
			RenderFan();
		}
	}

	public override bool CanRefresh => true;

	public override Task RefreshAsync(CancellationToken cancellationToken) => RefreshDatabaseAsync();

	// --- starting up ------------------------------------------------------------------------

	protected override void OnAttached() {
		state = Host.LoadState<DatabaseState>(StateKey);
		style = Host.Style<PanelStyle>();

		root = Part<Grid>("Root");
		newDb = Part<Button>("NewDb");
		openDb = Part<Button>("OpenDb");
		saveDb = Part<Button>("SaveDb");
		saveDbAs = Part<Button>("SaveDbAs");
		addTable = Part<Button>("AddTable");
		editColumns = Part<Button>("EditColumns");
		dropTable = Part<Button>("DropTable");
		addRow = Part<Button>("AddRow");
		editRow = Part<Button>("EditRow");
		deleteRow = Part<Button>("DeleteRow");
		reloadDb = Part<Button>("ReloadDb");
		dbTitle = Part<TextBlock>("DbTitle");
		tableBox = Part<ComboBox>("TableBox");
		statusText = Part<TextBlock>("StatusText");
		emptyPage = Part<StackPanel>("EmptyPage");
		emptyText = Part<TextBlock>("EmptyText");
		tablePage = Part<FrameworkElement>("TablePage");
		searchPage = Part<FrameworkElement>("SearchPage");
		graphicsPage = Part<FrameworkElement>("GraphicsPage");
		referencesPage = Part<FrameworkElement>("ReferencesPage");
		visualizerPage = Part<FrameworkElement>("VisualizerPage");

		controls.AddRange([newDb, openDb, saveDb, saveDbAs, addTable, editColumns, dropTable, addRow, editRow, deleteRow, reloadDb, tableBox]);

		newDb.Click += (_, _) => Do(NewDatabaseAsync, "Creating the database");
		openDb.Click += (_, _) => ShowOpenMenu(openDb);
		saveDb.Click += (_, _) => Do(SaveAsync, "Saving");
		saveDbAs.Click += (_, _) => Do(SaveAsAsync, "Saving a copy");
		reloadDb.Click += (_, _) => Do(RefreshDatabaseAsync, "Reading the database");
		addTable.Click += (_, _) => Do(() => DesignTableAsync(null), "Adding the table");
		editColumns.Click += (_, _) => Do(() => DesignTableAsync(CurrentTable), "Changing the table");
		dropTable.Click += (_, _) => Do(DropTableAsync, "Dropping the table");
		addRow.Click += (_, _) => Do(() => RowFormAsync(null), "Adding the row");
		editRow.Click += (_, _) => Do(() => RowFormAsync(selectedIds.Count > 0 ? selectedIds[0] : null), "Changing the row");
		deleteRow.Click += (_, _) => Do(DeleteSelectedAsync, "Deleting the rows");

		Part<Button>("EmptyNew").Click += (_, _) => Do(NewDatabaseAsync, "Creating the database");
		Part<Button>("EmptySample").Click += (_, _) => Do(OpenSampleAsync, "Opening the sample");
		var emptyOpen = Part<Button>("EmptyOpen");
		emptyOpen.Click += (_, _) => ShowOpenMenu(emptyOpen);

		tableBox.SelectionChanged += (_, _) => {
			if (!updatingBox && tableBox.SelectedItem is string name && !name.Equals(currentTable, StringComparison.OrdinalIgnoreCase)) {
				Do(() => SelectTableAsync(name), "Showing the table");
			}
		};

		AttachTable();
		AttachSearch();
		AttachGraphics();
		AttachReferences();
		AttachVisualizer();

		// The tabs, last: this moves the pages (and the Header) out of where the XAML has them, into the dock.
		AttachDock();

		Host.ThemeChanged += ApplyTheme;
		Host.Changed += OnHostChanged;

		// The folder picked in Storage: its database is the one shown.
		Host.Shared.Posted += key => {
			if (key == SharedKeys.ExplorerFolder && !disposed) {
				OnStorageFolder();
			}
			else if (key == PanelKeys.OpenDatabase) {
				OnOpenRequest();
			}
		};

		pickedFolder = Host.Shared.Read<string>(SharedKeys.ExplorerFolder) is { Length: > 0 } picked ? picked : null;

		currentTable = state.Table;
		ApplyTheme();
		ApplyPageVisibility();
		UpdateButtons();

		// Opened just now to show a database picked in Folders (it wasn't there to be told): that one.
		if (DatabaseRequest.Read(Host, freshOnly: true) is { } asked) {
			Do(() => OpenRequestAsync(asked), "Opening the database");
		}
		else {
			Do(() => OpenFileAsync(DatabaseInFolder(pickedFolder) ?? state.File), "Opening the database");
		}
	}

	// A Shell becoming ready is what the first open may have been waiting for.
	private void OnHostChanged() {
		if (retryOpen && Host.CommandWindows.Any(window => window.IsReady)) {
			retryOpen = false;

			if (pendingRequest is { } request) {
				Do(() => OpenRequestAsync(request), "Opening the database");
			}
			else {
				Do(() => OpenFileAsync(DatabaseInFolder(pickedFolder) ?? state.File), "Opening the database");
			}
		}
	}

	private void ApplyTheme() {
		var theme = Host.Theme;
		style = Host.Style<PanelStyle>();
		var padding = style.PanelPadding + 2;
		root.Padding = new Thickness(0);
		root.RowSpacing = 0;
		statusText.Margin = new Thickness(padding, 2, padding, padding);
		PanelKit.ApplyToControls(controls.Concat(AllPageControls()), style);
		statusText.Foreground = theme.Muted;
		dock?.Spacing(padding, style.Spacing + 2);

		if (dock is not null && dockTheme != theme) {
			dockTheme = theme;
			dock.Restyle(theme);
		}

		StyleTable();
		StyleSearch();
		StyleGraphics();
		StyleReferences();
		StyleVisualizer();
	}

	private void Save() {
		Host.SaveState(StateKey, state);
	}

	private TableInfo? CurrentTable => info?.Table(currentTable);

	// --- the folder picked in Storage ------------------------------------------------------------

	private const string DatabaseExtension = ".adb";

	// The .adb files in a folder, by name (none when it can't be read).
	private static List<string> DatabasesIn(string? folder) {
		if (folder is null || !Directory.Exists(folder)) {
			return [];
		}

		try {
			return [.. Directory.EnumerateFiles(folder, "*" + DatabaseExtension).OrderBy(path => path, StringComparer.OrdinalIgnoreCase)];
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return [];
		}
	}

	// The database to show for a folder: the one opened there last, else the first. Null: it has none.
	private string? DatabaseInFolder(string? folder) {
		var found = DatabasesIn(folder);

		if (found.Count == 0) {
			return null;
		}

		return folder is not null && state.FolderChoices.TryGetValue(folder, out var chosen) && found.FirstOrDefault(path => path.Equals(chosen, StringComparison.OrdinalIgnoreCase)) is { } remembered
			? remembered
			: found[0];
	}

	private bool IsInPickedFolder(string? path) {
		return pickedFolder is not null && path is not null && Path.GetDirectoryName(path) is { } directory && PanelKit.SamePath(directory, pickedFolder, Host.PathComparison);
	}

	// Another folder was picked in Storage: its database opens (when it has one).
	private void OnStorageFolder() {
		var folder = Host.Shared.Read<string>(SharedKeys.ExplorerFolder);

		if (string.IsNullOrEmpty(folder) || (pickedFolder is not null && PanelKit.SamePath(folder, pickedFolder, Host.PathComparison))) {
			return;
		}

		pickedFolder = folder;
		requestedFile = null;

		if (DatabaseInFolder(folder) is { } database) {
			if (file is null || !PanelKit.SamePath(database, file, Host.PathComparison)) {
				Do(() => OpenFileAsync(database), "Opening the folder's database");
			}
		}
		else if (info?.Exists == true) {
			UpdateHeader();
			SetStatus($"There's no database in {PanelKit.DisplayName(folder)}: still showing {PanelKit.DisplayName(info.File)}. New makes one in that folder.");
		}
		else {
			UpdateHeader();
		}
	}

	// A name typed for a new database or a copy: in the folder picked in Storage unless it says where.
	private string Locate(string name) {
		var says = Path.IsPathRooted(name) || name.Contains('\\') || name.Contains('/');
		return !says && pickedFolder is not null && Directory.Exists(pickedFolder) ? Path.Combine(pickedFolder, name) : name;
	}

	// --- calls into the Core ----------------------------------------------------------------

	// One db.* call on the open database (payload's "file" wins when it names another).
	private async Task<JsonObject> CallAsync(string name, JsonObject? payload = null) {
		payload ??= [];

		if (!payload.ContainsKey("file") && file is not null) {
			payload["file"] = file;
		}

		if (!Host.CommandWindows.Any(window => window.IsReady)) {
			retryOpen = true;
			throw new InvalidOperationException("The database is kept by a command window's Shell, and none is ready yet. Open a command window (or wait for one to start): this panel carries on by itself.");
		}

		var reply = await Host.CallAsync(name, payload.ToJsonString(), CancellationToken.None);
		return JsonNode.Parse(reply ?? "{}") as JsonObject ?? [];
	}

	// Runs work; a database or Core error is shown on the status line (and the host's), not thrown.
	private void Do(Func<Task> work, string what) {
		Guarded(work).Forget(Host, what);
	}

	private async Task Guarded(Func<Task> work) {
		try {
			await work();
		}
		catch (InvalidOperationException exception) {
			Fail(exception.Message);
		}
	}

	// A message for the status line that's also worth keeping in the output log (what was made, saved, run).
	private void Say(string text) {
		SetStatus(text);
		Host.Output.WriteLine(text, timestamp: true);
	}

	private void Fail(string message) {
		SetStatus(message, error: true);
		Host.Report(message, isError: true);
	}

	private void SetStatus(string text, bool error = false) {
		statusText.Text = text;
		statusText.Foreground = error ? Host.Theme.Danger : Host.Theme.Muted;
	}

	// --- the open database ------------------------------------------------------------------------

	private async Task OpenFileAsync(string? path) {
		file = path;
		await RefreshInfoAsync();
	}

	private async Task RefreshInfoAsync() {
		await ApplyInfoAsync(await CallAsync("db.info"));
	}

	// Takes a db.info answer as the open database, and shows it.
	private async Task ApplyInfoAsync(JsonObject json) {
		info = DatabaseInfo.From(json);
		file = info.File;
		state.File = file;
		await LoadMetaAsync();

		// Reached the database: an earlier "no Shell ready" or other error on the host's status line is over.
		Host.Report("");

		if (info.Exists && Path.GetDirectoryName(file) is { Length: > 0 } directory) {
			state.FolderChoices[directory] = file;
		}

		if (info.Exists) {
			var wanted = info.Table(currentTable) ?? info.Table(state.Table) ?? info.Tables.FirstOrDefault();
			currentTable = wanted?.Name;
			state.Table = currentTable;
			PruneFan();
		}

		Save();
		UpdateHeader();

		if (info.Exists && openedFile != file) {
			openedFile = file;
			Host.Output.WriteLine($"Opened {file}: {info.Tables.Count} tables, {info.Tables.Sum(table => table.Rows):N0} rows.", timestamp: true);
		}

		await ShowTabContentAsync();
	}

	private string? openedFile;

	private void UpdateHeader() {
		var open = info?.Exists == true;
		var rows = info?.Tables.Sum(table => table.Rows) ?? 0;

		if (open) {
			var name = info!.Name.Length > 0 ? info.Name : Path.GetFileNameWithoutExtension(info.File);
			var elsewhere = pickedFolder is not null && !IsInPickedFolder(info.File) && !IsRequested(info.File) ? $"   (Storage folder {PanelKit.DisplayName(pickedFolder)} has no database)" : "";
			var rebuilt = info.Kind is not null ? "   (made from the app's state: ⟳ rebuilds it, edits aren't kept)" : "";
			dbTitle.Text = $"{name}  ·  {PanelKit.DisplayName(info.File)}  ·  {info.Tables.Count} tables, {rows:N0} rows{elsewhere}{rebuilt}";
		}
		else {
			dbTitle.Text = info is null ? "Opening…" : "No database open";
		}

		ToolTipService.SetToolTip(dbTitle, info?.File);
		emptyPage.Visibility = open || info is null ? Visibility.Collapsed : Visibility.Visible;

		if (!open && info is not null) {
			var where = pickedFolder is not null
				? $"There's no database in {pickedFolder} (the folder picked in Storage). "
				: $"There's no database yet (they're kept as .adb files, in {info.Folder} unless you say where). ";

			emptyText.Text = where +"Start a new one there, open another, or try the sample shop (Suppliers, Products, Customers, Orders, OrderItems - linked, so every tab has something to show).";
		}

		updatingBox = true;
		tableBox.ItemsSource = info?.Tables.Select(table => table.Name).ToList();
		tableBox.SelectedItem = currentTable;
		updatingBox = false;

		ApplyPageVisibility();
		UpdateButtons();
	}

	private void UpdateButtons() {
		var open = info?.Exists == true;
		var hasTable = open && CurrentTable is not null;

		// A database made from the application's state is looked at, not changed: it is written over by the next rebuild.
		var editable = open && info?.Kind is null;
		saveDb.IsEnabled = editable;
		saveDbAs.IsEnabled = open;
		addTable.IsEnabled = editable;
		editColumns.IsEnabled = hasTable && editable;
		dropTable.IsEnabled = hasTable && editable;
		addRow.IsEnabled = hasTable && editable;
		editRow.IsEnabled = hasTable && editable && selectedIds.Count > 0;
		deleteRow.IsEnabled = hasTable && editable && selectedIds.Count > 0;
		tableBox.IsEnabled = open;
	}

	private async Task SelectTableAsync(string name) {
		currentTable = name;
		graphPick = null;
		state.Table = name;
		rowOffset = 0;
		sortColumn = null;
		sortDescending = false;
		selectedIds.Clear();
		Save();
		UpdateButtons();
		await ShowTabContentAsync();
	}

	// --- tabs ------------------------------------------------------------------------------------------

	// The tabs are a MiniDock (Shared\MiniDock.cs): groups of tabs the user can rearrange, each showing one tab, so
	// several tabs can show at once. Each page is built once (the XAML names them) and the dock moves it
	// into the group that holds its tab. The dock is made last in OnAttached because it moves them.
	private void AttachDock() {
		var dockArea = Part<Grid>("DockArea");
		var made = new MiniDock(Host.Theme, [
			new MiniTab("table", "Table", tablePage),
			new MiniTab("search", "Search", searchPage),
			new MiniTab("graphics", "Graphics", graphicsPage),
			new MiniTab("references", "References", referencesPage),
			new MiniTab("visualizer", "Visualizer", visualizerPage)
		], Part<FrameworkElement>("Header"));

		dockTheme = Host.Theme;
		made.Layout = state.Dock ?? "";

		// Kept from before the tabs were a dock: just the tab that was open.
		if (state.Dock is null && state.Tab is { } opened && TabNames.Contains(opened)) {
			made.Select(opened, raise: false);
		}

		dockArea.Children.Insert(0, made);

		made.Changed += OnDockChanged;
		made.Resized += () => {
			state.Dock = made.Layout;
			Save();
		};

		dock = made;
		shownTabs = [.. made.Shown];
	}

	// Whether a tab is open in its group now (a tab in a group behind another one is not).
	private bool IsShown(string name) => dock?.IsShown(name) == true;

	// The user picked a tab, or moved one: keep the layout, and show what just came into view (the tabs that
	// were showing already keep what they have: they only moved, and redraw themselves when their size changes).
	private void OnDockChanged() {
		if (dock is null) {
			return;
		}

		state.Dock = dock.Layout;
		Save();
		ApplyPageVisibility();

		var now = dock.Shown.ToHashSet();
		var fresh = now.Where(name => !shownTabs.Contains(name)).ToList();
		shownTabs = now;

		if (fresh.Count > 0) {
			Do(() => ShowTabContentAsync(fresh), "Showing the tab");
		}
	}

	// Shows a tab from the panel's own code (a link, a bubble, a search hit): in whichever group holds it.
	private void ShowTab(string name, bool load = true) {
		if (dock is null) {
			return;
		}

		dock.Select(name, raise: false);
		state.Dock = dock.Layout;
		Save();
		shownTabs = [.. dock.Shown];
		ApplyPageVisibility();

		if (load) {
			Do(() => ShowTabContentAsync([name]), "Showing the tab");
		}
	}

	// No database open: no page shows (the empty page does).
	private void ApplyPageVisibility() {
		if (dock is not null) {
			dock.PagesVisible = info?.Exists == true;
		}
	}

	// What the tabs that are open show, read fresh (only: just those of them).
	private async Task ShowTabContentAsync(IReadOnlyCollection<string>? only = null) {
		if (info?.Exists != true || dock is null) {
			return;
		}

		foreach (var name in dock.Shown) {
			if (only is not null && !only.Contains(name)) {
				continue;
			}

			switch (name) {
				case "table":
					await LoadRowsAsync();
					break;

				case "search":
					RefreshSearchControls();
					break;

				case "graphics":
					RefreshChartControls();
					await DrawChartAsync();
					break;

				case "references":
					await RenderReferencesAsync();
					break;

				case "visualizer":
					RenderFan();
					break;
			}
		}
	}

	// After a change: the tables' sizes and columns may have moved, and so may every tab.
	private Task ChangedAsync() => RefreshInfoAsync();

	// Jumps to a row of a table in the Table tab (a search hit, a link, a bubble's table).
	private async Task OpenRowAsync(string table, long? id) {
		if (info?.Table(table) is null) {
			return;
		}

		currentTable = table;
		graphPick = null;
		state.Table = table;
		focusId = id;
		rowFilterText = "";
		sortColumn = null;
		sortDescending = false;
		selectedIds.Clear();
		updatingBox = true;
		tableBox.SelectedItem = table;
		updatingBox = false;
		ShowTab("table", load: false);
		await LoadRowsAsync();
	}

	// --- files: open, new, save ------------------------------------------------------------------------

	private void ShowOpenMenu(FrameworkElement anchor) {
		var menu = new MenuFlyout();

		void AddAll(string heading, List<(string Name, string Location)> databases) {
			if (databases.Count == 0) {
				return;
			}

			if (menu.Items.Count > 0) {
				menu.Items.Add(new MenuFlyoutSeparator());
			}

			menu.Items.Add(new MenuFlyoutItem { Text = heading, IsEnabled = false });

			foreach (var (name, location) in databases) {
				var item = new MenuFlyoutItem { Text = name };
				item.Click += (_, _) => Do(() => OpenFileAsync(location), "Opening the database");
				menu.Items.Add(item);
			}
		}

		if (pickedFolder is not null) {
			AddAll($"In {PanelKit.DisplayName(pickedFolder)} (picked in Storage)", [.. DatabasesIn(pickedFolder).Select(path => (Path.GetFileName(path), path))]);
		}

		AddAll("In the databases folder", [.. (info?.Files ?? []).Select(known => (known.Name, known.Path))]);

		if (menu.Items.Count > 0) {
			menu.Items.Add(new MenuFlyoutSeparator());
		}

		var browse = new MenuFlyoutItem { Text = "Browse…" };
		browse.Click += (_, _) => Do(BrowseAsync, "Choosing a file");
		menu.Items.Add(browse);
		menu.ShowAt(anchor);
	}

	private async Task BrowseAsync() {
		var picked = await FilePicker.PickFilesAsync("Open a database", info?.Folder);

		if (picked is null) {
			SetStatus("Browsing for a file isn't available here: put the .adb file in the databases folder, or type its path in New.", error: true);
			return;
		}

		if (picked.Count > 0) {
			await OpenFileAsync(picked[0]);
		}
	}

	private async Task NewDatabaseAsync() {
		var folder = pickedFolder is not null && Directory.Exists(pickedFolder)
			? $"{pickedFolder}, the folder picked in Storage"
			: info?.Folder is { Length: > 0 } where ? where : "the databases folder";

		var name = await AskTextAsync("New database", $"A name for it (it's kept in {folder}), or the full path of a .adb file:", pickedFolder is null ? "" : PanelKit.DisplayName(pickedFolder), "Create");

		if (name is null) {
			return;
		}

		await ApplyInfoAsync(await CallAsync("db.new", new JsonObject { ["file"] = Locate(name) }));
		Say($"Made {PanelKit.DisplayName(file ?? name)}: add a table with + Table.");
	}

	private async Task OpenSampleAsync() {
		var target = Locate("Sample") + DatabaseExtension;

		if (Path.IsPathRooted(target) && File.Exists(target)) {
			await OpenFileAsync(target);
			return;
		}

		if (!Path.IsPathRooted(target) && info?.Files.FirstOrDefault(known => known.Name.Equals(target, StringComparison.OrdinalIgnoreCase)) is { } existing) {
			await OpenFileAsync(existing.Path);
			return;
		}

		await ApplyInfoAsync(await CallAsync("db.new", new JsonObject { ["file"] = Locate("Sample"), ["name"] = "Sample shop", ["sample"] = true }));
		Say($"Made {PanelKit.DisplayName(file ?? target)}: a small shop whose tables point at each other.");
	}

	private async Task SaveAsync() {
		await ApplyInfoAsync(await CallAsync("db.save"));
		Say($"Saved {PanelKit.DisplayName(file ?? "")}; the version before is kept as .bak.");
	}

	private async Task SaveAsAsync() {
		var name = await AskTextAsync("Save as", "A name for the copy, or its full path. You carry on in the copy; the original stays as it is.", info is null ? "" : $"{Path.GetFileNameWithoutExtension(info.File)} copy", "Save");

		if (name is null) {
			return;
		}

		await ApplyInfoAsync(await CallAsync("db.saveas", new JsonObject { ["to"] = Locate(name) }));
		Say($"Saved a copy as {PanelKit.DisplayName(file ?? name)}; it's open now.");
	}

	// --- small dialogs -------------------------------------------------------------------------------------------

	private async Task<string?> AskTextAsync(string title, string label, string? initial, string primary) {
		var box = new TextBox { Text = initial ?? "", MinWidth = 380 };
		var content = new StackPanel { Spacing = 8 };
		content.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
		content.Children.Add(box);

		var dialog = new ContentDialog { Title = title, Content = content, PrimaryButtonText = primary, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
		dialog.Opened += (_, _) => {
			box.Focus(FocusState.Programmatic);
			box.SelectAll();
		};

		if (await Host.ShowDialogAsync(dialog) != ContentDialogResult.Primary) {
			return null;
		}

		return box.Text.Trim() is { Length: > 0 } text ? text : null;
	}

	private async Task<bool> ConfirmAsync(string title, string message, string primary) {
		var dialog = new ContentDialog {
			Title = title,
			Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
			PrimaryButtonText = primary,
			CloseButtonText = "Cancel"
		};

		return await Host.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
	}

	// The controls the pages hold (so theme.json's control height and padding reach them).
	private IEnumerable<Control> AllPageControls() {
		return TableControls().Concat(SearchControlsList()).Concat(GraphicsControlsList()).Concat(ReferencesControlsList()).Concat(VisualizerControlsList());
	}
}
