using Alexander.Gui.Panels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;

namespace Alexander.Gui.Chrome;

// The entry the GUI finds in this assembly (Alexander.Gui.Abstractions: ITabBarFactory).
public sealed class TabChrome : ITabBarFactory {
	public ITabBar Create(ITabBarHost host) {
		return new TabBar(host);
	}
}

// One tab group's bar:
//   * the strip of tabs - the ordinary ones first (left), then the groups of tabs (right of them, after
//     a divider) as one tab each: an open or closed folder (or its own icon), its name and how many tabs;
//   * the list button (every tab, for when they don't fit) and the showing panel's buttons, at its end;
//   * the group bar under it: the tabs of the group that is open.
// A group's tab is plain until it is clicked open; then its colour trims and fills it. Tabs that don't
// fit scroll with the list button ("menu", the default), or wrap onto more rows ("rows") - and then the
// rows under an open group's tab are hidden, so its own tabs follow its row.
//
// What a tab does when clicked, dragged or right-clicked is the GUI's (ITabBarHost); this only makes the
// visuals, lays them out and says where a dragged tab would land (Locate). Following the pointer of a drag
// is TabDrag's.
internal sealed class TabBar : ITabBar {
	// The font a panel's tab icon is a glyph of, unless its PanelTabIcon names another.
	private const string DefaultIconFont = "Segoe MDL2 Assets";

	// Segoe MDL2 Assets: ChevronDown (the strip's list of every tab).
	private static readonly string ListGlyph = ((char)0xE70D).ToString();

	// A strip child's tag: the tab's key, and for a group's tab the group as it was last drawn.
	private sealed record TabTag(object Key, TabStackEntry? Stack);

	// A panel's tab: the row holding its icon (when it has one) and its title.
	private sealed record TabParts(StackPanel Row, TextBlock Icon, TextBlock Title);

	// A group's tab: its icon, name and how many tabs it holds.
	private sealed record StackParts(TextBlock Icon, TextBlock Name, TextBlock Count);

	private static readonly object DividerKey = new();

	private readonly ITabBarHost host;
	private readonly Grid root = new();
	private readonly TabStripPanel strip = new();
	private readonly ScrollViewer stripScroller;
	private readonly TabStripPanel subStrip = new();
	private readonly ScrollViewer subScroller;
	private readonly Border subBar;
	private readonly Grid headerRow;
	private readonly StackPanel tools;
	private readonly Button listButton;
	private readonly Dictionary<string, Button> toolButtons = [];
	private readonly Dictionary<string, Action> toolActions = [];
	private readonly Dictionary<object, TabParts> tabParts = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<object, StackParts> stackParts = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<object, TabEntry> entries = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<object, TabStackEntry> stacks = new(ReferenceEqualityComparer.Instance);
	private TabBarModel? model;
	private List<(char Kind, object Key)> shape = [];
	private object? revealedFor;
	private bool revealedOnce;

