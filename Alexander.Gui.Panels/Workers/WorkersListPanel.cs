using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Workers;

// One .wrk in the list. Public, for {Binding}: what it is (Name, Detail),
// whether it's on (the eye: EyeGlyph, Toggle) and whether it's running
// now (Indicator, a spinner frame; IndicatorVisibility).
public sealed class WorkerListItem : INotifyPropertyChanged {
	private static readonly Brush Clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

	private string state = "";
	private string frame = "";
	private WorkerLook? painted;
	private bool paintedSelected;

	public WorkerListItem(string path, string name, string detail, bool disabled, bool paused, bool failed, Action<WorkerListItem> toggle, int depth = 0,
		bool hasChildren = false, bool collapsed = false, Action<WorkerListItem>? collapse = null, WorkerRowLook? style = null, string? bannerPath = null) {
		Style = style is { } own && !own.IsPlain() ? own : null;
		BannerFile = bannerPath ?? WorkerLooks.ExistingImage(Style);
		OwnColor = Style?.Color is { } text ? WorkerColors.Parse(text) : null;
		Depth = depth;
		HasChildren = hasChildren;
		Collapsed = collapsed;
		ToggleCollapse = new ActionCommand(() => collapse?.Invoke(this));
		Path = path;
		Name = name;
		Detail = detail;
		Disabled = disabled;
		Paused = paused;
		Failed = failed;
		Toggle = new ActionCommand(() => toggle(this));
	}

	public bool Paused { get; }
	public bool Failed { get; }

	// The worker's own look (a colour and/or a banner picture, kept in the panel's state "workers.looks",
	// see WorkerRowLook.cs); null = none. BannerFile: the picture's file, when it has one and it is there.
	// BannerStatus: what the row's picture layer says ("loaded 640x360", "failed: ...") - for the snapshot.
	public WorkerRowLook? Style { get; }
	public string? BannerFile { get; }
	public Windows.UI.Color? OwnColor { get; }
	public string BannerStatus { get; set; } = "";

	// The row's colours by state (WorkerColors): playing > paused > error >
	// selected > normal; a selected row in another state gets a purple frame.
	// A plain row's normal colour is clear (the panel shows through, text in the theme's colour).
	// A worker with a colour or a banner of its own keeps that behind its text: the state shows as a
	// tint over it (RowTint), the picked row as a purple frame, a dimming layer (BannerShade) keeps the
	// text readable over a picture, and HoverFill is what the pointer lights it with (a plain row has the
	// list's own hover).
	public Brush RowBackground { get; private set; } = Clear;
	public Brush RowForeground { get; private set; } = Clear;
	public Brush RowBorder { get; private set; } = Clear;
	public Brush RowTint { get; private set; } = Clear;
	public Brush BannerShade { get; private set; } = Clear;
	public Brush HoverFill { get; private set; } = Clear;

	public WorkerLook Look => state.Length > 0 ? WorkerLook.Playing
		: Paused ? WorkerLook.Paused
		: Failed ? WorkerLook.Error
		: WorkerLook.Normal;

	internal void Paint(WorkerColors colors, bool selected, PanelTheme theme, bool force = false) {
		var look = Look == WorkerLook.Normal && selected ? WorkerLook.Selected : Look;

		if (!force && painted == look && paintedSelected == selected) {
			return;
		}

		painted = look;
		paintedSelected = selected;
		var purple = colors.Background(WorkerLook.Selected);

		if (OwnColor is null && BannerFile is null) {
			RowBackground = colors.Background(look);
			RowForeground = colors.IsClear(look) ? theme.Text : colors.Text(look);
			RowBorder = selected && look != WorkerLook.Selected ? purple : Clear;
			RowTint = Clear;
			BannerShade = Clear;
			HoverFill = Clear;
		} else {
			var faded = Disabled ? 0.45 : 1;
			var stateColour = colors.Color(look);
			RowBackground = OwnColor is { } own ? new SolidColorBrush(own) { Opacity = faded } : Clear;
			RowBorder = selected ? purple : Clear;
			RowTint = look == WorkerLook.Normal ? Clear
				: new SolidColorBrush(Windows.UI.Color.FromArgb(look == WorkerLook.Selected ? (byte)0x59 : (byte)0x99, stateColour.R, stateColour.G, stateColour.B));
			BannerShade = BannerFile is null ? Clear
				: new SolidColorBrush(Windows.UI.Color.FromArgb((byte)Math.Round(Math.Clamp(Style?.Dim ?? 0.35, 0, 0.9) * 255), 0, 0, 0)) { Opacity = faded };

			// White over a picture (it is dimmed); over a plain colour black or white to suit it - or
			// the state's colour, when that is tinted over it.
			RowForeground = BannerFile is not null ? new SolidColorBrush(Microsoft.UI.Colors.White)
				: look != WorkerLook.Normal ? colors.Text(look)
				: new SolidColorBrush(WorkerColors.IsLight(OwnColor!.Value) ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White);

			HoverFill = new SolidColorBrush(theme.IsDark ? Windows.UI.Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x22, 0, 0, 0));
		}

