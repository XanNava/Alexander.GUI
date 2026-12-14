using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Workers;

public sealed partial class WorkersListPanel
{
	// --- a worker's own look: colour and banner picture ------------------------------

	// "Set colour": the palette (a dot in each colour), and a custom one in the dialog.
	private MenuFlyoutSubItem ColourMenu(WorkerListItem item) {
		var sub = new MenuFlyoutSubItem { Text = "Set colour" };

		foreach (var (name, code) in WorkerLooks.Palette) {
			var entry = new MenuFlyoutItem {
				Text = name,
				Icon = new FontIcon { Glyph = "●", FontFamily = new FontFamily("Segoe UI"), Foreground = new SolidColorBrush(WorkerColors.Parse(code)!.Value) }
			};

			entry.Click += (_, _) => ChangeLook(item, look => look.Color = code);
			sub.Items.Add(entry);
		}

		sub.Items.Add(new MenuFlyoutSeparator());
		var custom = new MenuFlyoutItem { Text = "Custom colour…" };
		ToolTipService.SetToolTip(custom, "Any colour (#RRGGBB or #AARRGGBB) - opens the row look dialog with a preview");
		custom.Click += (_, _) => EditLookAsync(item).Forget(Host, "Row look");
		sub.Items.Add(custom);
		return sub;
	}

	// "Icon": a picture drawn by a theme's HTML/CSS page from the worker's name (rendered in the background by Chrome and
	// kept, see IconRender), or a picture file of your own. It shows at the row's left, beside the eye - a sub-worker
	// takes its parent's unless it has one of its own - and the folder the worker's .wrk is in takes it as its icon in
	// the Storage tree (switch off per worker).
	private MenuFlyoutSubItem IconMenu(WorkerListItem item) {
		var sub = new MenuFlyoutSubItem { Text = "Icon" };
		var own = item.Style?.Icon;
		var isSub = item.Depth > 0;

		FontIcon? Tick(bool on) {
			return on ? new FontIcon { Glyph = "✓", FontFamily = new FontFamily("Segoe UI") } : null;
		}

		foreach (var theme in WorkerIcons.Themes()) {
			var name = IconRender.DisplayName(theme);
			var entry = new MenuFlyoutItem { Text = $"{name} (generated)", Icon = Tick(string.Equals(own, theme, StringComparison.OrdinalIgnoreCase)) };
			ToolTipService.SetToolTip(entry, $"An icon drawn from this worker's name by the {name} theme's page (HTML/CSS, rendered once by Chrome and kept). Shown beside the row, and as the icon of its folder in Storage.");

			entry.Click += (_, _) => {
				ChangeLook(item, look => {
					look.Icon = theme;
					look.IconSeed ??= WorkerIcons.SeedOf(item.Name);
					look.IconFile = null;
				});

				if (IconRender.PageOf(theme) is null) {
					Host.Report($"The {name} theme has no icon page yet ({theme}\\icon.html) - the row shows a plain tile until there is one.", isError: false);
				}
			};

			sub.Items.Add(entry);
		}

		var image = new MenuFlyoutItem { Text = "Image file…", Icon = Tick(own == WorkerRowLook.IconImage) };
		ToolTipService.SetToolTip(image, "A picture of your own as this worker's icon (copied into Alexander's own folder)");
		image.Click += (_, _) => PickIconImageAsync(item).Forget(Host, "Icon");
		sub.Items.Add(image);

		sub.Items.Add(new MenuFlyoutSeparator());

		var folder = new ToggleMenuFlyoutItem { Text = "Also the folder's icon (Storage)", IsChecked = item.Style?.IconForFolder ?? true, IsEnabled = item.IconSpec is { Inherited: false } };
		ToolTipService.SetToolTip(folder, "The folder this worker's .wrk is in gets the same icon in the Storage panel's tree (when two workers in a folder have one, the higher in the list wins)");
		folder.Click += (_, _) => ChangeLook(item, look => look.IconForFolder = folder.IsChecked);
		sub.Items.Add(folder);

		sub.Items.Add(new MenuFlyoutSeparator());

		if (isSub) {
			var same = new MenuFlyoutItem { Text = "Same as the parent", IsEnabled = !string.IsNullOrEmpty(own) };
			ToolTipService.SetToolTip(same, "Takes the parent worker's icon (if it has one)");
			same.Click += (_, _) => ChangeLook(item, look => { look.Icon = null; look.IconFile = null; });
			sub.Items.Add(same);
		}

		var none = new MenuFlyoutItem { Text = "None", IsEnabled = item.IconSpec is not null || own == WorkerRowLook.IconNone };
		ToolTipService.SetToolTip(none, isSub ? "No icon, not even its parent's" : "Takes this worker's icon away");
		none.Click += (_, _) => ChangeLook(item, look => { look.Icon = isSub ? WorkerRowLook.IconNone : null; look.IconFile = null; });
		sub.Items.Add(none);
		return sub;
	}

