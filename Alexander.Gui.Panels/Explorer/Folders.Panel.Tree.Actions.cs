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

	// Right-click offers the actions for the row under the pointer: it is the target of the menu and nothing more -
	// not selected, not opened or folded, no other panel told. (A folder selected here makes the Files, Git and Database
	// panels follow it and brings its command window forward, which changes the Workers list.) For a file the actions
	// apply to its folder.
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

		// The tree may have selected the row itself on the press: that is put back. Picking several: the ticks
		// stay as they are; the menu acts on the row clicked, plus copying everything ticked.
		KeepSelectionAfterRightPress(node);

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
					Rebuild();
				});
			} else {
				Add("Bookmark", () => {
					saved.Bookmarks.Add(path);
					Save();
					Rebuild();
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

	// The last press on the tree: which button, and when. A right press is for the menu, so the tree's own click handling
	// (ItemInvoked) ignores it instead of picking the folder and opening or folding it.
	private bool lastPressRight;
	private long lastPressAt;

	// The node selected now and the one before it, and when that last changed (single selection).
	private TreeViewNode? selectedNow;
	private TreeViewNode? selectedBefore;
	private long selectedChangedAt;

	private void OnTreePointerPressed(object sender, PointerRoutedEventArgs e) {
		lastPressRight = e.GetCurrentPoint(tree).Properties.IsRightButtonPressed;
		lastPressAt = Environment.TickCount64;

		// The row has handled the press (and maybe selected itself) by the time it gets here.
		if (lastPressRight && !selecting) {
			var source = e.OriginalSource as DependencyObject;

			while (source is not null and not TreeViewItem) {
				source = VisualTreeHelper.GetParent(source);
			}

			if (source is TreeViewItem item && tree.NodeFromContainer(item) is { Content: FolderEntry } node) {
				KeepSelectionAfterRightPress(node);
			}
		}
	}

	// ItemInvoked is a click on a row; one made by the right button (still down, or pressed a moment ago) is not.
	private bool IsRightClickInvoke() {
		return KeyIsDown(Windows.System.VirtualKey.RightButton) || (lastPressRight && Environment.TickCount64 - lastPressAt < 400);
	}

	private void NoteSelectionChanged() {
		if (!ReferenceEquals(selectedNow, tree.SelectedNode)) {
			selectedBefore = selectedNow;
			selectedNow = tree.SelectedNode;
			selectedChangedAt = Environment.TickCount64;
		}
	}

	// A right press on a row can make the tree select it. The row should only be the target of the menu, so a selection
	// that came with this very press (not an older one: Reveal, a left click a moment ago) goes back to what it was.
	private void KeepSelectionAfterRightPress(TreeViewNode clicked) {
		if (selecting || !lastPressRight || !ReferenceEquals(tree.SelectedNode, clicked) || ReferenceEquals(selectedBefore, clicked)
			|| selectedChangedAt < lastPressAt - 60) {
			return;
		}

		trace?.Log($"Right press selected '{clicked.Content}': put back");
		var before = selectedBefore;

		try {
			if (before is null) {
				tree.SelectedNodes.Clear();
			} else {
				tree.SelectedNode = before;
			}
		}
		catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) {
			trace?.Log($"Putting the selection back failed: {exception.Message}");
		}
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

		Add("New database…", () => NewDataFileAsync(node, entry, project: false));
		Add("New project…", () => NewDataFileAsync(node, entry, project: true));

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

	// A new database (.adb) or project (.apj) in a folder. The Core makes the file (db.new / db.load: the Shells keep database files
	// and lock them), so nothing is written here; the folder is then listed again. Never over a file that is there already
	// (db.load would replace it).
	private async Task NewDataFileAsync(TreeViewNode node, FolderEntry entry, bool project) {
		var folder = entry.Path;
		var kind = project ? "project" : "database";
		var extension = project ? ProjectFile.Extension : DbSummary.Extension;

		if (await AskNameAsync($"New {kind} in {PanelKit.DisplayName(folder)}", project ? "Project name" : "Database name") is not { } name) {
			return;
		}

		var fileName = name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name : name + extension;
		var path = Path.Combine(folder, fileName);

		if (File.Exists(path)) {
			status.Text = $"{fileName} is already in {PanelKit.DisplayName(folder)}: nothing was changed.";
			return;
		}

		if (!Host.CommandWindows.Any(window => window.IsReady)) {
			status.Text = $"A {kind} is made by a command window's Shell, and none is ready yet. Open a command window (or wait for one to start) and try again.";
			return;
		}

		var title = Path.GetFileNameWithoutExtension(fileName);
		var payload = project ? ProjectFile.NewPayload(path, title) : new JsonObject { ["file"] = path, ["name"] = title };
		await Host.CallAsync(project ? "db.load" : "db.new", payload.ToJsonString(), CancellationToken.None);
		await ReloadAsync(node, entry);
		status.Text = $"Made {fileName} in {PanelKit.DisplayName(folder)}. Open it in the {(project ? "Projects" : "Database")} panel.";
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