		foreach (var name in new[] { nameof(RowBackground), nameof(RowForeground), nameof(RowBorder), nameof(RowTint), nameof(BannerShade), nameof(HoverFill) }) {
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
		}
	}

	public event PropertyChangedEventHandler? PropertyChanged;

	public string Path { get; }
	public string Name { get; }

	// A sub-worker sits under its parent: indented, with a ↳.
	public int Depth { get; }
	public Thickness Indent => new(Depth * 16, 0, 0, 0);
	// A worker with sub-workers: ▾ shows them under it, ▸ hides them.
	public bool HasChildren { get; }
	public bool Collapsed { get; }
	public ICommand ToggleCollapse { get; }
	public string CollapseGlyph => Collapsed ? "▸" : "▾";
	public Visibility CollapseVisibility => HasChildren ? Visibility.Visible : Visibility.Collapsed;
	public string CollapseTip => Collapsed ? "Show its sub-workers" : "Hide its sub-workers (collapse them into this one)";

	public string DisplayName => Depth > 0 ? $"↳ {Name}" : Name;
	public string Detail { get; }
	public bool Disabled { get; }

	public string EyeGlyph => Disabled ? WorkerEye.OffGlyph : WorkerEye.OnGlyph;
	public double NameOpacity => Disabled ? 0.45 : 1;
	public string EyeTip => Disabled ? "Turned off: it won't run. Click to turn it on." : "On. Click to turn it off (stops it if it's running).";
	public ICommand Toggle { get; }

	// "" (idle), WorkerStates.Running or WorkerStates.Ai.
	public string State => state;
	public string Indicator => state.Length == 0 ? "" : state == WorkerStates.Ai ? $"{frame} AI" : frame;
	public Visibility IndicatorVisibility => state.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

	internal void SetState(string newState, string newFrame) {
		if (newState == state && newFrame == frame) {
			return;
		}

		var visibilityChanged = (newState.Length == 0) != (state.Length == 0);
		state = newState;
		frame = newFrame;
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Indicator)));

		if (visibilityChanged) {
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IndicatorVisibility)));
		}
	}

	// Same file, same look: no need to rebuild the row.
	internal bool SameAs(WorkerListItem other) {
		return Path == other.Path && Name == other.Name && Detail == other.Detail && Disabled == other.Disabled && Depth == other.Depth
			&& HasChildren == other.HasChildren && Collapsed == other.Collapsed
			&& Paused == other.Paused && Failed == other.Failed
			&& WorkerRowLook.Same(Style, other.Style) && string.Equals(BannerFile, other.BannerFile, StringComparison.OrdinalIgnoreCase);
	}
}

// The list's order, per folder (saved state "workers.order"): folder (full
// path, lower case) to its workers' file names, top first. Workers not in
// it (new ones, copied in) follow in name order.
internal sealed class WorkerOrderState {
	public Dictionary<string, List<string>> Folders { get; set; } = [];
}

// Workers whose sub-workers are hidden (saved state "workers.collapsed"):
// their full paths, lower case.
internal sealed class WorkerCollapsedState {
	public List<string> Paths { get; set; } = [];
}

// The worker last picked in each folder (saved state "workers.selection"):
// folder (full path, lower case) to its file name. Picked again when the
// GUI starts or the folder comes back.
internal sealed class WorkerSelectionState {
	public Dictionary<string, string> Folders { get; set; } = [];
}

