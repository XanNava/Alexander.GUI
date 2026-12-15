using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using Windows.Foundation;

using Leaf = Alexander.Gui.Panels.DockTree.Leaf;
using Node = Alexander.Gui.Panels.DockTree.Node;
using Split = Alexander.Gui.Panels.DockTree.Split;
using Zone = Alexander.Gui.Panels.DockTree.Zone;

namespace Alexander.Gui.Panels;

// One page of a MiniDock: an element the panel already has, under an id and the title its tab shows.
internal sealed record MiniTab(string Id, string Title, FrameworkElement Page);

// A little dock inside ONE panel, for a panel whose tabs (the Database panel's Table, Search, Graphics,
// References, Visualizer) should be movable like the window's own: drag a tab along its strip to reorder it,
// onto another group's strip to move it there, or onto the edge of a group's body to split that group
// (left / right / top / bottom) - so a panel can show two or more of its tabs at once. Tabs never leave the
// panel (there is no floating, and a drop outside the dock does nothing), and the bars between groups drag to
// resize them. Right-click a strip: put every tab back in one group.
//
//   * The groups themselves (which tab is where, how they are split) are a DockTree, which knows nothing about
//     visuals; this class draws it and turns pointer drags into moves.
//   * The pages are the panel's own elements: the dock takes them out of wherever they are and puts each in
//     the body of the group that holds its tab (the selected tab's page shows, the others are collapsed), so the
//     panel's code keeps its handles on them. PagesVisible = false hides them all (no database open).
//   * The header (the panel's toolbar) is pinned under the strip of the first group - the one at the top left.
//   * The layout is a small JSON string (Layout): save it, give it back. Ids it doesn't know are dropped, tabs
//     it doesn't mention join the first group, so a layout saved by an older panel still loads.
//   * Changed: which tabs are shown, or the groups themselves, changed by the user (not by Layout or Select
//     with raise: false). Resized: only a bar was dragged.
internal sealed class MiniDock : Grid {
	// Where a drop would go: into Leaf as the tab at Index (Center), or beside it as a new group (the others).
	// Area is what the highlight covers.
	private readonly record struct Target(Leaf Leaf, Zone Zone, int Index, Rect Area);

	private sealed class LeafView(Leaf leaf, FrameworkElement view, FrameworkElement strip, Dictionary<string, Border> tabs) {
		public Leaf Leaf { get; } = leaf;
		public FrameworkElement View { get; } = view;
		public FrameworkElement Strip { get; } = strip;
		public Dictionary<string, Border> Tabs { get; } = tabs;
	}

	private const double SplitterWidth = 5;

	private readonly IReadOnlyList<MiniTab> tabs;
	private readonly Dictionary<string, MiniTab> tabsById;
	private readonly DockTree tree;
	private readonly FrameworkElement header;
	private readonly Canvas overlay = new() { IsHitTestVisible = false };
	private readonly Grid highlight = new() { Visibility = Visibility.Collapsed };
	private readonly Border highlightFill = new() { Opacity = 0.22 };
	private readonly Border highlightLine = new() { BorderThickness = new Thickness(2) };
	private readonly Border ghost = new() { Visibility = Visibility.Collapsed, Padding = new Thickness(10, 4, 10, 4), BorderThickness = new Thickness(1), Opacity = 0.92 };
	private readonly TextBlock ghostText = new();
	private readonly List<LeafView> views = [];

	private PanelTheme theme;
	private bool pagesVisible;
	private bool headerPlaced;
	private double pad = 8;
	private double gap = 6;

	public MiniDock(PanelTheme theme, IReadOnlyList<MiniTab> tabs, FrameworkElement header) {
		this.theme = theme;
		this.tabs = tabs;
		this.header = header;
		tabsById = tabs.ToDictionary(tab => tab.Id);
		tree = new DockTree(tabs.Select(tab => tab.Id));

		highlight.Children.Add(highlightFill);
		highlight.Children.Add(highlightLine);
		ghost.Child = ghostText;
		overlay.Children.Add(highlight);
		overlay.Children.Add(ghost);
		StyleOverlay();
		Rebuild();
	}

