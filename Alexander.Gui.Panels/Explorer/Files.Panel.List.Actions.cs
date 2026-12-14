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

public sealed partial class FilesPanel
{
	// --- the gear (its settings) and ⟳ -------------------------------------------------

	private const string ShowFoldersKey = "showFolders";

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