	public TabBar(ITabBarHost host) {
		this.host = host;

		// MinHeight keeps an empty group's strip a drop target too.
		stripScroller = new ScrollViewer {
			MinHeight = 30,
			Content = strip,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
			HorizontalScrollMode = ScrollMode.Enabled,
			VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
			VerticalScrollMode = ScrollMode.Disabled
		};

		// The group bar: shown while one of a group's tabs is.
		subScroller = new ScrollViewer {
			Content = subStrip,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
			HorizontalScrollMode = ScrollMode.Enabled,
			VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
			VerticalScrollMode = ScrollMode.Disabled
		};

		subBar = new Border {
			Child = subScroller,
			BorderThickness = new Thickness(0, 0, 0, 1),
			Padding = new Thickness(14, 0, 0, 0),
			Visibility = Visibility.Collapsed
		};

		// The far right of the strip: the showing panel's buttons.
		tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0) };

		// Before the tools: the list of every tab, for when they don't all fit (see ApplyOverflow).
		listButton = new Button {
			Content = new FontIcon { Glyph = ListGlyph, FontSize = 12 },
			Padding = new Thickness(7, 4, 7, 4),
			MinWidth = 0,
			MinHeight = 0,
			Margin = new Thickness(2, 0, 0, 0),
			BorderThickness = new Thickness(0),
			VerticalAlignment = VerticalAlignment.Center,
			Visibility = Visibility.Collapsed
		};

		ToolTipService.SetToolTip(listButton, "All tabs");

		headerRow = new Grid();
		headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(listButton, 1);
		Grid.SetColumn(tools, 2);
		headerRow.Children.Add(stripScroller);
		headerRow.Children.Add(listButton);
		headerRow.Children.Add(tools);

		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Grid.SetRow(subBar, 1);
		root.Children.Add(headerRow);
		root.Children.Add(subBar);

		listButton.Click += (_, _) => ShowTabList();

		// Whether the list button shows follows whether the tabs fit (see UpdateListButton).
		strip.SizeChanged += (_, _) => UpdateListButton();
		strip.HiddenRowsChanged += UpdateListButton;

		stripScroller.SizeChanged += (_, e) => {
			// Rows wrap at the strip's width: given it outright, whatever the scroller does with a width it can't scroll.
			if (strip.Wrap && e.NewSize.Width > 0) {
				strip.Width = e.NewSize.Width;
			}

			UpdateListButton();

			// The first time it has a size: the tab showing in view (a restored layout can have it off the end).
			if (!revealedOnce && stripScroller.ViewportWidth > 0) {
				revealedOnce = true;
				Post(EnsureVisible);
			}
		};

		// Rows: the group bar wraps too (given the width outright, like the strip).
		subScroller.SizeChanged += (_, e) => {
			if (subStrip.Wrap && e.NewSize.Width > 0) {
				subStrip.Width = e.NewSize.Width;
			}
		};
	}

	public FrameworkElement Visual => root;

	// Runs once the layout under way is done (or at once, where there is no UI thread to wait for).
	private void Post(Action action) {
		if (root.DispatcherQueue is { } queue) {
			queue.TryEnqueue(() => action());
		} else {
			action();
		}
	}

	// --- drawing the model -----------------------------------------------------

	public void Update(TabBarModel next) {
		model = next;

		entries.Clear();
		stacks.Clear();

		foreach (var entry in next.Tabs) {
			entries[entry.Key] = entry;
		}

		foreach (var stack in next.Stacks) {
			stacks[stack.Key] = stack;

			foreach (var member in stack.Members) {
				entries[member.Key] = member;
			}
		}

		ApplyTheme();
		ApplyOverflow();

		// Rebuilt only when the tabs themselves changed (which, in what order, which group is open);
		// titles, icons, the tab showing and a group's look are applied to the tabs that are there, so
		// a tab being dragged isn't rebuilt under the pointer by a title that changed.
		var wanted = ShapeOf(next);
		var rebuilt = !SameShape(wanted, shape);

		if (rebuilt) {
			Rebuild(next);
			shape = wanted;
		}

		Style();
		UpdateTools();
		UpdateShowUntil();

		// Once laid out: the tab showing in view (when it changed or the tabs did), and the list button as it should be.
		var scroll = rebuilt || !ReferenceEquals(revealedFor, next.Selected);
		revealedFor = next.Selected;

		Post(() => {
			if (scroll) {
				EnsureVisible();
			}

			UpdateListButton();
		});
	}

	private static List<(char Kind, object Key)> ShapeOf(TabBarModel model) {
		var list = new List<(char, object)>();

		foreach (var entry in model.Tabs) {
			list.Add(('t', entry.Key));
		}

		if (model.Stacks.Count > 0 && model.Tabs.Count > 0) {
			list.Add(('d', DividerKey));
		}

		foreach (var stack in model.Stacks) {
			list.Add(('s', stack.Key));
		}

		if (model.Stacks.FirstOrDefault(stack => stack.Open) is { } open) {
			foreach (var member in open.Members) {
				list.Add(('m', member.Key));
			}
		}

		return list;
	}

	private static bool SameShape(List<(char Kind, object Key)> a, List<(char Kind, object Key)> b) {
		return a.Count == b.Count && a.Zip(b).All(pair => pair.First.Kind == pair.Second.Kind && ReferenceEquals(pair.First.Key, pair.Second.Key));
	}

	// The group's tabs: its own tabs first (left), then its groups (right of them, after a divider); and
	// the group bar - the tabs of the group that is open, under the strip.
	private void Rebuild(TabBarModel next) {
		strip.Children.Clear();
		subStrip.Children.Clear();
		tabParts.Clear();
		stackParts.Clear();

		foreach (var entry in next.Tabs) {
			strip.Children.Add(BuildTab(entry));
		}

		if (next.Stacks.Count > 0 && strip.Children.Count > 0) {
			strip.Children.Add(new Border {
				Width = 1,
				Height = 18,
				Margin = new Thickness(6, 0, 6, 0),
				VerticalAlignment = VerticalAlignment.Center,
				Tag = TabStripPanel.DividerTag
			});
		}

		foreach (var stack in next.Stacks) {
			strip.Children.Add(BuildStackTab(stack));
		}

		if (next.Stacks.FirstOrDefault(stack => stack.Open) is { } open) {
			foreach (var member in open.Members) {
				subStrip.Children.Add(BuildTab(member));
			}

			subBar.Visibility = Visibility.Visible;
		} else {
			subBar.Visibility = Visibility.Collapsed;
		}
	}

	private void ApplyTheme() {
		var theme = model!.Theme;
		headerRow.Background = theme.Surface;
		stripScroller.Background = theme.Surface;
		subBar.Background = theme.Background;
		subBar.BorderBrush = theme.Border;
		listButton.Background = theme.Transparent;

		if (listButton.Content is FontIcon icon) {
			icon.Foreground = theme.Muted;
		}
	}

	// TabBarModel.Rows, for this bar's strip: false (the default) - one row that scrolls, with the list
	// button once the tabs don't fit; true - the tabs wrap onto more rows (and the list button shows only
	// while the rows under an open group's are hidden).
	private void ApplyOverflow() {
		var rows = model!.Rows;

		// The strip, and the group bar under it: rows wrap at the width they are given and don't scroll.
		static void Fit(ScrollViewer scroller, TabStripPanel panel, bool wrap) {
			panel.Wrap = wrap;
			panel.Width = wrap && scroller.ActualWidth > 0 ? scroller.ActualWidth : double.NaN;
			scroller.HorizontalScrollMode = wrap ? ScrollMode.Disabled : ScrollMode.Enabled;
			scroller.HorizontalScrollBarVisibility = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
		}

		Fit(stripScroller, strip, rows);
		Fit(subScroller, subStrip, rows);

		// The tools and the list button sit beside the first row.
		var alignment = rows ? VerticalAlignment.Top : VerticalAlignment.Center;
		var inset = rows ? 3 : 0;
		tools.VerticalAlignment = alignment;
		tools.Margin = new Thickness(4, inset, 6, 0);
		listButton.VerticalAlignment = alignment;
		listButton.Margin = new Thickness(2, inset, 0, 0);
	}

	// Rows: the rows under the open group's tab are hidden, and its tabs (the group bar) come right after
	// the row it is in.
	private void UpdateShowUntil() {
		var open = model!.Stacks.FirstOrDefault(stack => stack.Open);

		strip.ShowUntil = strip.Wrap && open is not null
			? strip.Children.OfType<Border>().FirstOrDefault(tab => tab.Tag is TabTag tag && tag.Stack is not null && ReferenceEquals(tag.Key, open.Key))
			: null;
	}

	// The list button shows while tabs run off the strip (it scrolls), or in rows while some are hidden.
	// A button that appears narrows the strip, which keeps it needed - so it doesn't flicker.
	private void UpdateListButton() {
		var needed = strip.Wrap ? strip.HasHiddenRows : stripScroller.ScrollableWidth > 1;
		var visibility = needed ? Visibility.Visible : Visibility.Collapsed;

		if (listButton.Visibility != visibility) {
			listButton.Visibility = visibility;
		}
	}

	// The tab showing, scrolled into view: in the strip (the group's tab, when one of its tabs shows) and
	// in the group bar. Rows don't scroll.
	private void EnsureVisible() {
		if (model is not { } current) {
			return;
		}

		var selected = current.Selected;

		static void Reveal(ScrollViewer scroller, Panel panel, Func<Border, bool> isIt) {
			if (scroller.ViewportWidth <= 0 || panel.Children.OfType<Border>().FirstOrDefault(isIt) is not { } tab) {
				return;
			}

			panel.UpdateLayout();
			var left = tab.TransformToVisual(panel).TransformPoint(new Point(0, 0)).X;
			var right = left + tab.ActualWidth;

			if (left < scroller.HorizontalOffset) {
				scroller.ChangeView(left, null, null, true);
			} else if (right > scroller.HorizontalOffset + scroller.ViewportWidth) {
				scroller.ChangeView(right - scroller.ViewportWidth, null, null, true);
			}
		}

		if (!strip.Wrap) {
			Reveal(stripScroller, strip, tab => tab.Tag is TabTag { Stack: { } stack } ? stack.Members.Any(member => ReferenceEquals(member.Key, selected)) : tab.Tag is TabTag tag && ReferenceEquals(tag.Key, selected));
		}

		if (!subStrip.Wrap && subBar.Visibility == Visibility.Visible) {
			Reveal(subScroller, subStrip, tab => tab.Tag is TabTag tag && ReferenceEquals(tag.Key, selected));
		}
	}

	// --- the tabs -----------------------------------------------------------------

	private Border BuildTab(TabEntry entry) {
		var title = new TextBlock {
			Text = entry.Title,
			VerticalAlignment = VerticalAlignment.Center,
			MaxWidth = 240,
			TextTrimming = TextTrimming.CharacterEllipsis
		};

		// No ✕: a tab closes from its right-click menu (Close is its first item).
		var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		row.Children.Add(title);

		// Its icon, if it has one: the panel says - nothing is decided here (see ApplyIcon).
		tabParts[entry.Key] = new TabParts(row, new TextBlock { VerticalAlignment = VerticalAlignment.Center }, title);

		var tab = new Border {
			Child = row,
			Padding = new Thickness(10, 5, 10, 5),
			BorderThickness = new Thickness(0, 0, 0, 2),
			Tag = new TabTag(entry.Key, null)
		};

		TabDrag.Attach(host.Drag, tab, entry.Key);

		tab.RightTapped += (_, e) => {
			ShowMenu(tab, entry.Key, e.GetPosition(tab));
			e.Handled = true;
		};

		return tab;
	}

	// A group of tabs as one tab: an open or closed folder, its name, and how many tabs it holds
	// (lighter). Clicking it opens or closes its row of tabs under the strip (the GUI does that: TabDrag
	// reports the click); right-clicking it has its menu.
	private Border BuildStackTab(TabStackEntry stack) {
		// Its glyph and colour are Style's.
		var icon = new TextBlock {
			FontFamily = new FontFamily(DefaultIconFont),
			VerticalAlignment = VerticalAlignment.Center
		};

		var name = new TextBlock {
			Text = stack.Name,
			VerticalAlignment = VerticalAlignment.Center,
			MaxWidth = 240,
			TextTrimming = TextTrimming.CharacterEllipsis
		};

		var count = new TextBlock {
			FontSize = 11,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0, 0, 6, 0)
		};

		var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		row.Children.Add(icon);
		row.Children.Add(name);
		row.Children.Add(count);
		stackParts[stack.Key] = new StackParts(icon, name, count);

		var tab = new Border {
			Child = row,
			Padding = new Thickness(10, 5, 4, 5),
			BorderThickness = new Thickness(0, 0, 0, 2),
			Tag = new TabTag(stack.Key, stack)
		};

		// A click (or a double-click) opens it and keeps it open; picking one of the main tabs closes it.
		// Dragging it moves the whole group, the way a tab moves.
		TabDrag.Attach(host.Drag, tab, stack.Key);
		tab.DoubleTapped += (_, e) => e.Handled = true;

		tab.RightTapped += (_, e) => {
			ShowMenu(tab, stack.Key, null);
			e.Handled = true;
		};

		return tab;
	}

	// The tab showing: the panel background and an accent underline. A group's tab is plain until it is
	// clicked open; then its colour (the accent, unless it has one of its own) trims it, and the same
	// colour fills it while it's open.
	private void Style() {
		var current = model!;
		var theme = current.Theme;

		foreach (var tab in strip.Children.OfType<Border>().Concat(subStrip.Children.OfType<Border>())) {
			if (tab.Tag is string) {
				// The divider.
				tab.Background = theme.Border;
				continue;
			}

			if (tab.Tag is not TabTag tag) {
				continue;
			}

			if (tag.Stack is not null && stacks.TryGetValue(tag.Key, out var stack) && stackParts.TryGetValue(tag.Key, out var look)) {
				tab.Tag = new TabTag(tag.Key, stack);
				var selected = stack.Members.Any(member => ReferenceEquals(member.Key, current.Selected));

				tab.Background = stack.Open ? StackLooks.Wash(stack.Color, theme.AccentWash) : selected ? theme.Background : theme.Surface;
				tab.BorderBrush = stack.Open ? StackLooks.Tint(stack.Color, theme.Accent) : theme.Transparent;

				// Its icon (its own, else the open or closed folder) in its colour (its own, else the System blue).
				look.Icon.Text = StackLooks.Glyph(stack.Icon) ?? (stack.Open ? StackLooks.FolderOpen : StackLooks.FolderClosed);
				look.Icon.Foreground = StackLooks.Tint(stack.Color, theme.SystemTone);
				look.Name.Text = stack.Name;
				look.Count.Text = stack.Members.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
				look.Count.Foreground = theme.Muted;

				ToolTipService.SetToolTip(tab, $"{stack.Name}: {string.Join(", ", stack.Members.Select(member => member.Title))}. Click to open its tabs (picking a main tab closes them); drag to move the group; right-click to rename it or change its icon and colour.");
				continue;
			}

			var isSelected = ReferenceEquals(tag.Key, current.Selected);
			tab.Background = isSelected ? theme.Background : theme.Surface;
			tab.BorderBrush = isSelected ? theme.Accent : theme.Transparent;

			// A retitled tab, a panel's new icon, a theme change recolouring it.
			if (entries.TryGetValue(tag.Key, out var entry) && tabParts.TryGetValue(tag.Key, out var parts)) {
				if (parts.Title.Text != entry.Title) {
					parts.Title.Text = entry.Title;
				}

				ApplyIcon(parts, entry, theme);
			}
		}
	}

	// The icon before a panel's title: what the panel gives (its tab icon), coloured by its group. In the
	// tab when there is one and out of it when there isn't, so a tab without an icon keeps no gap.
	private static void ApplyIcon(TabParts parts, TabEntry entry, TabTheme theme) {
		if (entry.Icon is not { IsNone: false } icon) {
			parts.Row.Children.Remove(parts.Icon);
			return;
		}

		var font = icon.Font ?? DefaultIconFont;

		if (parts.Icon.FontFamily?.Source != font) {
			parts.Icon.FontFamily = new FontFamily(font);
		}

		parts.Icon.Text = icon.Glyph;
		parts.Icon.Foreground = theme.GroupBrush(icon.Group);

		if (!parts.Row.Children.Contains(parts.Icon)) {
			parts.Row.Children.Insert(0, parts.Icon);
		}
	}

	// The far right of the strip: the showing panel's buttons, as the GUI lists them (all of them, the
	// ones that don't apply hidden). They are made once and kept: switching tabs only changes how they
	// look (and whether they show), so they don't vanish and come back with every tab picked. A click
	// does what the GUI gave last.
	private void UpdateTools() {
		var theme = model!.Theme;

		foreach (var tool in model.Tools) {
			if (!toolButtons.TryGetValue(tool.Id, out var button)) {
				var id = tool.Id;

				button = new Button {
					Content = new FontIcon { Glyph = tool.Glyph, FontSize = 14 },
					Padding = new Thickness(7, 4, 7, 4),
					MinWidth = 0,
					MinHeight = 0,
					Margin = new Thickness(2, 0, 0, 0),
					BorderThickness = new Thickness(0),
					VerticalAlignment = VerticalAlignment.Center
				};

				button.Click += (_, _) => {
					if (toolActions.TryGetValue(id, out var run)) {
						run();
					}
				};

				toolButtons[id] = button;
				tools.Children.Add(button);
			}

			toolActions[tool.Id] = tool.Run;
			button.Visibility = tool.Visible ? Visibility.Visible : Visibility.Collapsed;

			if (!tool.Visible) {
				continue;
			}

			if (button.Content is FontIcon icon) {
				if (icon.Glyph != tool.Glyph) {
					icon.Glyph = tool.Glyph;
				}

				icon.Foreground = tool.Lit ? theme.Accent : theme.Muted;
			}

			button.Background = tool.Lit ? theme.Background : theme.Transparent;

			if (!Equals(ToolTipService.GetToolTip(button), tool.Tip)) {
				ToolTipService.SetToolTip(button, tool.Tip);
			}
		}
	}

	// --- menus -------------------------------------------------------------------------

	// A tab's menu (a position: where it was right-clicked) or a group's (null: under its tab).
	private void ShowMenu(FrameworkElement tab, object key, Point? position) {
		var menu = new MenuFlyout();
		Fill(menu.Items, host.CommandsFor(key), tab, key);

		if (position is { } at) {
			menu.ShowAt(tab, at);
		} else {
			menu.ShowAt(tab, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
		}
	}

	private void Fill(IList<MenuFlyoutItemBase> items, IReadOnlyList<TabCommand> commands, FrameworkElement anchor, object key) {
		foreach (var command in commands) {
			if (command.IsSeparator) {
				items.Add(new MenuFlyoutSeparator());
			} else if (command.Id == TabCommand.LookId) {
				// The popup is shown after the menu has closed (a flyout opened from inside the click is dismissed with it).
				var look = new MenuFlyoutItem { Text = command.Text };
				look.Click += (_, _) => Post(() => ShowStackLook(anchor, key));
				items.Add(look);
			} else if (command.Children is { } children) {
				var sub = new MenuFlyoutSubItem { Text = command.Text };
				Fill(sub.Items, children, anchor, key);
				items.Add(sub);
			} else if (command.Checked is { } isChecked) {
				var item = new ToggleMenuFlyoutItem { Text = command.Text, IsChecked = isChecked };
				item.Click += (_, _) => command.Run?.Invoke();
				items.Add(item);
			} else {
				var item = new MenuFlyoutItem { Text = command.Text };
				item.Click += (_, _) => command.Run?.Invoke();
				items.Add(item);
			}
		}
	}

	// The group's icon and colour popup (from its menu). Each pick changes the tab at once, in place -
	// the GUI redraws the bar with the new look, which only restyles the tab, so the popup stays under it.
	private void ShowStackLook(FrameworkElement anchor, object key) {
		if (model is null || !stacks.TryGetValue(key, out var stack)) {
			return;
		}

		// The group's tab as it is now, if the strip was rebuilt since the menu was shown.
		var live = strip.Children.OfType<Border>().FirstOrDefault(tab => tab.Tag is TabTag tag && tag.Stack is not null && ReferenceEquals(tag.Key, key));

		var flyout = StackLookFlyout.Build(model.Theme, stack.Name, stack.Icon, stack.Color, (icon, color) => host.SetStackLook(key, icon, color));
		flyout.ShowAt(live ?? anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
	}

	// The list button's menu: every tab of the group, in strip order - the ordinary tabs, then each
	// group with its tabs under it. Picking one shows it (a group's tab opens its group).
	private void ShowTabList() {
		if (model is not { } current) {
			return;
		}

		var menu = new MenuFlyout();

		MenuFlyoutItemBase Entry(TabEntry tab) {
			var item = new ToggleMenuFlyoutItem { Text = tab.Title, IsChecked = ReferenceEquals(tab.Key, current.Selected) };
			item.Click += (_, _) => host.Select(tab.Key);
			return item;
		}

		foreach (var own in current.Tabs) {
			menu.Items.Add(Entry(own));
		}

		if (current.Stacks.Count > 0 && menu.Items.Count > 0) {
			menu.Items.Add(new MenuFlyoutSeparator());
		}

		foreach (var grouped in current.Stacks) {
			var sub = new MenuFlyoutSubItem { Text = grouped.Name };

			foreach (var member in grouped.Members) {
				sub.Items.Add(Entry(member));
			}

			menu.Items.Add(sub);
		}

		menu.ShowAt(listButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
	}

	// --- where a dragged tab would land ------------------------------------------------------

	public TabBarHit? Locate(Point position, UIElement relativeTo) {
		if (model is null) {
			return null;
		}

		var header = Bounds(stripScroller, relativeTo);

		if (position.Y <= header.Bottom) {
			// The middle half of a tab: stack onto it.
			foreach (var child in strip.Children.OfType<FrameworkElement>()) {
				if (child.Tag is not TabTag tag) {
					continue;
				}

				var tab = Bounds(child, relativeTo);

				// (A tab in a hidden row has no size; rows put tabs at different heights.)
				if (tab.Width > 0
					&& position.Y >= tab.Y && position.Y <= tab.Bottom
					&& position.X >= tab.X + tab.Width / 4 && position.X <= tab.Right - tab.Width / 4) {

					return new TabBarHit(TabBarZone.Strip, tab, tag.Stack?.FrontKey ?? tag.Key, null);
				}
			}

			var (before, x, rowTop, rowHeight) = InsertionPoint(position, relativeTo);

			var slot = rowHeight > 0
				? new Rect(x - 2, rowTop, 4, rowHeight)
				: new Rect(header.X + 2, header.Y, 4, Math.Max(4, header.Height));

			return new TabBarHit(TabBarZone.Strip, slot, null, before);
		}

		// On the group bar: into that group (a tab of it already: nothing).
		if (subBar.Visibility == Visibility.Visible
			&& Bounds(subBar, relativeTo) is { Height: > 0 } bar
			&& bar.Contains(position)
			&& model.Stacks.FirstOrDefault(stack => stack.Open) is { } open
			&& open.Members.FirstOrDefault() is { } showing) {

			return new TabBarHit(TabBarZone.GroupBar, bar, showing.Key, null);
		}

		return null;
	}

	// The tab slot nearest the pointer: in the row it is over (or the nearest one, above or below the
	// strip's rows), before the first tab of that row whose middle is to the right of it. Returns the key
	// of the panel the drop goes before (null: the end) and where to draw the marker: the slot, and that
	// row's top and height (height 0: no tab is showing).
	private (object? Before, double X, double Top, double Height) InsertionPoint(Point position, UIElement relativeTo) {
		var tabs = strip.Children.OfType<FrameworkElement>().ToList();

		// A strip slot counts a group as one: the drop goes before its first panel. The divider (and the
		// end) mean the end.
		object? KeyAt(int slot) => slot < tabs.Count && tabs[slot].Tag is TabTag tag ? tag.Stack?.FirstKey ?? tag.Key : null;

		// The tabs that are showing (a hidden row's have no size), with where they are.
		var shown = tabs
			.Select((tab, slot) => (Slot: slot, Place: Bounds(tab, relativeTo)))
			.Where(entry => entry.Place.Width > 0)
			.ToList();

		if (shown.Count == 0) {
			return (null, 0, 0, 0);
		}

		// The row nearest the pointer's height (a row: the tabs that start at the same height).
		var row = shown
			.GroupBy(entry => Math.Round(entry.Place.Y))
			.Select(rowTabs => rowTabs.ToList())
			.MinBy(rowTabs => position.Y < rowTabs[0].Place.Y
				? rowTabs[0].Place.Y - position.Y
				: Math.Max(0, position.Y - rowTabs.Max(entry => entry.Place.Bottom)))!;

		var top = row.Min(entry => entry.Place.Y);
		var height = row.Max(entry => entry.Place.Bottom) - top;

		foreach (var (slot, place) in row) {
			if (position.X < place.X + place.Width / 2) {
				return (KeyAt(slot), place.X, top, height);
			}
		}

		var last = row[^1];
		return (KeyAt(last.Slot + 1), last.Place.Right, top, height);
	}

	private static Rect Bounds(FrameworkElement element, UIElement relativeTo) {
		return element
			.TransformToVisual(relativeTo)
			.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
	}
}
