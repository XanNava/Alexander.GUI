using System.Text.Json.Nodes;

using Alexander.Gui.Panels.Relay;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Projects;

// Projects - logic. A project is a file (.apj: a database, like an .adb, that the Database panel can open too) with three tables:
//   Tasks    what there is to do: title, status, who, which worker, due, notes
//   Users    who the project is for: people from the Users panel (the tokens made in the Relay panel)
//   Workers  the workers the project uses
// What the project does for the web app: everyone in Users sees the project's tasks (title, status, due date, and which are theirs - never the notes
// or who else is in it) and every worker listed under Workers that isn't set to private, with all of its sub-workers (ShareGraph.cs). A worker has a
// user list of its own too (the Users button in its window) and shares its sub-workers the same way. Sharing a worker never lets anyone run it: the
// rules of the Relay panel (May answer, off by default) and of PhoneRuns (nothing that may change files outside its folders) still decide that.
//
// Reading the file is direct (ProjectFile.Read: no Shell needed, and the sharing code reads it the same way). Every change goes through the Core's
// db.* calls - the same ones the Database panel uses - so the Shells keep one copy of the file and the Database panel sees the change at once.
// This panel keeps no secret: a user is an id (never a token), a worker a path.
[Panel("projects", "Projects", Xaml = "Projects/ProjectsPanel.xaml", Icon = 0xE73A, Group = PanelGroup.Automation)]
public sealed partial class ProjectsPanel : PanelLogic {
	private const int MaxKnownFiles = 40;
	private static readonly string[] TabNames = ["tasks", "users", "workers"];

	private ProjectsState state = new();
	private PanelStyle style = new();

	private Grid root = null!;
	private Border banner = null!;
	private TextBlock bannerTitle = null!;
	private TextBlock bannerDetail = null!;
	private ComboBox picker = null!;
	private Button newProject = null!;
	private Button openProject = null!;
	private Button forgetProject = null!;
	private Button openTables = null!;
	private Button showFile = null!;
	private Border tabTasks = null!;
	private Border tabUsers = null!;
	private Border tabWorkers = null!;
	private TextBlock tabTasksText = null!;
	private TextBlock tabUsersText = null!;
	private TextBlock tabWorkersText = null!;
	private Button addItem = null!;
	private Button removeItem = null!;
	private Button? pasteItem;
	private CheckBox hideDone = null!;
	private TextBlock itemHint = null!;
	private StackPanel emptyPage = null!;
	private TextBlock emptyTitle = null!;
	private TextBlock emptyText = null!;
	private Border tableHost = null!;
	private TextBlock statusText = null!;

	private readonly List<Control> controls = [];
	private readonly List<string> pickerFiles = [];
	private string pickerKey = "";
	private bool updatingPicker;
	private bool disposed;

	private DispatcherTimer? timer;
	private string? file;
	private string? problem;
	private ProjectData? project;
	private string tab = "tasks";
	private string? pickedFolder;

	public override bool CanRefresh => true;

	public override Task RefreshAsync(CancellationToken cancellationToken) {
		Reload();
		return Task.CompletedTask;
	}

	// --- starting up -----------------------------------------------------------------------------------------------

