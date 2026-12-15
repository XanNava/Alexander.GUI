using Alexander.Gui.Chrome;
using Alexander.Gui.Panels;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.Graphics;

namespace Alexander.Gui;

// Draws one window's dock tree and handles the interaction:
//   * click a tab to show it; right-click it to close it;
//   * drag a tab onto a group's tab strip to join it as a tab (or to
//     reorder, within its own strip) - a bar marks the spot; onto the
//     middle of a group to join it at the end; onto an edge to split;
//   * drag a tab onto the middle of another tab to group them: a group is
//     one tab after the ordinary tabs - an open or closed folder, its name
//     and how many tabs; clicking it opens (or closes) its row of tabs under
//     the strip (underlined in its colour while it is open); right-click to
//     rename it, change its icon and colour, or show / take out / close /
//     ungroup its tabs;
//   * drag a tab onto another of Alexander's windows to dock it there (a
//     floating window that loses its last tab closes);
//   * drag a tab out of every window to float it in a window of its own,
//     where a half-transparent preview under the cursor showed it;
//   * drag the bars between groups to resize;
//   * right-click a tab for Close / Float / Dock in main window / Split.
internal sealed partial class DockHost : UserControl {

	// Segoe MDL2 Assets: Refresh, Settings (the gear).
	private static readonly string RefreshGlyph = ((char)0xE72C).ToString();
	private static readonly string GearGlyph = ((char)0xE713).ToString();
	private static readonly string OutputGlyph = ((char)0xE8FD).ToString();

	// Segoe MDL2 Assets: QuickNote - the notepad button (a text file of to do's and requests for the panel).
	private static readonly string NotesGlyph = ((char)0xE70B).ToString();

	// Segoe MDL2 Assets: Lock, Unlock (a panel's lock, next to its gear).
	private static readonly string LockedGlyph = ((char)0xE72E).ToString();
	private static readonly string UnlockedGlyph = ((char)0xE785).ToString();

	private readonly Grid content = new();
	private readonly Canvas overlay = new() { IsHitTestVisible = false };
	private readonly Border highlight = new() { Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(4) };
	private readonly List<GroupView> groupViews = [];

	// Each node's visual from the last Render (reused by the next), and the
	// ones the Render under way has placed.
	private Dictionary<DockNode, FrameworkElement> built = [];
	private Dictionary<DockNode, FrameworkElement> building = [];

	// Where the cursor's tip sits in a floated window: on its tab.
	private static readonly Point TabGrip = new(40, 15);

	// --- the group's body: its panels, kept --------------------------------

	// A tab group's body holds every panel of the group that has been shown,
	// one on top of the other: the one showing visible, the rest hidden. A
	// hidden panel stays loaded, so switching back to it shows it as it was -
	// taking it out and putting it back made it load (and refresh) again each
	// time. A panel leaves the body when it leaves the group.
	private static readonly object DeckMarker = new();

	// One tab group's view: the bar above (the strip of tabs, the group bar under it, the showing panel's
	// buttons - the Alexander.Gui.Chrome project's, hot-loaded, or BasicTabBar when that isn't there) and
	// the body under it holding its panels.
	private sealed class GroupView(TabGroup group, Grid view, Border body) {
		public TabGroup Group { get; } = group;
		public Grid View { get; } = view;
		public Border Body { get; } = body;
		public ITabBar Bar { get; set; } = null!;
		public ITabBarHost BarHost { get; set; } = null!;
	}

	// What a group's tab bar asks of the GUI (the bar only knows the tabs by their keys: the panels, and
	// the groups of tabs, themselves).
	private sealed class GroupBarHost(DockHost dock, TabGroup group) : ITabBarHost, ITabDragHost {
		public void Select(object key) {
			dock.SelectAndFocus(group, key);
		}

		public void AttachDrag(FrameworkElement tab, object key) {
			dock.AttachBarDrag(group, tab, key);
		}

		public ITabDragHost Drag => this;

		// The pointer side of a drag is the tab bar's (ITabDragHost); what a place is, is the dock's.
		public UIElement Space => dock;

		public Point? ToScreen(Point position) {
			return dock.ToScreen(position);
		}

