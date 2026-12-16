using System.ComponentModel;

using Alexander.Gui.Panels.Database;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

using Windows.ApplicationModel.DataTransfer;
using Windows.System;

using FileAttributes = System.IO.FileAttributes;
using JsonObject = System.Text.Json.Nodes.JsonObject;
using ProjectFile = Alexander.Gui.Panels.Projects.ProjectFile;
using WorkerIcons = Alexander.Gui.Panels.Workers.WorkerIcons;
using WorkerIconSpec = Alexander.Gui.Panels.Workers.WorkerIconSpec;

namespace Alexander.Gui.Panels.Explorer;

// What a folder-tree node shows: a heading ("Bookmarks", "This PC"), a
// placeholder, or a FolderEntry. The node's Content; public for {Binding}.
public class TreeEntry(string label) : INotifyPropertyChanged {
	private ImageSource? icon;
	private ImageSource? ownIcon;

	public event PropertyChangedEventHandler? PropertyChanged;

	public string Label { get; } = label;

	// The shell icon, once it's loaded - or the picture a worker in the folder gave it (OwnIcon), which wins.
	public ImageSource? Icon {
		get => ownIcon ?? icon;
		set {
			if (icon != value) {
				icon = value;
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
			}
		}
	}

	// The icon a worker whose .wrk is in this folder gave it (Workers > right-click > Icon); null = the shell's own.
	public ImageSource? OwnIcon {
		get => ownIcon;
		set {
			if (!ReferenceEquals(ownIcon, value)) {
				ownIcon = value;
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
			}
		}
	}

	// The arrow in front of a row: ▸ closed, ▾ open, nothing when there's nothing to open. The row draws
	// it itself - the tree's own arrow is hidden, and a click on this one is a click on the row, so it
	// opens (and folds) exactly as a click on the folder's icon or name does. The panel keeps both
	// flags in step with the node (RefreshArrows).
	private bool isOpen;
	private bool canOpen;

	public bool IsOpen {
		get => isOpen;
		set {
			if (isOpen != value) {
				isOpen = value;
				Raise(nameof(ArrowGlyph));
			}
		}
	}

	public bool CanOpen {
		get => canOpen;
		set {
			if (canOpen != value) {
				canOpen = value;
				Raise(nameof(ArrowGlyph));
			}
		}
	}

	public string ArrowGlyph => !canOpen ? "" : isOpen ? "▾" : "▸";

	// Files and folders keep a slot for their icon; headings don't.
	public virtual Visibility IconVisibility => Visibility.Collapsed;

	public virtual Visibility AddVisibility => Visibility.Collapsed;

	// Small marks beside the +: bookmarked, has a filter, holds workers.
	public virtual Visibility BookmarkVisibility => Visibility.Collapsed;
	public virtual Visibility FilterVisibility => Visibility.Collapsed;
	public virtual Visibility WorkerVisibility => Visibility.Collapsed;
	public virtual string WorkerText => "";

	// A symbol in the icon's place (a database's rows have no shell icon), and a few words at the row's
	// right with a tooltip (a table's row count). Folders and files have neither.
	public virtual string Glyph => "";
	public virtual Visibility GlyphVisibility => Visibility.Collapsed;
	public virtual string InfoText => "";
	public virtual string? InfoTip => null;
	public virtual Visibility InfoVisibility => Visibility.Collapsed;

	protected void Raise(string name) {
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
	}

	public override string ToString() => Label;
}

// A folder (or, with "Show files", a file) in the tree.
public sealed class FolderEntry(string path, string label, bool isFile = false) : TreeEntry(label) {
	public string Path { get; } = path;
	public bool IsFile { get; } = isFile;
	public Task? Loading { get; set; }

	// The folder actions apply to: a file's own folder.
	public string Folder => IsFile ? System.IO.Path.GetDirectoryName(Path) ?? Path : Path;

	public override Visibility IconVisibility => Visibility.Visible;

	// The + at the row's right (new subfolder, AI, undo): folders only.
	public override Visibility AddVisibility => IsFile ? Visibility.Collapsed : Visibility.Visible;

	private bool isBookmarked;
	private bool hasFilter;
	private int workerCount;

	public bool IsBookmarked {
		get => isBookmarked;
		set {
			if (isBookmarked != value) {
				isBookmarked = value;
				Raise(nameof(BookmarkVisibility));
			}
		}
	}

