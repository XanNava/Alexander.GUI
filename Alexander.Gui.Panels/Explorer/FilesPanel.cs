using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;
using System.Windows.Input;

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

// One row of the Files panel: a file, or the header of a file type
// ("▾ ….cab   12 files · 34 MB") that folds that type's files away.
// Public for {Binding}; a file is immutable but for its icon, which
// arrives later; a header's count, size and fold change as files stream in.
public sealed class FileListItem(string path, string name, string location, string size, string modified, long bytes = 0) : INotifyPropertyChanged {
	private ImageSource? icon;
	private Brush? highlight;
	private bool collapsed;
	private int count;
	private long totalBytes;

	public event PropertyChangedEventHandler? PropertyChanged;

	public string Path { get; } = path;
	public string Name { get; } = name;

	// Where it sits relative to the listed folder (subfolder listings only).
	public string Location { get; } = location;
	public Visibility LocationVisibility => Location.Length > 0 && !IsGroup ? Visibility.Visible : Visibility.Collapsed;

	public string Size { get; private set; } = size;

	// A file's time; a type header's file count, in the same column.
	public string Modified => IsGroup ? GroupDetail : modified;

	public long Bytes { get; } = bytes;

	public ImageSource? Icon {
		get => icon;
		set {
			if (icon != value) {
				icon = value;
				Raise(nameof(Icon));
			}
		}
	}

	// A tint behind a file something just made (PanelKeys.Created); null for every other row.
	public Brush? Highlight {
		get => highlight;
		set {
			if (!ReferenceEquals(highlight, value)) {
				highlight = value;
				Raise(nameof(Highlight));
			}
		}
	}

	// --- a file type's header row ----------------------------------------

	// ".cab", or "" for files without one. Null for a file row.
	public string? Extension { get; private init; }

	public bool IsGroup => Extension is not null;

	// A subfolder (the Files gear's "Show folders"): listed first, under "Folders".
	public bool IsFolder { get; init; }

	// The type key folders go under: sorts before every extension.
	public const string FolderType = "\u0001folders";

	public static FileListItem Group(string extension) {
		var label = extension == FolderType ? "Folders" : extension.Length == 0 ? "(no extension)" : "…" + extension;
		return new FileListItem("", label, "", "", "") { Extension = extension };
	}

	public bool IsCollapsed {
		get => collapsed;
		set {
			if (collapsed != value) {
				collapsed = value;
				Raise(nameof(Chevron));
			}
		}
	}

	public int Count => count;

	// The chevron button's command: folds or unfolds this type. Set by the panel.
	public ICommand? Toggle { get; internal set; }

	public string Chevron => IsGroup ? (collapsed ? "▸" : "▾") : "";
	public Visibility ChevronVisibility => IsGroup ? Visibility.Visible : Visibility.Collapsed;
	public Windows.UI.Text.FontWeight NameWeight => IsGroup ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
	public string GroupDetail => !IsGroup ? ""
		: Extension == FolderType ? $"{count:N0} folder{(count == 1 ? "" : "s")}"
		: $"{count:N0} file{(count == 1 ? "" : "s")}";

	internal void AddToGroup(FileListItem file) {
		count++;
		totalBytes += file.Bytes;
		Size = FilesPanel.FormatSize(totalBytes);
		Raise(nameof(Count));
		Raise(nameof(Modified));
		Raise(nameof(Size));
	}

	private void Raise(string property) {
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
	}
}

// The Files list by file type: a header row per type (in name order),
// then that type's files - or just the header, while the type is folded.
// A type with a single file has no header row (there is nothing to fold):
// the file stands alone, and the header appears in front of it when a second
// file of that type turns up. Rows go in and out of the list in place, so a
// listing that's still streaming in keeps its scroll. collapsed is the
// remembered set of folded types (".cab", "" for none), shared with the saved state.
internal sealed class FileTypeGroups(IList<FileListItem> rows, List<string> collapsed) {
	private readonly Dictionary<string, (FileListItem Header, List<FileListItem> Files)> groups = new(StringComparer.OrdinalIgnoreCase);
	private readonly List<string> order = [];

	public IReadOnlyDictionary<string, (FileListItem Header, List<FileListItem> Files)> Groups => groups;

	public IReadOnlyList<string> Order => order;

