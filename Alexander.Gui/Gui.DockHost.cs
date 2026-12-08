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
//     the strip; right-click to rename it, or show / take out / close /
//     ungroup its tabs;
//   * drag a tab onto another of Alexander's windows to dock it there (a
//     floating window that loses its last tab closes);
//   * drag a tab out of every window to float it in a window of its own,
//     where a half-transparent preview under the cursor showed it;
//   * drag the bars between groups to resize;
//   * right-click a tab for Close / Float / Dock in main window / Split.
internal sealed class DockHost : UserControl {
	// SubBar / SubStrip: the group bar - the tabs of the group showing, under the strip.
	// Tools: the far right of the strip - the showing panel's refresh and gear.
	private sealed record GroupView(TabGroup Group, Grid View, Border Body, StackPanel Strip, FrameworkElement Header, Border SubBar, StackPanel SubStrip, StackPanel Tools);

	// Segoe MDL2 Assets: Refresh, Settings (the gear).
	private static readonly string RefreshGlyph = ((char)0xE72C).ToString();
	private static readonly string GearGlyph = ((char)0xE713).ToString();
	private static readonly string OutputGlyph = ((char)0xE8FD).ToString();

	// Segoe MDL2 Assets: Lock, Unlock (a panel's lock, next to its gear).
	private static readonly string LockedGlyph = ((char)0xE72E).ToString();
	private static readonly string UnlockedGlyph = ((char)0xE785).ToString();

	private readonly record struct DropTarget(TabGroup Group, DockZone Zone, Rect Area, int? Index, IPanel? StackOn = null);

	// A group's tab in the strip: its stack and its tabs, in tab order.
	private sealed record StackTag(TabStack Stack, List<IPanel> Members);

	// Segoe MDL2 Assets: Folder (closed), FolderOpen - a group of tabs, which is the dock's own
	// (blue, like the System panels), not a panel's.
	private static readonly string FolderClosedGlyph = ((char)0xE8B7).ToString();
	private static readonly string FolderOpenGlyph = ((char)0xE838).ToString();

	// The font a panel's tab icon is a glyph of, unless its PanelTabIcon names another.
	private const string DefaultIconFont = "Segoe MDL2 Assets";

	// A panel's tab: the row holding its icon (when it has one) and title.
	private sealed record TabParts(StackPanel Row, TextBlock Icon);

	private readonly DockManager manager;
	private readonly Grid content = new();
	private readonly Canvas overlay = new() { IsHitTestVisible = false };
	private readonly Border highlight = new() { Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(4) };
	private readonly List<GroupView> groupViews = [];
	private readonly Dictionary<string, TextBlock> titles = new();
	private readonly Dictionary<string, TabParts> tabParts = new();

	// Each node's visual from the last Render (reused by the next), and the
	// ones the Render under way has placed.
	private Dictionary<DockNode, FrameworkElement> built = [];
	private Dictionary<DockNode, FrameworkElement> building = [];

	// Set while a tab is held down: ends the drag (position, released).
	private Action<Point, bool>? activeDragFinish;

	// The window currently showing this drag's drop highlight.
	private DockHost? hoverHost;

	// Outside every window: the would-be window under the cursor. Null,
	// with previewFailed set, where it can't be shown (not Windows).
	private DragPreview? preview;
	private bool previewFailed;

