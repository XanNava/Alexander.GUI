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

namespace Alexander.Gui.Panels.Explorer;

// What a folder-tree node shows: a heading ("Bookmarks", "This PC"), a
// placeholder, or a FolderEntry. The node's Content; public for {Binding}.
public class TreeEntry(string label) : INotifyPropertyChanged {
	private ImageSource? icon;

	public event PropertyChangedEventHandler? PropertyChanged;

	public string Label { get; } = label;

	// The shell icon, once it's loaded.
	public ImageSource? Icon {
		get => icon;
		set {
			if (icon != value) {
				icon = value;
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

	private readonly List<TreeViewNode> volumeRoots = [];
	private readonly List<TreeViewNode> bookmarkNodes = [];
	private TreeViewNode? homeNode;

	// The gear: which of the tree's top sections are shown.
	private const string ShowBookmarksKey = "showBookmarks";
	private const string ShowFiltersKey = "showFilters";
	private const string ShowHomeKey = "showHome";
	private const string ShowThisPcKey = "showThisPc";
	private const string ShowDriveKey = "showDrive";
	private const string FiltersGroupKey = "filtersGroup";

	// Filters shown straight at the top level (no "Filters" heading): their
	// nodes, and what they were made from.
	private readonly List<TreeViewNode> looseFilters = [];
	private string looseFiltersKey = "";

	private static PanelSetting Section(string key, string label, string description) {
		return new PanelSetting(key, label, "on", [
			new PanelSettingChoice("on", "Shown", description),
			new PanelSettingChoice("off", "Hidden", "Left out of the tree")
		]);
	}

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
	private readonly List<Control> controls = [];
	private readonly List<Button> runButtons = [];

	// Reused across rebuilds; its children are the visible filters.
	private readonly TreeViewNode filtersRoot = new() { Content = new TreeEntry("Filters"), IsExpanded = true };
	private bool filtersRootShown;
	private bool normalRootsShown;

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

	private static string ItemStyle(RowStyle folders) {
		var padding = PanelKit.Thickness(folders.RowPadding, new Thickness(2, 0, 4, 0));

		return $$"""
			<Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="TreeViewItem">
				<Setter Property="MinHeight" Value="{{PanelKit.Xaml(folders.RowHeight)}}" />
				<Setter Property="Padding" Value="{{PanelKit.Xaml(padding)}}" />
				<Setter Property="HorizontalContentAlignment" Value="Stretch" />
				<Setter Property="GlyphOpacity" Value="0" />
			</Style>
			""";
	}

	private MenuFlyout BuildViewMenu() {
		var menu = new MenuFlyout();

		void Toggle(string text, bool isChecked, Action<bool> changed) {
			var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = isChecked };
			item.Click += (_, _) => changed(item.IsChecked);
			menu.Items.Add(item);
		}

		void Add(string text, Action action, bool enabled = true) {
			var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
			item.Click += (_, _) => action();
			menu.Items.Add(item);
		}

		var hasFilters = saved.ActiveFilter || saved.Filters.Count > 0;

		Toggle("Show files", saved.ShowFiles, value => {
			saved.ShowFiles = value;
			Save();
			Rebuild();
		});

		menu.Items.Add(new MenuFlyoutSeparator());

		Toggle("Active folder filter", saved.ActiveFilter, value => {
			saved.ActiveFilter = value;
			saved.ActiveFilterVisible = true;
			FiltersChanged();
		});

		Toggle("Only show filtered folders", saved.FiltersOnly, value => {
			saved.FiltersOnly = value;
			Save();
			Rebuild();
		});

		Add("Add selected folder as filter", () => WithSelection(AddFilter), SelectedFolder is not null);

		Add("Show all filters", () => {
			saved.ActiveFilterVisible = true;
			saved.AlexanderDbHidden = false;
			saved.Filters.ForEach(filter => filter.Visible = true);
			FiltersChanged();
		});

		Add("Hide all filters", () => {
			saved.ActiveFilterVisible = false;
			saved.AlexanderDbHidden = true;
			saved.Filters.ForEach(filter => filter.Visible = false);
			FiltersChanged();
		});

		Add("Remove all filters", () => {
			saved.ActiveFilter = false;
			saved.Filters.Clear();
			FiltersChanged();
		}, hasFilters);

		menu.Items.Add(new MenuFlyoutSeparator());
		Add("Refresh", Rebuild);

		return menu;
	}

	// The Files panel (and anything else listening) follows the selection.
	// A command window already in that folder comes to the front (the one
	// showing stays, if it's one of them).
	private void OnSelected(FolderEntry entry) {
		trace?.Log($"OnSelected '{entry.Path}'");
		pathBox.Text = entry.Path;
		Host.Shared.Post(SharedKeys.ExplorerFolder, entry.Folder);
		status.Text = "";
		ShowTerminalFor(entry.Folder);
	}

	private void ShowTerminalFor(string folder) {
		static string Normal(string path) {
			try {
				return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			}
			catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
				return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			}
		}

		var wanted = Normal(folder);
		var matches = Host.CommandWindows
			.Where(window => window.Folder is { Length: > 0 } open && string.Equals(Normal(open), wanted, StringComparison.OrdinalIgnoreCase))
			.ToList();

		if (matches.Count == 0 || matches.Any(window => window.Id == Host.ActiveCommandWindowId)) {
			return;
		}

		Host.ActivateCommandWindow(matches[0].Id);
	}

	// --- filters -----------------------------------------------------------

	// --- the storage device at the top --------------------------------------------------

	private sealed record DriveChoice(string? Path, string Label) {
		public override string ToString() => Label;
	}

	private bool fillingDrives;

	// The gear's Show drive picture: the drop-down and the drawing go away (the drive picked stays).
	private void ShowDriveSection() {
		if (OptionalPart<StackPanel>("DriveSection") is { } section) {
			section.Visibility = ShowDrive ? Visibility.Visible : Visibility.Collapsed;
		}
	}

	private void SetUpDrives() {
		if (OptionalPart<ComboBox>("DriveBox") is not { } box) {
			return;
		}

		fillingDrives = true;
		var choices = new List<DriveChoice> { new(null, "All drives") };
		choices.AddRange(FindVolumes().Select(volume => new DriveChoice(volume.Path, volume.Label == volume.Path ? volume.Path : $"{volume.Label}  ({volume.Path})")));
		box.ItemsSource = choices;
		box.SelectedItem = choices.FirstOrDefault(choice => choice.Path is not null && saved.Drive is { } kept && SamePath(choice.Path, kept)) ?? choices[0];
		fillingDrives = false;

		box.SelectionChanged += (_, _) => {
			if (fillingDrives || box.SelectedItem is not DriveChoice choice) {
				return;
			}

			saved.Drive = choice.Path;
			Save();
			ShowDriveArt();
			Rebuild();
		};

		ShowDriveArt();
	}

	private static string Size(long bytes) {
		var units = new[] { "B", "KB", "MB", "GB", "TB", "PB" };
		var value = (double)bytes;
		var unit = 0;

		while (value >= 1024 && unit < units.Length - 1) {
			value /= 1024;
			unit++;
		}

		return unit < 3 ? $"{value:N0} {units[unit]}" : $"{value:N1} {units[unit]}";
	}

	// The drive as ASCII art: a box that fills from the bottom with what's used
	// (green, then amber, then red as it fills), the empty part dim, and what the
	// numbers say beneath. "All drives" adds the fixed ones up.
	private void ShowDriveArt() {
		if (OptionalPart<TextBlock>("DriveArt") is not { } art) {
			return;
		}

		long total = 0;
		long free = 0;
		var chosen = saved.Drive;
		var name = chosen ?? "All drives";

		foreach (var volume in FindVolumes()) {
			if (chosen is not null && !SamePath(volume.Path, chosen)) {
				continue;
			}

			try {
				var drive = new DriveInfo(volume.Path);

				if (drive.IsReady && (chosen is not null || drive.DriveType == DriveType.Fixed)) {
					total += drive.TotalSize;
					free += drive.AvailableFreeSpace;
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
			}
		}

		var theme = Host.Theme;
		art.Inlines.Clear();

		if (total <= 0) {
			art.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = $"{name}: no size to show", Foreground = theme.Muted });
			return;
		}

		var used = total - free;
		var share = (double)used / total;
		var fill = share < 0.6 ? theme.Success : share < 0.85 ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xA2, 0x3C)) : theme.Danger;

		const int width = 24;
		const int rows = 6;
		var cells = (int)Math.Round(share * width * rows);

		if (used > 0 && cells == 0) {
			cells = 1;
		}

		void Line(string text, Microsoft.UI.Xaml.Media.Brush brush) {
			art.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = text, Foreground = brush });
		}

		var end = Environment.NewLine;

		// A cylinder: a rounded lid with the drive's name on it, the body filling
		// from the bottom, and a curved base.
		var inner = width + 4;
		var title = name.Length > inner ? name[..inner] : name;
		var left = (inner + 2 - title.Length) / 2;

		Line("  ." + new string('-', inner) + "." + end, theme.Muted);
		Line(" (" + new string(' ', left) + title + new string(' ', inner + 2 - left - title.Length) + ")" + end, theme.Muted);
		Line("  '" + new string('-', inner) + "'" + end, theme.Muted);

		for (var row = 0; row < rows; row++) {
			var fromBottom = rows - 1 - row;
			var filled = Math.Clamp(cells - fromBottom * width, 0, width);
			Line("  |  ", theme.Muted);
			Line(new string('█', filled), fill);
			Line(new string('░', width - filled), theme.Muted);
			Line("  |" + end, theme.Muted);
		}

		Line("  '." + new string('_', inner - 2) + ".'" + end, theme.Muted);
		Line($"  {name}  ", theme.Text);
		Line($"{Size(used)} used of {Size(total)}  ({share:P0}), {Size(free)} free", fill);
	}

	// ▾ shown / ▸ folded, and the filters under the header with it.
	private void ShowFilterFold() {
		if (OptionalPart<ScrollViewer>("FilterScroll") is { } scroll) {
			scroll.Visibility = saved.FiltersFolded ? Visibility.Collapsed : Visibility.Visible;
		}

		if (OptionalPart<Button>("FilterFold") is { } fold) {
			fold.Content = saved.FiltersFolded ? "▸" : "▾";
		}
	}

	private void RenderFilterRows() {
		ShowFilterFold();
		filterRows.Children.Clear();

		// The filters side by side, each as wide as its name, wrapping like a
		// strip of tabs.
		var chips = new WrapPanel { HorizontalSpacing = 4, VerticalSpacing = 3 };

		// Alexander DB: the application's own state as a database - always one of the filters (no ✕);
		// unticked, it is left out of the tree.
		chips.Children.Add(FilterRow(
			"Alexander DB",
			"The application's own state as a database: its panels (a database for each), settings and keys. Rebuilt from the app whenever it is opened.",
			!saved.AlexanderDbHidden,
			visible => {
				saved.AlexanderDbHidden = !visible;
				Save();
				RefreshMarks();
				SyncFiltersAsync().Forget(Host, "Updating filters");
			},
			null));

		// This PC: there (no ✕) unless the gear's Show this PC is hidden; unticked, the drives are
		// left out of the tree.
		if (Setting(ShowThisPcKey) != "off") {
			chips.Children.Add(FilterRow(
				OperatingSystem.IsWindows() ? "This PC" : "Computer",
				"The drives (the computer's volumes). The gear's Show this PC hides them too.",
				!saved.ThisPcHidden,
				visible => {
					saved.ThisPcHidden = !visible;
					Save();
					Rebuild();
				},
				null));
		}

		if (saved.ActiveFilter) {
			var label = activeFolder is null ? "Active folder (no command window)" : $"Active: {PanelKit.DisplayName(activeFolder)}";

			chips.Children.Add(FilterRow(
				label,
				activeFolder ?? "Follows the Send-to window's current folder",
				saved.ActiveFilterVisible,
				visible => {
					saved.ActiveFilterVisible = visible;
					Save();
					SyncFiltersAsync().Forget(Host, "Updating filters");
				},
				() => {
					saved.ActiveFilter = false;
					FiltersChanged();
				}));
		}

		foreach (var filter in saved.Filters) {
			chips.Children.Add(FilterRow(
				FilterLabel(filter.Path),
				filter.Path,
				filter.Visible,
				visible => {
					filter.Visible = visible;
					Save();
					SyncFiltersAsync().Forget(Host, "Updating filters");
				},
				() => {
					saved.Filters.Remove(filter);
					FiltersChanged();
				}));
		}

		if (chips.Children.Count > 0) {
			filterRows.Children.Add(chips);
		} else {
			filterRows.Children.Add(new TextBlock {
				Text = "None - right-click a folder › Add as filter, or View › Active folder filter.",
				Foreground = Host.Theme.Muted,
				TextWrapping = TextWrapping.Wrap,
				FontSize = style.SmallFontSize
			});
		}
	}

	private FrameworkElement FilterRow(string label, string tooltip, bool visible, Action<bool> toggled, Action? removed) {
		var check = new CheckBox {
			IsChecked = visible,
			MinWidth = 0,
			MinHeight = style.ControlHeight,
			FontSize = style.FontSize,
			Padding = new Thickness(4, 0, 0, 0),
			VerticalAlignment = VerticalAlignment.Center,
			Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 }
		};

		ToolTipService.SetToolTip(check, $"{tooltip}\nTick to show in the tree, untick to hide");
		check.Checked += (_, _) => toggled(true);
		check.Unchecked += (_, _) => toggled(false);

		var remove = new Button {
			Content = "✕",
			FontSize = 10,
			Padding = new Thickness(6, 2, 6, 2),
			MinWidth = 0,
			MinHeight = 0,
			Background = Host.Theme.Transparent,
			BorderThickness = new Thickness(0),
			VerticalAlignment = VerticalAlignment.Center
		};

		ToolTipService.SetToolTip(remove, "Remove filter");
		remove.Click += (_, _) => removed?.Invoke();

		// A chip: the tick and name, the ✕ straight after - no wider than that.
		var chip = new StackPanel { Orientation = Orientation.Horizontal };
		chip.Children.Add(check);

		if (removed is not null) {
			chip.Children.Add(remove);
		} else {
			chip.Padding = new Thickness(0, 0, 6, 0);
		}

		return new Border {
			Child = chip,
			CornerRadius = new CornerRadius(4),
			BorderThickness = new Thickness(1),
			BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x50, 0x80, 0x80, 0x80)),
			Padding = new Thickness(5, 0, 0, 0)
		};
	}

	private void AddFilter(string folder) {
		// The Alexander database is always one: adding it shows it again.
		if (IsAlexanderFile(folder)) {
			saved.AlexanderDbHidden = false;
			FiltersChanged();
			return;
		}

		if (saved.Filters.FirstOrDefault(filter => SamePath(filter.Path, folder)) is { } existing) {
			existing.Visible = true;
		} else {
			saved.Filters.Add(new FolderFilter { Path = folder });
		}

		FiltersChanged();
	}

	private void RemoveFilter(string folder) {
		if (IsAlexanderFile(folder)) {
			saved.AlexanderDbHidden = true;
		}

		saved.Filters.RemoveAll(filter => SamePath(filter.Path, folder));
		FiltersChanged();
	}

	private void FiltersChanged() {
		Save();
		RefreshMarks();
		RenderFilterRows();
		SyncFiltersAsync().Forget(Host, "Updating filters");
	}

	// The filters to show in the tree, active folder first, without duplicates.
	private List<(string Path, string Label)> VisibleFilters() {
		var shown = new List<(string Path, string Label)>();

		// The application's own database is always one of the filters (its chip can be unticked).
		if (!saved.AlexanderDbHidden) {
			shown.Add((AlexanderStateDb.AlexanderFile, "Alexander"));
		}

		if (saved.ActiveFilter && saved.ActiveFilterVisible && activeFolder is { } active) {
			shown.Add((active, $"Active · {PanelKit.DisplayName(active)}"));
		}

		foreach (var filter in saved.Filters.Where(filter => filter.Visible)) {
			if (!shown.Any(existing => SamePath(existing.Path, filter.Path))) {
				shown.Add((filter.Path, FilterLabel(filter.Path)));
			}
		}

		return shown;
	}

	// Brings the "Filters" root in line with the filter list, keeping the
	// nodes (and their expansion) of filters that didn't change. A change
	// that adds or removes whole roots rebuilds the tree.
	private async Task SyncFiltersAsync() {
		var version = ++filtersVersion;
		var rootsAtStart = rootsVersion;
		var wanted = VisibleFilters();
		var existing = await Task.Run(() => wanted.Where(filter => FilterExists(filter.Path)).ToList());

		if (disposed || version != filtersVersion || rootsAtStart != rootsVersion) {
			return;
		}

		var showFilters = existing.Count > 0 && ShowFilters;
		var showNormal = !FiltersOnlyApply(existing);

		// The other roots come or go ("Only show filtered folders"): the whole tree.
		if (showNormal != normalRootsShown) {
			await RebuildAndRevealAsync(SelectedPath ?? RememberedFolder);
			return;
		}

		// No heading: the filters are roots themselves, so a change in them
		// means the roots are made again.
		if (!GroupFilters) {
			if (LooseKey(existing) != looseFiltersKey) {
				await RebuildAndRevealAsync(SelectedPath ?? RememberedFolder);
			}

			return;
		}

		FillFiltersRoot(existing, reuse: true);
		RefreshMarks();

		// The first filter shown, or the last one hidden: only the "Filters"
		// root comes or goes - the rest of the tree stays as it is.
		if (showFilters != filtersRootShown) {
			if (showFilters && !tree.RootNodes.Contains(filtersRoot)) {
				tree.RootNodes.Insert(0, filtersRoot);
				filtersRoot.IsExpanded = true;
			} else if (!showFilters) {
				tree.RootNodes.Remove(filtersRoot);
			}

			filtersRootShown = showFilters;
		}
	}

	private static string LooseKey(List<(string Path, string Label)> filters) {
		return string.Join("|", filters.Select(filter => filter.Path + "?" + filter.Label));
	}

	// reuse: change the root in place - a filter ticked off leaves, one ticked
	// on comes in at its place, and every other one stays where it is, open
	// or folded as it was (emptying the root and filling it again folded
	// them, and the root itself).
	private void FillFiltersRoot(List<(string Path, string Label)> filters, bool reuse) {
		if (!reuse) {
			filtersRoot.Children.Clear();

			foreach (var (path, label) in filters) {
				filtersRoot.Children.Add(CreateNode(path, label));
			}

			return;
		}

		static string? KeyOf(TreeViewNode node) => node.Content switch {
			FolderEntry entry => entry.Path + "\n" + entry.Label,
			DbEntry { IsDatabase: true } database => database.File + "\n" + database.Label,
			_ => null
		};

		var open = filtersRoot.IsExpanded;
		var wanted = filters.Select(filter => filter.Path + "\n" + filter.Label).ToList();

		for (var index = filtersRoot.Children.Count - 1; index >= 0; index--) {
			if (KeyOf(filtersRoot.Children[index]) is not { } key || !wanted.Contains(key)) {
				filtersRoot.Children.RemoveAt(index);
			}
		}

		for (var index = 0; index < filters.Count; index++) {
			if (index < filtersRoot.Children.Count && KeyOf(filtersRoot.Children[index]) == wanted[index]) {
				continue;
			}

			// Further down (the order changed): moved up; else it's new.
			var later = -1;

			for (var at = index + 1; at < filtersRoot.Children.Count && later < 0; at++) {
				if (KeyOf(filtersRoot.Children[at]) == wanted[index]) {
					later = at;
				}
			}

			if (later >= 0) {
				var node = filtersRoot.Children[later];
				filtersRoot.Children.RemoveAt(later);
				filtersRoot.Children.Insert(index, node);
			} else {
				filtersRoot.Children.Insert(index, CreateNode(filters[index].Path, filters[index].Label));
			}
		}

		// Duplicates of a kept one, left over past the end.
		while (filtersRoot.Children.Count > filters.Count) {
			filtersRoot.Children.RemoveAt(filtersRoot.Children.Count - 1);
		}

		if (filtersRoot.IsExpanded != open) {
			filtersRoot.IsExpanded = open;
		}
	}

	// --- active folder -------------------------------------------------------

	private void OnCommandWindowsChanged() {
		RefreshTargets();
		UpdateActiveFolder();
	}

	private string? CurrentActiveFolder() {
		var id = SelectedTarget ?? Host.ActiveCommandWindowId;
		return id is null ? null : Host.CommandWindows.FirstOrDefault(window => window.Id == id)?.Folder;
	}

	// Called often (every title change); only a real folder change counts.
	private void UpdateActiveFolder() {
		var current = CurrentActiveFolder();

		if (current == activeFolder || (current is not null && activeFolder is not null && SamePath(current, activeFolder))) {
			return;
		}

		activeFolder = current;
		trace?.Log($"Active folder is now '{current}' (active filter {saved.ActiveFilter})");

		if (saved.ActiveFilter) {
			RenderFilterRows();
			SyncFiltersAsync().Forget(Host, "Updating filters");
		}
	}

	// --- tree ------------------------------------------------------------

	private void Rebuild() {
		RebuildAndRevealAsync(SelectedPath ?? RememberedFolder).Forget(Host, "Reloading folders");
	}

	private async Task RebuildAndRevealAsync(string? path, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") {
		trace?.Log($"RebuildAndReveal from {caller} (every folder folds), reveal '{path}'");
		await BuildRootsAsync();

		if (path is not null && !disposed) {
			await RevealAsync(path, quiet: true);
		}
	}

	private async Task BuildRootsAsync() {
		var version = ++rootsVersion;
		filtersVersion++;
		icons?.Cancel();
		icons = null;

		var bookmarks = saved.Bookmarks.ToList();
		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		var wanted = VisibleFilters();

		// Volume labels and readiness can each take seconds to answer.
		var (existingBookmarks, volumes, existingFilters) = await Task.Run(() => (
			bookmarks.Where(Directory.Exists).ToList(),
			FindVolumes(),
			wanted.Where(filter => FilterExists(filter.Path)).ToList()));

		// A newer rebuild started while this one was waiting, or it closed.
		if (disposed || version != rootsVersion) {
			return;
		}

		tree.RootNodes.Clear();
		volumeRoots.Clear();

		looseFilters.Clear();
		looseFiltersKey = "";
		filtersRootShown = existingFilters.Count > 0 && ShowFilters;
		normalRootsShown = !FiltersOnlyApply(existingFilters);

		if (filtersRootShown && GroupFilters) {
			FillFiltersRoot(existingFilters, reuse: false);
			tree.RootNodes.Add(filtersRoot);
		} else if (filtersRootShown) {
			looseFiltersKey = LooseKey(existingFilters);

			foreach (var (path, label) in existingFilters) {
				var node = CreateNode(path, label);
				looseFilters.Add(node);
				tree.RootNodes.Add(node);
			}
		}

		if (!normalRootsShown) {
			return;
		}

		bookmarkNodes.Clear();
		homeNode = null;

		if (ShowBookmarks) {
			var bookmarkRoot = new TreeViewNode { Content = new TreeEntry("Bookmarks"), IsExpanded = true };

			foreach (var bookmark in existingBookmarks) {
				var bookmarkNode = CreateNode(bookmark, bookmark);
				bookmarkNodes.Add(bookmarkNode);
				bookmarkRoot.Children.Add(bookmarkNode);
			}

			if (bookmarkRoot.Children.Count == 0) {
				bookmarkRoot.Children.Add(new TreeViewNode { Content = new TreeEntry("(right-click a folder to bookmark it)") });
			}

			tree.RootNodes.Add(bookmarkRoot);
		}

		if (ShowHome) {
			homeNode = CreateNode(home, "Home");
			tree.RootNodes.Add(homeNode);
		}

		if (!ShowThisPc) {
			return;
		}

		var computer = new TreeViewNode { Content = new TreeEntry(OperatingSystem.IsWindows() ? "This PC" : "Computer"), IsExpanded = true };

		// The drive picked at the top (or all of them).
		var shownVolumes = saved.Drive is { } picked && volumes.Any(volume => SamePath(volume.Path, picked)) ? volumes.Where(volume => SamePath(volume.Path, picked)).ToList() : volumes;

		foreach (var (volumePath, label) in shownVolumes) {
			var node = CreateNode(volumePath, label);
			volumeRoots.Add(node);
			computer.Children.Add(node);
		}

		tree.RootNodes.Add(computer);
	}

	// Drives on Windows; "/" plus real mounted volumes elsewhere (skipping
	// /proc, /sys and the other pseudo filesystems DriveInfo also reports).
	private static List<(string Path, string Label)> FindVolumes() {
		var found = new List<(string Path, string Label)>();

		if (!OperatingSystem.IsWindows()) {
			found.Add(("/", "/"));
		}

		foreach (var drive in DriveInfo.GetDrives()) {
			try {
				if (!drive.IsReady) {
					continue;
				}

				var path = drive.RootDirectory.FullName;

				if (OperatingSystem.IsWindows()) {
					var name = drive.Name.TrimEnd('\\');
					found.Add((path, string.IsNullOrEmpty(drive.VolumeLabel) ? name : $"{name}  {drive.VolumeLabel}"));
					continue;
				}

				var isVolume = path.StartsWith("/Volumes/", StringComparison.Ordinal)
					|| path.StartsWith("/media/", StringComparison.Ordinal)
					|| path.StartsWith("/mnt/", StringComparison.Ordinal)
					|| path.StartsWith("/run/media/", StringComparison.Ordinal);

				if (isVolume && drive.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network or DriveType.CDRom) {
					found.Add((path, Path.GetFileName(path.TrimEnd('/'))));
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// Went away while we asked.
			}
		}

		return found;
	}

	// pending: what the row still has to draw (its icon, its worker count) - given by a folder being opened, which
	// holds its rows back until they are drawn (see LoadAsync). Rows made any other way are drawn as they come.
	private TreeViewNode CreateNode(string path, string? label = null, List<PendingPart>? pending = null) {
		// A database file (a filter can be one) is a row of its own kind.
		if (IsDbPath(path)) {
			return CreateDbNode(path, label);
		}

		var entry = new FolderEntry(path, label ?? PanelKit.DisplayName(path));
		RequestIcon(entry, pending);
		UpdateMarks(entry);

		var counting = CountWorkersAsync(entry);
		counting.Forget(Host, "Counting workers");
		pending?.Add(new PendingPart(null, counting));

		return new TreeViewNode { Content = entry, HasUnrealizedChildren = true };
	}

	// Bookmark and filter marks of one row, from the saved lists.
	private void UpdateMarks(FolderEntry entry) {
		entry.IsBookmarked = saved.Bookmarks.Any(bookmark => SamePath(bookmark, entry.Path));
		entry.HasFilter = saved.Filters.Any(filter => SamePath(filter.Path, entry.Path))
			|| (saved.ActiveFilter && activeFolder is not null && SamePath(activeFolder, entry.Path));
	}

	// Every row already in the tree (after filters were added or removed).
	private void RefreshMarks() {
		void Walk(IList<TreeViewNode> nodes) {
			foreach (var node in nodes) {
				if (node.Content is FolderEntry { IsFile: false } entry) {
					UpdateMarks(entry);
				} else if (node.Content is DbEntry { IsDatabase: true } database) {
					UpdateDbMark(database);
				}

				Walk(node.Children);
			}
		}

		Walk(tree.RootNodes);
	}

	// At most two folders read at a time, so a big listing doesn't hammer a disk.
	private readonly SemaphoreSlim workerCounting = new(2);

	// The .wrk files in the folder itself (not below it), off the UI thread.
	private async Task CountWorkersAsync(FolderEntry entry) {
		await workerCounting.WaitAsync();

		try {
			if (disposed) {
				return;
			}

			var count = await Task.Run(() => {
				try {
					return Directory.EnumerateFiles(entry.Path, "*.wrk").Count();
				}
				catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or System.Security.SecurityException) {
					return 0;
				}
			});

			if (!disposed) {
				entry.WorkerCount = count;
			}
		}
		finally {
			workerCounting.Release();
		}
	}

	private TreeViewNode CreateFileNode(string path, List<PendingPart>? pending = null) {
		var entry = new FolderEntry(path, Path.GetFileName(path), isFile: true);
		RequestIcon(entry, pending);
		return new TreeViewNode { Content = entry };
	}

	// Loads in the background; a rebuild drops what's still pending. With pending, the icon is also listed there
	// until it has arrived (one already known arrives at once, so it isn't listed at all).
	private void RequestIcon(FolderEntry entry, List<PendingPart>? pending = null) {
		var folders = style.Folders;

		if (!folders.ShowIcons || !Host.IconsSupported) {
			return;
		}

		// Pixels for the screen it's on, so icons stay sharp when scaled.
		var size = (int)Math.Round(folders.IconSize * (View.XamlRoot?.RasterizationScale ?? 1));
		icons ??= new CancellationTokenSource();

		var arrived = pending is null ? null : new TaskCompletionSource();

		Host.RequestIcon(entry.Path, !entry.IsFile, size, icons.Token, image => {
			entry.Icon = image;
			arrived?.TrySetResult();
		});

		// An icon that didn't come in time last time (the shell had none to give: it never says so) isn't waited for again.
		if (arrived is { Task.IsCompleted: false } && !iconsNotWaitedFor.Contains(entry.Path)) {
			pending!.Add(new PendingPart(entry.Path, arrived.Task));
		}
	}

	// --- opening a folder: its rows are drawn before they show --------------------------------------
	// A folder's rows used to go into the tree as they were made, and what each draws came after: the icons
	// (asked of the shell one at a time), the W count of workers, the arrow. The rows showed bare and filled in
	// one by one. Now LoadAsync makes the rows off to the side, waits for the first screenful to have its icon
	// and its count (RowsWait at most - a slow disk or a sleeping drive must not hold the folder shut), and
	// only then puts them into the tree, where they show complete.

	// One thing a row has still to draw. IconPath: the icon of that path (null for a count).
	private sealed record PendingPart(string? IconPath, Task Task);

	// Rows past these aren't waited for (they are below the fold, and a folder of thousands would take forever);
	// they ask for their icons as before, behind the first ones.
	private const int RowsWaitedFor = 60;
	private static readonly TimeSpan RowsWait = TimeSpan.FromMilliseconds(800);

	// Paths whose icon never arrived in time: the shell has none for them, or it was slow. Not waited for again.
	private readonly HashSet<string> iconsNotWaitedFor = new(StringComparer.OrdinalIgnoreCase);

	private async Task WaitForRowsAsync(List<PendingPart> pending) {
		if (pending.All(part => part.Task.IsCompleted)) {
			return;
		}

		static async Task Settled(Task task) {
			try {
				await task;
			}
			catch (Exception) {
				// A count that failed is told to the panel by its own Forget; here it only stops being waited for.
			}
		}

		var all = Task.WhenAll(pending.Select(part => Settled(part.Task)));
		var giveUp = Task.Delay(RowsWait, icons?.Token ?? CancellationToken.None);

		// Done - or a rebuild dropped the icons being asked for (nobody is late, the rows are gone).
		if (await Task.WhenAny(all, giveUp) == all || giveUp.IsCanceled) {
			return;
		}

		foreach (var part in pending.Where(part => part.IconPath is not null && !part.Task.IsCompleted)) {
			iconsNotWaitedFor.Add(part.IconPath!);
		}
	}

	// The folder last clicked without Shift: where a Shift+click's range starts.
	private TreeViewNode? lastPicked;

	private HashSet<TreeViewNode> pickedBefore = [];
	private HashSet<TreeViewNode> pickedNow = [];
	private long pickChangedAt;

	private static bool KeyIsDown(Windows.System.VirtualKey key) {
		return Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
	}

	// The nodes as they show, top to bottom: a folder's children only while it's open.
	private static IEnumerable<TreeViewNode> VisibleNodes(IEnumerable<TreeViewNode> nodes) {
		foreach (var node in nodes) {
			yield return node;

			if (node.IsExpanded) {
				foreach (var child in VisibleNodes(node.Children)) {
					yield return child;
				}
			}
		}
	}

	// Ctrl+click: pick / unpick that folder. Shift+click: pick the visible folders
	// from the last one clicked to this one. Either turns picking several on (the
	// ☑ at the front), keeping the folder that was selected.
	private void PickWithModifier(TreeViewNode clicked, bool ctrl, bool shift) {
		var alreadyPicking = selecting;
		var anchor = lastPicked;

		// Was it picked before this click? (The tree may have toggled it a moment ago.)
		var toggledByTree = Environment.TickCount64 - pickChangedAt < 400 && pickedBefore.Contains(clicked) != pickedNow.Contains(clicked);
		var wasPicked = toggledByTree ? pickedBefore.Contains(clicked) : tree.SelectedNodes.Contains(clicked);

		if (!alreadyPicking) {
			SetSelecting(true);
			tree.SelectedNodes.Clear();

			// The plain click already made the clicked one the selection: the one
			// before it is what stays picked.
			if (anchor is not null && !ReferenceEquals(anchor, clicked) && anchor.Content is FolderEntry) {
				tree.SelectedNodes.Add(anchor);
			}
		}

		if (shift) {
			var visible = VisibleNodes(tree.RootNodes).Where(node => node.Content is FolderEntry).ToList();
			var from = anchor is null ? -1 : visible.IndexOf(anchor);
			var to = visible.IndexOf(clicked);

			if (to >= 0) {
				var first = from < 0 ? to : Math.Min(from, to);
				var last = from < 0 ? to : Math.Max(from, to);
				tree.SelectedNodes.Clear();

				for (var index = first; index <= last; index++) {
					tree.SelectedNodes.Add(visible[index]);
				}
			}
		} else {
			lastPicked = clicked;

			// Ctrl+click: not picked before - it's added to the picked ones; picked
			// before - it's let go. Set outright, whatever the tree did itself.
			var picked = tree.SelectedNodes.Contains(clicked);

			if (alreadyPicking ? wasPicked : tree.SelectedNodes.Contains(clicked)) {
				if (picked) {
					tree.SelectedNodes.Remove(clicked);
				}
			} else if (!picked) {
				tree.SelectedNodes.Add(clicked);
			}
		}

		UpdateSelectionState();
	}

	// A click opens a folder: read its subfolders first (a folder not read yet
	// fills in after the click, which left it closed - it took a second click),
	// then open it.
	private async Task ExpandWhenLoadedAsync(TreeViewNode node, FolderEntry entry) {
		trace?.Log($"ExpandWhenLoaded start '{entry.Path}'");
		await EnsureLoadedAsync(node, entry);

		if (!disposed) {
			node.IsExpanded = true;
			trace?.Log($"ExpandWhenLoaded done '{entry.Path}' (expanded {node.IsExpanded})");
		}
	}

	private Task EnsureLoadedAsync(TreeViewNode node, FolderEntry entry) {
		return entry.Loading ??= LoadAsync(node, entry);
	}

	// The folder was opened before its rows were read: they fill in, which folds it - opened again.
	private async Task OpenOnceLoadedAsync(TreeViewNode node, Task load) {
		await load;

		if (!disposed && !node.IsExpanded) {
			node.IsExpanded = true;
		}
	}

	// --- the arrow in front of each row ----------------------------------------------------------
	// The tree's own arrow opened a folder whose rows weren't read yet, which then folded again as they
	// came in: two clicks. Each row now draws its own arrow (TreeEntry.ArrowGlyph, two glyphs that swap
	// with the node's state) and the tree's is hidden, so the arrow is part of the row and a click on it
	// is a click on the folder - the same path as its icon and name (ItemInvoked: pick it, open or fold it).

	private bool arrowsQueued;

	// At most one pass per turn of the UI thread, however many layouts and events ask.
	private void QueueArrows() {
		if (arrowsQueued || disposed) {
			return;
		}

		arrowsQueued = true;

		View.DispatcherQueue.TryEnqueue(() => {
			arrowsQueued = false;

			if (!disposed) {
				RefreshArrows();
			}
		});
	}

	// Each shown row's arrow from its node (open? anything to open?), and the tree's own arrows hidden.
	private void RefreshArrows() {
		foreach (var node in VisibleNodes(tree.RootNodes)) {
			if (node.Content is TreeEntry entry) {
				entry.IsOpen = node.IsExpanded;
				entry.CanOpen = node.HasChildren || node.HasUnrealizedChildren;
			}
		}

		HideBuiltInArrows(tree);
		ApplyCutLook();
	}

	// A cut folder shows it: its name in amber and its icon faded (as Explorer fades a cut file), until it is
	// pasted or the cut is dropped. What is cut is shared by every Storage panel (ClipboardKey). Only the
	// rows that are shown, and only when their look differs: rows made later are found on the next pass.
	private static readonly Brush CutBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xA5, 0x3B));

	private const double CutIconOpacity = 0.45;

	private void ApplyCutLook() {
		var cut = ReadClipboard() is { Cut: true } held ? held.Paths.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;

		void Walk(DependencyObject parent) {
			for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++) {
				var child = VisualTreeHelper.GetChild(parent, index);

				if (child is TreeViewItem item) {
					var isCut = cut is not null && tree.NodeFromContainer(item)?.Content is FolderEntry entry && cut.Contains(entry.Path);

					if (FindTagged(item, LabelTag) is TextBlock label) {
						if (isCut && !ReferenceEquals(label.Foreground, CutBrush)) {
							label.Foreground = CutBrush;
						} else if (!isCut && ReferenceEquals(label.Foreground, CutBrush)) {
							label.ClearValue(TextBlock.ForegroundProperty);
						}
					}

					if (FindTagged(item, IconTag) is { } icon && icon.Opacity != (isCut ? CutIconOpacity : 1)) {
						icon.Opacity = isCut ? CutIconOpacity : 1;
					}

					continue;
				}

				Walk(child);
			}
		}

		Walk(tree);
	}

	private static FrameworkElement? FindTagged(DependencyObject parent, string tag) {
		for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++) {
			var child = VisualTreeHelper.GetChild(parent, index);

			if (child is FrameworkElement element && Equals(element.Tag, tag)) {
				return element;
			}

			if (FindTagged(child, tag) is { } inside) {
				return inside;
			}
		}

		return null;
	}

	private const string BuiltInArrowName = "ExpandCollapseChevron";

	// The tree's arrow of every row there is now: no room, nothing to click, nothing to see (GlyphOpacity
	// in the row style is the same for what's drawn). Rows made later are found on the next pass.
	private static void HideBuiltInArrows(DependencyObject parent) {
		var count = VisualTreeHelper.GetChildrenCount(parent);

		for (var index = 0; index < count; index++) {
			var child = VisualTreeHelper.GetChild(parent, index);

			if (child is TreeViewItem item) {
				if (BuiltInArrowOf(item) is { } arrow && (arrow.IsHitTestVisible || arrow.Width != 0 || arrow.Opacity != 0 || arrow.Visibility != Visibility.Collapsed)) {
					arrow.IsHitTestVisible = false;
					arrow.MinWidth = 0;
					arrow.Width = 0;
					arrow.Opacity = 0;
					arrow.Visibility = Visibility.Collapsed;
				}

				continue;
			}

			HideBuiltInArrows(child);
		}
	}

	// Every row there is now is told its look again: Selected for the selected one, Normal for the
	// rest, and Enabled for the templates that keep that apart from the rest. The pointer does the
	// same on its first visit to a row - this is that visit, for rows that were made while the panel
	// was disabled and would stay dim until it came.
	private void RefreshRowLooks() {
		if (disposed || Host.Input.IsBlocked) {
			return;
		}

		void Walk(DependencyObject parent) {
			for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++) {
				var child = VisualTreeHelper.GetChild(parent, index);

				if (child is TreeViewItem item) {
					var before = FormatStates(item);
					VisualStateManager.GoToState(item, item.IsSelected ? "Selected" : "Normal", false);
					VisualStateManager.GoToState(item, "Enabled", false);
					trace?.Log($"Row '{(tree.NodeFromContainer(item)?.Content)}' enabled={item.IsEnabled} states {before} -> {FormatStates(item)}");
					continue;
				}

				Walk(child);
			}
		}

		Walk(tree);
	}

	// Each state group of a row's template, and the state it is in (the trace shows these).
	private static Dictionary<string, string?> StatesOf(TreeViewItem item) {
		var states = new Dictionary<string, string?>();

		if (VisualTreeHelper.GetChildrenCount(item) > 0 && VisualTreeHelper.GetChild(item, 0) is FrameworkElement templateRoot) {
			foreach (var group in VisualStateManager.GetVisualStateGroups(templateRoot)) {
				states[group.Name] = group.CurrentState?.Name;
			}
		}

		return states;
	}

	private static string FormatStates(TreeViewItem item) {
		return string.Join(", ", StatesOf(item).Select(pair => $"{pair.Key}={pair.Value ?? "-"}"));
	}

	// The arrow the row draws itself (the template's, marked with ArrowTag).
	private static FrameworkElement? RowArrowOf(DependencyObject parent) {
		var count = VisualTreeHelper.GetChildrenCount(parent);

		for (var index = 0; index < count; index++) {
			var child = VisualTreeHelper.GetChild(parent, index);

			if (child is FrameworkElement { Tag: ArrowTag } own) {
				return own;
			}

			if (RowArrowOf(child) is { } inside) {
				return inside;
			}
		}

		return null;
	}

	private static FrameworkElement? BuiltInArrowOf(DependencyObject parent) {
		var count = VisualTreeHelper.GetChildrenCount(parent);

		for (var index = 0; index < count; index++) {
			var child = VisualTreeHelper.GetChild(parent, index);

			if (child is FrameworkElement { Name: BuiltInArrowName } arrow) {
				return arrow;
			}

			if (BuiltInArrowOf(child) is { } inside) {
				return inside;
			}
		}

		return null;
	}

	private async Task LoadAsync(TreeViewNode node, FolderEntry entry) {
		var showHidden = settings.ShowHiddenFolders;
		var showFiles = saved.ShowFiles;

		var (folders, files, databases, failed) = await Task.Run(() => {
			try {
				var directory = new DirectoryInfo(entry.Path);
				var options = ListOptions(showHidden);

				var folderList = directory
					.EnumerateDirectories("*", options)
					.OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
					.Select(folder => folder.FullName)
					.ToList();

				// Whether each subfolder has anything to expand into, so
				// empty ones get no arrow. Within a time budget, so a big
				// or slow (network) folder still opens at once; the rest
				// are checked in the background below.
				var budget = System.Diagnostics.Stopwatch.StartNew();
				var peeked = folderList
					.Select(folder => budget.ElapsedMilliseconds < 150 ? HasEntries(folder, showHidden, showFiles) : (bool?)null)
					.ToList();

				// One past the cap, to know whether to say there are more.
				var fileList = showFiles
					? directory
						.EnumerateFiles("*", options)
						.Where(file => !IsDbPath(file.Name))
						.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
						.Select(file => file.FullName)
						.Take(MaxFilesPerFolder + 1)
						.ToList()
					: [];

				// Databases show in every folder (not only with "Show files"): a storage folder of their own kind.
				var databaseList = directory
					.EnumerateFiles("*" + DbSummary.Extension, options)
					.Where(file => IsDbPath(file.Name))
					.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
					.Select(file => file.FullName)
					.Take(MaxFilesPerFolder)
					.ToList();

				return (folderList.Zip(peeked).ToList(), fileList, databaseList, false);
			}
			catch (Exception exception) when (
				exception is UnauthorizedAccessException or IOException or System.Security.SecurityException) {

				return (new List<(string, bool?)>(), new List<string>(), new List<string>(), true);
			}
		});

		trace?.Log($"Load '{entry.Path}' done: {folders.Count} folders, {files.Count} files, failed={failed}");

		if (failed) {
			node.Children.Clear();
			node.HasUnrealizedChildren = false;
			node.Children.Add(new TreeViewNode { Content = new TreeEntry("(no access)") });
			return;
		}

		// The rows are made off to the side and go into the node once drawn: icon, worker count and arrow.
		var rows = new List<TreeViewNode>();
		var unknown = new List<TreeViewNode>();
		var pending = new List<PendingPart>();

		// Only the first screenful is waited for; the rest ask for their icons as they always did.
		List<PendingPart>? Waited() => rows.Count < RowsWaitedFor ? pending : null;

		foreach (var (folder, hasEntries) in folders) {
			var child = CreateNode(folder, pending: Waited());

			// Unchecked yet: keep the arrow until the check below says otherwise.
			child.HasUnrealizedChildren = hasEntries ?? true;

			// The arrow is there from the first frame, not brought in after the layout (QueueArrows).
			if (child.Content is TreeEntry made) {
				made.CanOpen = child.HasUnrealizedChildren;
			}

			if (hasEntries is null) {
				unknown.Add(child);
			}

			rows.Add(child);
		}

		foreach (var database in databases) {
			var made = CreateDbNode(database);

			if (made.Content is TreeEntry shown) {
				shown.CanOpen = made.HasUnrealizedChildren;
			}

			rows.Add(made);
		}

		foreach (var file in files.Take(MaxFilesPerFolder)) {
			rows.Add(CreateFileNode(file, Waited()));
		}

		if (files.Count > MaxFilesPerFolder) {
			rows.Add(new TreeViewNode { Content = new TreeEntry($"(more than {MaxFilesPerFolder} files - not all shown)") });
		}

		await WaitForRowsAsync(pending);

		if (disposed) {
			return;
		}

		node.Children.Clear();
		node.HasUnrealizedChildren = false;

		foreach (var row in rows) {
			node.Children.Add(row);
		}

		if (unknown.Count > 0) {
			PeekRemainingAsync(unknown, showHidden, showFiles).Forget(Host, "Checking folders");
		}

		QueueArrows();
	}

	// The subfolders LoadAsync ran out of time for, checked in batches so
	// arrows on empty folders disappear without holding anything up.
	private async Task PeekRemainingAsync(List<TreeViewNode> nodes, bool showHidden, bool showFiles) {
		foreach (var batch in nodes.Chunk(50)) {
			var paths = batch.Select(node => ((FolderEntry)node.Content).Path).ToList();
			var results = await Task.Run(() => paths.Select(path => HasEntries(path, showHidden, showFiles)).ToList());

			for (var index = 0; index < batch.Length; index++) {
				// Leave alone a node that's already been expanded and loaded.
				if (!results[index] && ((FolderEntry)batch[index].Content).Loading is null) {
					batch[index].HasUnrealizedChildren = false;
				}
			}

			// An empty folder loses its arrow.
			QueueArrows();
		}
	}

	// Anything the tree would show inside folder: a subfolder, or a file
	// when files are shown. Unreadable counts as "yes", so expanding it
	// says "(no access)" instead of the arrow quietly vanishing.
	private static bool HasEntries(string folder, bool showHidden, bool showFiles) {
		try {
			var directory = new DirectoryInfo(folder);
			var options = ListOptions(showHidden);

			// A database counts too: it is a storage folder in the tree, with or without "Show files".
			return showFiles
				? directory.EnumerateFileSystemInfos("*", options).Any()
				: directory.EnumerateDirectories("*", options).Any()
					|| directory.EnumerateFiles("*" + DbSummary.Extension, options).Any(file => IsDbPath(file.Name));
		}
		catch (Exception exception) when (
			exception is UnauthorizedAccessException or IOException or System.Security.SecurityException) {

			return true;
		}
	}

	// .NET reports dot-folders as Hidden on macOS and Linux too.
	private static EnumerationOptions ListOptions(bool showHidden) {
		return new EnumerationOptions {
			AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
			IgnoreInaccessible = false,
			RecurseSubdirectories = false,
			ReturnSpecialDirectories = false
		};
	}

	// Expands the tree down to path (a folder, or a file when files are
	// shown) and selects it.
	private async Task RevealAsync(string path, bool quiet = false) {
		if (path.Length == 0) {
			return;
		}

		trace?.Log($"Reveal '{path}' quiet={quiet}");
		var (isFolder, isFile) = await Task.Run(() => (Directory.Exists(path), File.Exists(path)));

		if (disposed) {
			return;
		}

		if (!isFolder && !isFile) {
			status.Text = quiet ? "" : $"Not found: {path}";
			return;
		}

		var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
		var folder = isFile ? Path.GetDirectoryName(full) ?? full : full;
		var comparison = Comparison;

		// Filters first: with "only filtered folders" on they're all there is.
		var roots = new List<TreeViewNode>();

		if (filtersRootShown) {
			roots.AddRange((GroupFilters ? filtersRoot.Children.ToList() : looseFilters).Where(candidate => candidate.Content is FolderEntry));
		}

		if (normalRootsShown) {
			roots.AddRange(volumeRoots);

			// Without the drives, a path is found under a bookmark or Home.
			if (volumeRoots.Count == 0) {
				roots.AddRange(bookmarkNodes);

				if (homeNode is not null) {
					roots.Add(homeNode);
				}
			}
		}

		// The root this path lives under: the longest match.
		var node = roots
			.Where(candidate => IsUnder(folder, ((FolderEntry)candidate.Content).Path, comparison))
			.OrderByDescending(candidate => ((FolderEntry)candidate.Content).Path.Length)
			.FirstOrDefault();

		if (node is null) {
			if (!quiet) {
				status.Text = $"Outside the filtered folders: {path}";
			}

			return;
		}

		var current = Path.TrimEndingDirectorySeparator(((FolderEntry)node.Content).Path);
		var remainder = folder.Length > current.Length ? folder[current.Length..] : "";

		foreach (var segment in remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)) {
			await EnsureLoadedAsync(node, (FolderEntry)node.Content);
			node.IsExpanded = true;
			current = Path.Combine(current, segment);

			var next = node.Children.FirstOrDefault(child =>
				child.Content is FolderEntry { IsFile: false } entry
				&& string.Equals(Path.TrimEndingDirectorySeparator(entry.Path), current, comparison));

			if (next is null) {
				break;
			}

			node = next;
		}

		if (isFile && saved.ShowFiles) {
			await EnsureLoadedAsync(node, (FolderEntry)node.Content);
			node.IsExpanded = true;

			node = node.Children.FirstOrDefault(child =>
				child.Content is FolderEntry { IsFile: true } entry
				&& string.Equals(entry.Path, full, comparison)) ?? node;
		}

		if (disposed) {
			return;
		}

		tree.SelectedNode = node;
		OnSelected((FolderEntry)node.Content);

		// Scrolled to once the rows just expanded are laid out: straight
		// away, the tree scrolled by the old rows, and could be left scrolled
		// past its top (C:\ and the first folders out of sight, no way back).
		await Task.Delay(30);

		if (disposed) {
			return;
		}

		tree.UpdateLayout();

		if (tree.ContainerFromNode(node) is FrameworkElement row) {
			row.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.3, AnimationDesired = false });
		}

		await Task.Delay(30);

		if (!disposed) {
			ClampTreeScroll();
		}
	}

	// --- the tree's scrolling ----------------------------------------------------------

	private ScrollViewer? treeScroll;

	// The tree's own scroll area (inside its template).
	private ScrollViewer? TreeScroll() {
		if (treeScroll is not null) {
			return treeScroll;
		}

		var pending = new Queue<DependencyObject>([tree]);

		while (pending.TryDequeue(out var at)) {
			if (at is ScrollViewer found) {
				return treeScroll = found;
			}

			for (var index = 0; index < VisualTreeHelper.GetChildrenCount(at); index++) {
				pending.Enqueue(VisualTreeHelper.GetChild(at, index));
			}
		}

		return null;
	}

	// Never scrolled past what's there: back within the rows (to the top
	// when they all fit).
	private void ClampTreeScroll() {
		if (TreeScroll() is not { } scroll) {
			return;
		}

		var most = Math.Max(0, scroll.ScrollableHeight);

		if (scroll.VerticalOffset > most + 0.5) {
			scroll.ChangeView(null, most, null, disableAnimation: true);
		}
	}

	// The tab bar's ⟳: the folders read again (new or removed ones), the
	// picked one shown again, and the tree scrolled back into place.
	public override bool CanRefresh => true;

	public override async Task RefreshAsync(CancellationToken cancellationToken) {
		var keep = SelectedPath ?? RememberedFolder;
		treeScroll = null;
		ShowDriveArt();

		if (TreeScroll() is { } scroll) {
			scroll.ChangeView(null, 0, null, disableAnimation: true);
		}

		await RebuildAndRevealAsync(keep);
	}

	private static bool IsUnder(string path, string root, StringComparison comparison) {
		var trimmed = Path.TrimEndingDirectorySeparator(root);

		return string.Equals(path, trimmed, comparison)
			|| path.StartsWith(trimmed.EndsWith(Path.DirectorySeparatorChar) ? trimmed : trimmed + Path.DirectorySeparatorChar, comparison)
			|| trimmed == "/";
	}

	private bool SamePath(string first, string second) {
		return PanelKit.SamePath(first, second, Comparison);
	}

	// --- targets and actions ---------------------------------------------

	private void RefreshTargets() {
		var previous = (targets.SelectedItem as TargetChoice)?.WindowId;

		var choices = Host.CommandWindows
			.Select((window, index) => new TargetChoice($"{index + 1}: {window.Title}", window.Id))
			.Append(new TargetChoice("New command window", null))
			.ToList();

		targets.ItemsSource = choices;
		targets.SelectedItem =
			choices.FirstOrDefault(choice => choice.WindowId is not null && choice.WindowId == (previous ?? Host.ActiveCommandWindowId))
			?? choices[0];
	}

	// The Send-to window's id, while it's still open.
	private string? SelectedTarget {
		get {
			var id = (targets.SelectedItem as TargetChoice)?.WindowId;
			return id is not null && Host.CommandWindows.Any(window => window.Id == id) ? id : null;
		}
	}

	private string? SelectedTargetTitle =>
		SelectedTarget is { } id ? Host.CommandWindows.FirstOrDefault(window => window.Id == id)?.Title : null;

	// Runs action on the selected folder (a selected file's folder). Not
	// while several are ticked: there's no one working folder then.
	private void WithSelection(Action<string> action) {
		if (selecting && PickedEntries().Count > 1) {
			status.Text = "Several folders are ticked, so there's no working folder: tick just one (or turn ☑ off) to run a command or set a folder.";
		} else if (SelectedFolder is { } folder) {
			action(folder);
		} else {
			status.Text = "Select a folder first.";
		}
	}

	// --- picking several, copying paths ------------------------------------------

	private void SetSelecting(bool on) {
		var current = tree.SelectedNode;
		selecting = on;
		selectToggle.IsChecked = on;
		tree.SelectionMode = on ? TreeViewSelectionMode.Multiple : TreeViewSelectionMode.Single;

		// Starting to pick: the folder that was selected starts ticked.
		if (on && current is not null && !tree.SelectedNodes.Contains(current)) {
			tree.SelectedNodes.Add(current);
		}

		UpdateSelectionState();
	}

	// What's ticked (picking) or selected (not).
	private List<FolderEntry> PickedEntries() {
		return selecting
			? tree.SelectedNodes.Select(node => node.Content).OfType<FolderEntry>().ToList()
			: SelectedEntry is { } entry ? [entry] : [];
	}

	// Copy's label and count; Run and the folder buttons only for one folder.
	private void UpdateSelectionState() {
		if (disposed) {
			return;
		}

		var picked = PickedEntries();
		copyButton.Content = picked.Count > 1 ? $"Copy paths ({picked.Count:N0})" : "Copy path";
		copyButton.IsEnabled = picked.Count > 0;

		var several = selecting && picked.Count > 1;

		foreach (var button in runButtons) {
			button.IsEnabled = !several;
		}

		if (several) {
			status.Text = $"{picked.Count:N0} folders ticked - no working folder, so nothing runs; Copy paths copies them.";
		} else if (selecting && picked.Count == 1) {
			pathBox.Text = picked[0].Path;
			status.Text = "";
		}
	}

	private async Task CopySelectedPathsAsync() {
		var paths = PickedEntries().Select(entry => entry.Path).Distinct(StringComparer.FromComparison(Comparison)).ToList();

		if (paths.Count == 0) {
			return;
		}

		Host.CopyText(string.Join(Environment.NewLine, paths));
		copyButton.Content = $"Copied {paths.Count:N0} ✓";
		await Task.Delay(1500);
		UpdateSelectionState();
	}

	private void SendFolder(string path) {
		if (SelectedTarget is { } target) {
			Host.ActivateCommandWindow(target);
			Host.SetFolderAsync(target, path).Forget(Host, "Setting a folder");
		} else {
			Host.OpenCommandWindow(path);
		}
	}

	private async Task RunHereAsync(string path) {
		var command = commandBox.Text.Trim();

		if (command.Length == 0) {
			status.Text = "Type a command to run.";
			return;
		}

		if (SelectedTarget is { } target) {
			Host.ActivateCommandWindow(target);
			await Host.RunInWindowAsync(target, command, path);
		} else {
			// A new window starts in the folder; run once its Shell is ready.
			var created = Host.OpenCommandWindow(path);
			await Host.WhenReadyAsync(created);
			await Host.RunInWindowAsync(created, command);
		}
	}

	// --- context menu ------------------------------------------------------

	// Right-click selects the item under the pointer and offers the actions.
	// For a file they apply to its folder.
	private void OnRightTapped(object sender, RightTappedRoutedEventArgs e) {
		var source = e.OriginalSource as DependencyObject;

		while (source is not null and not TreeViewItem) {
			source = VisualTreeHelper.GetParent(source);
		}

		if (source is not TreeViewItem item || tree.NodeFromContainer(item) is not { } node) {
			return;
		}

		if (node.Content is DbEntry dbEntry) {
			ShowDbMenu(item, e, node, dbEntry);
			e.Handled = true;
			return;
		}

		if (node.Content is not FolderEntry entry) {
			return;
		}

		// Picking several: leave the ticks (and the working folder) alone;
		// the menu acts on the row clicked, plus copying everything ticked.
		if (!selecting) {
			tree.SelectedNode = node;
			OnSelected(entry);
		}

		var path = entry.Path;
		var folder = entry.Folder;
		var where = entry.IsFile ? " (its folder)" : "";
		var menu = new MenuFlyout();

		void Add(string text, Action action) {
			var menuItem = new MenuFlyoutItem { Text = text };
			menuItem.Click += (_, _) => action();
			menu.Items.Add(menuItem);
		}

		if (selecting && PickedEntries() is { Count: > 1 } picked) {
			Add($"Copy the {picked.Count:N0} ticked paths", () => CopySelectedPathsAsync().Forget(Host, "Copying paths"));
			menu.Items.Add(new MenuFlyoutSeparator());
		}

		Add($"Set as folder in {SelectedTargetTitle ?? "a new command window"}{where}", () => SendFolder(folder));
		Add($"Run \"{commandBox.Text.Trim()}\" here{where}", () => RunHereAsync(folder).Forget(Host, "Running in a folder"));
		Add($"Open command window here{where}", () => Host.OpenCommandWindow(folder));
		menu.Items.Add(new MenuFlyoutSeparator());

		if (saved.Filters.Any(filter => SamePath(filter.Path, folder))) {
			Add(entry.IsFile ? "Remove its folder's filter" : "Remove filter", () => RemoveFilter(folder));
		} else {
			Add(entry.IsFile ? "Add its folder as filter" : "Add as filter", () => AddFilter(folder));
		}

		if (!entry.IsFile) {
			var bookmarked = saved.Bookmarks.Any(bookmark => string.Equals(bookmark, path, Comparison));

			if (bookmarked) {
				Add("Remove bookmark", () => {
					saved.Bookmarks.RemoveAll(bookmark => string.Equals(bookmark, path, Comparison));
					Save();
					RebuildAndRevealAsync(path).Forget(Host, "Updating bookmarks");
				});
			} else {
				Add("Bookmark", () => {
					saved.Bookmarks.Add(path);
					Save();
					RebuildAndRevealAsync(path).Forget(Host, "Updating bookmarks");
				});
			}
		}

		Add("Copy path", () => Host.CopyText(path));
		Add($"Show in {Host.FileManagerName}{where}", () => Host.RevealInFileManager(folder));
		AddClipboardItems(menu, entry, where);

		if (!entry.IsFile) {
			menu.Items.Add(new MenuFlyoutSeparator());
			AddFolderCommands(menu, node, entry);
		}

		menu.ShowAt(item, e.GetPosition(item));
		e.Handled = true;
	}

	// --- the + on a folder row -------------------------------------------------

	private void OnRowTapped(object sender, TappedRoutedEventArgs e) {
		trace?.Log($"OnRowTapped (picking several: {selecting})");
		var source = e.OriginalSource as DependencyObject;
		FrameworkElement? add = null;
		var onControl = false;

		while (source is not null and not TreeViewItem) {
			if (source is FrameworkElement { Tag: AddTag } tagged) {
				add = tagged;
			}

			// The tick box and the arrow do their own thing.
			if (source is CheckBox || source is FrameworkElement named && (named.Name.Contains("CheckBox", StringComparison.OrdinalIgnoreCase) || named.Name.Contains("Chevron", StringComparison.OrdinalIgnoreCase))) {
				onControl = true;
			}

			source = VisualTreeHelper.GetParent(source);
		}

		// Picking several: a click on the folder itself still opens / closes it (the
		// tree's ItemInvoked only ticks then, so it took a double click).
		if (selecting && add is null && !onControl
			&& !KeyIsDown(Windows.System.VirtualKey.Control) && !KeyIsDown(Windows.System.VirtualKey.Shift)
			&& source is TreeViewItem row && tree.NodeFromContainer(row) is { Content: FolderEntry { IsFile: false } openEntry } openNode) {

			if (openNode.IsExpanded) {
				openNode.IsExpanded = false;
			} else {
				ExpandWhenLoadedAsync(openNode, openEntry).Forget(Host, "Loading a folder");
			}

			return;
		}

		if (add is null || source is not TreeViewItem item || tree.NodeFromContainer(item) is not { Content: FolderEntry { IsFile: false } entry } node) {
			return;
		}

		e.Handled = true;

		if (!selecting) {
			tree.SelectedNode = node;
			OnSelected(entry);
		}

		var menu = new MenuFlyout();
		AddFolderCommands(menu, node, entry);
		menu.ShowAt(add);
	}

	// Each runs as a command in the Send-to window, in this folder - so it's
	// shown and logged there (.terminal.log), and /undo reverses it.
	private void AddFolderCommands(MenuFlyout menu, TreeViewNode node, FolderEntry entry) {
		var folder = entry.Path;

		void Add(string text, Func<Task> action) {
			var menuItem = new MenuFlyoutItem { Text = text };
			menuItem.Click += (_, _) => action().Forget(Host, text);
			menu.Items.Add(menuItem);
		}

		Add("New subfolder…", async () => {
			if (await AskNameAsync($"New folder in {PanelKit.DisplayName(folder)}", "Folder name") is { } name) {
				await RunInFolderAsync(folder, $"/mkdir --path={Quote(name)}");
				await ReloadAsync(node, entry);
			}
		});

		Add("New file…", async () => {
			if (await AskNameAsync($"New file in {PanelKit.DisplayName(folder)}", "File name") is { } name) {
				await RunInFolderAsync(folder, $"/make --path={Quote(name)}");
				await ReloadAsync(node, entry);
			}
		});

		menu.Items.Add(new MenuFlyoutSeparator());

		Add("Ask AI…", async () => {
			var target = await TargetAsync(folder);
			var commands = await Host.AskAiForCommandsAsync(target, folder);

			if (commands.Count == 0) {
				return;
			}

			await Host.SetFolderAsync(target, folder);

			foreach (var command in commands) {
				await Host.RunInWindowAsync(target, command);
			}

			await ReloadAsync(node, entry);
		});

		menu.Items.Add(new MenuFlyoutSeparator());

		Add("Undo last change", async () => {
			var target = await TargetAsync(folder);
			await Host.RunInWindowAsync(target, "/undo");
			Rebuild();
		});

		Add("Undo history", async () => await Host.RunInWindowAsync(await TargetAsync(folder), "/undo --list"));
	}

	// --- copy, cut, paste and undo ---------------------------------------------------------------
	// Copy and Cut only remember what was picked (Cut also shows it: ApplyCutLook). Paste runs it as
	// commands in the Send-to window - /copy for a copy, /move for a cut - with the folder it goes into as
	// that window's folder, so each one is shown and logged there and /undo (Ctrl+Z) reverses it.

	// What was copied or cut: the mode ("copy" or "cut") first, then the paths. Strings only, so it stays
	// readable when this panel is rebuilt (types of the Panels project are dropped from the shared values),
	// and every Storage panel sees the same.
	private const string ClipboardKey = "folders.clipboard";

	private sealed record FolderClip(bool Cut, List<string> Paths);

	private FolderClip? ReadClipboard() {
		return Host.Shared.Read<string[]>(ClipboardKey) is { Length: > 1 } held ? new FolderClip(held[0] == "cut", [.. held.Skip(1)]) : null;
	}

	private void SetClipboard(bool cut, IEnumerable<string> paths) {
		string[] held = [cut ? "cut" : "copy", .. paths];
		Host.Shared.Post(ClipboardKey, held);
	}

	private void ClearClipboard() {
		Host.Shared.Post(ClipboardKey, null);
	}

	// Copy, Cut and Paste in the right-click menu: for the row clicked, or every folder ticked when it is
	// one of several. A file's Paste goes into its folder.
	private void AddClipboardItems(MenuFlyout menu, FolderEntry entry, string where) {
		var sources = selecting && PickedEntries() is { Count: > 1 } many && many.Contains(entry)
			? many.Select(picked => picked.Path).ToList()
			: [entry.Path];

		var noun = sources.Count > 1 ? $"the {sources.Count:N0} ticked" : entry.IsFile ? "file" : "folder";
		var held = ReadClipboard();

		void Add(string text, string tip, Action action) {
			var item = new MenuFlyoutItem { Text = text };
			ToolTipService.SetToolTip(item, tip);
			item.Click += (_, _) => action();
			menu.Items.Add(item);
		}

		menu.Items.Add(new MenuFlyoutSeparator());
		Add($"Copy {noun}", "Paste (right-click a folder) makes a copy of it there. Ctrl+Z undoes the paste.", () => HoldOnClipboard(sources, cut: false));
		Add($"Cut {noun}", "Paste (right-click a folder) moves it there. Until then it shows in another colour. Ctrl+Z undoes the move.", () => HoldOnClipboard(sources, cut: true));

		if (held is null) {
			return;
		}

		var what = held.Paths.Count == 1 ? (Directory.Exists(held.Paths[0]) ? "folder" : "file") : $"{held.Paths.Count:N0} items";
		var into = entry.Folder;
		var names = string.Join(", ", held.Paths.Take(3).Select(PanelKit.DisplayName)) + (held.Paths.Count > 3 ? ", …" : "");

		Add($"Paste {what} here{where}", $"{(held.Cut ? "Moves" : "Copies")} {names} into {PanelKit.DisplayName(into)}. Ctrl+Z undoes it.", () => PasteAsync(into).Forget(Host, "Pasting"));

		if (held.Cut) {
			Add("Cancel cut", "Drops the cut: nothing moves, and the colour goes back.", ClearClipboard);
		}
	}

	private void HoldOnClipboard(List<string> paths, bool cut) {
		SetClipboard(cut, paths);
		var what = paths.Count == 1 ? $"\"{PanelKit.DisplayName(paths[0])}\"" : $"{paths.Count:N0} items";

		status.Text = cut
			? $"Cut {what} - right-click a folder and Paste moves it there. Ctrl+Z undoes the move."
			: $"Copied {what} - right-click a folder and Paste makes a copy there. Ctrl+Z undoes the paste.";
	}

	// Each copied item is a /copy, each cut one a /move, newest undone first by Ctrl+Z. A cut that went
	// through is dropped from the clipboard (what moved is no longer where it was); one that didn't stays,
	// so it can be pasted somewhere else. A copy stays, to paste again.
	private async Task PasteAsync(string destination) {
		if (ReadClipboard() is not { } held) {
			return;
		}

		var target = await TargetAsync(destination);
		var command = held.Cut ? "/move" : "/copy";
		var inDestination = false;
		var touched = new List<string> { destination };

		foreach (var path in held.Paths) {
			if (!File.Exists(path) && !Directory.Exists(path)) {
				status.Text = $"{PanelKit.DisplayName(path)} is gone - skipped.";
				continue;
			}

			// The first one makes the destination the window's folder; the rest are already there.
			await Host.RunInWindowAsync(target, $"{command} --path={Quote(path)}", inDestination ? null : destination);
			inDestination = true;

			if (held.Cut && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) is { } parent) {
				touched.Add(parent);
			}
		}

		if (held.Cut) {
			var left = held.Paths.Where(path => File.Exists(path) || Directory.Exists(path)).ToList();

			if (left.Count == 0) {
				ClearClipboard();
			} else {
				SetClipboard(true, left);
			}
		}

		await RefreshFoldersAsync(touched, destination);
		status.Text = $"Pasted into {PanelKit.DisplayName(destination)} - the command window shows what happened. Ctrl+Z undoes it.";
	}

	// Ctrl+Z (and Undo last change): the last change the Send-to window's Shell made, reversed. A window
	// that was just opened has no history, so with none picked there is nothing to undo.
	private async Task UndoLastAsync() {
		if (SelectedTarget is not { } target) {
			status.Text = "No Send-to window, so there is nothing to undo.";
			return;
		}

		await Host.WhenReadyAsync(target);
		await Host.RunInWindowAsync(target, "/undo");
		Rebuild();
	}

	// These folders' rows, listed again wherever they're loaded (a folder can be in the tree more than
	// once), shallowest first: listing a folder starts its rows over, so a deeper one is found anew
	// afterwards. The folder pasted into opens, to show what came in; the others stay as they were.
	private async Task RefreshFoldersAsync(IEnumerable<string> folders, string destination) {
		foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path.Length)) {
			var isDestination = SamePath(folder, destination);
			var nodes = AllNodes(tree.RootNodes).Where(node => node.Content is FolderEntry { IsFile: false } entry && SamePath(entry.Path, folder)).ToList();

			foreach (var node in nodes) {
				var entry = (FolderEntry)node.Content;

				if (entry.Loading is null) {
					// Not read yet: it will list what is there when it's opened.
					if (isDestination) {
						await ExpandWhenLoadedAsync(node, entry);
					}

					continue;
				}

				var wasOpen = node.IsExpanded;
				await ReloadAsync(node, entry);
				node.IsExpanded = wasOpen || isDestination;
			}
		}
	}

	private static IEnumerable<TreeViewNode> AllNodes(IEnumerable<TreeViewNode> nodes) {
		foreach (var node in nodes) {
			yield return node;

			foreach (var child in AllNodes(node.Children)) {
				yield return child;
			}
		}
	}

	// Quotes a path for a --flag="..." value. On Windows the command
	// tokenizer treats \" as an escaped quote, so a trailing backslash
	// ("C:\") would swallow the closing quote - "C:\." is the same folder.
	private static string Quote(string path) {
		return path.EndsWith('\\') ? $"\"{path}.\"" : $"\"{path}\"";
	}

	// The Send-to window, or a new one in folder - once its Shell is ready.
	private async Task<string> TargetAsync(string folder) {
		if (SelectedTarget is { } target) {
			Host.ActivateCommandWindow(target);
			await Host.WhenReadyAsync(target);
			return target;
		}

		var created = Host.OpenCommandWindow(folder);
		await Host.WhenReadyAsync(created);
		return created;
	}

	private async Task RunInFolderAsync(string folder, string command) {
		var target = await TargetAsync(folder);
		await Host.RunInWindowAsync(target, command, folder);
	}

	// Lists the folder again, open, with what the command made in it.
	private async Task ReloadAsync(TreeViewNode node, FolderEntry entry) {
		entry.Loading = null;
		node.Children.Clear();
		node.HasUnrealizedChildren = true;
		await EnsureLoadedAsync(node, entry);
		node.IsExpanded = true;
	}

	// A file or folder name; null when cancelled or not a valid name.
	private async Task<string?> AskNameAsync(string title, string placeholder) {
		var box = new TextBox { PlaceholderText = placeholder };

		var dialog = new ContentDialog {
			Title = title,
			Content = box,
			PrimaryButtonText = "Create",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		if (await Host.ShowDialogAsync(dialog) != ContentDialogResult.Primary) {
			return null;
		}

		var name = box.Text.Trim();

		if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) {
			status.Text = name.Length == 0 ? "No name given." : $"\"{name}\" can't be a file or folder name.";
			return null;
		}

		return name;
	}
}