		public Point? FromScreen(Point screen) {
			return dock.FromScreen(screen);
		}

		public bool TryGetCursor(out int x, out int y) {
			return NativeWindows.TryGetCursor(out x, out y);
		}

		public bool IsPrimaryButtonDown() {
			return NativeWindows.IsPrimaryButtonDown();
		}

		public void Over(object key, Point position) {
			dock.TabDragOver(group, key, position);
		}

		public void Drop(object key, Point position) {
			dock.TabDragDrop(group, key, position);
		}

		public void Click(object key) {
			dock.TabDragClick(group, key);
		}

		public IReadOnlyList<TabCommand> CommandsFor(object key) {
			return dock.CommandsFor(group, key);
		}

		public void SetStackLook(object stack, string? icon, string? color) {
			dock.SetStackLook(group, stack, icon, color);
		}
	}

	private readonly record struct DropTarget(TabGroup Group, DockZone Zone, Rect Area, int? Index, IPanel? StackOn = null);

	private readonly DockManager manager;

	// Set while a tab is held down: ends the drag (position, released).
	private Action<Point, bool>? activeDragFinish;

	// The window currently showing this drag's drop highlight.
	private DockHost? hoverHost;

	// Outside every window: the would-be window under the cursor. Null,
	// with previewFailed set, where it can't be shown (not Windows).
	private DragPreview? preview;
	private bool previewFailed;

	public DockHost(DockManager manager, Window window, bool isMain) {
		this.manager = manager;
		Window = window;
		IsMain = isMain;

		overlay.Children.Add(highlight);

		// The release of a tab drag, wherever it lands (see AttachTabDrag).
		AddHandler(PointerReleasedEvent, new PointerEventHandler((_, e) => {
			if (activeDragFinish is { } finish) {
				finish(e.GetCurrentPoint(this).Position, true);
			}
		}), handledEventsToo: true);

		var layer = new Grid();
		layer.Children.Add(content);
		layer.Children.Add(overlay);
		Content = layer;

		// A floating window's input counts for the screen recorder's input log too (the main window's root has it).
		if (!isMain) {
			InputTap.Attach(this);
		}

		// A panel's refresh / gear changed: its group's tab bar shows it.
		Loaded += (_, _) => PanelTools.Changed += OnPanelToolsChanged;
		Unloaded += (_, _) => PanelTools.Changed -= OnPanelToolsChanged;
	}

	private void OnPanelToolsChanged(IPanel panel) {
		foreach (var groupView in groupViews.Where(view => ReferenceEquals(view.Group.Selected, panel)).ToList()) {
			RefreshBar(groupView);
		}
	}

	// The far right of the strip (the bar draws them): the showing panel's notepad, output log, refresh,
	// lock (only for a panel that has one - the Files panel's) and gear (when it has settings - they open
	// in place of its content). All of them, always in this order; the ones that don't apply are not
	// Visible, so the bar's buttons keep their places and don't vanish and come back with every tab
	// picked. A click acts on the panel showing then.
	private List<TabTool> ToolsFor(TabGroup group) {
		var showing = group.Selected;
		var tools = showing as IPanelTools;
		var locked = tools is { HasLock: true, IsLocked: true };

		// The notepad first, for every kind of panel: its to do / requests file, in the Text editor.
		return [
			new TabTool(
				"notes", NotesGlyph,
				showing is null ? "" : $"To do and requests for {PanelNotes.NameOf(showing)} (a text file)",
				false, showing is not null,
				() => {
					if (group.Selected is { } panel) {
						PanelNotes.Open(manager, panel);
					}
				}),

			// Then the output log, refresh, the lock and the gear.
			new TabTool(
				"output", OutputGlyph,
				tools is { OutputOpen: true } ? "Hide the output" : "Show the output",
				tools is { OutputOpen: true }, tools is { HasOutput: true },
				() => (group.Selected as IPanelTools)?.ToggleOutput()),

			new TabTool(
				"refresh", RefreshGlyph,
				tools is { IsRefreshing: true } ? "Refreshing…" : "Refresh",
				tools is { IsRefreshing: true }, tools is { CanRefresh: true },
				() => (group.Selected as IPanelTools)?.Refresh()),

			new TabTool(
				"lock", locked ? LockedGlyph : UnlockedGlyph,
				tools is { HasLock: true } ? tools.LockTip : "",
				locked, tools is { HasLock: true },
				() => (group.Selected as IPanelTools)?.ToggleLock()),

			new TabTool(
				"gear", GearGlyph,
				tools is { SettingsOpen: true } ? "Close the settings" : "Settings",
				tools is { SettingsOpen: true }, tools is { HasSettings: true },
				() => (group.Selected as IPanelTools)?.ToggleSettings())
		];
	}