	// The tabs shown, or the groups, changed (the user picked a tab, or moved one).
	public event Action? Changed;

	// Only the sizes changed (a bar was dragged).
	public event Action? Resized;

	// The layout as text, to keep between runs. Setting it rebuilds the groups; it raises nothing.
	public string Layout {
		get => tree.Save();
		set {
			tree.Load(value);
			Rebuild();
		}
	}

	// False: every page is hidden (there is nothing to show yet).
	public bool PagesVisible {
		get => pagesVisible;
		set {
			pagesVisible = value;
			ApplyVisibility();
		}
	}

	// The ids of the tabs showing now: one for each group.
	public IReadOnlyList<string> Shown => [.. tree.Leaves().Select(leaf => leaf.Selected).OfType<string>()];

	public bool IsShown(string id) => tree.LeafOf(id)?.Selected == id;

	public void Restyle(PanelTheme newTheme) {
		theme = newTheme;
		StyleOverlay();
		Rebuild();
	}

	// The space round a group's content, and between its toolbar and the content.
	public void Spacing(double padding, double between) {
		if (pad == padding && gap == between) {
			return;
		}

		pad = padding;
		gap = between;
		Rebuild();
	}

	// Shows a tab (in whichever group holds it). raise: false when the caller does its own showing.
	public void Select(string id, bool raise = true) {
		if (!tree.Select(id)) {
			return;
		}

		if (tree.LeafOf(id) is { } leaf && views.FirstOrDefault(view => view.Leaf == leaf) is { } view) {
			StyleTabs(view);
		}

		ApplyVisibility();

		if (raise) {
			Changed?.Invoke();
		}
	}

	// Every tab back in one group, in their first order.
	public void Reset() {
		tree.Reset();
		Rebuild();
		Changed?.Invoke();
	}

	// --- building the groups -----------------------------------------------------------------------

	private void Rebuild() {
		// Out of the old groups first: an element can have one parent.
		foreach (var tab in tabs) {
			Detach(tab.Page);
		}

		Detach(header);
		views.Clear();
		headerPlaced = false;
		Children.Clear();
		Children.Add(Build(tree.Root));
		Children.Add(overlay);
		ApplyVisibility();
	}

	private static void Detach(FrameworkElement element) {
		switch (element.Parent) {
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

	private FrameworkElement Build(Node node) {
		return node is Split split ? BuildSplit(split) : BuildLeaf((Leaf)node);
	}

	private Grid BuildSplit(Split split) {
		var grid = new Grid();
		var horizontal = split.Horizontal;

		for (var index = 0; index < split.Children.Count; index++) {
			if (index > 0) {
				AddDefinition(grid, horizontal, new GridLength(SplitterWidth), 0);
				var bar = CreateSplitter(split, index - 1, grid);
				Place(bar, grid, horizontal);
				grid.Children.Add(bar);
			}

			AddDefinition(grid, horizontal, new GridLength(Math.Max(DockTree.MinSize, split.Sizes[index]), GridUnitType.Star), horizontal ? 90 : 70);
			var child = Build(split.Children[index]);
			Place(child, grid, horizontal);
			grid.Children.Add(child);
		}

		return grid;
	}

	private static void AddDefinition(Grid grid, bool horizontal, GridLength length, double minimum) {
		if (horizontal) {
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = length, MinWidth = minimum });
		}
		else {
			grid.RowDefinitions.Add(new RowDefinition { Height = length, MinHeight = minimum });
		}
	}

	// Both, so nothing keeps a row (or column) from a split that ran the other way.
	private static void Place(FrameworkElement element, Grid grid, bool horizontal) {
		var index = (horizontal ? grid.ColumnDefinitions.Count : grid.RowDefinitions.Count) - 1;
		Grid.SetColumn(element, horizontal ? index : 0);
		Grid.SetRow(element, horizontal ? 0 : index);
	}