// Workers (the list) - logic. The .wrk files in the active command
// window's folder; + makes a new one there; ↑ ↓ reorder them. Picking one
// posts its path (WorkerKeys.Selected) and opens the Worker window, which
// shows it.
[Panel("workers", "Workers", Xaml = "Workers/WorkersListPanel.xaml", Icon = 0xE945, Group = PanelGroup.Automation)]
public sealed class WorkersListPanel : PanelLogic {
	private const string OrderKey = "workers.order";
	private const string SelectionKey = "workers.selection";
	private const string CollapsedKey = "workers.collapsed";
	private const string LooksKey = "workers.looks";

	private readonly ObservableCollection<WorkerListItem> workers = [];
	private FileSystemWatcher? watcher;
	private string? folder;
	private bool filling;
	private bool disposed;
	private Microsoft.UI.Dispatching.DispatcherQueueTimer? spinner;
	private int frame;
	private WorkerColors? colors;

	// What the rows did (the debug snapshot shows these): containers the list made or reused, those whose template
	// was found, those that had to wait for it to load.
	private int rowsPrepared;
	private int rowsFound;
	private int rowsWaited;

	protected override void OnAttached() {
		// Row colours by state, from theme.json - repainted when it's saved.
		colors = new WorkerColors(View.DispatcherQueue);
		colors.Changed += () => PaintAll(force: true);

		// Rows of running workers spin while anything runs.
		spinner = View.DispatcherQueue.CreateTimer();
		spinner.Interval = TimeSpan.FromMilliseconds(150);
		spinner.Tick += (_, _) => {
			frame = (frame + 1) % WorkerPanel.SpinnerFrames.Length;
			ShowActivity();
		};

		// Idle rows are clear and their text follows the theme: repaint when it changes.
		Host.ThemeChanged += () => PaintAll(force: true);

		// Rows made while the panel was disabled (its loading cover) stay in the list's disabled look until the
		// pointer visits them: when input is back every row is told its state again.
		Host.Input.BlockedChanged += () => {
			if (!Host.Input.IsBlocked) {
				View.DispatcherQueue.TryEnqueue(RefreshRowStates);
			}
		};

		var list = Part<ListView>("WorkerList");
		list.ItemsSource = workers;

		// A worker's banner picture and hover light are put into its row when the list makes or reuses one.
		list.ContainerContentChanging += (_, args) => ApplyRow(args.ItemContainer as ListViewItem, args.InRecycleQueue ? null : args.Item as WorkerListItem);

		list.SelectionChanged += (_, _) => {
			PaintAll();
			ShowMoveButtons();

			if (!filling && list.SelectedItem is WorkerListItem item) {
				Open(item.Path);
			}
		};

		// A click always opens the worker - also the row already highlighted,
		// which raises no SelectionChanged (say the Worker window shows
		// another one, or a refresh just replaced the rows).
		list.IsItemClickEnabled = true;
		list.ItemClick += (_, e) => {
			if (e.ClickedItem is WorkerListItem item) {
				Open(item.Path);
			}
		};

		HookDragToNest(list);

		// Right-click a worker: what you can do with its file.
		list.AddHandler(UIElement.RightTappedEvent, new Microsoft.UI.Xaml.Input.RightTappedEventHandler((_, e) => {
			var menu = (e.OriginalSource as FrameworkElement)?.DataContext is WorkerListItem item ? WorkerMenu(item) : ListMenu();

			menu.ShowAt(list, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions {
				Position = e.GetPosition(list)
			});

			e.Handled = true;
		}), handledEventsToo: true);

		Part<Button>("AddWorker").Click += (_, _) => AddWorker();

		if (OptionalPart<Button>("DeleteWorker") is { } delete) {
			delete.Click += (_, _) => {
				if (Part<ListView>("WorkerList").SelectedItem is WorkerListItem picked) {
					DeleteWorker(picked.Path);
				} else {
					Host.Report("Pick a worker to delete first.", isError: true);
				}
			};
		}

		if (OptionalPart<Button>("UndoDeleteWorker") is { } undo) {
			undo.Click += (_, _) => UndoDelete();
		}

		if (OptionalPart<Button>("MoveWorkerUp") is { } up) {
			up.Click += (_, _) => MoveSelected(-1);
		}

		if (OptionalPart<Button>("MoveWorkerDown") is { } down) {
			down.Click += (_, _) => MoveSelected(1);
		}

		// Alt+↑ / Alt+↓ in the list: the same. Before the list's own arrow
		// keys, which would move the selection instead.
		list.PreviewKeyDown += (_, e) => {
			if (e.Key is not (Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)) {
				return;
			}

			var alt = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu)
				.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

			if (alt) {
				MoveSelected(e.Key == Windows.System.VirtualKey.Up ? -1 : 1);
				e.Handled = true;
			}
		};

