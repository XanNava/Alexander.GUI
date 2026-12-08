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
// Rows go in and out of the list in place, so a listing that's still
// streaming in keeps its scroll. collapsed is the remembered set of folded
// types (".cab", "" for none), shared with the saved state.
internal sealed class FileTypeGroups(IList<FileListItem> rows, List<string> collapsed) {
	private readonly Dictionary<string, (FileListItem Header, List<FileListItem> Files)> groups = new(StringComparer.OrdinalIgnoreCase);
	private readonly List<string> order = [];

	public IReadOnlyDictionary<string, (FileListItem Header, List<FileListItem> Files)> Groups => groups;

	public IReadOnlyList<string> Order => order;

	public bool AnyOpen => groups.Values.Any(group => !group.Header.IsCollapsed);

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
	public FileListItem? Add(FileListItem file) {
		var type = TypeOf(file);
		FileListItem? created = null;

		if (!groups.TryGetValue(type, out var group)) {
			created = FileListItem.Group(type);
			created.IsCollapsed = collapsed.Contains(type, StringComparer.OrdinalIgnoreCase);
			group = (created, []);
			groups[type] = group;

			var position = order.BinarySearch(type, StringComparer.Ordinal);
			order.Insert(position < 0 ? ~position : position, type);
			rows.Insert(HeaderIndex(type), created);
		}

		group.Files.Add(file);
		group.Header.AddToGroup(file);

		if (!group.Header.IsCollapsed) {
			rows.Insert(HeaderIndex(type) + group.Files.Count, file);
		}

		return created;
	}

