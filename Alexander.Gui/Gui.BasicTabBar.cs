using Alexander.Gui.Chrome;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

using Windows.Foundation;

namespace Alexander.Gui;

// The tab bar the GUI falls back on while the real one (the Alexander.Gui.Chrome project, ChromeCatalog)
// isn't there - not built yet, or it won't build or load: one row of plain tabs that scrolls, a group of
// tabs as a tab with its own tabs after it while it is open, and the showing panel's buttons. It does
// everything a tab bar must (show, close, drag, drop, the buttons) and nothing more, so a broken tab
// bar never leaves the GUI unusable.
internal sealed class BasicTabBar : ITabBar {
	private sealed record BasicTag(object Key, object FrontKey, object FirstKey);

	private readonly ITabBarHost host;
	private readonly Grid root = new();
	private readonly StackPanel strip = new() { Orientation = Orientation.Horizontal };
	private readonly ScrollViewer scroller;
	private readonly StackPanel tools = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0) };

	public BasicTabBar(ITabBarHost host) {
		this.host = host;

		scroller = new ScrollViewer {
			MinHeight = 30,
			Content = strip,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
			HorizontalScrollMode = ScrollMode.Enabled,
			VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
			VerticalScrollMode = ScrollMode.Disabled
		};

		root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(tools, 1);
		root.Children.Add(scroller);
		root.Children.Add(tools);
	}

	public FrameworkElement Visual => root;

	public void Update(TabBarModel model) {
		var theme = model.Theme;
		root.Background = theme.Surface;
		scroller.Background = theme.Surface;
		strip.Children.Clear();

		void Add(object key, string title, bool selected, bool indented, object frontKey, object firstKey) {
			var tab = new Border {
				Child = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis },
				Padding = new Thickness(indented ? 18 : 10, 5, 10, 5),
				BorderThickness = new Thickness(0, 0, 0, 2),
				Background = selected ? theme.Background : theme.Surface,
				BorderBrush = selected ? theme.Accent : theme.Transparent,
				Tag = new BasicTag(key, frontKey, firstKey)
			};

			host.AttachDrag(tab, key);

			tab.RightTapped += (_, e) => {
				var menu = new MenuFlyout();
				Fill(menu.Items, host.CommandsFor(key));
				menu.ShowAt(tab, e.GetPosition(tab));
				e.Handled = true;
			};

			strip.Children.Add(tab);
		}

		foreach (var entry in model.Tabs) {
			Add(entry.Key, entry.Title, ReferenceEquals(entry.Key, model.Selected), false, entry.Key, entry.Key);
		}

		foreach (var stack in model.Stacks) {
			Add(stack.Key, $"{stack.Name} ({stack.Members.Count})", stack.Members.Any(member => ReferenceEquals(member.Key, model.Selected)) && !stack.Open, false, stack.FrontKey, stack.FirstKey);

			if (stack.Open) {
				foreach (var member in stack.Members) {
					Add(member.Key, member.Title, ReferenceEquals(member.Key, model.Selected), true, member.Key, member.Key);
				}
			}
		}

		tools.Children.Clear();

		foreach (var tool in model.Tools.Where(tool => tool.Visible)) {
			var button = new Button {
				Content = new FontIcon { Glyph = tool.Glyph, FontSize = 14, Foreground = tool.Lit ? theme.Accent : theme.Muted },
				Padding = new Thickness(7, 4, 7, 4),
				MinWidth = 0,
				MinHeight = 0,
				Margin = new Thickness(2, 0, 0, 0),
				BorderThickness = new Thickness(0),
				Background = tool.Lit ? theme.Background : theme.Transparent,
				VerticalAlignment = VerticalAlignment.Center
			};

			var run = tool.Run;
			button.Click += (_, _) => run();
			ToolTipService.SetToolTip(button, tool.Tip);
			tools.Children.Add(button);
		}
	}

	private static void Fill(IList<MenuFlyoutItemBase> items, IReadOnlyList<TabCommand> commands) {
		foreach (var command in commands) {
			if (command.IsSeparator) {
				items.Add(new MenuFlyoutSeparator());
			} else if (command.Id == TabCommand.LookId) {
				// The icon and colour popup is the real tab bar's.
			} else if (command.Children is { } children) {
				var sub = new MenuFlyoutSubItem { Text = command.Text };
				Fill(sub.Items, children);
				items.Add(sub);
			} else {
				var item = new MenuFlyoutItem { Text = command.Text };
				item.Click += (_, _) => command.Run?.Invoke();
				items.Add(item);
			}
		}
	}

	public TabBarHit? Locate(Point position, UIElement relativeTo) {
		var bar = Bounds(root, relativeTo);

		if (position.Y > bar.Bottom) {
			return null;
		}

		var tabs = strip.Children.OfType<FrameworkElement>().Where(child => child.Tag is BasicTag).ToList();

		foreach (var child in tabs) {
			var tab = Bounds(child, relativeTo);
			var tag = (BasicTag)child.Tag;

			if (tab.Width > 0 && position.Y >= tab.Y && position.Y <= tab.Bottom
				&& position.X >= tab.X + tab.Width / 4 && position.X <= tab.Right - tab.Width / 4) {

				return new TabBarHit(TabBarZone.Strip, tab, tag.FrontKey, null);
			}
		}

		foreach (var child in tabs) {
			var tab = Bounds(child, relativeTo);

			if (position.X < tab.X + tab.Width / 2) {
				return new TabBarHit(TabBarZone.Strip, new Rect(tab.X - 2, tab.Y, 4, tab.Height), null, ((BasicTag)child.Tag).FirstKey);
			}
		}

		var last = tabs.Count > 0 ? Bounds(tabs[^1], relativeTo) : new Rect(bar.X + 2, bar.Y, 0, Math.Max(4, bar.Height));
		return new TabBarHit(TabBarZone.Strip, new Rect(last.Right - 2, last.Y, 4, last.Height), null, null);
	}

	private static Rect Bounds(FrameworkElement element, UIElement relativeTo) {
		return element
			.TransformToVisual(relativeTo)
			.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
	}
}