	public bool HasFilter {
		get => hasFilter;
		set {
			if (hasFilter != value) {
				hasFilter = value;
				Raise(nameof(FilterVisibility));
			}
		}
	}

	// .wrk files directly in this folder.
	public int WorkerCount {
		get => workerCount;
		set {
			if (workerCount != value) {
				workerCount = value;
				Raise(nameof(WorkerVisibility));
				Raise(nameof(WorkerText));
			}
		}
	}

	public override Visibility BookmarkVisibility => isBookmarked && !IsFile ? Visibility.Visible : Visibility.Collapsed;
	public override Visibility FilterVisibility => hasFilter && !IsFile ? Visibility.Visible : Visibility.Collapsed;
	public override Visibility WorkerVisibility => workerCount > 0 && !IsFile ? Visibility.Visible : Visibility.Collapsed;
	public override string WorkerText => $"W{workerCount}";
}

// What the Folders panel remembers (state.json, "folders").
internal sealed class FoldersState {
	public List<string> Bookmarks { get; set; } = [];

	// List files under each folder, not just folders.
	public bool ShowFiles { get; set; }

	// With any filter shown, hide Bookmarks / Home / This PC.
	public bool FiltersOnly { get; set; }

	// The filters under the "Filters" header are folded away (the header's ▾ / ▸).
	public bool FiltersFolded { get; set; }

	// The storage device shown (its path, e.g. "C:\"); null = all of them.
	public string? Drive { get; set; }

	// The "This PC" filter chip is unticked: the drives aren't in the tree.
	public bool ThisPcHidden { get; set; }

	// The "Alexander DB" filter chip is unticked: the application's own database isn't in the tree.
	public bool AlexanderDbHidden { get; set; }

	// The "active folder" filter: follows the current folder of the
	// Send-to command window. Present in the list / shown in the tree.
	public bool ActiveFilter { get; set; }
	public bool ActiveFilterVisible { get; set; } = true;

	public List<FolderFilter> Filters { get; set; } = [];
}

internal sealed class FolderFilter {
	public string Path { get; set; } = "";

	// Unticked filters stay in the list but out of the tree.
	public bool Visible { get; set; } = true;
}

// Folders - logic. Not a file manager, but a picker whose job is to hand a
// folder to a command window. Pick a folder in the tree (the Files panel
// follows it, through SharedKeys.ExplorerFolder), pick a target ("Send
// to"), then either make it that Shell's current folder or run a command
// there. Folders can also be dragged onto any command window, and
// right-clicked for the same actions.
//
// Filters narrow the tree to the folders you're working in: each one is a
// root under "Filters" at the top, ticked to show it, unticked to hide it,
// ✕ to remove it. The "active folder" filter follows the Send-to window's
// current folder. View ▾ can hide everything but the filters, and list
// files under the folders.
//
// Roots per OS: drives on Windows; "/" plus mounted volumes on macOS
// (/Volumes) and Linux (/media, /mnt, /run/media). All disk access runs
// off the UI thread - enumeration can stall on network or sleeping drives.
[Panel(Id, "Storage", Xaml = "Explorer/FoldersPanel.xaml", Dock = "left", Icon = 0xEDA2, Group = PanelGroup.System)]
public sealed partial class FoldersPanel : PanelLogic {

	private readonly List<TreeViewNode> volumeRoots = [];
	private readonly List<TreeViewNode> bookmarkNodes = [];

	// Filters shown straight at the top level (no "Filters" heading): their
	// nodes, and what they were made from.
	private readonly List<TreeViewNode> looseFilters = [];
	private string looseFiltersKey = "";

	public override PanelSettingsPage? SettingsPage { get; } = new("Folders", PanelIcon.Gear, [
		Section(ShowBookmarksKey, "Show bookmarks", "The folders you bookmarked, at the top"),
		Section(ShowFiltersKey, "Show filters", "The folders you filter on (the Filters section)"),
		new PanelSetting(FiltersGroupKey, "Filters group heading", "on", [
			new PanelSettingChoice("on", "Grouped", "The active filters sit under a \"Filters\" heading"),
			new PanelSettingChoice("off", "No heading", "Only the active filters, each straight at the top level")
		]),
		Section(ShowHomeKey, "Show home", "Your home folder"),
		Section(ShowThisPcKey, "Show this PC", "The drives (the computer's volumes)"),
		Section(ShowDriveKey, "Show drive picture", "The drive drop-down and the drawing of how full it is, at the top")
	]);