	// The bar between children first and first + 1: dragging it moves space between just those two.
	private Border CreateSplitter(Split split, int first, Grid grid) {
		var horizontal = split.Horizontal;
		var bar = new Border { Background = theme.Border };
		var dragging = false;
		double start = 0, firstPixels = 0, secondPixels = 0, totalWeight = 0;

		double Along(PointerRoutedEventArgs e) {
			var point = e.GetCurrentPoint(grid).Position;
			return horizontal ? point.X : point.Y;
		}

		double Actual(int child) {
			return horizontal ? grid.ColumnDefinitions[child * 2].ActualWidth : grid.RowDefinitions[child * 2].ActualHeight;
		}

		void SetWeight(int child, double weight) {
			var length = new GridLength(Math.Max(DockTree.MinSize, weight), GridUnitType.Star);

			if (horizontal) {
				grid.ColumnDefinitions[child * 2].Width = length;
			}
			else {
				grid.RowDefinitions[child * 2].Height = length;
			}
		}

		bar.PointerPressed += (_, e) => {
			if (!e.GetCurrentPoint(bar).Properties.IsLeftButtonPressed) {
				return;
			}

			dragging = bar.CapturePointer(e.Pointer);
			start = Along(e);
			firstPixels = Actual(first);
			secondPixels = Actual(first + 1);
			totalWeight = split.Sizes[first] + split.Sizes[first + 1];
			e.Handled = true;
		};

		bar.PointerMoved += (_, e) => {
			var pixels = firstPixels + secondPixels;

			if (!dragging || pixels <= 0) {
				return;
			}

			var newFirst = Math.Clamp(firstPixels + Along(e) - start, 40, Math.Max(40, pixels - 40));
			split.Sizes[first] = totalWeight * newFirst / pixels;
			split.Sizes[first + 1] = totalWeight - split.Sizes[first];
			SetWeight(first, split.Sizes[first]);
			SetWeight(first + 1, split.Sizes[first + 1]);
		};

		bar.PointerReleased += (_, e) => {
			if (!dragging) {
				return;
			}

			dragging = false;
			bar.ReleasePointerCapture(e.Pointer);
			Resized?.Invoke();
		};

		bar.PointerCaptureLost += (_, _) => {
			if (dragging) {
				dragging = false;
				Resized?.Invoke();
			}
		};

		return bar;
	}

	// A group: its strip of tabs on top, then (in the first group) the header, then the pages.
	private Grid BuildLeaf(Leaf leaf) {
		var first = !headerPlaced;
		headerPlaced = true;

		var view = new Grid { Background = theme.Background };
		view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		view.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

		var strip = new StackPanel { Orientation = Orientation.Horizontal };
		var borders = new Dictionary<string, Border>();

		foreach (var id in leaf.Tabs) {
			var tab = new Border {
				Padding = new Thickness(12, 5, 12, 5),
				BorderThickness = new Thickness(0, 0, 0, 2),
				Child = new TextBlock { Text = tabsById[id].Title }
			};

			AttachDrag(tab, id);
			strip.Children.Add(tab);
			borders[id] = tab;
		}

		var scroller = new ScrollViewer {
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
			VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
			HorizontalScrollMode = ScrollMode.Auto,
			VerticalScrollMode = ScrollMode.Disabled,
			Content = strip
		};

		var stripHost = new Border {
			Background = theme.Surface,
			BorderBrush = theme.Border,
			BorderThickness = new Thickness(0, 0, 0, 1),
			Child = scroller
		};

		stripHost.RightTapped += (_, e) => {
			ShowMenu(stripHost);
			e.Handled = true;
		};

		view.Children.Add(stripHost);

		if (first) {
			header.Margin = new Thickness(pad, pad, pad, 0);
			Grid.SetRow(header, 1);
			view.Children.Add(header);
		}

		var body = new Grid { Margin = new Thickness(pad, first ? gap : pad, pad, pad) };
		Grid.SetRow(body, 2);

		foreach (var id in leaf.Tabs) {
			body.Children.Add(tabsById[id].Page);
		}

		view.Children.Add(body);

		var leafView = new LeafView(leaf, view, stripHost, borders);
		views.Add(leafView);
		StyleTabs(leafView);
		return view;
	}

