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
	// --- the icon a worker gives its folder --------------------------------------------------------
	// A worker with an icon (Workers panel > right-click > Icon) hands it to the folder its .wrk is in: the row shows that
	// picture in place of the shell's folder icon (still dimmed when cut, like any icon). A theme's picture is drawn in the
	// background (IconRender), so the shell's icon stays until it is there. The folder-to-icon map is read from the saved
	// worker looks and kept for a few seconds; the Workers panel posts WorkerIcons.ChangedKey when a choice changes.
	private Dictionary<string, WorkerIconSpec>? folderIcons;
	private DateTime folderIconsRead;

	private Dictionary<string, WorkerIconSpec> FolderIcons() {
		if (folderIcons is null || DateTime.UtcNow - folderIconsRead > FolderIconsFresh) {
			folderIcons = WorkerIcons.FolderMap(Host);
			folderIconsRead = DateTime.UtcNow;
		}

		return folderIcons;
	}

	private void ApplyOwnIcon(FolderEntry entry) {
		if (entry.IsFile) {
			return;
		}

		var map = FolderIcons();
		WorkerIconSpec? spec = null;

		if (map.Count > 0) {
			try {
				map.TryGetValue(WorkerIcons.FolderKey(entry.Path), out spec);
			}
			catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
				// Not a path that has a key: no icon of its own.
			}
		}

		if (spec is null) {
			entry.OwnIcon = null;
			ownIconFolders.Remove(entry.Path);
			return;
		}

		if (WorkerIcons.PathOf(spec) is { } have) {
			ownIconFolders[entry.Path] = "loading";
			entry.OwnIcon = WorkerIcons.Open(have, image => entry.OwnIcon = image, what => ownIconFolders[entry.Path] = what);
			return;
		}

		// Not drawn yet: the shell's icon until it is (one render at a time, in the background).
		entry.OwnIcon = null;
		ownIconFolders.Remove(entry.Path);
		var key = spec.Key;

		WorkerIcons.Request(spec, path => View.DispatcherQueue.TryEnqueue(() => {
			if (!disposed && path is not null && FolderIcons().TryGetValue(WorkerIcons.FolderKey(entry.Path), out var now) && now.Key == key) {
				ownIconFolders[entry.Path] = "loading";
				entry.OwnIcon = WorkerIcons.Open(path, image => entry.OwnIcon = image, what => ownIconFolders[entry.Path] = what);
			}
		}));
	}

	// Every folder row already in the tree gets its own icon (or loses it): after a worker's icon changed.
	private void RefreshOwnIcons() {
		if (disposed) {
			return;
		}

		folderIcons = null;

		void Walk(IList<TreeViewNode> nodes) {
			foreach (var node in nodes) {
				if (node.Content is FolderEntry { IsFile: false } entry) {
					ApplyOwnIcon(entry);
				}

				Walk(node.Children);
			}
		}

		Walk(tree.RootNodes);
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

		var (folders, files, databases, workers, failed) = await Task.Run(() => {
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
						.Where(file => !IsDbPath(file.Name) && !IsWorkerPath(file.Name))
						.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
						.Select(file => file.FullName)
						.Take(MaxFilesPerFolder + 1)
						.ToList()
					: [];

				// Databases show in every folder (not only with "Show files"): a storage folder of their own kind.
				var databaseList = DbSummary.Extensions
					.SelectMany(extension => directory.EnumerateFiles("*" + extension, options))
					.Where(file => IsDbPath(file.Name))
					.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
					.Select(file => file.FullName)
					.Take(MaxFilesPerFolder)
					.ToList();

				// Workers show in every folder too (FoldersPanel.Workers.cs): a grouping of what a worker does and asks.
				var workerList = ListWorkers(directory, options);

				return (folderList.Zip(peeked).ToList(), fileList, databaseList, workerList, false);
			}
			catch (Exception exception) when (
				exception is UnauthorizedAccessException or IOException or System.Security.SecurityException) {

				return (new List<(string, bool?)>(), new List<string>(), new List<string>(), new List<WorkerRow>(), true);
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

		foreach (var worker in workers) {
			var made = CreateWorkerNode(worker);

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
					|| DbSummary.Extensions.Any(extension => directory.EnumerateFiles("*" + extension, options).Any(file => IsDbPath(file.Name)))
					|| HasWorkerFiles(directory, options);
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
}