	private readonly List<Control> controls = [];
	private readonly List<Button> runButtons = [];

	// Reused across rebuilds; its children are the visible filters.
	private readonly TreeViewNode filtersRoot = new() { Content = new TreeEntry("Filters"), IsExpanded = true };

	private Grid root = null!;
	private Grid top = null!;
	private StackPanel filterSection = null!;
	private StackPanel filterRows = null!;
	private TreeView tree = null!;
	private StackPanel buttons = null!;
	private Grid runRow = null!;
	private StackPanel bottom = null!;
	private TextBox pathBox = null!;
	private Button viewButton = null!;
	private ComboBox targets = null!;
	private TextBox commandBox = null!;
	private TextBlock status = null!;
	private ToggleButton selectToggle = null!;
	private Button copyButton = null!;

	private FoldersState saved = new();
	private PanelStyle style = new();
	private PanelSettings settings = new();

	// The folder rows that show a worker's icon now (the debug snapshot lists them: the tree's rows are not in it).
	private readonly Dictionary<string, string> ownIconFolders = new(StringComparer.OrdinalIgnoreCase);
	private static readonly TimeSpan FolderIconsFresh = TimeSpan.FromSeconds(5);

	// At most two folders read at a time, so a big listing doesn't hammer a disk.
	private readonly SemaphoreSlim workerCounting = new(2);

	private static readonly TimeSpan RowsWait = TimeSpan.FromMilliseconds(800);

	// Paths whose icon never arrived in time: the shell has none for them, or it was slow. Not waited for again.
	private readonly HashSet<string> iconsNotWaitedFor = new(StringComparer.OrdinalIgnoreCase);

	private HashSet<TreeViewNode> pickedBefore = [];
	private HashSet<TreeViewNode> pickedNow = [];