		Host.Changed += Refresh;

		// Another panel (or a new worker) picked one: show it selected here.
		Host.Shared.Posted += key => {
			if (key == WorkerKeys.Selected) {
				SelectCurrent();
				RememberSelection();
			} else if (key == WorkerKeys.Activity) {
				ShowActivity();
			} else if (key == WorkerKeys.Toggled || key == WorkerKeys.TerminalWorker) {
				// (A worker picked in the terminal: the list narrows to it.)
				Fill();
			} else if (key == WorkerKeys.Log) {
				ShowLog();
			}
		};

		// The output pane is every panel's (its output button in the tab bar shows it; it has Copy and Clear):
		// the workers' log goes there. Clear notes the time for this folder; the logs keep everything.
		Host.Output.Cleared += () => {
			if (folder is not null) {
				WorkerLog.ClearList(folder, DateTimeOffset.Now);
			}

			Host.Shared.Post(WorkerKeys.Log, "");
		};

		// History: every run in this folder, all workers, oldest first.
		Host.Output.AddButton("History", "Every run of every worker in this folder, to read or copy", () => {
			if (folder is not null) {
				var runs = WorkerLog.ReadFolder(folder).Where(entry => entry.Type == WorkerLogEntry.RunType && entry.Parent is null).ToList();
				WorkerHistory.ShowAsync(View.XamlRoot, $"History: workers in {folder}", runs).ContinueWith(_ => { }, TaskScheduler.Default);
			}
		});

