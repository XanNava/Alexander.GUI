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
		bool hasChildren = false, bool collapsed = false, Action<WorkerListItem>? collapse = null, WorkerRowLook? style = null, string? bannerPath = null,
		WorkerIconSpec? icon = null, string? iconPath = null) {
		Style = style is { } own && !own.IsPlain() ? own : null;
		BannerFile = bannerPath ?? WorkerLooks.ExistingImage(Style);
		OwnColor = Style?.Color is { } text ? WorkerColors.Parse(text) : null;
		IconSpec = icon;
		IconTileBrush = icon is null ? Clear : new SolidColorBrush(WorkerIcons.TileColor(icon.Seed));
		SetIcon(iconPath);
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

	// The worker's icon - its own, or its parent's when it has none (WorkerIcons); null = none. A theme's picture is
	// drawn in the background (IconRender), so until IconImage is there the row shows a plain tile with the worker's
	// first letter. IconStatus: what became of it ("rendering", "picture", "failed: ...") - for the snapshot.
	internal WorkerIconSpec? IconSpec { get; }
	internal string? IconPath { get; private set; }
	public ImageSource? IconImage { get; private set; }
	public string IconStatus { get; set; } = "";
	public Brush IconTileBrush { get; }
	public Visibility IconVisibility => IconSpec is null ? Visibility.Collapsed : Visibility.Visible;
	public Visibility IconLetterVisibility => IconImage is null ? Visibility.Visible : Visibility.Collapsed;
	public string IconLetter => IconSpec is null ? "" : WorkerIcons.Letter(IconSpec.Seed);

	public string IconTip => IconSpec is not { } spec ? ""
		: spec.Inherited ? $"The icon of {spec.From}, its parent"
		: spec.IsImage ? "Its own icon picture"
		: $"{IconRender.DisplayName(spec.Kind)} icon, drawn from \"{spec.Seed}\"";

	// The picture is there (null: it isn't - the tile stays).
	internal void SetIcon(string? path) {
		IconPath = path;
		IconImage = path is null ? null : WorkerIcons.Open(path, image => {
			IconImage = image;
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconImage)));
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconLetterVisibility)));
		}, what => IconStatus = $"picture, {what}");

		IconStatus = IconSpec is null ? "" : path is null ? "plain tile" : "picture";
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconImage)));
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconLetterVisibility)));
	}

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
			&& WorkerRowLook.Same(Style, other.Style) && string.Equals(BannerFile, other.BannerFile, StringComparison.OrdinalIgnoreCase)
			&& Equals(IconSpec, other.IconSpec) && string.Equals(IconPath, other.IconPath, StringComparison.OrdinalIgnoreCase);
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
public sealed partial class WorkersListPanel : PanelLogic {

	private readonly ObservableCollection<WorkerListItem> workers = [];

	private const string OrderKey = "workers.order";
	private const string SelectionKey = "workers.selection";
	private const string CollapsedKey = "workers.collapsed";
	private const string LooksKey = "workers.looks";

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

	// Icon pictures asked of IconRender since the panel loaded (rows sharing one count once).
	private int iconsAsked;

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
		menu.Items.Add(IconMenu(item));
		menu.Items.Add(new MenuFlyoutSeparator());

		// Who sees it on the web app: the users ticked, and its sub-workers with it (saved in the .wrk).
		Add("Users…", $"Who {Path.GetFileNameWithoutExtension(item.Path)} - and its sub-workers - is shown to on the web app: tick the users",
			() => WorkerUsers.EditAsync(View.XamlRoot, item.Path, text => Host.Report(text, isError: false)).Forget(Host, "Worker users"));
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
}