	// A cut folder shows it: its name in amber and its icon faded (as Explorer fades a cut file), until it is
	// pasted or the cut is dropped. What is cut is shared by every Storage panel (ClipboardKey). Only the
	// rows that are shown, and only when their look differs: rows made later are found on the next pass.
	private static readonly Brush CutBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xA5, 0x3B));

	public const string Id = "folders";
	private const string StateKey = "folders";

	// A huge folder (node_modules, a photo dump) would make the tree crawl.
	private const int MaxFilesPerFolder = 2000;

	// Marks a row's + in the template, for OnRowTapped.
	private const string AddTag = "folder-add";

	// The row's own arrow (see TreeEntry.ArrowGlyph): its tag, and the room it keeps in front of the icon
	// (the same for every row, so names line up whether or not there is something to open).
	private const string ArrowTag = "folder-arrow";

	// The row's name and icon, found again to show a cut folder (ApplyCutLook).
	private const string LabelTag = "folder-label";
	private const string IconTag = "folder-icon";
	private const double ArrowWidth = 16;

	private sealed record TargetChoice(string Label, string? WindowId) {
		public override string ToString() => Label;
	}

	private TreeViewNode? homeNode;

	// The gear: which of the tree's top sections are shown.
	private const string ShowBookmarksKey = "showBookmarks";
	private const string ShowFiltersKey = "showFilters";
	private const string ShowHomeKey = "showHome";
	private const string ShowThisPcKey = "showThisPc";
	private const string ShowDriveKey = "showDrive";
	private const string FiltersGroupKey = "filtersGroup";

	private static PanelSetting Section(string key, string label, string description) {
		return new PanelSetting(key, label, "on", [
			new PanelSettingChoice("on", "Shown", description),
			new PanelSettingChoice("off", "Hidden", "Left out of the tree")
		]);
	}

	private bool ShowBookmarks => Setting(ShowBookmarksKey) != "off";
	private bool ShowFilters => Setting(ShowFiltersKey) != "off";
	private bool GroupFilters => Setting(FiltersGroupKey) != "off";
	private bool ShowHome => Setting(ShowHomeKey) != "off";
	private bool ShowDrive => Setting(ShowDriveKey) != "off";
	private bool ShowThisPc => Setting(ShowThisPcKey) != "off" && !saved.ThisPcHidden;

	protected override void OnSettingChanged(string key) {
		if (key == ShowDriveKey) {
			ShowDriveSection();
			return;
		}

		if (key is ShowBookmarksKey or ShowFiltersKey or FiltersGroupKey or ShowHomeKey or ShowThisPcKey) {
			if (key == ShowThisPcKey) {
				RenderFilterRows();   // the This PC chip comes and goes with it
			}

			Rebuild();
		}
	}

	private bool filtersRootShown;
	private bool normalRootsShown;

	private int rootsVersion;
	private int filtersVersion;
	private CancellationTokenSource? icons;
	private bool selecting;
	private bool disposed;

	// The Send-to window's current folder, as last seen.
	private string? activeFolder;

	private StringComparison Comparison => Host.PathComparison;

	// Picking several: the one ticked folder, or none when it's several.
	private FolderEntry? SelectedEntry => selecting
		? (tree.SelectedNodes.Count == 1 ? tree.SelectedNodes[0].Content as FolderEntry : null)
		: tree.SelectedNode?.Content as FolderEntry;

	// The selected file or folder.
	private string? SelectedPath => SelectedEntry?.Path;

	// The folder the actions use: the selection, or a selected file's folder.
	private string? SelectedFolder => SelectedEntry?.Folder;

	// The folder picked last (remembered by the GUI between runs).
	private string? RememberedFolder => Host.Shared.Read<string>(SharedKeys.ExplorerFolder);

	protected override void OnAttached() {
		saved = Host.LoadState<FoldersState>(StateKey);
		settings = Host.Settings<PanelSettings>();

		root = Part<Grid>("Root");
		top = Part<Grid>("Top");
		filterSection = Part<StackPanel>("FilterSection");
		filterRows = Part<StackPanel>("FilterRows");
		tree = Part<TreeView>("Tree");

		// Folders folding up (or the panel growing) never leaves the tree
		// scrolled past its rows.
		tree.SizeChanged += (_, _) => ClampTreeScroll();
		tree.Collapsed += (_, _) => {
			View.DispatcherQueue.TryEnqueue(ClampTreeScroll);
			QueueArrows();
		};

		// New rows (scrolling, opening a folder) come with the tree's own arrow: hidden again, and the
		// row arrows brought in step. Does nothing - and so lays nothing out - once they are.
		tree.LayoutUpdated += (_, _) => QueueArrows();

		// The panel is disabled while it loads (and while the GUI builds it), so the rows made in that
		// time start out in their disabled look - dimmed - and keep it until the pointer first touches
		// them. Enabled again: each row is told its look once more.
		// Another Storage panel (or this one) copied or cut something: the cut rows are drawn again.
		Host.Shared.Posted += key => {
			if (key == ClipboardKey) {
				QueueArrows();
			} else if (key == WorkerIcons.ChangedKey) {
				// A worker's icon was chosen, changed or taken away: the folders' pictures are read again.
				folderIcons = null;
				View.DispatcherQueue.TryEnqueue(RefreshOwnIcons);
			}
		};

		// Ctrl+Z in the tree: the last change the Send-to window's Shell made (a new folder, a paste, a
		// move...) reversed - the same as the menu's Undo last change.
		tree.KeyDown += (_, e) => {
			if (e.Key == VirtualKey.Z && KeyIsDown(VirtualKey.Control) && !KeyIsDown(VirtualKey.Shift)) {
				e.Handled = true;
				UndoLastAsync().Forget(Host, "Undoing the last change");
			}
		};

		Host.Input.BlockedChanged += () => {
			if (!Host.Input.IsBlocked) {
				View.DispatcherQueue.TryEnqueue(RefreshRowLooks);
			}
		};
		buttons = Part<StackPanel>("Buttons");
		runRow = Part<Grid>("RunRow");
		bottom = Part<StackPanel>("Bottom");
		pathBox = Part<TextBox>("PathBox");
		viewButton = Part<Button>("ViewButton");
		targets = Part<ComboBox>("Targets");
		commandBox = Part<TextBox>("CommandBox");
		status = Part<TextBlock>("Status");
		selectToggle = Part<ToggleButton>("SelectToggle");
		copyButton = Part<Button>("CopyButton");

		var up = Part<Button>("Up");
		var setFolder = Part<Button>("SetFolder");
		var newWindow = Part<Button>("NewWindow");
		var run = Part<Button>("Run");

		controls.AddRange([selectToggle, up, pathBox, copyButton, viewButton, targets, setFolder, newWindow, commandBox, run]);
		runButtons.AddRange([setFolder, newWindow, run]);

		SetUpDrives();
		ShowDriveSection();

		up.Click += (_, _) => {
			if (SelectedPath is { } path && Directory.GetParent(Path.TrimEndingDirectorySeparator(path)) is { } parent) {
				RevealAsync(parent.FullName).Forget(Host, "Revealing a folder");
			}
		};

		pathBox.KeyDown += (_, e) => {
			if (e.Key == VirtualKey.Enter) {
				RevealAsync(pathBox.Text.Trim().Trim('"')).Forget(Host, "Revealing a folder");
				e.Handled = true;
			}
		};

		viewButton.Click += (_, _) => BuildViewMenu().ShowAt(viewButton);

		// ☑ at the front: tick boxes on every row, to pick several folders.
		// While more than one is ticked there's no working folder, so nothing
		// runs in "a" folder (Run, Set folder, New window) until it's one again.
		selectToggle.Click += (_, _) => SetSelecting(selectToggle.IsChecked == true);
		copyButton.Click += (_, _) => CopySelectedPathsAsync().Forget(Host, "Copying paths");
		Part<Button>("AddFilter").Click += (_, _) => {
			if (SelectedDbFile is { } database) {
				AddFilter(database);
			} else {
				WithSelection(AddFilter);
			}
		};

		if (OptionalPart<Button>("FilterFold") is { } fold) {
			fold.Click += (_, _) => {
				saved.FiltersFolded = !saved.FiltersFolded;
				Host.SaveState(StateKey, saved);
				ShowFilterFold();
			};
		}

		tree.Expanding += (_, e) => {
			if (e.Node.Content is DbEntry { IsDatabase: true } database) {
				// A database not read yet fills in after it opened, as a folder does: opened once more when its rows are there.
				var firstRead = database.Loading is null;
				var load = EnsureDbLoadedAsync(e.Node, database);

				if (firstRead) {
					OpenOnceLoadedAsync(e.Node, load).Forget(Host, "Reading a database");
				} else {
					load.Forget(Host, "Reading a database");
				}
			} else if (e.Node.Content is DbEntry { IsWorker: true } worker) {
				// A worker is read when it is first opened, the same way.
				var firstRead = worker.Loading is null;
				var load = EnsureWorkerLoadedAsync(e.Node, worker);

				if (firstRead) {
					OpenOnceLoadedAsync(e.Node, load).Forget(Host, "Reading a worker");
				} else {
					load.Forget(Host, "Reading a worker");
				}
			} else if (e.Node.Content is FolderEntry { IsFile: false } entry) {
				// A folder not read yet fills in after it opened, and filling it in folds it again (the
				// reason the old arrow took two clicks): opened once more when its rows are there. A click
				// reads the folder first (ExpandWhenLoadedAsync), so this is for the keyboard and the like.
				var firstRead = entry.Loading is null;
				var load = EnsureLoadedAsync(e.Node, entry);

				if (firstRead) {
					OpenOnceLoadedAsync(e.Node, load).Forget(Host, "Loading a folder");
				} else {
					load.Forget(Host, "Loading a folder");
				}
			}

			QueueArrows();
		};

		tree.ItemInvoked += (_, e) => {
			// A right-click is for the menu (OnRightTapped), not a click on the folder: it picks and opens nothing.
			if (IsRightClickInvoke()) {
				return;
			}

			// Ctrl+click picks / unpicks a folder, Shift+click picks every
			// visible folder from the last one picked to this one.
			var ctrl = KeyIsDown(Windows.System.VirtualKey.Control);
			var shift = KeyIsDown(Windows.System.VirtualKey.Shift);

			if ((ctrl || shift) && (e.InvokedItem as TreeViewNode ?? tree.SelectedNode) is { Content: FolderEntry } clicked) {
				PickWithModifier(clicked, ctrl, shift);
				return;
			}

			// A database, or something it holds: shown in the Database panel, and opened or folded like a folder.
			if ((e.InvokedItem as TreeViewNode ?? tree.SelectedNode) is { Content: DbEntry dbEntry } dbNode) {
				OnDbInvoked(dbNode, dbEntry);
				return;
			}

			// A heading (Filters, Bookmarks, This PC) opens and folds on a click as a folder does.
			if ((e.InvokedItem as TreeViewNode ?? tree.SelectedNode) is { Content: TreeEntry and not FolderEntry, HasChildren: true } heading) {
				heading.IsExpanded = !heading.IsExpanded;
				return;
			}

			// Picking several: the tick changes, nothing else - the working
			// folder only follows a single selection.
			if (selecting) {
				lastPicked = e.InvokedItem as TreeViewNode ?? lastPicked;
				View.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateSelectionState);
				return;
			}

			var node = e.InvokedItem as TreeViewNode ?? tree.SelectedNode;

			if (node?.Content is FolderEntry entry) {
				lastPicked = node;
				tree.SelectedNode = node;
				OnSelected(entry);

				// One click opens a folder (and folds an open one), like the arrow
				// beside it - no double click needed. (A double click still ends
				// up the same: two of these and the tree's own toggle.)
				if (!entry.IsFile) {
					trace?.Log($"ItemInvoked handler: '{entry.Path}' expanded={node.IsExpanded}, so it will {(node.IsExpanded ? "fold" : "open")}");

					if (node.IsExpanded) {
						node.IsExpanded = false;
					} else {
						ExpandWhenLoadedAsync(node, entry).Forget(Host, "Loading a folder");
					}
				}
			}
		};

		tree.SelectionChanged += (_, _) => {
			NoteSelectionChanged();

			// What was picked before this change: Ctrl+click needs it, as the
			// tree may or may not have toggled the clicked row itself by then.
			pickedBefore = pickedNow;
			pickedNow = tree.SelectedNodes.ToHashSet();
			pickChangedAt = Environment.TickCount64;
			UpdateSelectionState();
		};

		tree.DragItemsStarting += (_, e) => {
			// A file drops as its path; command windows take its folder.
			if (e.Items.FirstOrDefault() is TreeViewNode { Content: FolderEntry entry }) {
				e.Data.SetText(entry.Path);
				e.Data.RequestedOperation = DataPackageOperation.Copy;
			} else {
				e.Cancel = true;
			}
		};

		tree.RightTapped += OnRightTapped;

		// handledEventsToo: the row handles the press first; this notes which button it was and puts back a selection it made.
		tree.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnTreePointerPressed), handledEventsToo: true);

		// Live events for a test tool (PanelTrace: only written while panel-trace-on exists).
		trace = new PanelTrace(tree, "folders", TraceRows);
		tree.ItemInvoked += (_, e) => trace.Log($"ItemInvoked {PanelTrace.Describe(e.InvokedItem)} -> expanded {(e.InvokedItem as TreeViewNode ?? tree.SelectedNode)?.IsExpanded}, selecting {selecting}");
		tree.Expanding += (_, e) => trace.Log($"Expanding '{e.Node.Content}'");
		tree.Collapsed += (_, e) => trace.Log($"Collapsed '{e.Node.Content}'");
		tree.SelectionChanged += (_, _) => trace.Log($"SelectionChanged ({tree.SelectedNodes.Count} picked)");

		// handledEventsToo: the row itself handles the tap (selection) first.
		tree.AddHandler(UIElement.TappedEvent, new TappedEventHandler(OnRowTapped), handledEventsToo: true);

		targets.SelectionChanged += (_, _) => UpdateActiveFolder();
		setFolder.Click += (_, _) => WithSelection(SendFolder);
		newWindow.Click += (_, _) => WithSelection(path => Host.OpenCommandWindow(path));

		commandBox.Text = settings.ExplorerCommand;
		commandBox.KeyDown += (_, e) => {
			if (e.Key == VirtualKey.Enter) {
				WithSelection(path => RunHereAsync(path).Forget(Host, "Running in a folder"));
				e.Handled = true;
			}
		};

		run.Click += (_, _) => WithSelection(path => RunHereAsync(path).Forget(Host, "Running in a folder"));

		ApplyLook();

		Host.Changed += OnCommandWindowsChanged;
		Host.ThemeChanged += OnThemeChanged;

		// Another panel asks to show a file or folder (PanelKeys.Reveal):
		// its folder, selected here (Files then lists it).
		Host.Shared.Posted += key => {
			if (key == PanelKeys.Reveal && PathRequest.Read(Host, key) is { } shown) {
				var folder = Directory.Exists(shown) ? shown : Path.GetDirectoryName(shown);

				if (folder is not null) {
					RevealAsync(folder).Forget(Host, "Showing a folder");
				}
			}
		};
		RefreshTargets();
		activeFolder = CurrentActiveFolder();
		RenderFilterRows();

		// Opened just now to show something (it wasn't there to be told):
		// that folder rather than the one remembered.
		var asked = PathRequest.Read(Host, PanelKeys.Reveal, freshOnly: true) is { } path
			? Directory.Exists(path) ? path : Path.GetDirectoryName(path)
			: null;

		LoadFoldersAsync(asked ?? RememberedFolder).Forget(Host, "Loading folders");
	}

	// The first read of the tree (volume labels can take seconds to answer): the panel is in its
	// loading state - greyed out, no input, a bar in the middle - until the folders are there.
	private async Task LoadFoldersAsync(string? path) {
		using var load = Host.Loading.Begin("Reading the folders…");
		await RebuildAndRevealAsync(path);
	}

	private PanelTrace? trace;

	// Where the tree's rows are (DIPs from the window's top left), for a tool that clicks them.
	private List<object> TraceRows() {
		var rows = new List<object>();
		var top = View.XamlRoot?.Content as UIElement;

		void Walk(DependencyObject parent) {
			for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++) {
				var child = VisualTreeHelper.GetChild(parent, index);

				if (child is TreeViewItem item && item.ActualHeight > 0 && top is not null && tree.NodeFromContainer(item) is { } node) {
					var bounds = item.TransformToVisual(top).TransformBounds(new Windows.Foundation.Rect(0, 0, item.ActualWidth, item.ActualHeight));

					rows.Add(new {
						text = node.Content?.ToString(),
						path = (node.Content as FolderEntry)?.Path,
						database = (node.Content as DbEntry) is { } dbRow ? new { part = dbRow.Part.ToString(), file = dbRow.File, table = dbRow.Table, info = dbRow.Info, glyph = dbRow.Glyph } : null,
						folder = node.Content is FolderEntry { IsFile: false },
						expandable = node.HasChildren || node.HasUnrealizedChildren,
						expanded = node.IsExpanded,
						arrow = (node.Content as TreeEntry)?.ArrowGlyph,
						enabled = item.IsEnabled,
						states = StatesOf(item),
						builtInArrow = BuiltInArrowOf(item) is { } builtIn ? new { width = builtIn.ActualWidth, hitTest = builtIn.IsHitTestVisible, opacity = builtIn.Opacity, visibility = builtIn.Visibility.ToString() } : null,
						arrowLeft = RowArrowOf(item) is { } own && top is not null ? own.TransformToVisual(top).TransformPoint(new Windows.Foundation.Point(0, 0)).X - bounds.X : (double?)null,
						x = bounds.X,
						y = bounds.Y,
						w = bounds.Width,
						h = bounds.Height
					});
				}

				Walk(child);
			}
		}

		Walk(tree);
		return rows;
	}

	public override void Dispose() {
		disposed = true;
		trace?.Dispose();
		icons?.Cancel();
		base.Dispose();
	}

	private void Save() {
		Host.SaveState(StateKey, saved);
	}

	// Hidden-folder visibility or the row style may have changed: reload,
	// keeping the selection.
	private void OnThemeChanged() {
		settings = Host.Settings<PanelSettings>();

		if (string.IsNullOrEmpty(commandBox.Text)) {
			commandBox.Text = settings.ExplorerCommand;
		}

		ApplyLook();
		RenderFilterRows();
		Rebuild();
	}

	// Colors, spacing and sizes from the theme and theme.json. The tree's
	// rows pick up a new template when the tree is rebuilt.
	private void ApplyLook() {
		style = Host.Style<PanelStyle>();
		var theme = Host.Theme;

		status.Foreground = theme.Muted;
		commandBox.FontFamily = new FontFamily(theme.MonoFont);
		root.Padding = new Thickness(style.PanelPadding);
		root.RowSpacing = style.Spacing;
		top.ColumnSpacing = style.Spacing;
		filterSection.Spacing = style.Spacing / 2;
		buttons.Spacing = style.Spacing;
		runRow.ColumnSpacing = style.Spacing;
		bottom.Spacing = style.Spacing;
		status.FontSize = style.SmallFontSize;
		PanelKit.ApplyToControls(controls, style);

		tree.FontSize = style.Folders.FontSize;
		tree.ItemTemplate = (DataTemplate)XamlReader.Load(ItemTemplate(style.Folders, Host.IconsSupported));
		tree.ItemContainerStyle = (Style)XamlReader.Load(ItemStyle(style.Folders));

		// Picking several adds a tick box to each row: as tall as the row, so the
		// rows keep their height (the default box is the controls' height).
		tree.Resources["CheckBoxMinHeight"] = style.Folders.RowHeight;
		tree.Resources["CheckBoxHeight"] = style.Folders.RowHeight;
		tree.Resources["CheckBoxPadding"] = new Thickness(4, 0, 0, 0);
	}

	// A node's Content is a TreeEntry; the template's DataContext is the node.
	private static string ItemTemplate(RowStyle folders, bool iconsSupported) {
		var icon = iconsSupported && folders.ShowIcons;
		Func<double, string> x = PanelKit.Xaml;

		return $$"""
			<DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
				<Grid>
					<Grid.ColumnDefinitions>
						<ColumnDefinition Width="Auto" />
						<ColumnDefinition Width="Auto" />
						<ColumnDefinition Width="*" />
						<ColumnDefinition Width="Auto" />
					</Grid.ColumnDefinitions>
					<TextBlock Tag="{{ArrowTag}}" Text="{Binding Content.ArrowGlyph}" FontSize="{{x(folders.FontSize)}}"
						Width="{{x(ArrowWidth)}}" TextAlignment="Center" Opacity="0.75" VerticalAlignment="Center" />
					<Image Tag="{{IconTag}}" Grid.Column="1" Source="{Binding Content.Icon}" Width="{{x(folders.IconSize)}}" Height="{{x(folders.IconSize)}}"
						Margin="0,0,{{x(folders.IconSpacing)}},0" VerticalAlignment="Center"
						Visibility="{{(icon ? "{Binding Content.IconVisibility}" : "Collapsed")}}" />
					<TextBlock Grid.Column="1" Text="{Binding Content.Glyph}" FontSize="{{x(folders.FontSize)}}" Width="{{x(folders.IconSize)}}"
						Margin="0,0,{{x(folders.IconSpacing)}},0" TextAlignment="Center" VerticalAlignment="Center"
						Visibility="{Binding Content.GlyphVisibility}" />
					<TextBlock Tag="{{LabelTag}}" Grid.Column="2" Text="{Binding Content.Label}" FontSize="{{x(folders.FontSize)}}"
						VerticalAlignment="Center" TextTrimming="CharacterEllipsis" />
					<StackPanel Grid.Column="3" Orientation="Horizontal" VerticalAlignment="Center" Spacing="4" Margin="4,0,0,0">
						<TextBlock Text="{Binding Content.InfoText}" FontSize="{{x(folders.FontSize - 1)}}" Opacity="0.6" VerticalAlignment="Center"
							Visibility="{Binding Content.InfoVisibility}" ToolTipService.ToolTip="{Binding Content.InfoTip}" />
						<TextBlock Text="{Binding Content.WorkerText}" FontSize="{{x(folders.FontSize - 1)}}" FontWeight="SemiBold"
							Opacity="0.75" VerticalAlignment="Center" Visibility="{Binding Content.WorkerVisibility}"
							ToolTipService.ToolTip="Workers (.wrk files) in this folder" />
						<TextBlock Text="&#x1F50D;" FontSize="{{x(folders.FontSize - 1)}}" Opacity="0.8" VerticalAlignment="Center"
							Visibility="{Binding Content.FilterVisibility}" ToolTipService.ToolTip="This folder is a filter" />
						<TextBlock Text="&#x1F516;" FontSize="{{x(folders.FontSize - 1)}}" Opacity="0.8" VerticalAlignment="Center"
							Visibility="{Binding Content.BookmarkVisibility}" ToolTipService.ToolTip="Bookmarked" />
						<Border Tag="{{AddTag}}" Background="Transparent" Padding="6,0,6,0"
							CornerRadius="3" VerticalAlignment="Stretch" Visibility="{Binding Content.AddVisibility}"
							ToolTipService.ToolTip="New subfolder, Ask AI, Undo">
							<TextBlock Text="+" FontSize="{{x(folders.FontSize + 2)}}" Opacity="0.65" VerticalAlignment="Center" />
						</Border>
					</StackPanel>
				</Grid>
			</DataTemplate>
			""";
	}
}