	private async Task PickIconImageAsync(WorkerListItem item) {
		if (await FilePicker.PickFilesAsync("Pick an icon image", Path.GetDirectoryName(item.Path)) is not { Count: > 0 } files) {
			return;
		}

		if (!ImagePicker.IsImage(files[0])) {
			Host.Report($"Not an image file that exists: {files[0]}", isError: true);
			return;
		}

		string kept;

		try {
			kept = WorkerLooks.Import(files[0]);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't keep that picture: {exception.Message}", isError: true);
			return;
		}

		ChangeLook(item, look => {
			look.Icon = WorkerRowLook.IconImage;
			look.IconFile = kept;
		});
	}

	// The themes' pictures for the rows that have none yet, drawn in the background one at a time (IconRender); each
	// shows as soon as it is there. Rows asking for the same picture share one render.
	private void RequestIcons() {
		var asked = new HashSet<string>();

		foreach (var item in workers.ToList()) {
			if (item.IconSpec is not { IsImage: false } spec || item.IconPath is not null || !asked.Add(spec.Key)) {
				continue;
			}

			var key = spec.Key;
			iconsAsked++;

			var stopped = WorkerIcons.Request(spec, path => View.DispatcherQueue.TryEnqueue(() => {
				if (!disposed) {
					AttachIcon(key, path);
				}
			}));

			if (stopped is not null) {
				foreach (var row in workers.Where(row => row.IconSpec?.Key == key)) {
					row.IconStatus = stopped;
				}
			} else {
				foreach (var row in workers.Where(row => row.IconSpec?.Key == key && row.IconPath is null)) {
					row.IconStatus = "rendering";
				}
			}
		}
	}

	private void AttachIcon(string key, string? path) {
		foreach (var item in workers.Where(item => item.IconSpec?.Key == key)) {
			if (path is not null) {
				item.SetIcon(path);
				item.IconStatus = "picture (rendered)";
			} else {
				item.IconStatus = $"plain tile: {(IconRender.LastError.Length > 0 ? IconRender.LastError : "no picture")}";
			}
		}
	}

	// Changes one worker's look and saves it: nothing is kept for a worker with no colour, no picture and no icon.
	private void ChangeLook(WorkerListItem item, Action<WorkerRowLook> change) {
		var state = Host.LoadState<WorkerLooksState>(LooksKey);
		var key = WorkerLooks.KeyOf(item.Path);
		var before = state.Workers.TryGetValue(key, out var have) ? have : null;
		var look = before?.Copy() ?? new WorkerRowLook();
		change(look);
		StoreLook(state, key, before, look);
	}

	private void StoreLook(WorkerLooksState state, string key, WorkerRowLook? before, WorkerRowLook look) {
		if (look.IsPlain()) {
			state.Workers.Remove(key);
		} else {
			state.Workers[key] = look;
		}

		Host.SaveState(LooksKey, state);

		// A picture nobody uses any more goes from Alexander's folder.
		if (before?.Image is { Length: > 0 } old && !string.Equals(old, look.Image, StringComparison.OrdinalIgnoreCase)) {
			WorkerLooks.Release(old, state);
		}

		if (before?.IconFile is { Length: > 0 } oldIcon && !string.Equals(oldIcon, look.IconFile, StringComparison.OrdinalIgnoreCase)) {
			WorkerLooks.Release(oldIcon, state);
		}

		Fill();
		RefreshBanners();

		// The Storage tree reads the folders' icons again.
		Host.Shared.Post(WorkerIcons.ChangedKey, DateTime.UtcNow.Ticks.ToString());
	}