	protected override void OnAttached() {
		state = Host.LoadState<ProjectsState>(ProjectsState.Key);
		style = Host.Style<PanelStyle>();

		root = Part<Grid>("Root");
		banner = Part<Border>("ProjectsBanner");
		bannerTitle = Part<TextBlock>("ProjectsTitle");
		bannerDetail = Part<TextBlock>("ProjectsDetail");
		picker = Part<ComboBox>("ProjectPicker");
		newProject = Part<Button>("NewProject");
		openProject = Part<Button>("OpenProject");
		forgetProject = Part<Button>("ForgetProject");
		openTables = Part<Button>("OpenTables");
		showFile = Part<Button>("ShowFile");
		tabTasks = Part<Border>("TabTasks");
		tabUsers = Part<Border>("TabUsers");
		tabWorkers = Part<Border>("TabWorkers");
		tabTasksText = Part<TextBlock>("TabTasksText");
		tabUsersText = Part<TextBlock>("TabUsersText");
		tabWorkersText = Part<TextBlock>("TabWorkersText");
		addItem = Part<Button>("AddItem");
		removeItem = Part<Button>("RemoveItem");
		pasteItem = OptionalPart<Button>("PasteItem");
		hideDone = Part<CheckBox>("HideDone");
		itemHint = Part<TextBlock>("ItemHint");
		emptyPage = Part<StackPanel>("EmptyPage");
		emptyTitle = Part<TextBlock>("EmptyTitle");
		emptyText = Part<TextBlock>("EmptyText");
		tableHost = Part<Border>("TableHost");
		statusText = Part<TextBlock>("StatusText");

		controls.AddRange([picker, newProject, openProject, forgetProject, openTables, showFile, addItem, removeItem, Part<Button>("EmptyNew"), Part<Button>("EmptyOpen")]);

		if (pasteItem is not null) {
			controls.Add(pasteItem);
		}

		tab = TabNames.Contains(state.Tab) ? state.Tab : "tasks";
		hideDone.IsChecked = state.HideDone;
		pickedFolder = Host.Shared.Read<string>(SharedKeys.ExplorerFolder) is { Length: > 0 } picked ? picked : null;

		picker.SelectionChanged += (_, _) => {
			if (!updatingPicker && picker.SelectedIndex >= 0 && picker.SelectedIndex < pickerFiles.Count && !SameFile(pickerFiles[picker.SelectedIndex], file)) {
				OpenFile(pickerFiles[picker.SelectedIndex]);
			}
		};

		newProject.Click += (_, _) => Do(NewProjectAsync, "Making the project");
		Part<Button>("EmptyNew").Click += (_, _) => Do(NewProjectAsync, "Making the project");
		openProject.Click += (_, _) => ShowOpenMenu(openProject);
		var emptyOpen = Part<Button>("EmptyOpen");
		emptyOpen.Click += (_, _) => ShowOpenMenu(emptyOpen);
		forgetProject.Click += (_, _) => Forget();
		openTables.Click += (_, _) => ShowInDatabasePanel();
		showFile.Click += (_, _) => ShowFile();
		addItem.Click += (_, _) => Do(AddAsync, "Adding");
		removeItem.Click += (_, _) => Do(RemoveSelectedAsync, "Removing");

		// Paste worker: the button, and Ctrl+V after a click in the panel (on the Workers tab).
		if (pasteItem is not null) {
			pasteItem.Click += (_, _) => Do(PasteWorkerAsync, "Pasting a worker");
		}

		PanelPaste.Attach(root, () => project is not null && tab == "workers", () => Do(PasteWorkerAsync, "Pasting a worker"));
		ShowPasteTip();

		// A renamed worker keeps its row (else a worker made here, then renamed, would show as "file missing").
		Workers.WorkerFile.Renamed += OnWorkerRenamed;

		hideDone.Checked += (_, _) => SetHideDone(true);
		hideDone.Unchecked += (_, _) => SetHideDone(false);

		tabTasks.Tapped += (_, _) => ShowTab("tasks");
		tabUsers.Tapped += (_, _) => ShowTab("users");
		tabWorkers.Tapped += (_, _) => ShowTab("workers");

		Host.ThemeChanged += ApplyTheme;

		// A project picked in Folders while this panel is open.
		Host.Shared.Posted += key => {
			if (key == PanelKeys.OpenProject && !disposed) {
				OnOpenRequest();
			}
			else if (key == SharedKeys.ExplorerFolder && !disposed) {
				pickedFolder = Host.Shared.Read<string>(SharedKeys.ExplorerFolder) is { Length: > 0 } folder ? folder : null;
			}
			else if (key == Workers.WorkerClipboard.Key && !disposed) {
				ShowPasteTip();
			}
		};

		// The file changes under us (the Shell, the Database panel, a hand edit): drawn again when its write time moves.
		timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
		timer.Tick += (_, _) => CheckFile();
		timer.Start();

		ApplyTheme();

		// Opened just now to show a project picked in Folders (it wasn't there to be told): that one.
		var start = ProjectRequest.Read(Host, freshOnly: true)?.File
			?? (state.Current is { Length: > 0 } last && File.Exists(last) ? last : state.Files.FirstOrDefault(File.Exists));

		OpenFile(start, remember: false);
	}