	// The open tab has the panel colour and an accent underline, the others are muted.
	private void StyleTabs(LeafView view) {
		foreach (var (id, border) in view.Tabs) {
			var open = view.Leaf.Selected == id;
			border.Background = open ? theme.Background : theme.Surface;
			border.BorderBrush = open ? theme.Accent : theme.Transparent;

			if (border.Child is TextBlock text) {
				text.Foreground = open ? theme.Text : theme.Muted;
			}
		}
	}

	private void ApplyVisibility() {
		foreach (var view in views) {
			foreach (var id in view.Leaf.Tabs) {
				tabsById[id].Page.Visibility = pagesVisible && view.Leaf.Selected == id ? Visibility.Visible : Visibility.Collapsed;
			}
		}
	}

	private void StyleOverlay() {
		highlightFill.Background = theme.Accent;
		highlightLine.BorderBrush = theme.Accent;
		ghost.Background = theme.Surface;
		ghost.BorderBrush = theme.Accent;
		ghostText.Foreground = theme.Text;
	}

	private void ShowMenu(FrameworkElement anchor) {
		var inOrder = tree.Root is Leaf only && only.Tabs.SequenceEqual(tabs.Select(tab => tab.Id));
		var menu = new MenuFlyout();
		var reset = new MenuFlyoutItem { Text = "Put the tabs back in one group", IsEnabled = !inOrder };
		reset.Click += (_, _) => Reset();
		menu.Items.Add(reset);
		menu.ShowAt(anchor);
	}

	// --- dragging a tab -----------------------------------------------------------------------------

	// A press and a release on a tab is a click (shows it); a press, a move of a few pixels and a release is a
	// drag: the highlight shows where it would go, and the release puts it there. A release outside the
	// capturing tab can arrive as a lost capture on Uno, so both end the drag (at the last place seen).
	private void AttachDrag(Border tab, string id) {
		var pressed = false;
		var dragging = false;
		var start = default(Point);
		var last = default(Point);

		void Finish(Point position, bool released) {
			if (!pressed) {
				return;
			}

			pressed = false;

			if (dragging) {
				dragging = false;
				HideFeedback();

				if (HitTest(position, id) is { } target) {
					// Not inside the event: the drop rebuilds the strip this tab lives in.
					Post(() => DropTab(id, target));
				}
			}
			else if (released) {
				Select(id);
			}
		}

		tab.PointerPressed += (_, e) => {
			var point = e.GetCurrentPoint(this);

			if (!point.Properties.IsLeftButtonPressed) {
				return;
			}

			pressed = true;
			dragging = false;
			start = last = point.Position;
			tab.CapturePointer(e.Pointer);
			e.Handled = true;
		};

		tab.PointerMoved += (_, e) => {
			if (!pressed) {
				return;
			}

			last = e.GetCurrentPoint(this).Position;

			if (!dragging && (Math.Abs(last.X - start.X) > 6 || Math.Abs(last.Y - start.Y) > 6)) {
				dragging = true;
				ghostText.Text = tabsById[id].Title;
				ghost.Visibility = Visibility.Visible;
			}

			if (dragging) {
				Canvas.SetLeft(ghost, last.X + 10);
				Canvas.SetTop(ghost, last.Y + 12);
				ShowTarget(HitTest(last, id));
			}
		};

		tab.PointerReleased += (_, e) => {
			if (!pressed) {
				return;
			}

			// Finish first: releasing the capture raises PointerCaptureLost.
			Finish(e.GetCurrentPoint(this).Position, released: true);
			tab.ReleasePointerCapture(e.Pointer);
			e.Handled = true;
		};

		tab.PointerCaptureLost += (_, _) => Finish(last, released: false);
	}