	private async Task EditLookAsync(WorkerListItem item) {
		if (colors is null) {
			return;
		}

		var list = Part<ListView>("WorkerList");
		var container = list.ContainerFromItem(item) as FrameworkElement;
		var width = container is { ActualWidth: > 0 } ? container.ActualWidth : Math.Max(list.ActualWidth - 16, 320);
		var height = container is { ActualHeight: > 0 } ? container.ActualHeight : 46;
		var key = WorkerLooks.KeyOf(item.Path);
		var start = Host.LoadState<WorkerLooksState>(LooksKey).Workers.TryGetValue(key, out var have) ? have.Copy() : new WorkerRowLook();

		if (await WorkerLookDialog.AskAsync(Host, colors, item, start, width, height) is not { } result) {
			return;
		}

		// Read again: the state may have changed while the dialog was open.
		var state = Host.LoadState<WorkerLooksState>(LooksKey);
		StoreLook(state, key, state.Workers.TryGetValue(key, out var before) ? before : null, result);
		Host.Report(result.IsPlain() ? $"{item.Name} has no look of its own now." : $"Saved {item.Name}'s look.", isError: false);
	}

	// A row's banner picture and hover light, put in when the list makes or reuses its container (item null:
	// the container goes back to the pool).
	private void ApplyRow(ListViewItem? container, WorkerListItem? item) {
		if (container is null) {
			return;
		}

		rowsPrepared++;
		HookHover(container);

		if (WorkerRowVisuals.FindTagged(container, "rowbody") is not Grid body) {
			// The template isn't built yet (a new row): once it has loaded.
			if (item is not null) {
				rowsWaited++;

				void Loaded(object sender, RoutedEventArgs e) {
					container.Loaded -= Loaded;
					ApplyRow(container, container.Content as WorkerListItem ?? item);
				}

				container.Loaded += Loaded;
			}

			return;
		}

		rowsFound++;
		var banner = body.Children.OfType<BannerView>().FirstOrDefault();

		if (banner is null) {
			if (item?.BannerFile is null) {
				return;
			}

			banner = new BannerView();
			body.Children.Insert(0, banner);
		}

		banner.Show(item?.BannerFile, item?.Style, item?.Disabled ?? false, item is null ? null : status => item.BannerStatus = status);

		if (item is not null) {
			item.BannerStatus = banner.Status;
		}
	}

	// Every row there is now is told its state again (Normal / Selected), then gets its banner.
	private void RefreshRowStates() {
		if (disposed || Host.Input.IsBlocked) {
			return;
		}

		var list = Part<ListView>("WorkerList");

		foreach (var item in workers) {
			if (list.ContainerFromItem(item) is ListViewItem container) {
				VisualStateManager.GoToState(container, container.IsSelected ? "Selected" : "Normal", false);
			}
		}

		RefreshBanners();
	}

	// Every row there is now gets its banner (after a look changed; rows made later come through ContainerContentChanging).
	private void RefreshBanners() {
		var list = Part<ListView>("WorkerList");

		foreach (var item in workers) {
			if (list.ContainerFromItem(item) is ListViewItem container) {
				ApplyRow(container, item);
			}
		}
	}

	// The light a row with a colour or a picture shows under the pointer (the list's own hover is hidden behind
	// its colour). Once per container.
	private static void HookHover(ListViewItem container) {
		if (container.Tag is "hooked") {
			return;
		}

		container.Tag = "hooked";
		container.PointerEntered += (_, _) => SetHover(container, on: true);
		container.PointerExited += (_, _) => SetHover(container, on: false);
	}

	private static void SetHover(ListViewItem container, bool on) {
		if (WorkerRowVisuals.FindTagged(container, "hover") is { } light) {
			light.Opacity = on ? 1 : 0;
		}
	}

	// A renamed worker keeps its look.
	private void RenameLook(string oldPath, string newPath) {
		var state = Host.LoadState<WorkerLooksState>(LooksKey);

		if (state.Workers.Remove(WorkerLooks.KeyOf(oldPath), out var look)) {
			state.Workers[WorkerLooks.KeyOf(newPath)] = look;
			Host.SaveState(LooksKey, state);
		}
	}