	// Folds a type into its header row, or unfolds it; remembered.
	public void Fold(FileListItem header, bool collapse) {
		if (header.Extension is not { } type || header.IsCollapsed == collapse || !groups.TryGetValue(type, out var group)) {
			return;
		}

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

	// Where a type's header row is: after every type before it, each one
	// row plus its files unless folded.
	public int HeaderIndex(string type) {
		var index = 0;

		foreach (var before in order) {
			if (string.Equals(before, type, StringComparison.OrdinalIgnoreCase)) {
				return index;
			}

			var (header, files) = groups[before];
			index += 1 + (header.IsCollapsed ? 0 : files.Count);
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
public sealed class FilesPanel : PanelLogic {
	public const string Id = "files";
	private const string StateKey = "files";
	private const int MaxItems = 100_000;
	private const int BatchSize = 500;

	private static readonly (string Label, int Depth)[] Depths = [
		("This folder", 0),
		("+1 level", 1),
		("+2 levels", 2),
		("All subfolders", -1)
	];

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

	private readonly ObservableCollection<FileListItem> items = [];
	private readonly List<Control> controls = [];
	private string? pendingSelect;   // a file to select once it's listed (PanelKeys.Reveal)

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
	private IReadOnlyDictionary<string, (FileListItem Header, List<FileListItem> Files)> groups => types.Groups;

	private PanelStyle style = new();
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
		foldButton.Click += (_, _) => FoldAll(groups.Values.Any(group => !group.Header.IsCollapsed));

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

	// --- files something just made (PanelKeys.Created) ----------------------------------------------
	// Their folder shown, the files picked (the list goes to picking-several, so "Copy paths" has them all) and
	// tinted, until the folder changes.

	private HashSet<string> madeFiles = [];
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

	// --- the gear (its settings) and ⟳ -------------------------------------------------

	private const string ShowFoldersKey = "showFolders";

	public override PanelSettingsPage? SettingsPage { get; } = new("Files", PanelIcon.Gear, [
		new PanelSetting(ShowFoldersKey, "Show folders", "on", [
			new PanelSettingChoice("on", "On", "The folder's own subfolders, first, under \"Folders\" - double-click one to open it"),
			new PanelSettingChoice("off", "Off", "Files only")
		])
	]);

	protected override void OnSettingChanged(string key) {
		if (key == ShowFoldersKey) {
			Rescan();
		}
	}

	// ⟳: the folder listed again.
	public override bool CanRefresh => true;

	public override Task RefreshAsync(CancellationToken cancellationToken) {
		Rescan();
		return Task.CompletedTask;
	}

	// --- listing ---------------------------------------------------------

	private void OnExplorerFolderChanged(string selected) {
		// Already listing it (e.g. the explorer re-selecting on startup).
		if (folder is not null && PanelKit.SamePath(folder, selected, Host.PathComparison)) {
			return;
		}

		ShowFolder(selected);
	}

	private void ShowFolder(string? path) {
		// Another folder: the tint of what was made goes (ShowCreated puts it back on, once this is called).
		if (folder is null || path is null || !PanelKit.SamePath(folder, path, Host.PathComparison)) {
			madeFiles = [];
			pickMade = false;
		}

		// Locked: wherever you go yourself is where it is locked now.
		if (locked && path is not null && saved.LockedFolder != path) {
			saved.LockedFolder = path;
			Save();
		}

		folder = path;
		folderLabel.Text = path ?? "";
		ToolTipService.SetToolTip(folderLabel, path);
		Rescan();
	}

	private void Rescan() {
		ScanAsync().Forget(Host, "Listing files");
	}

	// Waits for a pause in typing before listing again.
	private async Task FilterChangedAsync() {
		var version = ++filterVersion;
		await Task.Delay(300);

		if (version == filterVersion && !disposed) {
			Rescan();
		}
	}

	private async Task ScanAsync() {
		scan?.Cancel();
		var source = new CancellationTokenSource();
		scan = source;
		var token = source.Token;
		var version = ++scanVersion;

		icons?.Cancel();
		icons = null;
		types.Clear();
		UpdateCopyButton();

		if (folder is null) {
			status.Text = "Select a folder in the Folders panel.";
			stopButton.Visibility = Visibility.Collapsed;
			return;
		}

		var listed = folder;
		var depth = Depths[Math.Max(0, depthBox.SelectedIndex)].Depth;
		var pattern = Pattern(filterBox.Text);
		var showHidden = Host.Settings<PanelSettings>().ShowHiddenFolders;

		// Bounded: the lister waits while the UI catches up, so memory
		// stays flat however fast the disk is.
		var channel = Channel.CreateBounded<List<FileListItem>>(new BoundedChannelOptions(4) {
			SingleReader = true,
			SingleWriter = true
		});

		status.Text = "Listing…";
		stopButton.Visibility = Visibility.Visible;

		var showFolders = Setting(ShowFoldersKey) == "on";
		var lister = Task.Run(() => ListEntries(listed, depth, pattern, showHidden, showFolders, channel.Writer, token), CancellationToken.None);
		var count = 0;

		try {
			await foreach (var batch in channel.Reader.ReadAllAsync(token)) {
				foreach (var item in batch) {
					AddToGroup(item);
				}

				RequestIcons(batch);
				count += batch.Count;
				status.Text = $"Listing… {count:N0} files, {groups.Count:N0} types";

				// Let input and rendering in between batches.
				await Task.Delay(10, token);
			}

			var (truncated, error) = await lister;

			if (version != scanVersion) {
				return;
			}

			status.Text = error is not null ? error
				: truncated ? $"Stopped at {MaxItems:N0} files - pick a smaller folder or depth, or filter by name."
				: count == 0 ? (pattern == "*" ? "No files here." : "No files match the filter.")
				: $"{count:N0} files, {groups.Count:N0} types - ▾ on a type's row folds it";

			SelectPending(final: true);
			SelectMade();
		}
		catch (OperationCanceledException) {
			// Superseded (another folder, depth or filter), Stop, or closed.
			if (version == scanVersion && !disposed) {
				status.Text = $"Stopped - {count:N0} files listed.";
			}
		}
		finally {
			if (version == scanVersion && !disposed) {
				stopButton.Visibility = Visibility.Collapsed;
			}
		}
	}

	// Thread pool. Streams batches into writer; returns whether MaxItems
	// cut it short, or the error that stopped it.
	private static (bool Truncated, string? Error) ListEntries(
		string root,
		int depth,
		string pattern,
		bool showHidden,
		bool showFolders,
		ChannelWriter<List<FileListItem>> writer,
		CancellationToken token) {

		try {
			var options = new EnumerationOptions {
				RecurseSubdirectories = depth != 0,
				MaxRecursionDepth = depth < 0 ? int.MaxValue : depth,

				// Skips folders it can't read (deep listings hit plenty)
				// instead of failing; the listed folder itself still throws.
				IgnoreInaccessible = true,
				AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
				MatchType = MatchType.Simple,
				MatchCasing = MatchCasing.CaseInsensitive,
				ReturnSpecialDirectories = false
			};

			var directory = new DirectoryInfo(root);

			if (!directory.Exists) {
				return (false, $"Not found: {root}");
			}

			IEnumerable<FileInfo> entries = directory.EnumerateFiles(pattern, options);

			// One level is cheap to sort by name. Deeper listings stream in
			// the order the disk gives them.
			if (depth == 0) {
				entries = entries
					.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
					.ToList();
			}

			var batch = new List<FileListItem>(BatchSize);
			var sinceFlush = Stopwatch.StartNew();
			var total = 0;

			// Its own subfolders first (the gear's "Show folders"), by name -
			// just this folder's, whatever the depth.
			if (showFolders) {
				var topOnly = new EnumerationOptions {
					RecurseSubdirectories = false,
					IgnoreInaccessible = true,
					AttributesToSkip = options.AttributesToSkip,
					MatchType = MatchType.Simple,
					MatchCasing = MatchCasing.CaseInsensitive,
					ReturnSpecialDirectories = false
				};

				foreach (var sub in directory.EnumerateDirectories(pattern, topOnly).OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)) {
					token.ThrowIfCancellationRequested();
					batch.Add(new FileListItem(sub.FullName, sub.Name, "", "", sub.LastWriteTime.ToString("yyyy-MM-dd HH:mm")) { IsFolder = true });
				}
			}

			void Flush() {
				if (batch.Count == 0) {
					return;
				}

				writer.WriteAsync(batch, token).AsTask().GetAwaiter().GetResult();
				batch = new List<FileListItem>(BatchSize);
				sinceFlush.Restart();
			}

			foreach (var entry in entries) {
				token.ThrowIfCancellationRequested();

				if (total == MaxItems) {
					Flush();
					return (true, null);
				}

				batch.Add(ToItem(root, entry));
				total++;

				// Full batches, or whatever arrived in the last 150 ms - a
				// slow (network) folder still shows something promptly.
				if (batch.Count >= BatchSize || sinceFlush.ElapsedMilliseconds > 150) {
					Flush();
				}
			}

			Flush();
			return (false, null);
		}
		catch (OperationCanceledException) {
			// The UI side reports the stop.
			return (false, null);
		}
		catch (Exception exception) when (
			exception is UnauthorizedAccessException or IOException or System.Security.SecurityException) {

			return (false, $"Can't list {root}: {exception.Message}");
		}
		finally {
			writer.TryComplete();
		}
	}

	private static FileListItem ToItem(string root, FileInfo file) {
		var relative = file.DirectoryName is { } parent ? Path.GetRelativePath(root, parent) : ".";

		return new FileListItem(
			file.FullName,
			file.Name,
			relative == "." ? "" : relative,
			FormatSize(file.Length),
			file.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
			file.Length);
	}

	// --- file types ------------------------------------------------------

	private void AddToGroup(FileListItem file) {
		if (madeFiles.Count > 0 && madeFiles.Contains(file.Path)) {
			file.Highlight = MadeBrush();
		}

		if (types.Add(file) is { } newHeader) {
			newHeader.Toggle = new ActionCommand(() => Fold(newHeader, !newHeader.IsCollapsed));
			RequestHeaderIcon(newHeader, file);
		}
	}

	// The file another panel asked to show: unfold its type, select it and
	// scroll to it. final: the listing's done - if it isn't there (the
	// filter or depth leaves it out), say so and stop waiting for it.
	private void SelectPending(bool final) {
		if (pendingSelect is not { } wanted) {
			return;
		}

		foreach (var (header, members) in groups.Values) {
			if (members.FirstOrDefault(file => PanelKit.SamePath(file.Path, wanted, Host.PathComparison)) is not { } match) {
				continue;
			}

			pendingSelect = null;

			if (header.IsCollapsed) {
				Fold(header, collapse: false);
			}

			list.SelectedItem = match;
			list.ScrollIntoView(match);
			return;
		}

		if (final) {
			pendingSelect = null;
			status.Text = $"{Path.GetFileName(wanted)} isn't listed here - the name filter or depth leaves it out.";
		}
	}

	private void Fold(FileListItem header, bool collapse) {
		types.Fold(header, collapse);
		foldButton.Content = types.AnyOpen ? "⊟" : "⊞";
		Save();
	}

	private void FoldAll(bool collapse) {
		types.FoldAll(collapse);
		foldButton.Content = types.AnyOpen ? "⊟" : "⊞";
		Save();
	}

	// --- picking several, copying paths -----------------------------------

	private void SetSelecting(bool on) {
		selecting = on;
		selectToggle.IsChecked = on;
		list.SelectionMode = on ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
		UpdateCopyButton();
	}

	private static bool KeyIsDown(VirtualKey key) {
		return Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
	}

	// Ctrl+click or Shift+click on a file or folder while picking several is off: it's turned on, and
	// what was clicked is picked along with the row that was selected before (Ctrl: those two;
	// Shift: every row from that one to this one, as the list shows them).
	private void PickWithModifier(FileListItem clicked, bool shift) {
		var before = ReferenceEquals(anchor, clicked) ? anchorBefore : anchor;
		SetSelecting(true);
		syncingSelection = true;

		try {
			list.SelectedItems.Clear();

			var from = before is null ? -1 : items.IndexOf(before);
			var to = items.IndexOf(clicked);

			if (shift && from >= 0 && to >= 0) {
				for (var index = Math.Min(from, to); index <= Math.Max(from, to); index++) {
					if (!items[index].IsGroup) {
						list.SelectedItems.Add(items[index]);
					}
				}
			} else {
				if (before is not null && !ReferenceEquals(before, clicked) && from >= 0) {
					list.SelectedItems.Add(before);
				}

				list.SelectedItems.Add(clicked);
			}
		}
		finally {
			syncingSelection = false;
		}

		anchorBefore = before;
		anchor = clicked;
		UpdateCopyButton();
	}

	// The files picked: a type's header stands for all its files (folded too).
	private List<string> SelectedPaths() {
		var picked = list.SelectedItems.OfType<FileListItem>().ToList();

		return picked
			.SelectMany(item => item.IsGroup && item.Extension is { } type && groups.TryGetValue(type, out var group)
				? group.Files
				: [item])
			.Where(item => !item.IsGroup)
			.Select(item => item.Path)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	private void UpdateCopyButton() {
		var count = list.SelectedItems.Count == 0 ? 0 : SelectedPaths().Count;
		copyButton.Content = count > 1 ? $"Copy paths ({count:N0})" : "Copy path";
		copyButton.IsEnabled = count > 0;
	}

	private async Task CopySelectedPathsAsync() {
		var paths = SelectedPaths();

		if (paths.Count == 0) {
			return;
		}

		Host.CopyText(string.Join(Environment.NewLine, paths));
		copyButton.Content = $"Copied {paths.Count:N0} ✓";
		await Task.Delay(1500);

		if (!disposed) {
			UpdateCopyButton();
		}
	}

	// Ticking a type's header ticks its shown files too (and unticking, unticks).
	private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) {
		if (syncingSelection) {
			return;
		}

		if (!selecting && e.AddedItems.OfType<FileListItem>().FirstOrDefault(item => !item.IsGroup) is { } now) {
			anchorBefore = anchor;
			anchor = now;
		} else if (!selecting && e.AddedItems.Count == 0 && e.RemovedItems.Count > 0) {
			// Unpicked (a Ctrl+click on the selected row): nothing was selected before the next click.
			anchorBefore = null;
		}

		if (selecting) {
			syncingSelection = true;

			try {
				foreach (var header in e.AddedItems.OfType<FileListItem>().Where(item => item.IsGroup)) {
					foreach (var file in groups[header.Extension!].Files.Where(file => !header.IsCollapsed && !list.SelectedItems.Contains(file))) {
						list.SelectedItems.Add(file);
					}
				}

				foreach (var header in e.RemovedItems.OfType<FileListItem>().Where(item => item.IsGroup)) {
					foreach (var file in groups[header.Extension!].Files.Where(list.SelectedItems.Contains)) {
						list.SelectedItems.Remove(file);
					}
				}
			}
			finally {
				syncingSelection = false;
			}
		}

		UpdateCopyButton();
	}

	// One click on a type's header row folds or unfolds it (when not
	// picking). The chevron is a button of its own, which works while
	// picking too.
	private void OnTapped(object sender, TappedRoutedEventArgs e) {
		// Ctrl or Shift on a row while picking several is off: it turns on, with that row picked (see PickWithModifier).
		if (!selecting && !OnButton(e.OriginalSource as DependencyObject)) {
			var ctrl = KeyIsDown(VirtualKey.Control);
			var shift = KeyIsDown(VirtualKey.Shift);

			if ((ctrl || shift) && (e.OriginalSource as FrameworkElement)?.DataContext is FileListItem { IsGroup: false } clicked) {
				PickWithModifier(clicked, shift);
				e.Handled = true;
				return;
			}
		}

		if (selecting || OnButton(e.OriginalSource as DependencyObject)) {
			return;
		}

		if ((e.OriginalSource as FrameworkElement)?.DataContext is FileListItem { IsGroup: true } header) {
			Fold(header, !header.IsCollapsed);
			e.Handled = true;
		}
	}

	private bool OnButton(DependencyObject? element) {
		for (; element is not null && element != list; element = VisualTreeHelper.GetParent(element)) {
			if (element is ButtonBase) {
				return true;
			}
		}

		return false;
	}

	internal static string FormatSize(long bytes) {
		string[] units = ["B", "KB", "MB", "GB", "TB"];
		double size = bytes;
		var unit = 0;

		while (size >= 1024 && unit < units.Length - 1) {
			size /= 1024;
			unit++;
		}

		return unit == 0 ? $"{bytes} B" : $"{size:0.#} {units[unit]}";
	}

	// Plain text matches anywhere in the name; * and ? are wildcards.
	private static string Pattern(string text) {
		var trimmed = text.Trim();

		return trimmed.Length == 0 ? "*"
			: trimmed.IndexOfAny(['*', '?']) >= 0 ? trimmed
			: $"*{trimmed}*";
	}

	// --- actions ---------------------------------------------------------

	private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) {
		if ((e.OriginalSource as FrameworkElement)?.DataContext is FileListItem { IsGroup: false } item) {
			Open(item);
			e.Handled = true;
		}
	}

	// A type's header: fold it, fold them all, copy its paths, or list only it.
	private void ShowTypeMenu(FileListItem header, RightTappedRoutedEventArgs e) {
		var menu = new MenuFlyout();
		var files = groups.TryGetValue(header.Extension!, out var group) ? group.Files : [];

		void Add(string text, Action action) {
			var menuItem = new MenuFlyoutItem { Text = text };
			menuItem.Click += (_, _) => action();
			menu.Items.Add(menuItem);
		}

		Add(header.IsCollapsed ? $"Unfold {header.Name}" : $"Fold {header.Name} into one line", () => Fold(header, !header.IsCollapsed));
		Add("Fold every type", () => FoldAll(collapse: true));
		Add("Unfold every type", () => FoldAll(collapse: false));
		menu.Items.Add(new MenuFlyoutSeparator());
		Add($"Copy the paths of all {files.Count:N0} {header.Name} files", () => Host.CopyText(string.Join(Environment.NewLine, files.Select(file => file.Path))));

		if (header.Extension!.Length > 0) {
			Add($"List only {header.Name} files", () => filterBox.Text = "*" + header.Extension);
		}

		menu.ShowAt(list, e.GetPosition(list));
		e.Handled = true;
	}

	// Opens a file in its default app.
	// A file opens with its app; a folder opens here (and in Folders).
	private void Open(FileListItem item) {
		if (item.IsFolder) {
			PanelActions.ShowInFoldersAndFiles(Host, item.Path);
			ShowFolder(item.Path);
			return;
		}

		Host.OpenPath(item.Path);
	}

	private static string FolderOf(FileListItem item) {
		return Path.GetDirectoryName(item.Path) ?? item.Path;
	}

	private void OnRightTapped(object sender, RightTappedRoutedEventArgs e) {
		if ((e.OriginalSource as FrameworkElement)?.DataContext is not FileListItem item) {
			return;
		}

		if (item.IsGroup) {
			ShowTypeMenu(item, e);
			return;
		}

		// Picking several: keep them picked; the menu adds copying them all.
		if (!selecting) {
			list.SelectedItem = item;
		}

		var target = Host.ActiveCommandWindowId is { } id ? Host.CommandWindows.FirstOrDefault(window => window.Id == id) : null;
		var itemFolder = FolderOf(item);
		const string where = " (its folder)";
		var menu = new MenuFlyout();

		void Add(string text, Action action) {
			var menuItem = new MenuFlyoutItem { Text = text };
			menuItem.Click += (_, _) => action();
			menu.Items.Add(menuItem);
		}

		Add("Open", () => Open(item));
		Add("Open in Text editor", () => PanelActions.OpenInEditor(Host, item.Path));
		menu.Items.Add(new MenuFlyoutSeparator());

		Add($"Set as folder in {target?.Title ?? "a new command window"}{where}", () => {
			if (target is not null) {
				Host.ActivateCommandWindow(target.Id);
				Host.SetFolderAsync(target.Id, itemFolder).Forget(Host, "Setting a folder");
			} else {
				Host.OpenCommandWindow(itemFolder);
			}
		});

		Add($"Open command window here{where}", () => Host.OpenCommandWindow(itemFolder));
		menu.Items.Add(new MenuFlyoutSeparator());

		Add("Copy path", () => Host.CopyText(item.Path));
		Add("Copy name", () => Host.CopyText(item.Name));

		if (selecting && SelectedPaths() is { Count: > 1 } picked) {
			Add($"Copy the {picked.Count:N0} selected paths", () => Host.CopyText(string.Join(Environment.NewLine, picked)));
		}

		// The file selected in Explorer (its folder, elsewhere).
		Add($"Show in {Host.FileManagerName}", () => PanelActions.RevealFile(Host, item.Path));

		menu.ShowAt(list, e.GetPosition(list));
		e.Handled = true;
	}
}