	// Some type with a header row (two files or more) is unfolded.
	public bool AnyOpen => groups.Values.Any(group => group.Files.Count >= 2 && !group.Header.IsCollapsed);

	public static string TypeOf(FileListItem file) {
		return file.IsFolder ? FileListItem.FolderType : Path.GetExtension(file.Name).ToLowerInvariant();
	}

	public void Clear() {
		rows.Clear();
		groups.Clear();
		order.Clear();
	}

	// A file joins its type, shown at the end of it unless folded. Returns
	// the type's header when this file made it (for its icon), else null.
	// The first file of a type goes in on its own; the second one brings the
	// header row in front of it (and, if the type is remembered as folded,
	// takes both files out of the list again).
	public FileListItem? Add(FileListItem file) {
		var type = TypeOf(file);

		if (!groups.TryGetValue(type, out var group)) {
			var created = FileListItem.Group(type);
			created.IsCollapsed = collapsed.Contains(type, StringComparer.OrdinalIgnoreCase);
			group = (created, []);
			groups[type] = group;

			var position = order.BinarySearch(type, StringComparer.Ordinal);
			order.Insert(position < 0 ? ~position : position, type);
			group.Files.Add(file);
			group.Header.AddToGroup(file);
			rows.Insert(HeaderIndex(type), file);
			return created;
		}

		var first = HeaderIndex(type);
		group.Files.Add(file);
		group.Header.AddToGroup(file);

		if (group.Files.Count == 2) {
			rows.Insert(first, group.Header);

			if (group.Header.IsCollapsed) {
				rows.RemoveAt(first + 1);
			} else {
				rows.Insert(first + 2, file);
			}
		} else if (!group.Header.IsCollapsed) {
			rows.Insert(first + group.Files.Count, file);
		}

		return null;
	}

	// Folds a type into its header row, or unfolds it; remembered. A type
	// with one file has no header row to fold: only what is remembered changes.
	public void Fold(FileListItem header, bool collapse) {
		if (header.Extension is not { } type || header.IsCollapsed == collapse || !groups.TryGetValue(type, out var group)) {
			return;
		}

		if (group.Files.Count >= 2) {
			var at = HeaderIndex(type) + 1;

			if (collapse) {
				for (var count = 0; count < group.Files.Count; count++) {
					rows.RemoveAt(at);
				}
			} else {
				for (var offset = 0; offset < group.Files.Count; offset++) {
					rows.Insert(at + offset, group.Files[offset]);
				}
			}
		}

		header.IsCollapsed = collapse;
		collapsed.RemoveAll(known => string.Equals(known, type, StringComparison.OrdinalIgnoreCase));

		if (collapse) {
			collapsed.Add(type);
		}
	}

	public void FoldAll(bool collapse) {
		foreach (var type in order.ToList()) {
			Fold(groups[type].Header, collapse);
		}
	}

	// Where a type's first row is (its header, or its one file when it has no
	// header): after every type before it - a type with one file is that one
	// row, any other is its header plus its files unless folded.
	public int HeaderIndex(string type) {
		var index = 0;

		foreach (var before in order) {
			if (string.Equals(before, type, StringComparison.OrdinalIgnoreCase)) {
				return index;
			}

			var (header, files) = groups[before];
			index += files.Count < 2 ? files.Count : 1 + (header.IsCollapsed ? 0 : files.Count);
		}

		return index;
	}
}

// What the Files panel remembers (state.json, "files").
internal sealed class FilesState {
	// How deep below the folder to list: 0 = just its contents, -1 = all.
	public int Depth { get; set; }

	// File types folded into one line (".cab", "" for none), lower case.
	public List<string> CollapsedTypes { get; set; } = [];

	// The tab bar's lock: this panel stays on LockedFolder whatever the shared folder does.
	public bool Locked { get; set; }
	public string? LockedFolder { get; set; }
}

// Files - logic. Lists the files in the folder picked in the Folders panel
// (the shared value SharedKeys.ExplorerFolder), optionally with its
// subfolders' files too; folders themselves aren't listed - browsing them
// is the Folders panel's job. Listing runs on the thread pool and streams
// in, in batches, through a bounded channel: the UI never waits on the
// disk, a huge tree (a whole drive picked by mistake) fills in gradually
// and stops at MaxItems, and picking another folder, changing the depth or
// filter, or Stop cancels it at once.
//
// Double-click (or Enter) opens a file. Right-click for more; drag a file
// onto a command window to make its folder current.
[Panel(Id, "Files", Xaml = "Explorer/FilesPanel.xaml", Dock = "left", Below = FoldersPanel.Id, Icon = 0xE8A5, Group = PanelGroup.System)]
public sealed partial class FilesPanel : PanelLogic {