	private void CopyWorkers(string path) {
		var copied = new Dictionary<string, string> { ["top"] = Path.GetFileName(path) };
		var all = WithSubWorkers(path);

		foreach (var worker in all) {
			copied["wrk:" + Path.GetFileName(worker)] = File.ReadAllText(worker);

			if (File.Exists(WorkerLog.PathOf(worker))) {
				copied["log:" + Path.GetFileName(worker)] = File.ReadAllText(WorkerLog.PathOf(worker));
			}
		}

		Host.Shared.Post(ClipboardKey, copied);
		Host.Report($"Copied {Path.GetFileNameWithoutExtension(path)}{(all.Count > 1 ? $" and {all.Count - 1} sub-worker{(all.Count == 2 ? "" : "s")}" : "")} - right-click a Workers list to paste it", isError: false);
	}

	// A clone of the copied workers in this folder: same state (commands,
	// outputs, conversations, TODO lists, run state, run logs). Names taken
	// here get " (copy)"; links among the copies (sub-worker -> parent, TODO
	// -> sub-worker) follow the new names; the top one's parent link goes if
	// that parent isn't in this folder.
	private void PasteWorkers() {
		if (folder is null || !Directory.Exists(folder)) {
			Host.Report("Open a command window first: workers are pasted into its folder.", isError: true);
			return;
		}

		if (Clipboard() is not { } copied) {
			Host.Report("Nothing to paste - right-click a worker and Copy it first.", isError: true);
			return;
		}

		var names = copied.Keys.Where(key => key.StartsWith("wrk:", StringComparison.Ordinal)).Select(key => key[4..]).ToList();
		var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var name in names) {
			var stem = Path.GetFileNameWithoutExtension(name);
			var candidate = name;

			for (var number = 1; File.Exists(Path.Combine(folder, candidate)) || taken.Contains(candidate); number++) {
				candidate = $"{stem} (copy{(number == 1 ? "" : $" {number}")}){WorkerFile.Extension}";
			}

			taken.Add(candidate);
			renamed[name] = candidate;
		}

		var top = renamed[copied["top"]];