	private static Grid? DeckOf(Border body) {
		return body.Child is Grid deck && ReferenceEquals(deck.Tag, DeckMarker) ? deck : null;
	}

	private static void ShowInBody(GroupView groupView, IPanel panel) {
		var body = groupView.Body;
		var deck = DeckOf(body);

		if (deck is null) {
			deck = new Grid { Tag = DeckMarker };
			body.Child = deck;
		}

		var element = panel.Element;

		if (!deck.Children.Contains(element)) {
			Detach(element);
			deck.Children.Add(element);
		}

		foreach (var child in deck.Children.OfType<FrameworkElement>().ToList()) {
			if (!groupView.Group.Items.Any(item => ReferenceEquals(item.Element, child))) {
				deck.Children.Remove(child);
			} else {
				child.Visibility = ReferenceEquals(child, element) ? Visibility.Visible : Visibility.Collapsed;
			}
		}
	}

	// Lets go of every panel the body holds (they're going somewhere else).
	private static void ClearBody(Border body) {
		if (DeckOf(body) is { } deck) {
			foreach (var child in deck.Children.OfType<FrameworkElement>()) {
				child.Visibility = Visibility.Visible;
			}

			deck.Children.Clear();
		}

		body.Child = null;
	}

	public Window Window { get; }

	public bool IsMain { get; }

	public DockNode? Root { get; set; }

	// Brings the visuals in line with the tree. What's still there is kept
	// where it is: a group's view, a split's grid and the panel showing in
	// each stay in place, so only what changed redraws. Taking everything
	// out and rebuilding made every panel vanish (a grey window) and load
	// again whenever one closed. Panels are never recreated, so their state
	// (output, scroll, Shell) carries over either way.
	public void Render() {
		var theme = manager.Theme;
		RequestedTheme = theme.ElementTheme;
		Background = theme.Background;
		highlight.Background = theme.AccentWash;
		highlight.BorderBrush = theme.Accent;
		highlight.BorderThickness = new Thickness(2);

		var previousViews = groupViews.ToList();
		groupViews.Clear();
		building = [];

		FrameworkElement? root = null;

		if (Root is not null) {
			DockManager.Flatten(Root);
			root = Build(Root, previousViews);
		}

		built = building;

		if (root is null) {
			content.Children.Clear();
		} else if (content.Children.Count != 1 || !ReferenceEquals(content.Children[0], root)) {
			content.Children.Clear();
			Detach(root);
			content.Children.Add(root);
		}

		// Groups that are gone let go of whatever they still show.
		foreach (var view in previousViews.Where(view => !groupViews.Contains(view))) {
			ClearBody(view.Body);
		}

		// Which floating windows may be captured follows what they hold.
		manager.NoteCapturable();
	}

	// Takes every panel element out of its container, so it can be
	// placed somewhere else.
	public void DetachPanels() {
		foreach (var view in groupViews) {
			ClearBody(view.Body);
		}
	}

	// Takes just this panel's element out of its container (it's leaving
	// its group); the others stay on screen.
	public void DetachPanel(IPanel panel) {
		Detach(panel.Element);
		panel.Element.Visibility = Visibility.Visible;
	}

	// Out of whatever holds it now, so it can go somewhere else.
	private static void Detach(FrameworkElement element) {
		var parent = element.Parent ?? VisualTreeHelper.GetParent(element);

		switch (parent) {
			case Panel panel:
				panel.Children.Remove(element);
				break;
			case Border border:
				border.Child = null;
				break;
			case ContentControl control:
				control.Content = null;
				break;
		}
	}