	public override void Dispose() {
		disposed = true;
		timer?.Stop();
		Workers.WorkerFile.Renamed -= OnWorkerRenamed;
		base.Dispose();
	}

	private void Save() {
		Host.SaveState(ProjectsState.Key, state);
	}

	private void ApplyTheme() {
		style = Host.Style<PanelStyle>();
		root.Padding = new Thickness(style.PanelPadding + 2);
		root.RowSpacing = style.Spacing + 2;
		PanelKit.ApplyToControls(controls, style);
		statusText.Foreground = Host.Theme.Muted;
		StyleTabs();

		// The table's colours come from the theme when it is made: a new theme, a new table.
		look = null;
		view = null;

		if (project is not null || file is not null) {
			Draw();
		}
	}

	// --- which project -----------------------------------------------------------------------------------------------

	private bool SameFile(string? first, string? second) => first is not null && second is not null && PanelKit.SamePath(first, second, Host.PathComparison);

	private void OnOpenRequest() {
		if (ProjectRequest.Read(Host) is { } asked) {
			OpenFile(asked.File);
		}
	}

	// Shows a project. A new one is remembered (in the saved state) so the web app's sharing finds it even when it sits in a folder nothing else knows.
	private void OpenFile(string? path, bool remember = true) {
		problem = null;

		if (string.IsNullOrWhiteSpace(path)) {
			file = null;
			project = null;
			state.Current = null;
			Save();
			Draw();
			return;
		}

		try {
			file = Path.GetFullPath(path);
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			file = null;
			project = null;
			problem = "That isn't a usable path.";
			Draw();
			return;
		}

		if (!ProjectFile.IsProjectPath(file)) {
			problem = $"{Path.GetFileName(file)} isn't a project file: project files end in {ProjectFile.Extension}.";
			project = null;
			Draw();
			return;
		}

		if (remember || state.Files.Any(known => SameFile(known, file))) {
			Remember(file);
		}

		state.Current = file;
		Save();
		Reload();
	}

	private void Remember(string path) {
		if (state.Files.Any(known => SameFile(known, path))) {
			return;
		}

		state.Files.Add(path);

		if (state.Files.Count > MaxKnownFiles) {
			state.Files.RemoveRange(0, state.Files.Count - MaxKnownFiles);
		}

		Save();
	}

	// Takes the project off the list; the file stays on disk.
	private void Forget() {
		if (file is null) {
			return;
		}

		var gone = file;
		state.Files.RemoveAll(known => SameFile(known, gone));
		Save();
		Say($"Took {Path.GetFileName(gone)} off the list. The file is still there; Open… finds it again.");
		OpenFile(state.Files.FirstOrDefault(File.Exists), remember: false);
	}

	private void Reload() {
		if (file is null) {
			project = null;
			Draw();
			return;
		}

		project = ProjectFile.Read(file);
		problem = project is not null ? null
			: !File.Exists(file) ? $"{Path.GetFileName(file)} isn't there any more (moved, or its drive is away). Forget takes it off the list."
			: $"{Path.GetFileName(file)} can't be read as a project: it is damaged, too big, or not an Alexander database.";

		Draw();
	}