		try {
			foreach (var name in names) {
				var target = Path.Combine(folder, renamed[name]);
				File.WriteAllText(target, copied["wrk:" + name]);

				var file = WorkerFile.Load(target);

				if (!string.Equals(name, renamed[name], StringComparison.OrdinalIgnoreCase)) {
					file.Name = Path.GetFileNameWithoutExtension(renamed[name]);
				}

				if (file.Parent is { } parent) {
					file.Parent = renamed.TryGetValue(parent, out var newParent) ? newParent
						: File.Exists(Path.Combine(folder, parent)) ? parent
						: null;
				}

				foreach (var todo in file.Commands.SelectMany(command => command.Todos ?? [])) {
					if (todo.SplitTo is { } child && renamed.TryGetValue(child, out var newChild)) {
						todo.SplitTo = newChild;
					}
				}

				file.Save(target);

				if (copied.TryGetValue("log:" + name, out var log)) {
					var logPath = WorkerLog.PathOf(target);
					Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
					File.AppendAllText(logPath, log);
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			Host.Report($"Couldn't paste every worker into {folder}: {exception.Message}", isError: true);
		}

		Fill();
		Host.Shared.Post(WorkerKeys.Selected, Path.Combine(folder, top));
		Host.Report($"Pasted {Path.GetFileNameWithoutExtension(top)}{(names.Count > 1 ? $" and {names.Count - 1} sub-worker{(names.Count == 2 ? "" : "s")}" : "")} into {folder}", isError: false);
	}

	// Hides or shows a worker's sub-workers; remembered.
	private void Collapse(WorkerListItem item) {
		var state = Host.LoadState<WorkerCollapsedState>(CollapsedKey);
		var key = Path.GetFullPath(item.Path).ToLowerInvariant();

		if (state.Paths.RemoveAll(path => string.Equals(path, key, StringComparison.OrdinalIgnoreCase)) == 0) {
			state.Paths.Add(key);
		}

		Host.SaveState(CollapsedKey, state);
		Fill();
	}

	// The worker and all its sub-workers (at every level), parent first.
	private static List<string> WithSubWorkers(string path) {
		return WorkerTree.WithSubWorkers(path);
	}

	private static string? ParentOf(string path) {
		return WorkerTree.ParentOf(path);
	}

	private void Toggle(WorkerListItem item) {
		WorkerEye.Toggle(Host, item.Path, !item.Disabled);
	}

	private void Open(string path) {
		Host.Shared.Post(WorkerKeys.Selected, path);
		Host.ShowPanel("worker");
	}

	// A new sub-worker under parent: the parent unfolded (so it shows), then opened.
	private void AddSubWorker(string parent) {
		try {
			var path = WorkerFile.CreateSubWorker(parent);
			WorkerOrder.AppendLast(Host, path);
			var state = Host.LoadState<WorkerCollapsedState>(CollapsedKey);

			if (state.Paths.RemoveAll(folded => string.Equals(folded, Path.GetFullPath(parent), StringComparison.OrdinalIgnoreCase)) > 0) {
				Host.SaveState(CollapsedKey, state);
			}

			Fill();
			Open(path);
			Host.Report($"Added {Path.GetFileNameWithoutExtension(path)} under {Path.GetFileNameWithoutExtension(parent)} - rename it in the Worker window.", isError: false);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't add a sub-worker: {exception.Message}", isError: true);
		}
	}

	private void AddWorker() {
		if (Host.ActiveFolder is not { } active) {
			Host.Report("Open a command window first: workers are made in its folder.", isError: true);
			return;
		}

		try {
			var path = WorkerFile.CreateIn(active);
			WorkerOrder.AppendLast(Host, path);
			Fill();
			Open(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't create a worker in {active}: {exception.Message}", isError: true);
		}
	}

	// The active window changed (or its folder did).
	// Another command window became active (or its folder changed): first
	// clear the list and say which worker the Worker window should show -
	// cheap: the one last picked here, else the first file - so both panels
	// switch at once; then read every worker and the folder's log, at low
	// priority, without holding the Worker window up.
	private void Refresh() {
		var active = Host.ActiveFolder;
		Part<TextBlock>("ActiveFolder").Text = active ?? "(no command window)";

		if (active == folder) {
			Fill();
			ShowUndo();
			return;
		}

		folder = active;
		ShowUndo();
		filling = true;
		workers.Clear();
		filling = false;
		Part<TextBlock>("WorkerCount").Text = "";

		if (OptionalPart<TextBlock>("EmptyText") is { } empty) {
			empty.Visibility = Visibility.Collapsed;
		}

		Host.Shared.Post(WorkerKeys.Log, "");
		PickForFolder();
		Watch();

		var target = folder;
		View.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => {
			if (!disposed && target == folder) {
				Fill();
				LoadLog();
			}
		});
	}

	// The worker to show for the new folder, without reading any worker:
	// the current one if it's here, else the one last picked here, else the
	// first in list order; none for a folder without workers.
	private void PickForFolder() {
		var selected = Host.Shared.Read<string>(WorkerKeys.Selected);

		if (folder is null || !Directory.Exists(folder)) {
			if (selected is not null) {
				Host.Shared.Post(WorkerKeys.Selected, null);
			}

			return;
		}

		if (selected is not null && File.Exists(selected) && InFolder(selected, folder)) {
			return;
		}

		var remembered = Host.LoadState<WorkerSelectionState>(SelectionKey).Folders.TryGetValue(OrderKeyOf(folder), out var name)
			? Path.Combine(folder, name)
			: null;

		var pick = remembered is not null && File.Exists(remembered)
			? remembered
			: InListOrder(folder, Directory.EnumerateFiles(folder, "*" + WorkerFile.Extension)).FirstOrDefault();

		if (pick != selected) {
			Host.Shared.Post(WorkerKeys.Selected, pick);
		}
	}

	// .wrk files come and go from outside too (renamed in the Worker
	// window, copied in, deleted in Explorer).
	private void Watch() {
		watcher?.Dispose();
		watcher = null;

		if (folder is null || !Directory.Exists(folder)) {
			return;
		}

		watcher = new FileSystemWatcher(folder, "*" + WorkerFile.Extension) {
			NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
		};

		FileSystemEventHandler changed = (_, _) => View.DispatcherQueue.TryEnqueue(() => {
			if (!disposed) {
				Fill();
			}
		});

		watcher.Created += changed;
		watcher.Deleted += changed;
		watcher.Changed += changed;
		// A renamed worker keeps its place in the list.
		watcher.Renamed += (_, e) => View.DispatcherQueue.TryEnqueue(() => {
			if (!disposed) {
				RenameInOrder(e.OldFullPath, e.FullPath);
				RenameLook(e.OldFullPath, e.FullPath);
				Fill();
			}
		});
		watcher.EnableRaisingEvents = true;
	}

	private void Fill() {
		var found = new List<WorkerListItem>();

		if (folder is not null && Directory.Exists(folder)) {
			var described = InListOrder(folder, Directory.EnumerateFiles(folder, "*" + WorkerFile.Extension))
				.Select(path => (Path: path, Info: Describe(path)))
				.ToList();

			// Sub-workers right under their parent (in list order among
			// themselves); ones whose parent isn't here stand on their own.
			var names = described.Select(item => Path.GetFileName(item.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
			var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			var collapsed = Host.LoadState<WorkerCollapsedState>(CollapsedKey).Paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
			var looks = Host.LoadState<WorkerLooksState>(LooksKey).Workers;
			var iconPaths = new Dictionary<string, string?>();

			// hidden: under a collapsed worker - placed (so it isn't put at
			// the top), but not shown.
			// A sub-worker split off a TODO item of another version of its
			// parent's AI conversation (not the one shown now) isn't shown
			// either - it comes back when that version does.
			// inheritedIcon: what its parent shows (a sub-worker without an icon of its own shows that).
			void Place(string path, (string Detail, bool Disabled, bool Paused, bool Failed, string? Parent, IReadOnlySet<string> OtherVersions) info, int depth, bool hidden = false, WorkerIconSpec? inheritedIcon = null) {
				if (!placed.Add(path)) {
					return;
				}

				var own = looks.GetValueOrDefault(WorkerLooks.KeyOf(path));
				var icon = WorkerIcons.Resolve(own, Path.GetFileNameWithoutExtension(path), inheritedIcon);
				string? iconPath = null;

				if (icon is not null && !iconPaths.TryGetValue(icon.Key, out iconPath)) {
					iconPath = iconPaths[icon.Key] = WorkerIcons.PathOf(icon);
				}

				var all = described.Where(item => string.Equals(item.Info.Parent, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)).ToList();
				var children = all.Where(item => !info.OtherVersions.Contains(Path.GetFileName(item.Path))).ToList();
				var elsewhere = all.Count - children.Count;
				var folded = children.Count > 0 && collapsed.Contains(Path.GetFullPath(path));

				if (!hidden) {
					var under = folded ? children.Sum(child => 1 + CountUnder(child.Path)) : 0;
					var detail = info.Detail
						+ (folded ? $" · {under} sub-worker{(under == 1 ? "" : "s")} hidden" : "")
						+ (elsewhere > 0 ? $" · {elsewhere} in other versions" : "");

					found.Add(new WorkerListItem(path, Path.GetFileNameWithoutExtension(path), detail, info.Disabled, info.Paused, info.Failed, Toggle, depth,
						children.Count > 0, folded, Collapse, own, icon: icon, iconPath: iconPath));
				}

				foreach (var child in all) {
					Place(child.Path, child.Info, depth + 1, hidden || folded || !children.Contains(child), icon);
				}
			}

			// Sub-workers at every level under one.
			int CountUnder(string path) {
				var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				var pending = new Stack<string>([path]);

				while (pending.TryPop(out var parent)) {
					foreach (var child in described.Where(item => string.Equals(item.Info.Parent, Path.GetFileName(parent), StringComparison.OrdinalIgnoreCase))) {
						if (seen.Add(child.Path)) {
							pending.Push(child.Path);
						}
					}
				}

				return seen.Count;
			}

			foreach (var (path, info) in described.Where(item => item.Info.Parent is null || !names.Contains(item.Info.Parent))) {
				Place(path, info, 0);
			}

			// Anything left (a loop of parents): at the top.
			foreach (var (path, info) in described) {
				Place(path, info, 0);
			}
		}

		// A worker picked in the terminal's list: just it and the ones under it.
		var everyone = found.Count;
		var picked = Host.Shared.Read<string>(WorkerKeys.TerminalWorker);
		var from = picked is null ? -1 : found.FindIndex(item => string.Equals(item.Path, picked, StringComparison.OrdinalIgnoreCase));

		if (from >= 0) {
			var top = found[from];
			found = found.Skip(from).TakeWhile((item, at) => at == 0 || item.Depth > top.Depth).ToList();
		}

		if (found.Count == workers.Count && found.Zip(workers).All(pair => string.Equals(pair.First.Path, pair.Second.Path, StringComparison.OrdinalIgnoreCase))) {
			// The same workers in the same order (a file was saved): replace
			// only the rows that changed, so a click on another row isn't lost.
			filling = true;

			for (var index = 0; index < found.Count; index++) {
				if (!found[index].SameAs(workers[index])) {
					workers[index] = found[index];
				}
			}

			filling = false;
			ShowActivity();
		} else {
			filling = true;
			workers.Clear();

			foreach (var item in found) {
				workers.Add(item);
			}

			filling = false;
			ShowActivity();
		}

		Part<TextBlock>("WorkerCount").Text = workers.Count == 0 ? ""
			: from >= 0 ? $"({workers.Count} of {everyone} - the one picked in the terminal; pick a row that isn't a worker there for all)"
			: $"({workers.Count})";

		if (OptionalPart<TextBlock>("EmptyText") is { } empty) {
			empty.Visibility = workers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
		}

		EnsureSelection();
		SelectCurrent();
		ShowMoveButtons();

		// The rows have their containers by then: banner pictures into them, and the icons still to be drawn asked for.
		View.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => {
			if (!disposed) {
				RefreshBanners();
				RequestIcons();
			}
		});
	}

	// Nothing from this folder picked (the GUI just started, or another
	// command window became active): pick the one last picked here, else the
	// first - so the Worker window shows a worker from this list. It isn't
	// brought to the front for that.
	private void EnsureSelection() {
		var selected = Host.Shared.Read<string>(WorkerKeys.Selected);

		// No workers here (or no command window): the Worker window shows
		// none, not one left over from another folder.
		if (folder is null || workers.Count == 0) {
			if (selected is not null && (folder is null || !InFolder(selected, folder))) {
				Host.Shared.Post(WorkerKeys.Selected, null);
			}

			return;
		}

		// Picked and in this folder - shown, or hidden under a collapsed one.
		if (selected is not null && File.Exists(selected)
			&& string.Equals(Path.GetDirectoryName(Path.GetFullPath(selected)), Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		var remembered = Host.LoadState<WorkerSelectionState>(SelectionKey).Folders.TryGetValue(OrderKeyOf(folder), out var name)
			? workers.FirstOrDefault(item => string.Equals(Path.GetFileName(item.Path), name, StringComparison.OrdinalIgnoreCase))
			: null;

		Host.Shared.Post(WorkerKeys.Selected, (remembered ?? workers[0]).Path);
	}

	private static bool InFolder(string path, string where) {
		return string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFullPath(where).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
	}

	private void RememberSelection() {
		if (Host.Shared.Read<string>(WorkerKeys.Selected) is not { } selected || Path.GetDirectoryName(selected) is not { } where) {
			return;
		}

		var state = Host.LoadState<WorkerSelectionState>(SelectionKey);
		var key = OrderKeyOf(where);

		if (!state.Folders.TryGetValue(key, out var name) || !string.Equals(name, Path.GetFileName(selected), StringComparison.OrdinalIgnoreCase)) {
			state.Folders[key] = Path.GetFileName(selected);
			Host.SaveState(SelectionKey, state);
		}
	}

	private void SelectCurrent() {
		var selected = Host.Shared.Read<string>(WorkerKeys.Selected);
		var list = Part<ListView>("WorkerList");
		var match = workers.FirstOrDefault(item => string.Equals(item.Path, selected, StringComparison.OrdinalIgnoreCase));

		if (!ReferenceEquals(list.SelectedItem, match)) {
			filling = true;
			list.SelectedItem = match;
			filling = false;
		}
	}

	// --- order ---------------------------------------------------------------

	// ↑ needs a picked worker that isn't first, ↓ one that isn't last.
	private void ShowMoveButtons() {
		var index = Part<ListView>("WorkerList").SelectedItem is WorkerListItem item ? workers.IndexOf(item) : -1;

		if (OptionalPart<Button>("MoveWorkerUp") is { } up) {
			up.IsEnabled = index > 0;
		}

		if (OptionalPart<Button>("MoveWorkerDown") is { } down) {
			down.IsEnabled = index >= 0 && index < workers.Count - 1;
		}
	}

	// Moves the picked worker one place (by -1 up, 1 down) and saves the
	// whole list's order for this folder.
	private void MoveSelected(int by) {
		var list = Part<ListView>("WorkerList");

		if (folder is null || list.SelectedItem is not WorkerListItem item) {
			return;
		}

		var from = workers.IndexOf(item);
		var to = from + by;

		if (from < 0 || to < 0 || to >= workers.Count) {
			return;
		}

		var names = workers.Select(worker => Path.GetFileName(worker.Path)).ToList();
		(names[from], names[to]) = (names[to], names[from]);
		SaveOrder(folder, names);

		filling = true;
		workers.Move(from, to);
		list.SelectedItem = item;
		filling = false;

		list.ScrollIntoView(item);
		PaintAll(force: true);
		ShowMoveButtons();
	}

	private static string OrderKeyOf(string folder) {
		return Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
	}

	private List<string> LoadOrder(string folder) {
		return Host.LoadState<WorkerOrderState>(OrderKey).Folders.TryGetValue(OrderKeyOf(folder), out var names) ? names : [];
	}

	private void SaveOrder(string folder, List<string> names) {
		var state = Host.LoadState<WorkerOrderState>(OrderKey);
		state.Folders[OrderKeyOf(folder)] = names;
		Host.SaveState(OrderKey, state);
	}

	// The saved order first; workers it doesn't name (new, copied in)
	// after, by name.
	private IEnumerable<string> InListOrder(string folder, IEnumerable<string> paths) {
		var order = LoadOrder(folder);
		var place = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

		for (var index = 0; index < order.Count; index++) {
			place.TryAdd(order[index], index);
		}

		return paths
			.OrderBy(path => place.TryGetValue(Path.GetFileName(path), out var index) ? index : int.MaxValue)
			.ThenBy(path => path, StringComparer.OrdinalIgnoreCase);
	}

	private void RenameInOrder(string oldPath, string newPath) {
		if (Path.GetDirectoryName(oldPath) is not { } parent) {
			return;
		}

		var names = LoadOrder(parent);
		var index = names.FindIndex(name => string.Equals(name, Path.GetFileName(oldPath), StringComparison.OrdinalIgnoreCase));

		if (index >= 0) {
			names[index] = Path.GetFileName(newPath);
			SaveOrder(parent, names);
		}
	}

	// "3 commands · paused at 2" / "· failed 23:13" / "· ran 23:13" / "· never run".
	// Not the file's time: results are saved after every command.
	// OtherVersions: sub-workers (file names) split off TODO items of earlier
	// versions of this worker's AI conversations but not of the current ones.
	private static (string Detail, bool Disabled, bool Paused, bool Failed, string? Parent, IReadOnlySet<string> OtherVersions) Describe(string path) {
		try {
			var file = WorkerFile.Load(path);
			var count = file.Commands.Count;

			var state = file.IsPaused ? $"paused at {file.ResumeAt + 1}{(file.ResumeWorker is { } inside ? $" (in {Path.GetFileNameWithoutExtension(inside)})" : "")}"
				: file.LastResultAt is { } at ? $"{(file.Failed ? "failed" : file.LastResult == WorkerRunner.StoppedExitCode ? "stopped" : file.LastResult == WorkerRunner.UsageStoppedExitCode ? "stopped (Claude usage cap)" : "ran")} {at.LocalDateTime:yyyy-MM-dd HH:mm}"
				: "never run";

			var otherVersions = WorkerFile.OtherVersionSubs(file);

			return ($"{count} command{(count == 1 ? "" : "s")} · {state}{(file.Disabled ? " · off" : "")}", file.Disabled, file.IsPaused, file.Failed, file.Parent, otherVersions);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return ("can't read this file", false, false, false, null, new HashSet<string>());
		}
	}
}