	// "Settings, Files" - for menus that list windows.
	public string Describe() {
		var names = DockManager.Groups(Root).SelectMany(group => group.Items).Select(panel => panel.Title).ToList();
		return names.Count == 0 ? "no tabs" : string.Join(", ", names.Take(3)) + (names.Count > 3 ? ", …" : "");
	}

	// A panel was retitled, or its icon changed (PanelLogic.TabIcon): the bar of its group draws the new one.
	public void UpdateTitle(IPanel panel) {
		RefreshBarsOf(panel);
	}

	public void UpdateIcon(IPanel panel) {
		RefreshBarsOf(panel);
	}

	private void RefreshBarsOf(IPanel panel) {
		foreach (var groupView in groupViews.Where(view => view.Group.Items.Contains(panel)).ToList()) {
			RefreshBar(groupView);
		}
	}

	// Shows a tab without rebuilding anything else.
	public void Select(TabGroup group, IPanel panel) {
		manager.Select(group, panel);

		if (groupViews.FirstOrDefault(view => view.Group == group) is not { } groupView) {
			Render();
			return;
		}

		ShowInBody(groupView, panel);

		// With groups: the group tab names the one showing, and the group bar shows (or goes) - which
		// rebuilds tabs, so not inside the click: it would rebuild the tab clicked.
		if (group.StackOf.Count > 0) {
			UiThread.Post(() => RefreshBar(groupView));
		} else {
			RefreshBar(groupView);
		}
	}

	// Shows a panel and gives it the keyboard (the bar's list of tabs, and a group's menu).
	private void SelectAndFocus(TabGroup group, object key) {
		if (key is IPanel panel) {
			Select(group, panel);
			panel.Element.Focus(FocusState.Programmatic);
		}
	}

	// --- building ---------------------------------------------------------

	private FrameworkElement Build(DockNode node, List<GroupView> previousViews) {
		FrameworkElement element = node switch {
			SplitNode split => BuildSplit(split, previousViews),
			TabGroup group => BuildGroup(group, previousViews),
			_ => new Grid()
		};

		building[node] = element;
		return element;
	}

	// The split's grid from last time when there is one: its sizes and
	// bars are redone (cheap), children still in it stay put, and only
	// new ones are moved in.
	private Grid BuildSplit(SplitNode split, List<GroupView> previousViews) {
		var grid = built.TryGetValue(split, out var old) && old is Grid reused ? reused : new Grid();
		var horizontal = split.Orientation == Orientation.Horizontal;
		var wanted = new List<FrameworkElement>();

		grid.ColumnDefinitions.Clear();
		grid.RowDefinitions.Clear();

		for (var index = 0; index < split.Children.Count; index++) {
			if (index > 0) {
				AddDefinition(grid, horizontal, new GridLength(5));
				var splitter = CreateSplitter(split, index - 1, grid, horizontal);
				Place(splitter, grid.ColumnDefinitions.Count + grid.RowDefinitions.Count - 1, horizontal);
				wanted.Add(splitter);
			}

			AddDefinition(grid, horizontal, new GridLength(Math.Max(0.01, split.Sizes[index]), GridUnitType.Star));
			var child = Build(split.Children[index], previousViews);
			Place(child, grid.ColumnDefinitions.Count + grid.RowDefinitions.Count - 1, horizontal);
			wanted.Add(child);
		}

		foreach (var stale in grid.Children.OfType<FrameworkElement>().Where(element => !wanted.Contains(element)).ToList()) {
			grid.Children.Remove(stale);
		}

		foreach (var element in wanted) {
			if (!grid.Children.Contains(element)) {
				Detach(element);
				grid.Children.Add(element);
			}
		}

		return grid;
	}