	// Where the cursor's tip sits in a floated window: on its tab.
	private static readonly Point TabGrip = new(40, 15);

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
		foreach (var groupView in groupViews.Where(view => ReferenceEquals(view.Group.Selected, panel))) {
			UpdateTools(groupView);
		}
	}

	// The far right of the strip: the showing panel's output log button, its refresh, then its gear
	// (when it has settings - they open in place of its content).
	//
	// The two buttons are made once per tab group and kept: switching tabs
	// only changes how they look (and whether they show), so they don't
	// vanish and come back with every tab picked. A click acts on the panel
	// showing then.
	private void UpdateTools(GroupView groupView) {
		var theme = manager.Theme;
		var tools = groupView.Group.Selected as IPanelTools;

		Button Tool(string key, string glyph, Action<IPanelTools> act) {
			if (groupView.Tools.Children.OfType<Button>().FirstOrDefault(have => Equals(have.Tag, key)) is { } kept) {
				return kept;
			}

			var button = new Button {
				Tag = key,
				Content = new FontIcon { Glyph = glyph, FontSize = 14 },
				Padding = new Thickness(7, 4, 7, 4),
				MinWidth = 0,
				MinHeight = 0,
				Margin = new Thickness(2, 0, 0, 0),
				BorderThickness = new Thickness(0),
				VerticalAlignment = VerticalAlignment.Center
			};

			button.Click += (_, _) => {
				if (groupView.Group.Selected is IPanelTools showing) {
					act(showing);
				}
			};

			groupView.Tools.Children.Add(button);
			return button;
		}

		void Show(Button button, bool shown, bool lit, string tip) {
			button.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;

			if (!shown) {
				return;
			}

			if (button.Content is FontIcon icon) {
				icon.Foreground = lit ? theme.Accent : theme.Muted;
			}

			button.Background = lit ? theme.Background : theme.Transparent;

			if (!Equals(ToolTipService.GetToolTip(button), tip)) {
				ToolTipService.SetToolTip(button, tip);
			}
		}

		// The output log first, then refresh, then the gear (made in that order, once).
		Show(
			Tool("output", OutputGlyph, showing => showing.ToggleOutput()),
			tools is { HasOutput: true },
			tools is { OutputOpen: true },
			tools is { OutputOpen: true } ? "Hide the output" : "Show the output");

		Show(
			Tool("refresh", RefreshGlyph, showing => showing.Refresh()),
			tools is { CanRefresh: true },
			tools is { IsRefreshing: true },
			tools is { IsRefreshing: true } ? "Refreshing…" : "Refresh");

		// The lock, between refresh and the gear: only for a panel that has one (the Files panel's).
		var lockButton = Tool("lock", LockedGlyph, showing => showing.ToggleLock());
		var locked = tools is { HasLock: true, IsLocked: true };

		Show(lockButton, tools is { HasLock: true }, locked, tools is { HasLock: true } ? tools.LockTip : "");

		if (lockButton.Content is FontIcon lockIcon) {
			lockIcon.Glyph = locked ? LockedGlyph : UnlockedGlyph;
		}

		Show(
			Tool("gear", GearGlyph, showing => showing.ToggleSettings()),
			tools is { HasSettings: true },
			tools is { SettingsOpen: true },
			tools is { SettingsOpen: true } ? "Close the settings" : "Settings");
	}

	// --- the group's body: its panels, kept --------------------------------

	// A tab group's body holds every panel of the group that has been shown,
	// one on top of the other: the one showing visible, the rest hidden. A
	// hidden panel stays loaded, so switching back to it shows it as it was -
	// taking it out and putting it back made it load (and refresh) again each
	// time. A panel leaves the body when it leaves the group.
	private static readonly object DeckMarker = new();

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
		titles.Clear();
		tabParts.Clear();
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

	public void UpdateTitle(IPanel panel) {
		if (titles.TryGetValue(panel.ContentId, out var title)) {
			title.Text = panel.Title;
		}
	}

	// The panel's icon changed (PanelLogic.TabIcon): its tab draws the new one.
	public void UpdateIcon(IPanel panel) {
		if (tabParts.TryGetValue(panel.ContentId, out var parts)) {
			ApplyIcon(parts, panel);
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
		StyleTabs(groupView);
		UpdateTools(groupView);

		// With groups: the group tab names the one showing, and the group bar
		// shows (or goes). Not inside the click: it rebuilds the tab clicked.
		if (group.StackOf.Count > 0 || groupView.SubBar.Visibility == Visibility.Visible) {
			UiThread.Post(() => {
				FillStrip(groupView);
				StyleTabs(groupView);
			});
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

	// The group's view from last time when there is one: its tabs are
	// redone (cheap), and the panel showing stays put unless another one
	// is picked now.
	private Grid BuildGroup(TabGroup group, List<GroupView> previousViews) {
		if (previousViews.FirstOrDefault(view => view.Group == group) is not { } existing) {
			return BuildNewGroup(group);
		}

		var theme = manager.Theme;
		existing.View.Background = theme.Surface;
		existing.Body.Background = theme.Background;

		if (existing.Header is ScrollViewer scroller) {
			scroller.Background = theme.Surface;
		}

		if (existing.Tools.Parent is Grid headerRow) {
			headerRow.Background = theme.Surface;
		}

		existing.SubBar.Background = theme.Background;
		existing.SubBar.BorderBrush = theme.Border;
		groupViews.Add(existing);
		FillStrip(existing);

		ShowSelected(existing);
		StyleTabs(existing);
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

		UpdateTools(groupView);
	}

	private Grid BuildNewGroup(TabGroup group) {
		var theme = manager.Theme;

		var strip = new StackPanel { Orientation = Orientation.Horizontal };
		// MinHeight keeps an empty group's strip a drop target too.
		var stripScroller = new ScrollViewer {
			MinHeight = 30,
			Content = strip,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
			HorizontalScrollMode = ScrollMode.Enabled,
			VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
			VerticalScrollMode = ScrollMode.Disabled,
			Background = theme.Surface
		};

		var body = new Border { Background = theme.Background };

		// The group bar: shown while one of a group's tabs is.
		var subStrip = new StackPanel { Orientation = Orientation.Horizontal };
		var subBar = new Border {
			Child = new ScrollViewer {
				Content = subStrip,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
				HorizontalScrollMode = ScrollMode.Enabled,
				VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
				VerticalScrollMode = ScrollMode.Disabled
			},
			Background = theme.Background,
			BorderBrush = theme.Border,
			BorderThickness = new Thickness(0, 0, 0, 1),
			Padding = new Thickness(14, 0, 0, 0),
			Visibility = Visibility.Collapsed
		};

		// The strip's far right: the showing panel's refresh and gear.
		var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0) };
		var headerRow = new Grid { Background = theme.Surface };
		headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(tools, 1);
		headerRow.Children.Add(stripScroller);
		headerRow.Children.Add(tools);

		var view = new Grid { Background = theme.Surface };
		view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		view.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		Grid.SetRow(subBar, 1);
		Grid.SetRow(body, 2);
		view.Children.Add(headerRow);
		view.Children.Add(subBar);
		view.Children.Add(body);

		var groupView = new GroupView(group, view, body, strip, stripScroller, subBar, subStrip, tools);
		groupViews.Add(groupView);
		FillStrip(groupView);

		ShowSelected(groupView);

		// Focus inside a group makes its panel the active one.
		body.GotFocus += (_, _) => {
			if (group.Selected is { } focused) {
				manager.NoteFocus(group, focused);
			}
		};

		StyleTabs(groupView);
		return view;
	}

	// The group's tabs: its own tabs first (left), then its groups (right of
	// them, after a divider); and the group bar - the tabs of the group
	// showing, under the strip.
	private void FillStrip(GroupView groupView) {
		var group = groupView.Group;
		var theme = manager.Theme;
		groupView.Strip.Children.Clear();

		foreach (var panel in group.Items.Where(panel => group.StackFor(panel) is null)) {
			groupView.Strip.Children.Add(BuildTab(groupView, panel));
		}

		var stacks = group.Items.Select(group.StackFor).OfType<TabStack>().Distinct().ToList();

		if (stacks.Count > 0 && groupView.Strip.Children.Count > 0) {
			groupView.Strip.Children.Add(new Border {
				Width = 1,
				Height = 18,
				Margin = new Thickness(6, 0, 6, 0),
				VerticalAlignment = VerticalAlignment.Center,
				Background = theme.Border
			});
		}

		foreach (var stack in stacks) {
			groupView.Strip.Children.Add(BuildStackTab(groupView, stack, group.Members(stack)));
		}

		// The group bar: the open group's tabs, if one is open.
		groupView.SubStrip.Children.Clear();

		if (stacks.FirstOrDefault(stack => stack.Open) is { } showing) {
			foreach (var member in group.Members(showing)) {
				groupView.SubStrip.Children.Add(BuildTab(groupView, member));
			}

			groupView.SubBar.Visibility = Visibility.Visible;
		} else {
			groupView.SubBar.Visibility = Visibility.Collapsed;
		}

		UpdateTools(groupView);
	}

	// A group of tabs as one tab: an open or closed folder, its name, and
	// how many tabs it holds (lighter). Clicking it opens or closes its row
	// of tabs under the strip; right-clicking it has its menu.
	private Border BuildStackTab(GroupView groupView, TabStack stack, List<IPanel> members) {
		var theme = manager.Theme;

		var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		row.Children.Add(new TextBlock {
			Text = stack.Open ? FolderOpenGlyph : FolderClosedGlyph,
			FontFamily = new FontFamily(DefaultIconFont),
			Foreground = theme.GroupBrush(PanelGroup.System),
			VerticalAlignment = VerticalAlignment.Center
		});
		row.Children.Add(new TextBlock {
			Text = stack.Name,
			VerticalAlignment = VerticalAlignment.Center,
			MaxWidth = 240,
			TextTrimming = TextTrimming.CharacterEllipsis
		});
		row.Children.Add(new TextBlock {
			Text = members.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
			Foreground = theme.Muted,
			FontSize = 11,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0, 0, 6, 0)
		});

		var tab = new Border {
			Child = row,
			Padding = new Thickness(10, 5, 4, 5),
			BorderThickness = new Thickness(0, 0, 0, 2),
			Tag = new StackTag(stack, members)
		};

		// A click (or a double-click) opens it and keeps it open; picking one
		// of the main tabs closes it. Dragging it moves the whole group, the
		// way a tab moves.
		var front = members.Contains(stack.Front) ? stack.Front : members[0];

		AttachTabDrag(
			tab,
			groupView,
			front,
			onClick: _ => manager.OpenStack(groupView.Group, stack),
			onDrop: position => DropStack(groupView.Group, stack, position),
			previewTitle: stack.Name);

		tab.DoubleTapped += (_, e) => e.Handled = true;

		tab.RightTapped += (_, e) => {
			ShowStackMenu(tab, groupView, stack);
			e.Handled = true;
		};

		ToolTipService.SetToolTip(tab, $"{stack.Name}: {string.Join(", ", members.Select(member => member.Title))}. Click to open its tabs (picking a main tab closes them); drag to move the group; right-click to rename it.");
		return tab;
	}

	// The group's drop-down: every tab in it (the one showing ticked) - pick
	// one to show it; then take one out, close one, or ungroup them all.
	private void ShowStackMenu(FrameworkElement anchor, GroupView groupView, TabStack stack) {
		var group = groupView.Group;
		var members = group.Members(stack);
		var menu = new MenuFlyout();

		var rename = new MenuFlyoutItem { Text = "Rename group…" };
		rename.Click += (_, _) => RenameStackAsync(group, stack).Forget("Renaming a tab group");
		menu.Items.Add(rename);
		menu.Items.Add(new MenuFlyoutSeparator());

		foreach (var member in members) {
			var item = new ToggleMenuFlyoutItem { Text = member.Title, IsChecked = ReferenceEquals(member, group.Selected) };
			item.Click += (_, _) => {
				Select(group, member);
				member.Element.Focus(FocusState.Programmatic);
			};
			menu.Items.Add(item);
		}

		menu.Items.Add(new MenuFlyoutSeparator());

		MenuFlyoutSubItem Sub(string text, Action<IPanel> act) {
			var sub = new MenuFlyoutSubItem { Text = text };

			foreach (var member in members) {
				var item = new MenuFlyoutItem { Text = member.Title };
				item.Click += (_, _) => act(member);
				sub.Items.Add(item);
			}

			return sub;
		}

		menu.Items.Add(Sub("Take out of the group", member => manager.TakeOutOfStack(group, member)));
		menu.Items.Add(Sub("Close", manager.Close));

		var ungroup = new MenuFlyoutItem { Text = "Ungroup all" };
		ungroup.Click += (_, _) => manager.Ungroup(group, stack);
		menu.Items.Add(ungroup);

		menu.ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
	}

	// Asks for the group's new name.
	private async Task RenameStackAsync(TabGroup group, TabStack stack) {
		if (XamlRoot is null) {
			return;
		}

		var box = new TextBox { Text = stack.Name, MinWidth = 280 };
		box.SelectAll();

		var dialog = new ContentDialog {
			Title = "Rename group",
			Content = box,
			PrimaryButtonText = "Rename",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = XamlRoot
		};

		if (await Diagnostics.ShowDialogAsync(dialog) == ContentDialogResult.Primary) {
			manager.RenameStack(group, stack, box.Text);
		}
	}

	// A strip child's first panel in tab order (a group's first tab).
	private static IPanel? FirstPanel(TabGroup group, FrameworkElement element) {
		return element.Tag switch {
			IPanel panel => panel,
			StackTag stack => group.Items.FirstOrDefault(stack.Members.Contains),
			_ => null
		};
	}

	// The panel a tab is dropped onto to group with it: a group's front.
	private static IPanel? FrontPanel(FrameworkElement element) {
		return element.Tag switch {
			IPanel panel => panel,
			StackTag stack => stack.Members.Contains(stack.Stack.Front) ? stack.Stack.Front : stack.Members[0],
			_ => null
		};
	}

	// onClick: what a click (no drag) does instead of showing the tab - given where (this host's coordinates).
	private Border BuildTab(GroupView groupView, IPanel panel, Action<Point>? onClick = null) {
		var theme = manager.Theme;

		var title = new TextBlock {
			Text = panel.Title,
			VerticalAlignment = VerticalAlignment.Center,
			MaxWidth = 240,
			TextTrimming = TextTrimming.CharacterEllipsis
		};

		titles[panel.ContentId] = title;

		// No ✕: a tab closes from its right-click menu (Close is its first item).
		var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		row.Children.Add(title);

		// Its icon, if it has one: the panel says (IPanel.TabIcon) - nothing is decided here.
		var parts = new TabParts(row, new TextBlock { VerticalAlignment = VerticalAlignment.Center });
		tabParts[panel.ContentId] = parts;
		ApplyIcon(parts, panel);

		var tab = new Border {
			Child = row,
			Padding = new Thickness(10, 5, 10, 5),
			BorderThickness = new Thickness(0, 0, 0, 2),
			Tag = panel
		};

		AttachTabDrag(tab, groupView, panel, onClick);

		tab.RightTapped += (_, e) => {
			ShowTabMenu(tab, groupView.Group, panel, e.GetPosition(tab));
			e.Handled = true;
		};

		return tab;
	}

	// The icon before a panel's title: what the panel gives (IPanel.TabIcon - a hot panel asks its
	// logic, then its [Panel] attribute), coloured by its group (GuiTheme.GroupBrush). In the tab when
	// there is one and out of it when there isn't, so a tab without an icon keeps no gap.
	private void ApplyIcon(TabParts parts, IPanel panel) {
		if (panel.TabIcon is not { IsNone: false } icon) {
			parts.Row.Children.Remove(parts.Icon);
			return;
		}

		var font = icon.Font ?? DefaultIconFont;

		if (parts.Icon.FontFamily?.Source != font) {
			parts.Icon.FontFamily = new FontFamily(font);
		}

		parts.Icon.Text = icon.Glyph;
		parts.Icon.Foreground = manager.Theme.GroupBrush(icon.Group);

		if (!parts.Row.Children.Contains(parts.Icon)) {
			parts.Row.Children.Insert(0, parts.Icon);
		}
	}

	// The tab showing: the panel background and an accent underline. A
	// group's tab is a lighter shade when another tab is showing.
	private void StyleTabs(GroupView groupView) {
		var theme = manager.Theme;

		foreach (var tab in groupView.Strip.Children.OfType<Border>().Concat(groupView.SubStrip.Children.OfType<Border>()).Where(tab => tab.Tag is IPanel or StackTag)) {
			var isGroup = tab.Tag is StackTag;
			var selected = tab.Tag is StackTag stack ? stack.Members.Contains(groupView.Group.Selected!) : tab.Tag == groupView.Group.Selected;

			if (tab.Tag is StackTag { Stack.Open: var open }) {
				// A group: the accent as its trim; the same colour fills it while it's open.
				tab.Background = open ? theme.AccentWash : selected ? theme.Background : theme.Surface;
				tab.BorderBrush = theme.Accent;
				continue;
			}

			tab.Background = selected ? theme.Background : theme.Surface;
			tab.BorderBrush = selected ? theme.Accent : theme.Transparent;

			// A theme change recolours its icon (and the panel may have changed it).
			if (tab.Tag is IPanel shown && tabParts.TryGetValue(shown.ContentId, out var parts)) {
				ApplyIcon(parts, shown);
			}
		}
	}

	private void ShowTabMenu(FrameworkElement tab, TabGroup group, IPanel panel, Point position) {
		var menu = new MenuFlyout();

		void Add(string text, Action action) {
			var item = new MenuFlyoutItem { Text = text };
			item.Click += (_, _) => action();
			menu.Items.Add(item);
		}

		Add("Close", () => manager.RequestClose(panel).Forget("Closing a tab"));
		menu.Items.Add(new MenuFlyoutSeparator());

		if (IsMain) {
			Add("Float in a new window", () => manager.Float(panel));
		} else {
			Add("Dock in main window", () => manager.DockToMain(panel));
		}

		// The same as dragging onto another window, as a menu.
		var others = manager.Hosts.Where(host => host != this && host.Root is not null).ToList();

		if (others.Count > 0) {
			var moveTo = new MenuFlyoutSubItem { Text = "Move to window" };

			foreach (var host in others) {
				var item = new MenuFlyoutItem { Text = host.IsMain ? "Main window" : $"Window with {host.Describe()}" };
				item.Click += (_, _) => manager.MoveTo(panel, host);
				moveTo.Items.Add(item);
			}

			menu.Items.Add(moveTo);
		}

		if (group.Items.Count > 1) {
			Add("Split right", () => manager.Dock(panel, group, DockZone.Right));
			Add("Split down", () => manager.Dock(panel, group, DockZone.Bottom));
		}

		// In a group: out of it, or the whole group apart.
		if (group.StackFor(panel) is { } stack) {
			menu.Items.Add(new MenuFlyoutSeparator());
			Add($"Take {panel.Title} out of the group", () => manager.TakeOutOfStack(group, panel));
			Add("Ungroup all", () => manager.Ungroup(group, stack));
		}

		menu.ShowAt(tab, position);
	}

	// --- tab dragging -------------------------------------------------------

	// A tab drag ends on whichever arrives first: the tab's PointerReleased,
	// the host's (handledEventsToo - if the release is routed to wherever
	// the pointer is rather than to the tab holding capture), or the tab's
	// PointerCaptureLost. On Uno a release outside the capturing element
	// can arrive only as a lost capture, which used to cancel the drop.
	//
	// On Windows a lost capture while the button is still down (showing
	// the preview window can take it) isn't the end: the drag carries on
	// by polling the cursor and button until the real release.
	//
	// onDrop: what a drop does instead of moving panel (a group's tab moves
	// all its tabs); previewTitle: the preview window's title then.
	private void AttachTabDrag(Border tab, GroupView groupView, IPanel panel, Action<Point>? onClick = null, Action<Point>? onDrop = null, string? previewTitle = null) {
		var pressed = false;
		var dragging = false;
		var start = default(Point);
		var last = default(Point);
		Microsoft.UI.Dispatching.DispatcherQueueTimer? poller = null;

		// Screen cursor minus ToScreen(pointer): the window frame's offset,
		// measured on real pointer events so polling can convert back.
		Point? cursorOffset = null;

		void Track(Point position, bool fromPointer) {
			last = position;

			if (!dragging && (Math.Abs(last.X - start.X) > 8 || Math.Abs(last.Y - start.Y) > 8)) {
				dragging = true;
			}

			if (!dragging) {
				return;
			}

			if (fromPointer && NativeWindows.TryGetCursor(out var x, out var y) && ToScreen(position) is { } screen) {
				cursorOffset = new Point(x - screen.X, y - screen.Y);
			}

			ShowDragFeedback(position);
			UpdatePreview(panel, position, previewTitle);
		}

		void Finish(Point position, bool released) {
			if (!pressed) {
				return;
			}

			pressed = false;
			activeDragFinish = null;
			poller?.Stop();
			poller = null;

			if (dragging) {
				dragging = false;
				HideDragFeedback();

				// Not inside the event: the drop rebuilds the strip this
				// tab lives in.
				UiThread.Post(() => {
					if (onDrop is null) {
						DropPanelSafely(panel, position);
						return;
					}

					try {
						onDrop(position);
					}
					catch (Exception exception) {
						Diagnostics.Report("Docking a group of tabs", exception);
					}
				});
			} else if (released && onClick is not null) {
				onClick(position);
			} else if (released) {
				Select(groupView.Group, panel);
				panel.Element.Focus(FocusState.Programmatic);
			}
		}

		void StartPolling() {
			if (poller is not null) {
				return;
			}

			poller = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
			poller.Interval = TimeSpan.FromMilliseconds(15);
			poller.Tick += (_, _) => {
				if (!NativeWindows.IsPrimaryButtonDown()) {
					Finish(last, released: true);
					return;
				}

				if (cursorOffset is { } offset
					&& NativeWindows.TryGetCursor(out var x, out var y)
					&& FromScreen(new Point(x - offset.X, y - offset.Y)) is { } local) {

					Track(local, fromPointer: false);
				}
			};

			poller.Start();
		}

		tab.PointerPressed += (_, e) => {
			var point = e.GetCurrentPoint(this);

			if (!point.Properties.IsLeftButtonPressed) {
				return;
			}

			pressed = true;
			dragging = false;
			cursorOffset = null;
			start = last = point.Position;
			activeDragFinish = Finish;
			tab.CapturePointer(e.Pointer);
			e.Handled = true;
		};

		tab.PointerMoved += (_, e) => {
			if (pressed) {
				Track(e.GetCurrentPoint(this).Position, fromPointer: true);
			}
		};

		tab.PointerReleased += (_, e) => {
			if (!pressed) {
				return;
			}

			// Finish first: releasing capture raises PointerCaptureLost.
			Finish(e.GetCurrentPoint(this).Position, released: true);
			tab.ReleasePointerCapture(e.Pointer);
			e.Handled = true;
		};

		tab.PointerCaptureLost += (_, _) => {
			if (pressed && dragging && cursorOffset is not null && NativeWindows.IsPrimaryButtonDown()) {
				StartPolling();
				return;
			}

			Finish(last, released: false);
		};
	}

	// Where a window floated from a drop at position should put its outer
	// corner: so the cursor lands on its tab. Same screen space as
	// ToScreen (outer corners), so the frame offset cancels out.
	private PointInt32? FloatPosition(Point position) {
		if (ToScreen(position) is not { } screen) {
			return null;
		}

		var scale = XamlRoot?.RasterizationScale ?? 1;

		return new PointInt32 {
			X = (int)Math.Round(screen.X - TabGrip.X * scale),
			Y = (int)Math.Round(screen.Y - TabGrip.Y * scale)
		};
	}

	// Shows the preview while the pointer is outside every window.
	private void UpdatePreview(IPanel panel, Point position, string? title = null) {
		if (Locate(position) is not null || FloatPosition(position) is not { } corner) {
			preview?.Hide();
			return;
		}

		if (preview is null && !previewFailed) {
			var size = DockManager.FloatSize(panel);
			preview = DragPreview.TryCreate(manager.Theme, title ?? panel.Title, size.Width, size.Height);
			previewFailed = preview is null;
		}

		preview?.MoveTo(corner);

		if (preview is { Usable: false }) {
			preview.Close();
			preview = null;
			previewFailed = true;
		}
	}

	private void ClosePreview() {
		var hadPreview = preview is not null;
		preview?.Close();
		preview = null;
		previewFailed = false;

		// Showing it took activation from this window; give it back (the
		// drop activates wherever the tab lands after this).
		if (hadPreview) {
			Window.Activate();
		}
	}

	private void DropPanelSafely(IPanel panel, Point position) {
		try {
			DropPanel(panel, position);
		}
		catch (Exception exception) {
			Diagnostics.Report("Docking a tab", exception);
		}
	}

	// Where a tab dropped at position (this host's coordinates) would go:
	//   * on a group's tab strip - joins that group as a tab at the slot
	//     under the pointer (or reorders, in its own group);
	//   * in the outer quarter of a group's body - docks beside it;
	//   * in the middle of the body - joins it as the last tab.
	private DropTarget? HitTest(Point position) {
		foreach (var groupView in groupViews) {
			var bounds = Bounds(groupView.View);

			if (!bounds.Contains(position) || bounds.Width <= 0 || bounds.Height <= 0) {
				continue;
			}

			var header = Bounds(groupView.Header);
			var stripBottom = header.Height > 0 ? header.Bottom : bounds.Y;

			if (position.Y <= stripBottom) {
				// The middle half of a tab: stack onto it.
				foreach (var child in groupView.Strip.Children.OfType<FrameworkElement>()) {
					var tab = Bounds(child);

					if (position.X >= tab.X + tab.Width / 4 && position.X <= tab.Right - tab.Width / 4 && FrontPanel(child) is { } onto) {
						return new DropTarget(groupView.Group, DockZone.Center, tab, null, onto);
					}
				}

				var (index, x) = InsertionPoint(groupView, position.X, bounds);
				var slot = new Rect(x - 2, bounds.Y, 4, Math.Max(4, stripBottom - bounds.Y));
				return new DropTarget(groupView.Group, DockZone.Center, slot, index);
			}

			// On the group bar: into that group (a tab of it already: nothing).
			if (groupView.SubBar.Visibility == Visibility.Visible
				&& Bounds(groupView.SubBar) is { Height: > 0 } bar
				&& bar.Contains(position)
				&& groupView.Group.StackOf.Values.FirstOrDefault(stack => stack.Open) is { } open
				&& groupView.Group.Members(open).FirstOrDefault() is { } showing) {

				return new DropTarget(groupView.Group, DockZone.Center, bar, null, showing);
			}

			if (groupView.SubBar.Visibility == Visibility.Visible && Bounds(groupView.SubBar) is { Height: > 0 } below) {
				stripBottom = Math.Max(stripBottom, below.Bottom);
			}

			var body = new Rect(bounds.X, stripBottom, bounds.Width, Math.Max(1, bounds.Bottom - stripBottom));
			var nx = (position.X - body.X) / body.Width;
			var ny = (position.Y - body.Y) / body.Height;

			var zone = nx < 0.25 ? DockZone.Left
				: nx > 0.75 ? DockZone.Right
				: ny < 0.25 ? DockZone.Top
				: ny > 0.75 ? DockZone.Bottom
				: DockZone.Center;

			var area = zone switch {
				DockZone.Left => new Rect(bounds.X, bounds.Y, bounds.Width / 2, bounds.Height),
				DockZone.Right => new Rect(bounds.X + bounds.Width / 2, bounds.Y, bounds.Width / 2, bounds.Height),
				DockZone.Top => new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height / 2),
				DockZone.Bottom => new Rect(bounds.X, bounds.Y + bounds.Height / 2, bounds.Width, bounds.Height / 2),
				_ => bounds
			};

			return new DropTarget(groupView.Group, zone, area, null);
		}

		return null;
	}

	// The tab slot nearest x: before the first tab whose middle is to the
	// right of it. Returns the slot and where to draw the marker.
	private (int Index, double X) InsertionPoint(GroupView groupView, double x, Rect groupBounds) {
		var tabs = groupView.Strip.Children.OfType<FrameworkElement>().ToList();
		var edge = groupBounds.X + 4;

		// A strip slot counts a stack as one; the index is in the group's tabs.
		int ItemsIndex(int slot) => slot < tabs.Count && FirstPanel(groupView.Group, tabs[slot]) is { } first
			? groupView.Group.Items.IndexOf(first)
			: groupView.Group.Items.Count;

		for (var index = 0; index < tabs.Count; index++) {
			var tab = Bounds(tabs[index]);

			if (x < tab.X + tab.Width / 2) {
				return (ItemsIndex(index), tab.X);
			}

			edge = tab.Right;
		}

		return (groupView.Group.Items.Count, edge);
	}

	private Rect Bounds(FrameworkElement element) {
		return element
			.TransformToVisual(this)
			.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
	}

	// --- across windows ------------------------------------------------------

	// Which window is under position (this host's coordinates, which run
	// past its edges while the tab holds the pointer), and where in it.
	// Other windows are found through screen coordinates; topmost guess:
	// floating windows before the main one.
	private (DockHost Host, Point Local)? Locate(Point position) {
		if (new Rect(0, 0, ActualWidth, ActualHeight).Contains(position)) {
			return (this, position);
		}

		if (ToScreen(position) is not { } screen) {
			return null;
		}

		foreach (var host in manager.Hosts.Reverse()) {
			if (host != this
				&& host.FromScreen(screen) is { } local
				&& new Rect(0, 0, host.ActualWidth, host.ActualHeight).Contains(local)) {

				return (host, local);
			}
		}

		return null;
	}

	// Screen pixels via the window's position. Every Alexander window has
	// the same frame, so measuring from the outer corner instead of the
	// client area cancels out between them. Null where the desktop host
	// can't report window positions.
	private Point? ToScreen(Point local) {
		try {
			var origin = Window.AppWindow.Position;
			var scale = XamlRoot?.RasterizationScale ?? 1;
			var inWindow = TransformToVisual(null).TransformPoint(local);
			return new Point(origin.X + inWindow.X * scale, origin.Y + inWindow.Y * scale);
		}
		catch {
			return null;
		}
	}

	private Point? FromScreen(Point screen) {
		try {
			var origin = Window.AppWindow.Position;
			var scale = XamlRoot?.RasterizationScale ?? 1;
			var inWindow = new Point((screen.X - origin.X) / scale, (screen.Y - origin.Y) / scale);
			return TransformToVisual(null).Inverse?.TransformPoint(inWindow);
		}
		catch {
			return null;
		}
	}

	private void ShowDragFeedback(Point position) {
		var located = Locate(position);

		if (hoverHost is not null && hoverHost != located?.Host) {
			hoverHost.HideDropTarget();
		}

		hoverHost = located?.Host;
		located?.Host.ShowDropTarget(located.Value.Local);
	}

	private void HideDragFeedback() {
		hoverHost?.HideDropTarget();
		hoverHost = null;
		HideDropTarget();
		ClosePreview();
	}

	private void ShowDropTarget(Point position) {
		if (HitTest(position) is not { } hit) {
			HideDropTarget();
			return;
		}

		Canvas.SetLeft(highlight, hit.Area.X);
		Canvas.SetTop(highlight, hit.Area.Y);
		highlight.Width = hit.Area.Width;
		highlight.Height = hit.Area.Height;
		highlight.Visibility = Visibility.Visible;
	}

	private void HideDropTarget() {
		highlight.Visibility = Visibility.Collapsed;
	}

	// Into a group of whichever window it was dropped on (this one or
	// another); outside every window, into a new window of its own.
	private void DropPanel(IPanel panel, Point position) {
		if (Locate(position) is not { } located) {
			manager.Float(panel, FloatPosition(position));
			return;
		}

		if (located.Host.HitTest(located.Local) is { } hit) {
			if (hit.StackOn is { } onto) {
				manager.Stack(panel, hit.Group, onto);
			} else {
				manager.Dock(panel, hit.Group, hit.Zone, hit.Index);
			}

			if (located.Host != this) {
				located.Host.Window.Activate();
			}
		}
	}

	// A group's tab dropped: all its tabs go where one tab would - onto a
	// tab, they join its group.
	private void DropStack(TabGroup group, TabStack stack, Point position) {
		if (Locate(position) is not { } located) {
			manager.FloatStack(group, stack, FloatPosition(position));
			return;
		}

		if (located.Host.HitTest(located.Local) is { } hit) {
			if (hit.StackOn is { } onto) {
				manager.MergeStack(group, stack, hit.Group, onto);
			} else {
				manager.DockStack(group, stack, hit.Group, hit.Zone, hit.Index);
			}

			if (located.Host != this) {
				located.Host.Window.Activate();
			}
		}
	}
}