		Refresh();
		ShowActivity();
		ShowLog();
	}

	// This folder's runs since its last Clear, from the workers' logs - so
	// the log is there after a restart too. New lines then add on live.
	private void LoadLog() {
		if (folder is null) {
			Host.Shared.Post(WorkerKeys.Log, "");
			return;
		}

		var runs = WorkerLog.ReadFolder(folder, WorkerLog.ListClearedAt(folder))
			.Where(entry => entry.Type == WorkerLogEntry.RunType && entry.Parent is null);
		var text = WorkerHistory.Text(runs);
		Host.Shared.Post(WorkerKeys.Log, text.Length > 0 ? text + Environment.NewLine + Environment.NewLine : "");
	}

	// The workers' log in the output pane (which follows the end, unless you've scrolled up to read).
	private void ShowLog() {
		Host.Output.Replace(Host.Shared.Read<string>(WorkerKeys.Log) ?? "");
	}

	public override void Dispose() {
		disposed = true;
		watcher?.Dispose();
		spinner?.Stop();
		colors?.Dispose();
		base.Dispose();
	}

	// Every row's colours: its state, and whether it's the one selected.
	private void PaintAll(bool force = false) {
		if (colors is null) {
			return;
		}

		var selected = Part<ListView>("WorkerList").SelectedItem;

		var theme = Host.Theme;

		foreach (var item in workers) {
			item.Paint(colors, ReferenceEquals(item, selected), theme, force);
		}

		if (force) {
			RefreshBanners();
		}
	}

	// Each row shows its worker's state from WorkerKeys.Activity.
	private void ShowActivity() {
		var activity = Host.Shared.Read<Dictionary<string, string>>(WorkerKeys.Activity);
		var current = WorkerPanel.SpinnerFrames[frame];

		foreach (var item in workers) {
			var state = activity is not null && activity.TryGetValue(Path.GetFullPath(item.Path), out var value) ? value : "";
			item.SetState(state, current);
		}

		PaintAll();

		if (activity is { Count: > 0 }) {
			spinner?.Start();
		} else {
			spinner?.Stop();
		}
	}

	// The right-click menu for one worker in the list.
	private MenuFlyout WorkerMenu(WorkerListItem item) {
		var menu = new MenuFlyout();

		MenuFlyoutItem Add(string text, string tip, Action action) {
			var entry = new MenuFlyoutItem { Text = text };
			ToolTipService.SetToolTip(entry, tip);

			entry.Click += (_, _) => {
				try {
					action();
				}
				catch (Exception exception) when (exception is not OutOfMemoryException) {
					Host.Report($"{text}: {exception.Message}", isError: true);
				}
			};

			menu.Items.Add(entry);
			return entry;
		}

		var folder = Path.GetDirectoryName(item.Path) ?? "";

		var under = WithSubWorkers(item.Path).Count - 1;

		Add("Add sub-worker", $"A new, empty worker under {Path.GetFileNameWithoutExtension(item.Path)} (it gets that one's conversation as background), opened in the Worker window",
			() => AddSubWorker(item.Path));

		menu.Items.Add(new MenuFlyoutSeparator());

		Add(under > 0 ? $"Copy worker (+ {under} sub-worker{(under == 1 ? "" : "s")})" : "Copy worker",
			"Copies this worker as it is now - commands, outputs, conversations, TODO lists, run logs" +
			(under > 0 ? " - and its sub-workers" : "") + ". Paste it in any folder's Workers list (right-click).",
			() => CopyWorkers(item.Path));

		if (PasteLabel() is { } paste) {
			Add(paste, "Makes a clone of the copied worker(s) in this folder", PasteWorkers);
		}

		menu.Items.Add(new MenuFlyoutSeparator());
		menu.Items.Add(CreateMenu(item.Path));
		menu.Items.Add(new MenuFlyoutSeparator());

		// The worker's own look: a colour, or a banner picture behind its row (kept in the panel's state, not in the .wrk).
		menu.Items.Add(ColourMenu(item));
		Add("Clear colour", "Takes this worker's own colour away", () => ChangeLook(item, look => look.Color = null)).IsEnabled = item.Style?.Color is not null;
		Add("Banner image…", "A picture behind this worker's row: pick it, then fit, zoom, move and dim it with a preview", () => EditLookAsync(item).Forget(Host, "Row look"));
		Add("Remove banner image", "Takes this worker's banner picture away", () => ChangeLook(item, look => look.Image = null)).IsEnabled = item.Style?.Image is not null;
		menu.Items.Add(new MenuFlyoutSeparator());

		Add("Copy worker path", $"Copies {item.Path} - the full path of its .wrk file", () => {
			Host.CopyText(item.Path);
			Host.Report($"Copied {item.Path}", isError: false);
		});

		Add("Copy folder path", $"Copies {folder}", () => {
			Host.CopyText(folder);
			Host.Report($"Copied {folder}", isError: false);
		});

		var subWorkers = WithSubWorkers(item.Path).Count - 1;

		Add(subWorkers > 0 ? $"Copy all output logs (+ {subWorkers} sub-worker{(subWorkers == 1 ? "" : "s")})" : "Copy all output logs",
			"Copies every run's output (all of History) of this worker" + (subWorkers > 0 ? " and of its sub-workers, each under a heading" : "") +
			$". Over {ClipboardFile.DefaultLimit:N0} characters it is saved as a .txt in Alexander's clipboard folder, and its path is copied.", () => {
				var name = Path.GetFileNameWithoutExtension(item.Path);
				var text = WorkerTree.AllOutput(item.Path);
				var file = ClipboardFile.Copy(Host, text, $"output of {name}", ClipboardFile.DefaultLimit);
				var what = $"the output logs of {name}{(subWorkers > 0 ? $" and {subWorkers} sub-worker{(subWorkers == 1 ? "" : "s")}" : "")}";

				Host.Report(file is null
					? $"Copied {what}"
					: $"{what}: {text.Length:N0} characters, saved to {file} (its path is copied)", isError: false);
			});

		menu.Items.Add(new MenuFlyoutSeparator());
		Add("Show in Folders / Files", "Selects its folder in Folders and the worker's file in Files", () => PanelActions.ShowInFoldersAndFiles(Host, item.Path));
		Add("Open in Text editor", "Opens the .wrk file itself (JSON) in the Text editor", () => PanelActions.OpenInEditor(Host, item.Path));

		menu.Items.Add(new MenuFlyoutSeparator());
		Add(under > 0 ? $"Delete worker (+ {under} sub-worker{(under == 1 ? "" : "s")})" : "Delete worker",
			"Moves it" + (under > 0 ? " and its sub-workers" : "") + ", with their run logs, to .alexander\\deleted in this folder - Undo delete (or ↶) brings it back",
			() => DeleteWorker(item.Path));

		if (LastDeleted(folder) is { } last) {
			Add($"Undo delete \"{last.Name}\"", "Brings back the last worker deleted in this folder, with its sub-workers and logs", UndoDelete);
		}

		return menu;
	}

	// --- drag a worker onto another: make it a sub-worker ---------------------------

	// The worker being dragged (its path), while a drag is on.
	private string? dragged;

	// Drop a worker on another: it becomes that one's sub-worker (its Parent;
	// shown under it, and its versions go with that one's). Drop it on the
	// empty part of the list: a top-level worker again. Not onto itself or
	// anything under it.
	private void HookDragToNest(ListView list) {
		list.CanDragItems = true;
		list.AllowDrop = true;

		list.DragItemsStarting += (_, e) => {
			if (e.Items.FirstOrDefault() is WorkerListItem item) {
				dragged = item.Path;
				e.Data.SetText(item.Path);
				e.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
			} else {
				e.Cancel = true;
			}
		};

		list.DragItemsCompleted += (_, _) => dragged = null;

		list.DragOver += (_, e) => {
			if (dragged is null) {
				return;
			}

			var (allowed, caption) = NestPlan(dragged, DropTarget(e));
			e.AcceptedOperation = allowed ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
			e.DragUIOverride.Caption = caption;
			e.DragUIOverride.IsCaptionVisible = true;
			e.Handled = true;
		};

		list.Drop += (_, e) => {
			if (dragged is not { } moving) {
				return;
			}

			var target = DropTarget(e);
			dragged = null;
			e.Handled = true;

			if (!NestPlan(moving, target).Allowed) {
				return;
			}

			var parent = target is null ? null : Path.GetFileName(target.Path);
			var name = Path.GetFileNameWithoutExtension(moving);

			if (!WorkerFile.UpdateState(moving, file => file.Parent = parent)) {
				Host.Report($"Couldn't move {name}.", isError: true);
				return;
			}

			Fill();
			Host.Report(target is null
				? $"{name} is a top-level worker again."
				: $"{name} is now a sub-worker of {Path.GetFileNameWithoutExtension(target.Path)}.", isError: false);
		};
	}

	// The worker row under the pointer (null: the empty part of the list).
	private static WorkerListItem? DropTarget(DragEventArgs e) {
		for (var at = e.OriginalSource as DependencyObject; at is not null; at = VisualTreeHelper.GetParent(at)) {
			if (at is FrameworkElement { DataContext: WorkerListItem item }) {
				return item;
			}

			if (at is ListView) {
				break;
			}
		}

		return null;
	}

	// Whether that drop is allowed, and what it would do (the drag's caption).
	private static (bool Allowed, string Caption) NestPlan(string moving, WorkerListItem? target) {
		var name = Path.GetFileNameWithoutExtension(moving);

		if (target is null) {
			return ParentOf(moving) is null ? (false, $"{name} is already top-level") : (true, $"Make {name} a top-level worker");
		}

		if (string.Equals(target.Path, moving, StringComparison.OrdinalIgnoreCase)) {
			return (false, "Drop it on another worker");
		}

		if (WithSubWorkers(moving).Any(under => string.Equals(under, target.Path, StringComparison.OrdinalIgnoreCase))) {
			return (false, $"Can't: {Path.GetFileNameWithoutExtension(target.Path)} is under {name}");
		}

		return string.Equals(ParentOf(moving), Path.GetFileName(target.Path), StringComparison.OrdinalIgnoreCase)
			? (false, $"Already under {Path.GetFileNameWithoutExtension(target.Path)}")
			: (true, $"Make {name} a sub-worker of {Path.GetFileNameWithoutExtension(target.Path)}");
	}

	// --- delete (and undo) ------------------------------------------------------------

	// A delete, kept in <folder>\.alexander\deleted\<when>\: the .wrk files
	// (the worker and its sub-workers) and their run logs, and deleted.json -
	// where each came from. Undo moves them back; nothing is erased.
	private sealed class DeletedEntry {
		public string Name { get; set; } = "";
		public DateTimeOffset At { get; set; }
		public List<string[]> Files { get; set; } = [];   // [kept here, came from]
	}

	private static string DeletedRoot(string folder) {
		return Path.Combine(folder, ".alexander", "deleted");
	}

	// The newest delete in a folder that can still be undone (its folder, its record).
	private static (string Folder, string Name)? LastDeleted(string folder) {
		var root = DeletedRoot(folder);

		if (!Directory.Exists(root)) {
			return null;
		}

		foreach (var kept in Directory.EnumerateDirectories(root).OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)) {
			if (ReadDeleted(kept) is { } entry) {
				return (kept, entry.Name);
			}
		}

		return null;
	}

	private static DeletedEntry? ReadDeleted(string kept) {
		try {
			var record = Path.Combine(kept, "deleted.json");
			return File.Exists(record) ? System.Text.Json.JsonSerializer.Deserialize<DeletedEntry>(File.ReadAllText(record)) : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return null;
		}
	}

	private void DeleteWorker(string path) {
		if (Path.GetDirectoryName(path) is not { } where || !File.Exists(path)) {
			return;
		}

		var name = Path.GetFileNameWithoutExtension(path);
		var kept = Path.Combine(DeletedRoot(where), DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture));
		var entry = new DeletedEntry { Name = name, At = DateTimeOffset.Now };

		// The record is written after every move, so a delete that stops
		// part-way (a file in use) can still be undone.
		void Moved(string from, string to) {
			File.Move(from, to);
			entry.Files.Add([to, from]);
			File.WriteAllText(Path.Combine(kept, "deleted.json"), System.Text.Json.JsonSerializer.Serialize(entry));
		}

		try {
			Directory.CreateDirectory(kept);
			var index = 0;

			// The worker and its sub-workers, each with its run log.
			foreach (var file in WithSubWorkers(path)) {
				index++;
				Moved(file, Path.Combine(kept, $"{index}{WorkerFile.Extension}"));

				var log = WorkerLog.PathOf(file);

				if (File.Exists(log)) {
					Moved(log, Path.Combine(kept, $"{index}.log"));
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Fill();
			ShowUndo();
			Host.Report($"Couldn't delete all of {name}: {exception.Message} - what was moved can be brought back with Undo delete (↶).", isError: true);
			return;
		}

		var count = entry.Files.Count(pair => pair[1].EndsWith(WorkerFile.Extension, StringComparison.OrdinalIgnoreCase));
		Fill();
		ShowUndo();
		Host.Report($"Deleted {name}{(count > 1 ? $" and {count - 1} sub-worker{(count == 2 ? "" : "s")}" : "")} - Undo delete (or ↶) brings {(count > 1 ? "them" : "it")} back.", isError: false);
	}

	// The newest delete in the active folder, back where it was (a name
	// that's been taken since gets " (restored)").
	private void UndoDelete() {
		if (folder is null || LastDeleted(folder) is not { } last || ReadDeleted(last.Folder) is not { } entry) {
			Host.Report("Nothing deleted here to bring back.", isError: true);
			return;
		}

		string? first = null;

		try {
			foreach (var pair in entry.Files) {
				var (from, to) = (pair[0], pair[1]);

				if (!File.Exists(from)) {
					continue;
				}

				if (File.Exists(to)) {
					to = Path.Combine(Path.GetDirectoryName(to)!, Path.GetFileNameWithoutExtension(to) + " (restored)" + Path.GetExtension(to));
				}

				Directory.CreateDirectory(Path.GetDirectoryName(to)!);
				File.Move(from, to);
				first ??= to.EndsWith(WorkerFile.Extension, StringComparison.OrdinalIgnoreCase) ? to : null;
			}

			Directory.Delete(last.Folder, recursive: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't bring {entry.Name} back: {exception.Message}", isError: true);
			return;
		}

		Fill();
		ShowUndo();

		if (first is not null) {
			Open(first);
		}

		Host.Report($"Brought {entry.Name} back.", isError: false);
	}

	// ↶ shows while the active folder has a delete to undo.
	private void ShowUndo() {
		if (OptionalPart<Button>("UndoDeleteWorker") is not { } undo) {
			return;
		}

		var last = folder is null ? null : LastDeleted(folder);
		undo.Visibility = last is null ? Visibility.Collapsed : Visibility.Visible;
		ToolTipService.SetToolTip(undo, last is { } entry ? $"Undo delete: bring \"{entry.Name}\" back" : "Undo the last delete");
	}

	// --- copy and paste ------------------------------------------------------

	// The copied workers (shared, so any Workers list can paste them, and a
	// panels rebuild keeps them): "top" = the copied worker's file name,
	// "wrk:<file name>" = each .wrk's text, "log:<file name>" = its run log.
	// A snapshot from when Copy was clicked.
	private const string ClipboardKey = "workers.clipboard";

	private Dictionary<string, string>? Clipboard() {
		return Host.Shared.Read<Dictionary<string, string>>(ClipboardKey) is { } copied && copied.ContainsKey("top") ? copied : null;
	}

	// "Paste Name (+ 2 sub-workers)", or null when nothing's copied.
	private string? PasteLabel() {
		if (Clipboard() is not { } copied) {
			return null;
		}

		var count = copied.Keys.Count(key => key.StartsWith("wrk:", StringComparison.Ordinal));
		return $"Paste {Path.GetFileNameWithoutExtension(copied["top"])}{(count > 1 ? $" (+ {count - 1} sub-worker{(count == 2 ? "" : "s")})" : "")}";
	}

	// Right-click on the list itself, not a worker.
	private MenuFlyout ListMenu() {
		var menu = new MenuFlyout();
		var paste = new MenuFlyoutItem { Text = PasteLabel() ?? "Paste worker (copy one first)", IsEnabled = Clipboard() is not null };
		ToolTipService.SetToolTip(paste, "Makes a clone of the copied worker(s) in this folder");
		paste.Click += (_, _) => PasteWorkers();
		menu.Items.Add(paste);

		var add = new MenuFlyoutItem { Text = "New worker" };
		add.Click += (_, _) => AddWorker();
		menu.Items.Add(add);

		menu.Items.Add(CreateMenu((Part<ListView>("WorkerList").SelectedItem as WorkerListItem)?.Path));
		return menu;
	}

	// --- Create > Image ------------------------------------------------------------

	// "Create" submenu: things that add to a worker. For the worker the menu was
	// opened on (or the picked one, from the empty part of the list).
	private MenuFlyoutSubItem CreateMenu(string? workerPath) {
		var create = new MenuFlyoutSubItem { Text = "Create" };
		var image = new MenuFlyoutItem { Text = "Image…", IsEnabled = workerPath is not null };

		ToolTipService.SetToolTip(image, workerPath is null
			? "Pick a worker first"
			: "Attach an image (a file, or one from the clipboard) to this worker's AI steps, as context for the AI");

		image.Click += (_, _) => {
			if (workerPath is not null) {
				AttachImageAsync(workerPath).Forget(Host, "Attaching an image");
			}
		};

		create.Items.Add(image);
		return create;
	}

	// Pick an image (see ImagePicker), then add it to the attached files (📎) of
	// each of the worker's AI steps, so it's passed to the AI.
	private async Task AttachImageAsync(string workerPath) {
		var folder = Path.GetDirectoryName(workerPath) ?? "";
		var workerName = Path.GetFileNameWithoutExtension(workerPath);

		if (await ImagePicker.AskAsync(Host, folder, $"Attach an image to {workerName}", "Attach") is not { } image) {
			return;
		}

		var worker = WorkerFile.Load(workerPath);
		var steps = worker.Commands.Where(command => command.IsAi).ToList();

		if (steps.Count == 0) {
			Host.Report($"{workerName} has no AI steps to pass the image to.", isError: true);
			return;
		}

		foreach (var step in steps) {
			step.Attachments = (step.Attachments ?? []).Append(image).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		}

		worker.Save(workerPath);
		Host.Report($"Attached {Path.GetFileName(image)} to {steps.Count} AI step{(steps.Count == 1 ? "" : "s")} of {workerName}.", isError: false);
	}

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

	// Changes one worker's look and saves it: nothing is kept for a worker with no colour and no picture.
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

		Fill();
		RefreshBanners();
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

			// hidden: under a collapsed worker - placed (so it isn't put at
			// the top), but not shown.
			// A sub-worker split off a TODO item of another version of its
			// parent's AI conversation (not the one shown now) isn't shown
			// either - it comes back when that version does.
			void Place(string path, (string Detail, bool Disabled, bool Paused, bool Failed, string? Parent, IReadOnlySet<string> OtherVersions) info, int depth, bool hidden = false) {
				if (!placed.Add(path)) {
					return;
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
						children.Count > 0, folded, Collapse, looks.GetValueOrDefault(WorkerLooks.KeyOf(path))));
				}

				foreach (var child in all) {
					Place(child.Path, child.Info, depth + 1, hidden || folded || !children.Contains(child));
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

		// The rows have their containers by then: banner pictures into them.
		View.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => {
			if (!disposed) {
				RefreshBanners();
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