	private static readonly (string Label, int Depth)[] Depths = [
		("This folder", 0),
		("+1 level", 1),
		("+2 levels", 2),
		("All subfolders", -1)
	];

	private readonly ObservableCollection<FileListItem> items = [];
	private readonly List<Control> controls = [];

	private Grid root = null!;
	private Grid top = null!;
	private Grid options = null!;
	private TextBlock folderLabel = null!;
	private ComboBox depthBox = null!;
	private TextBox filterBox = null!;
	private Button stopButton = null!;
	private TextBlock status = null!;
	private ListView list = null!;
	private ToggleButton selectToggle = null!;
	private Button copyButton = null!;
	private Button foldButton = null!;

	// The listing by file type (header rows that fold), kept in items.
	private FileTypeGroups types = null!;
	private FilesState saved = new();

	private PanelStyle style = new();

	// --- files something just made (PanelKeys.Created) ----------------------------------------------
	// Their folder shown, the files picked (the list goes to picking-several, so "Copy paths" has them all) and
	// tinted, until the folder changes.

	private HashSet<string> madeFiles = [];

	public override PanelSettingsPage? SettingsPage { get; } = new("Files", PanelIcon.Gear, [
		new PanelSetting(ShowFoldersKey, "Show folders", "on", [
			new PanelSettingChoice("on", "On", "The folder's own subfolders, first, under \"Folders\" - double-click one to open it"),
			new PanelSettingChoice("off", "Off", "Files only")
		])
	]);

	public const string Id = "files";
	private const string StateKey = "files";
	private const int MaxItems = 100_000;
	private const int BatchSize = 500;

	// Rebuilt from theme.json's "files" section whenever it changes.
	private static string ItemTemplate(PanelStyle style, bool iconsSupported) {
		var files = style.Files;
		var icon = iconsSupported && files.ShowIcons;
		Func<double, string> x = PanelKit.Xaml;

		return $$"""
			<DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
				<Grid Background="{Binding Highlight}" ColumnSpacing="{{x(files.ColumnSpacing)}}">
					<Grid.ColumnDefinitions>
						<ColumnDefinition Width="*" />
						<ColumnDefinition Width="{{x(files.SizeColumnWidth)}}" />
						<ColumnDefinition Width="{{x(files.ModifiedColumnWidth)}}" />
					</Grid.ColumnDefinitions>
					<Grid ColumnSpacing="{{x(icon ? files.IconSpacing : 0)}}">
						<Grid.ColumnDefinitions>
							<ColumnDefinition Width="Auto" />
							<ColumnDefinition Width="Auto" />
							<ColumnDefinition Width="*" />
						</Grid.ColumnDefinitions>
						<Button Content="{Binding Chevron}" Command="{Binding Toggle}" Visibility="{Binding ChevronVisibility}"
							FontSize="{{x(files.FontSize)}}" Width="18" MinWidth="0" MinHeight="0" Padding="0"
							Background="Transparent" BorderThickness="0" VerticalAlignment="Stretch"
							HorizontalContentAlignment="Center" ToolTipService.ToolTip="Fold or unfold this type" />
						<Image Grid.Column="1" Source="{Binding Icon}" Width="{{x(files.IconSize)}}" Height="{{x(files.IconSize)}}"
							VerticalAlignment="Center" Visibility="{{(icon ? "Visible" : "Collapsed")}}" />
						<StackPanel Grid.Column="2" VerticalAlignment="Center">
							<TextBlock Text="{Binding Name}" FontWeight="{Binding NameWeight}" FontSize="{{x(files.FontSize)}}" TextTrimming="CharacterEllipsis" />
							<TextBlock Text="{Binding Location}" Visibility="{Binding LocationVisibility}"
								Opacity="0.6" FontSize="{{x(style.SmallFontSize)}}" TextTrimming="CharacterEllipsis" />
						</StackPanel>
					</Grid>
					<TextBlock Grid.Column="1" Text="{Binding Size}" FontSize="{{x(style.SmallFontSize)}}" Opacity="0.7"
						HorizontalAlignment="Right" VerticalAlignment="Center" />
					<TextBlock Grid.Column="2" Text="{Binding Modified}" FontSize="{{x(style.SmallFontSize)}}" Opacity="0.7"
						VerticalAlignment="Center" TextTrimming="CharacterEllipsis" />
				</Grid>
			</DataTemplate>
			""";
	}