	private static void AddDefinition(Grid grid, bool horizontal, GridLength length) {
		if (horizontal) {
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = length });
		} else {
			grid.RowDefinitions.Add(new RowDefinition { Height = length });
		}
	}

	// Both, so an element moved over from a split running the other way
	// doesn't keep its old row (or column).
	private static void Place(FrameworkElement element, int index, bool horizontal) {
		Grid.SetColumn(element, horizontal ? index : 0);
		Grid.SetRow(element, horizontal ? 0 : index);
	}

	// The bar between children first and first + 1. Dragging it moves
	// space between just those two, keeping their combined weight.
	private Border CreateSplitter(SplitNode split, int first, Grid grid, bool horizontal) {
		var bar = new Border { Background = manager.Theme.Splitter };
		var dragging = false;
		double start = 0, firstPixels = 0, secondPixels = 0, totalWeight = 0;

		double Along(PointerRoutedEventArgs e) {
			var point = e.GetCurrentPoint(grid).Position;
			return horizontal ? point.X : point.Y;
		}

		double Actual(int child) {
			return horizontal
				? grid.ColumnDefinitions[child * 2].ActualWidth
				: grid.RowDefinitions[child * 2].ActualHeight;
		}

		void SetWeight(int child, double weight) {
			var length = new GridLength(Math.Max(0.01, weight), GridUnitType.Star);

			if (horizontal) {
				grid.ColumnDefinitions[child * 2].Width = length;
			} else {
				grid.RowDefinitions[child * 2].Height = length;
			}
		}

		bar.PointerPressed += (_, e) => {
			dragging = bar.CapturePointer(e.Pointer);
			start = Along(e);
			firstPixels = Actual(first);
			secondPixels = Actual(first + 1);
			totalWeight = split.Sizes[first] + split.Sizes[first + 1];
			e.Handled = true;
		};

		bar.PointerMoved += (_, e) => {
			if (!dragging) {
				return;
			}

			var pixels = firstPixels + secondPixels;

			if (pixels <= 0) {
				return;
			}

			var newFirst = Math.Clamp(firstPixels + Along(e) - start, 40, Math.Max(40, pixels - 40));
			split.Sizes[first] = totalWeight * newFirst / pixels;
			split.Sizes[first + 1] = totalWeight - split.Sizes[first];
			SetWeight(first, split.Sizes[first]);
			SetWeight(first + 1, split.Sizes[first + 1]);
		};

		bar.PointerReleased += (_, e) => {
			dragging = false;
			bar.ReleasePointerCapture(e.Pointer);
		};

		bar.PointerCaptureLost += (_, _) => dragging = false;

		return bar;
	}

	// The group's view from last time when there is one: its bar redraws itself from what the group is
	// now (cheap), and the panel showing stays put unless another one is picked now.
	private Grid BuildGroup(TabGroup group, List<GroupView> previousViews) {
		if (previousViews.FirstOrDefault(view => view.Group == group) is not { } existing) {
			return BuildNewGroup(group);
		}

		var theme = manager.Theme;
		existing.View.Background = theme.Surface;
		existing.Body.Background = theme.Background;
		groupViews.Add(existing);

		ShowSelected(existing);
		return existing.View;
	}

	// The selected panel in the group's body (moved in from wherever it
	// was), or the hint when the main window's group is empty.
	private void ShowSelected(GroupView groupView) {
		var group = groupView.Group;
		var body = groupView.Body;
		group.Selected ??= group.Items.FirstOrDefault();

		if (group.Selected is { } selected) {
			ShowInBody(groupView, selected);
		} else if (IsMain) {
			if (body.Child is TextBlock hint) {
				hint.Foreground = manager.Theme.Muted;
			} else {
				ClearBody(body);
				body.Child = new TextBlock {
					Text = "File > New command window, or drag a tab here.",
					Foreground = manager.Theme.Muted,
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Center
				};
			}
		} else {
			ClearBody(body);
		}

		// The bar: its tabs, the one showing, its buttons.
		RefreshBar(groupView);
	}

	private Grid BuildNewGroup(TabGroup group) {
		var theme = manager.Theme;
		var body = new Border { Background = theme.Background };

		// The bar above, the body under it.
		var view = new Grid { Background = theme.Surface };
		view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		view.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		Grid.SetRow(body, 1);
		view.Children.Add(body);

		var groupView = new GroupView(group, view, body) { BarHost = new GroupBarHost(this, group) };
		groupViews.Add(groupView);
		MakeBar(groupView);

		ShowSelected(groupView);

		// Focus inside a group makes its panel the active one.
		body.GotFocus += (_, _) => {
			if (group.Selected is { } focused) {
				manager.NoteFocus(group, focused);
			}
		};

		return view;
	}
}