	// The timer: the file was written to (by a Shell, or by hand): read it again.
	private void CheckFile() {
		if (file is null || disposed) {
			return;
		}

		try {
			var stamp = File.GetLastWriteTimeUtc(file);

			if (project is not null && stamp == project.Modified) {
				return;
			}

			if (project is null && problem is not null && !File.Exists(file)) {
				return;
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return;
		}

		// A read that fails right now may be a write in progress: the old picture stays until it works (or the file is gone).
		if (ProjectFile.Read(file) is { } fresh) {
			project = fresh;
			problem = null;
			Draw();
		}
		else if (!File.Exists(file)) {
			Reload();
		}
	}

	// --- drawing ---------------------------------------------------------------------------------------------------------

	private void ShowTab(string name) {
		if (tab == name) {
			return;
		}

		tab = name;
		state.Tab = name;
		Save();
		Draw();
	}

	private void SetHideDone(bool value) {
		if (state.HideDone == value) {
			return;
		}

		state.HideDone = value;
		Save();

		if (project is not null && tab == "tasks") {
			DrawTasks();
		}
	}

	private void Draw() {
		FillPicker();
		StyleTabs();

		var open = project is not null;
		emptyPage.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
		tableHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
		forgetProject.IsEnabled = file is not null;
		openTables.IsEnabled = open;
		showFile.IsEnabled = open;
		addItem.IsEnabled = open;
		hideDone.Visibility = open && tab == "tasks" ? Visibility.Visible : Visibility.Collapsed;

		if (pasteItem is not null) {
			pasteItem.Visibility = open && tab == "workers" ? Visibility.Visible : Visibility.Collapsed;
		}

		if (project is null) {
			removeItem.IsEnabled = false;
			PaintBanner("off", file is null ? "Projects" : $"{Path.GetFileNameWithoutExtension(file)} - not open", file is null
				? "A project keeps tasks, the people it is for (Users) and the workers it uses. Everyone in it sees the project, and its workers, on the web app."
				: problem ?? "");

			emptyTitle.Text = file is null ? "No project open" : "This project can't be shown";
			emptyText.Text = file is null
				? $"New makes a {ProjectFile.Extension} file in the folder picked in Storage. Projects also show in the Storage tree beside the databases; picking one there opens it here."
				: problem ?? "";

			tabTasksText.Text = "Tasks";
			tabUsersText.Text = "Users";
			tabWorkersText.Text = "Workers";
			return;
		}

		var openTasks = project.Tasks.Count(task => task.Status != "done");
		var sharing = project.Workers.Count(worker => worker.Share);

		tabTasksText.Text = project.Tasks.Count == 0 ? "Tasks" : $"Tasks ({openTasks})";
		tabUsersText.Text = project.Users.Count == 0 ? "Users" : $"Users ({project.Users.Count})";
		tabWorkersText.Text = project.Workers.Count == 0 ? "Workers" : $"Workers ({project.Workers.Count})";

		var detail = $"{openTasks} open task{(openTasks == 1 ? "" : "s")}, {project.Tasks.Count - openTasks} done · {project.Users.Count} user{(project.Users.Count == 1 ? "" : "s")} · {project.Workers.Count} worker{(project.Workers.Count == 1 ? "" : "s")}"
			+ (project.Workers.Count > sharing ? $" ({sharing} shown)" : "");

		if (project.Users.Count == 0) {
			detail += ". Nobody sees this project yet: add users on the Users tab to share it on the web app.";
		}
		else if (RelayAgent.Current is null) {
			detail += ". The relay agent isn't running yet, so nobody sees it until it is.";
		}
		else {
			detail += ". Its users see its tasks and workers on the web app.";
		}

		PaintBanner(project.Users.Count == 0 ? "off" : "good", project.Title, detail);

		switch (tab) {
			case "users":
				DrawUsers();
				break;

			case "workers":
				DrawWorkers();
				break;

			default:
				DrawTasks();
				break;
		}
	}

	private void FillPicker() {
		var key = string.Join("|", state.Files) + "#" + file;

		if (key == pickerKey) {
			return;
		}

		pickerKey = key;
		updatingPicker = true;

		try {
			pickerFiles.Clear();
			picker.Items.Clear();

			foreach (var path in state.Files) {
				pickerFiles.Add(path);
				picker.Items.Add(Path.GetFileNameWithoutExtension(path) + (File.Exists(path) ? "" : " (missing)"));
			}

			picker.SelectedIndex = file is null ? -1 : pickerFiles.FindIndex(known => SameFile(known, file));
		}
		finally {
			updatingPicker = false;
		}
	}

	private void StyleTabs() {
		var theme = Host.Theme;

		foreach (var (border, name) in new[] { (tabTasks, "tasks"), (tabUsers, "users"), (tabWorkers, "workers") }) {
			var current = tab == name;
			border.Background = current ? theme.Background : theme.Surface;
			border.BorderBrush = current ? theme.Accent : theme.Transparent;
		}
	}

	private void PaintBanner(string tone, string title, string detail) {
		banner.Background = ToneBrush(tone, 0x2E);
		banner.BorderBrush = ToneBrush(tone);
		bannerTitle.Text = $"● {title}";
		bannerTitle.Foreground = ToneBrush(tone);
		bannerDetail.Text = detail;
	}

	private Windows.UI.Color ToneColor(string tone) => tone switch {
		"good" => ColorOf(Host.Theme.Success, 0x3F, 0xB9, 0x50),
		"bad" => ColorOf(Host.Theme.Danger, 0xF8, 0x51, 0x49),
		"warn" => Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xA5, 0x3B),
		_ => Windows.UI.Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)
	};

	private static Windows.UI.Color ColorOf(Brush brush, byte red, byte green, byte blue) =>
		brush is SolidColorBrush solid ? solid.Color : Windows.UI.Color.FromArgb(0xFF, red, green, blue);

	private SolidColorBrush ToneBrush(string tone, byte alpha = 0xFF) {
		var color = ToneColor(tone);
		return new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, color.R, color.G, color.B));
	}

	// --- the file's own buttons ---------------------------------------------------------------------------------------------

	private async Task NewProjectAsync() {
		var folder = FolderForNew();

		var typed = await AskTextAsync(
			"New project",
			folder is null
				? $"A name for it, or the full path of a {ProjectFile.Extension} file:"
				: $"A name for it (it is kept in {folder}), or the full path of a {ProjectFile.Extension} file:",
			"",
			"Create");

		if (typed is null) {
			return;
		}

		var path = ResolveNewPath(typed, folder);

		if (File.Exists(path)) {
			throw new InvalidOperationException($"{Path.GetFileName(path)} is already there: Open… shows it (nothing was changed).");
		}

		if (Path.GetDirectoryName(path) is not { Length: > 0 } directory || !Directory.Exists(directory)) {
			throw new InvalidOperationException($"The folder for {Path.GetFileName(path)} doesn't exist.");
		}

		await CallAsync("db.load", ProjectFile.NewPayload(path, Path.GetFileNameWithoutExtension(path)));
		OpenFile(path);
		Say($"Made {Path.GetFileName(path)}. Add the people it is for on the Users tab, and the workers it uses on the Workers tab.");
	}

	private string? FolderForNew() {
		if (pickedFolder is { } picked && Directory.Exists(picked)) {
			return picked;
		}

		return Host.ActiveFolder is { Length: > 0 } active && Directory.Exists(active) ? active : null;
	}

	private static string ResolveNewPath(string typed, string? folder) {
		var name = typed.Trim().Trim('"');
		var says = Path.IsPathRooted(name) || name.Contains('\\') || name.Contains('/');

		if (!says && folder is null) {
			throw new InvalidOperationException("There is no folder to put it in: pick one in Storage, or type the full path of the file.");
		}

		try {
			var full = says ? Path.GetFullPath(name) : Path.Combine(folder!, name);
			return ProjectFile.IsProjectPath(full) ? full : full + ProjectFile.Extension;
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			throw new InvalidOperationException("That isn't a name a file can have.");
		}
	}

	private void ShowOpenMenu(FrameworkElement anchor) {
		var menu = new MenuFlyout();

		if (pickedFolder is { } folder && Directory.Exists(folder)) {
			try {
				var found = Directory.EnumerateFiles(folder, "*" + ProjectFile.Extension)
					.Where(ProjectFile.IsProjectPath)
					.Order(StringComparer.OrdinalIgnoreCase)
					.ToList();

				if (found.Count > 0) {
					menu.Items.Add(new MenuFlyoutItem { Text = $"In {PanelKit.DisplayName(folder)} (picked in Storage)", IsEnabled = false });

					foreach (var path in found) {
						var item = new MenuFlyoutItem { Text = Path.GetFileName(path) };
						item.Click += (_, _) => OpenFile(path);
						menu.Items.Add(item);
					}

					menu.Items.Add(new MenuFlyoutSeparator());
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// A folder that can't be listed has none to offer; Browse… still works.
			}
		}

		var browse = new MenuFlyoutItem { Text = "Browse…" };
		browse.Click += (_, _) => Do(BrowseAsync, "Choosing a file");
		menu.Items.Add(browse);
		menu.ShowAt(anchor);
	}

	private async Task BrowseAsync() {
		var picked = await FilePicker.PickFilesAsync($"Open a project ({ProjectFile.Extension})", file is not null ? Path.GetDirectoryName(file) : pickedFolder);

		if (picked is null) {
			SetStatus("Browsing for a file isn't available here: pick the project in Storage instead.", error: true);
			return;
		}

		if (picked.Count == 0) {
			return;
		}

		if (picked.FirstOrDefault(ProjectFile.IsProjectPath) is not { } path) {
			SetStatus($"That isn't a project file: they end in {ProjectFile.Extension}.", error: true);
			return;
		}

		OpenFile(path);
	}

	private void ShowInDatabasePanel() {
		if (file is null) {
			return;
		}

		Host.Shared.Post(PanelKeys.OpenDatabase, new DatabaseRequest(file, null, DateTime.UtcNow));
		Host.ShowPanel("database");
	}

	private void ShowFile() {
		if (project is not null && Directory.Exists(project.Folder)) {
			Host.RevealInFileManager(project.Folder);
		}
	}

	// --- calls into the Core -------------------------------------------------------------------------------------------------

	// One db.* call (the payload names the file). The Shells keep the files and lock them: nothing here writes a project file itself.
	private async Task<JsonObject> CallAsync(string name, JsonObject payload) {
		if (!Host.CommandWindows.Any(window => window.IsReady)) {
			throw new InvalidOperationException("Changing a project goes through a command window's Shell, and none is ready yet. Open a command window (or wait for one to start) and try again.");
		}

		var reply = await Host.CallAsync(name, payload.ToJsonString(), CancellationToken.None);
		return JsonNode.Parse(reply ?? "{}") as JsonObject ?? [];
	}

	private Task<JsonObject> RowCallAsync(string name, string table, JsonObject rest) {
		rest["file"] = file ?? throw new InvalidOperationException("No project is open.");
		rest["table"] = table;
		return CallAsync(name, rest);
	}

	private Task<JsonObject> AddRowAsync(string table, JsonObject values) => RowCallAsync("db.row.add", table, new JsonObject { ["values"] = values });

	private Task<JsonObject> UpdateRowAsync(string table, long id, JsonObject values) => RowCallAsync("db.row.update", table, new JsonObject { ["id"] = id, ["values"] = values });

	// onReferenced "clear": a task that pointed at the removed user or worker stays, pointing at nobody.
	private Task<JsonObject> DeleteRowsAsync(string table, IEnumerable<long> ids) =>
		RowCallAsync("db.row.delete", table, new JsonObject { ["ids"] = new JsonArray([.. ids.Select(id => (JsonNode)JsonValue.Create(id))]), ["onReferenced"] = "clear" });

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

	// --- small dialogs ------------------------------------------------------------------------------------------------------

	// Every dialog of this panel covers this panel only (PanelDialog), not the whole window. accept returning false keeps it open;
	// opened puts the focus where it belongs (else the primary button has it).
	private Task<bool> DialogAsync(string title, UIElement body, string primary, Func<bool>? accept = null, Action? opened = null) {
		return PanelDialog.ShowAsync(Host, root, title, body, primary, "Cancel", accept, opened);
	}

	private async Task<string?> AskTextAsync(string title, string label, string? initial, string primary) {
		var box = new TextBox { Text = initial ?? "", MinWidth = 380 };
		var content = new StackPanel { Spacing = 8 };
		content.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
		content.Children.Add(box);

		if (!await DialogAsync(title, content, primary, opened: () => {
			box.Focus(FocusState.Programmatic);
			box.SelectAll();
		})) {
			return null;
		}

		return box.Text.Trim() is { Length: > 0 } text ? text : null;
	}

	private async Task<bool> ConfirmAsync(string title, string message, string primary) {
		return await DialogAsync(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 }, primary);
	}
}