	private static string ItemStyle(PanelStyle style) {
		var padding = PanelKit.Thickness(style.Files.RowPadding, new Thickness(4, 0, 4, 0));

		return $$"""
			<Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="ListViewItem">
				<Setter Property="MinHeight" Value="{{PanelKit.Xaml(style.Files.RowHeight)}}" />
				<Setter Property="Padding" Value="{{PanelKit.Xaml(padding)}}" />
				<Setter Property="HorizontalContentAlignment" Value="Stretch" />
			</Style>
			""";
	}

	private string? pendingSelect;   // a file to select once it's listed (PanelKeys.Reveal)

	private IReadOnlyDictionary<string, (FileListItem Header, List<FileListItem> Files)> groups => types.Groups;

	private string? appliedTemplate;
	private string? appliedContainer;
	private bool selecting;
	private bool syncingSelection;

	// The row picked last while not picking several, and the one before it: a Ctrl or Shift click
	// turns picking on and keeps the earlier one (Shift: everything between).
	private FileListItem? anchor;
	private FileListItem? anchorBefore;
	private bool disposed;

	private string? folder;
	private CancellationTokenSource? scan;
	private CancellationTokenSource? icons;
	private int scanVersion;
	private int filterVersion;

	protected override void OnAttached() {
		saved = Host.LoadState<FilesState>(StateKey);
		types = new FileTypeGroups(items, saved.CollapsedTypes);

		root = Part<Grid>("Root");
		top = Part<Grid>("Top");
		options = Part<Grid>("Options");
		folderLabel = Part<TextBlock>("FolderLabel");
		depthBox = Part<ComboBox>("DepthBox");
		filterBox = Part<TextBox>("FilterBox");
		stopButton = Part<Button>("StopButton");
		status = Part<TextBlock>("Status");
		list = Part<ListView>("List");
		selectToggle = Part<ToggleButton>("SelectToggle");
		copyButton = Part<Button>("CopyButton");
		foldButton = Part<Button>("FoldButton");

		var up = Part<Button>("Up");
		var refresh = Part<Button>("Refresh");
		controls.AddRange([up, refresh, selectToggle, depthBox, filterBox, copyButton, foldButton, stopButton]);

		up.Click += (_, _) => {
			if (folder is not null && Directory.GetParent(Path.TrimEndingDirectorySeparator(folder)) is { } parent) {
				ShowFolder(parent.FullName);
			}
		};

		refresh.Click += (_, _) => Rescan();

		depthBox.ItemsSource = Depths.Select(depth => depth.Label).ToList();
		depthBox.SelectedIndex = Math.Max(0, Array.FindIndex(Depths, depth => depth.Depth == saved.Depth));
		depthBox.SelectionChanged += (_, _) => {
			saved.Depth = Depths[Math.Max(0, depthBox.SelectedIndex)].Depth;
			Save();
			Rescan();
		};

		filterBox.TextChanged += (_, _) => FilterChangedAsync().Forget(Host, "Filtering files");
		stopButton.Click += (_, _) => scan?.Cancel();
		selectToggle.Click += (_, _) => SetSelecting(selectToggle.IsChecked == true);
		copyButton.Click += (_, _) => CopySelectedPathsAsync().Forget(Host, "Copying paths");
		foldButton.Click += (_, _) => FoldAll(types.AnyOpen);

		list.ItemsSource = items;
		list.DoubleTapped += OnDoubleTapped;
		list.RightTapped += OnRightTapped;

		// The row (ListViewItem) marks its taps handled - listen to those too.
		list.AddHandler(UIElement.TappedEvent, new TappedEventHandler(OnTapped), handledEventsToo: true);
		list.SelectionChanged += OnSelectionChanged;
		list.KeyDown += (_, e) => {
			if (e.Key == VirtualKey.Enter && list.SelectedItem is FileListItem item) {
				if (item.IsGroup) {
					Fold(item, !item.IsCollapsed);
				} else {
					Open(item);
				}

				e.Handled = true;
			}
		};

		list.DragItemsStarting += (_, e) => {
			if (e.Items.FirstOrDefault() is FileListItem { IsGroup: false } item) {
				e.Data.SetText(item.Path);
				e.Data.RequestedOperation = DataPackageOperation.Copy;
			} else {
				e.Cancel = true;
			}
		};

		ApplyLook();
		Host.ThemeChanged += ApplyLook;

		// The Folders panel posts the folder it picks; any panel can ask to
		// show a file (PanelKeys.Reveal): its folder listed, the file selected.
		void Reveal(string shown) {
			pendingSelect = shown;
			var parent = Path.GetDirectoryName(shown)!;

			if (folder is not null && PanelKit.SamePath(folder, parent, Host.PathComparison)) {
				SelectPending(final: false);
			} else {
				ShowFolder(parent);
			}
		}

		// A locked panel stays where it is: none of these move it (see Lock below).
		Host.Shared.Posted += key => {
			if (locked) {
				return;
			}

			if (key == SharedKeys.ExplorerFolder && Host.Shared.Read<string>(key) is { Length: > 0 } picked) {
				OnExplorerFolderChanged(picked);
			} else if (key == PanelKeys.Reveal && PathRequest.Read(Host, key) is { } shown && File.Exists(shown)) {
				Reveal(shown);
			} else if (key == PanelKeys.Created && Host.Shared.Read<string[]>(key) is { Length: > 0 } made) {
				ShowCreated(made);
			}
		};

		// Locked last time: back on the folder it was locked to, not the shared one.
		locked = saved.Locked && saved.LockedFolder is { Length: > 0 };
		ShowFolder(locked ? saved.LockedFolder : Host.Shared.Read<string>(SharedKeys.ExplorerFolder));

		if (locked) {
			return;
		}

		// Opened just now to show a file, or files something just made (it wasn't there to be told).
		if (PathRequest.Read(Host, PanelKeys.Reveal, freshOnly: true) is { } asked && File.Exists(asked)) {
			Reveal(asked);
		}

		if (Host.Shared.Read<long>(PanelKeys.CreatedAt) is > 0 and var postedAt
			&& DateTime.UtcNow - new DateTime(postedAt, DateTimeKind.Utc) < TimeSpan.FromSeconds(5)
			&& Host.Shared.Read<string[]>(PanelKeys.Created) is { Length: > 0 } fresh) {

			ShowCreated(fresh);
		}
	}

