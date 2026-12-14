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

public sealed partial class FoldersPanel
{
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
		ApplyOwnIcon(entry);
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
}