	private void Post(Action action) {
		if (DispatcherQueue is { } queue && queue.TryEnqueue(() => action())) {
			return;
		}

		action();
	}

	private Rect BoundsOf(FrameworkElement element) {
		return element.TransformToVisual(this).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
	}

	// Where a tab dropped at position (this dock's coordinates) would go:
	//   * on a group's strip - into that group as the tab at the slot under the pointer (reorders, in its own);
	//   * in the outer quarter of a group's body - a new group beside it;
	//   * in the middle of the body - into that group as its last tab.
	// What would change nothing (a group's only tab onto its own group, a tab to where it is) has no target.
	private Target? HitTest(Point position, string dragged) {
		var source = tree.LeafOf(dragged);

		foreach (var view in views) {
			var bounds = BoundsOf(view.View);

			if (!bounds.Contains(position) || bounds.Width <= 0 || bounds.Height <= 0) {
				continue;
			}

			var leaf = view.Leaf;
			var own = leaf == source;
			var strip = BoundsOf(view.Strip);

			if (position.Y <= strip.Bottom) {
				if (own && leaf.Tabs.Count == 1) {
					return null;
				}

				var index = leaf.Tabs.Count;
				var x = strip.X;

				for (var at = 0; at < leaf.Tabs.Count; at++) {
					var tabBounds = BoundsOf(view.Tabs[leaf.Tabs[at]]);

					if (position.X < tabBounds.X + tabBounds.Width / 2) {
						index = at;
						x = tabBounds.X;
						break;
					}

					x = tabBounds.Right;
				}

				// Dropping a tab where it already is changes nothing.
				if (own && leaf.Tabs.IndexOf(dragged) is var current && (index == current || index == current + 1)) {
					return null;
				}

				return new Target(leaf, Zone.Center, index, new Rect(x - 2, strip.Y, 4, strip.Height));
			}

			var content = new Rect(bounds.X, strip.Bottom, bounds.Width, Math.Max(1, bounds.Bottom - strip.Bottom));
			var nx = (position.X - content.X) / content.Width;
			var ny = (position.Y - content.Y) / content.Height;

			var zone = nx < 0.25 ? Zone.Left
				: nx > 0.75 ? Zone.Right
				: ny < 0.25 ? Zone.Top
				: ny > 0.75 ? Zone.Bottom
				: Zone.Center;

			if (own && (leaf.Tabs.Count == 1 || zone == Zone.Center)) {
				return null;
			}

			var area = zone switch {
				Zone.Left => new Rect(bounds.X, bounds.Y, bounds.Width / 2, bounds.Height),
				Zone.Right => new Rect(bounds.X + bounds.Width / 2, bounds.Y, bounds.Width / 2, bounds.Height),
				Zone.Top => new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height / 2),
				Zone.Bottom => new Rect(bounds.X, bounds.Y + bounds.Height / 2, bounds.Width, bounds.Height / 2),
				_ => new Rect(bounds.X, strip.Bottom, bounds.Width, Math.Max(1, bounds.Bottom - strip.Bottom))
			};

			return new Target(leaf, zone, leaf.Tabs.Count, area);
		}

		return null;
	}

	private void ShowTarget(Target? target) {
		if (target is not { } found) {
			highlight.Visibility = Visibility.Collapsed;
			return;
		}

		Canvas.SetLeft(highlight, found.Area.X);
		Canvas.SetTop(highlight, found.Area.Y);
		highlight.Width = found.Area.Width;
		highlight.Height = found.Area.Height;
		highlight.Visibility = Visibility.Visible;
	}

	private void HideFeedback() {
		highlight.Visibility = Visibility.Collapsed;
		ghost.Visibility = Visibility.Collapsed;
	}

	private void DropTab(string id, Target target) {
		if (!tree.Move(id, target.Leaf, target.Zone, target.Index)) {
			return;
		}

		Rebuild();
		Changed?.Invoke();
	}
}