	// --- the lock (tab bar, beside the gear) --------------------------------------------------------
	// Unlocked, this panel follows the folder the others pick (Folders' pick, a revealed file, files something
	// just made). Locked, it stays on the folder it was locked on - what is posted meanwhile doesn't move it -
	// and kept so across restarts. Going around in it yourself (Up, a double-clicked folder) still works, and
	// the folder you get to is the one it is locked on. Unlocking shows the current shared folder at once.

	private bool locked;

	private void SetLocked(bool on) {
		if (on == locked || (on && folder is null)) {
			return;
		}

		locked = on;
		saved.Locked = on;
		saved.LockedFolder = on ? folder : null;
		Save();

		// Back to following: where everyone else is now.
		if (!on && Host.Shared.Read<string>(SharedKeys.ExplorerFolder) is { Length: > 0 } current) {
			OnExplorerFolderChanged(current);
		}

		LockChanged();
	}

	// The tab bar draws the lock again (filled in once the interface has it - see the lock overrides).
	public override bool? IsLocked => locked;

	public override string LockTip => locked
		? "Locked to this folder - click to unlock and follow the current folder again"
		: "Following the current folder - click to lock this panel to the folder it shows";

	public override void ToggleLock() {
		SetLocked(!locked);
	}

	private void LockChanged() {
		RaiseToolsChanged();
	}

	private bool pickMade;   // the listing under way is to pick them (once)
	private Brush? madeBrush;

	private void ShowCreated(string[] paths) {
		if (locked) {
			return;
		}

		var existing = paths.Where(File.Exists).ToList();

		if (existing.Count == 0 || Path.GetDirectoryName(existing[0]) is not { } parent) {
			return;
		}

		var sameFolder = folder is not null && PanelKit.SamePath(folder, parent, Host.PathComparison);

		// A different folder clears the tint (ShowFolder); the listing that follows puts it on these.
		if (!sameFolder) {
			ShowFolder(parent);
		}

		madeFiles = new HashSet<string>(existing, StringComparer.FromComparison(Host.PathComparison));
		pickMade = true;

		// The folder was showing already: list it again, to take in what is new.
		if (sameFolder) {
			Rescan();
		}
	}

	// The accent colour, see-through: behind a row it reads as "this one's new".
	private Brush? MadeBrush() {
		if (madeBrush is null && Host.Theme.Accent is SolidColorBrush accent) {
			madeBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(70, accent.Color.R, accent.Color.G, accent.Color.B));
		}

		return madeBrush;
	}

	// The scan is done: pick and show what was made.
	private void SelectMade() {
		if (!pickMade || madeFiles.Count == 0) {
			return;
		}

		pickMade = false;
		var found = new List<FileListItem>();

		foreach (var (header, members) in groups.Values) {
			var these = members.Where(file => madeFiles.Contains(file.Path)).ToList();

			if (these.Count > 0 && header.IsCollapsed) {
				Fold(header, collapse: false);
			}

			found.AddRange(these);
		}

		if (found.Count == 0) {
			return;
		}

		SetSelecting(true);
		syncingSelection = true;

		try {
			list.SelectedItems.Clear();

			foreach (var file in found) {
				list.SelectedItems.Add(file);
			}
		}
		finally {
			syncingSelection = false;
		}

		list.ScrollIntoView(found[0]);
		UpdateCopyButton();
	}

	public override void Dispose() {
		disposed = true;
		scan?.Cancel();
		icons?.Cancel();
		base.Dispose();
	}

	private void Save() {
		Host.SaveState(StateKey, saved);
	}

	// Colors, spacing and sizes from the theme and theme.json. The row
	// template only changes when it has to: swapping it re-creates every row.
	private void ApplyLook() {
		var previous = style;
		style = Host.Style<PanelStyle>();
		var theme = Host.Theme;
		madeBrush = null;

		folderLabel.Foreground = theme.Muted;
		status.Foreground = theme.Muted;
		list.Background = theme.Background;
		root.Padding = new Thickness(style.PanelPadding);
		root.RowSpacing = style.Spacing;
		top.ColumnSpacing = style.Spacing;
		options.ColumnSpacing = style.Spacing;
		status.FontSize = style.SmallFontSize;
		PanelKit.ApplyToControls(controls, style);

		var template = ItemTemplate(style, Host.IconsSupported);
		var container = ItemStyle(style);

		if (template != appliedTemplate || container != appliedContainer) {
			list.ItemTemplate = (DataTemplate)XamlReader.Load(template);
			list.ItemContainerStyle = (Style)XamlReader.Load(container);
			appliedTemplate = template;
			appliedContainer = container;
		}

		// Same files, icons at the new size (folded ones too).
		if (previous.Files.ShowIcons != style.Files.ShowIcons || previous.Files.IconSize != style.Files.IconSize) {
			var files = groups.Values.SelectMany(group => group.Files).ToList();

			foreach (var item in files) {
				item.Icon = null;
			}

			foreach (var (header, members) in groups.Values) {
				header.Icon = null;
				RequestHeaderIcon(header, members[0]);
			}

			RequestIcons(files);
		}
	}

	// Pixels for the screen it's on, so icons stay sharp when scaled.
	private int IconPixels => (int)Math.Round(style.Files.IconSize * (View.XamlRoot?.RasterizationScale ?? 1));

	// A type's header shows the icon of its first file (the same for every
	// file of a type, mostly).
	private void RequestHeaderIcon(FileListItem header, FileListItem sample) {
		if (!style.Files.ShowIcons || !Host.IconsSupported) {
			return;
		}

		icons ??= new CancellationTokenSource();
		Host.RequestIcon(sample.Path, isFolder: sample.IsFolder, IconPixels, icons.Token, image => header.Icon = image);
	}

	// Icons for rows still listed; a new listing drops what's pending.
	private void RequestIcons(IReadOnlyList<FileListItem> batch) {
		if (!style.Files.ShowIcons || !Host.IconsSupported) {
			return;
		}

		icons ??= new CancellationTokenSource();
		var token = icons.Token;
		var size = IconPixels;

		foreach (var item in batch) {
			Host.RequestIcon(item.Path, isFolder: item.IsFolder, size, token, image => item.Icon = image);
		}
	}
}
