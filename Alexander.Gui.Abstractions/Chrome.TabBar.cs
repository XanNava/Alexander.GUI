using Alexander.Gui.Panels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;

namespace Alexander.Gui.Chrome;

// The tab bar of a group of tabs - how the strip of tabs, the group bar under it, the list of every tab
// and the showing panel's buttons look and lay themselves out - is not part of the GUI: it is the
// Alexander.Gui.Chrome project, loaded and rebuilt while the GUI runs, the way the panels are. This is
// everything the two sides know of each other, so it is plain data (what to show) and callbacks (what
// the user did); the GUI keeps the dock tree, the places a dragged tab can land and what each menu entry
// does. The pointer side of dragging a tab (a press, how far counts as a drag, a lost capture) is the
// bar's: it reports through ITabDragHost.
//
// Keys: every tab is named by an opaque key the GUI gives (the GUI's own object for the panel, or for a
// group of tabs). The bar only keeps them, compares them by reference and hands them back.
//
// Loaded once by the GUI and shared with every generation of Alexander.Gui.Chrome - change it only when
// the GUI is rebuilt and restarted too (like the rest of this project).

// The chrome project's entry: one public class with this, and a parameterless constructor.
public interface ITabBarFactory {
	// A bar for one group of tabs.
	ITabBar Create(ITabBarHost host);
}

// One group's tab bar, as the GUI holds it.
public interface ITabBar {
	// Everything above the group's body: the strip of tabs with the list button and the panel buttons at
	// its end, and under it the group bar (collapsed while no group of tabs is open).
	FrameworkElement Visual { get; }

	// Draws the model: whatever changed since last time (the GUI calls it after every change that could
	// show - a tab added, picked, retitled, a theme or setting change).
	void Update(TabBarModel model);

	// What a tab dragged over position (in relativeTo's coordinates) would land on: null when it is below
	// the bar (over the group's body).
	TabBarHit? Locate(Point position, UIElement relativeTo);
}

// What a bar asks of the GUI.
public interface ITabBarHost {
	// Shows the panel with this key, and gives it the keyboard.
	void Select(object key);

	// Makes a tab the bar built draggable and clickable, the GUI's own way (click to show it - or, for a
	// group's tab, to open it -, drag to move it, onto another window, out to a window of its own). The
	// plain fallback bar uses it; a bar that follows the pointer itself uses Drag instead. The key is the
	// tab's, or the group's.
	void AttachDrag(FrameworkElement tab, object key);

	// What a bar that follows the pointer of a dragged tab itself reports to.
	ITabDragHost Drag { get; }

	// A tab's right-click menu (or a group's): what it holds is the GUI's, how it looks the bar's.
	IReadOnlyList<TabCommand> CommandsFor(object key);

	// A group of tabs got another icon and colour (null: the dock's own) - from the popup.
	void SetStackLook(object stack, string? icon, string? color);
}

// The GUI's side of dragging a tab, for a bar that follows the pointer itself: the bar decides what a
// press is (a click, or a drag once it has moved far enough, and what a lost capture means) and says so;
// the GUI decides what a place is - the dock tree, the other windows, the drop highlight and the preview
// of the window a drop outside them all would open. A tab is named by the key the bar was given; the same
// key names the group's tab, which moves all its tabs.
public interface ITabDragHost {
	// The element the pointer's positions are in: the window's root. A dragged tab leaves the bar (and the
	// window), so positions in the bar's own coordinates would end at its edge.
	UIElement Space { get; }

	// A position in Space as screen pixels, and back (null where the desktop host can't say). The pointer
	// stops reporting once it leaves the window while a drag runs, so the bar needs these to follow it.
	Point? ToScreen(Point position);
	Point? FromScreen(Point screen);

	// The cursor in screen pixels, and whether the primary mouse button is down (swapped buttons honoured).
	// Windows only: false elsewhere.
	bool TryGetCursor(out int x, out int y);
	bool IsPrimaryButtonDown();

	// A drag is held at position (in Space's coordinates): the GUI marks where a drop would land.
	void Over(object key, Point position);

	// The drag ended at position: the GUI clears what it marked and moves the tab (or the group's tabs).
	void Drop(object key, Point position);

	// The press ended without a drag: the GUI shows the tab, or opens the group.
	void Click(object key);
}

// A menu entry the GUI offers; the bar draws the menu. Checked: null is a plain entry, true / false a
// ticked / unticked one (the tab showing, in a list of tabs). Children: a submenu.
public sealed record TabCommand(string Text, Action? Run = null, bool? Checked = null, IReadOnlyList<TabCommand>? Children = null, bool IsSeparator = false, string? Id = null) {
	public static TabCommand Separator { get; } = new("", IsSeparator: true);

	// In a group's menu: where the bar puts its own "Icon and colour…" popup.
	public const string LookId = "stack-look";
}

// Everything a bar draws.
public sealed record TabBarModel(
	// The ordinary tabs, left to right.
	IReadOnlyList<TabEntry> Tabs,
	// The groups of tabs, after them.
	IReadOnlyList<TabStackEntry> Stacks,
	// The key of the panel showing (it is in Tabs, or in a group's Members).
	object? Selected,
	// GuiSettings.TabOverflow == "rows": tabs that don't fit wrap onto more rows; otherwise one row that
	// scrolls, with the list button.
	bool Rows,
	TabTheme Theme,
	// The panel buttons at the end of the strip, in order - all of them, the ones that don't apply with
	// Visible off (so the buttons keep their places as the tab changes).
	IReadOnlyList<TabTool> Tools);

public sealed record TabEntry(object Key, string Title, PanelTabIcon? Icon);

// A group of tabs: its own tab (folder icon, name, how many) in the strip; its members are the group bar
// while it is open. Icon: a hex code point of Segoe MDL2 Assets, Color: #RRGGBB (null: the dock's own).
public sealed record TabStackEntry(object Key, string Name, string? Icon, string? Color, bool Open, IReadOnlyList<TabEntry> Members, object FrontKey, object FirstKey);

public sealed record TabTool(string Id, string Glyph, string Tip, bool Lit, bool Visible, Action Run);

// The colours a bar uses (the GUI's, from settings and theme.json).
public sealed record TabTheme(
	bool IsDark,
	Brush Background,
	Brush Surface,
	Brush Border,
	Brush Text,
	Brush Muted,
	Brush Accent,
	Brush AccentWash,
	Brush Transparent,
	Brush SystemTone,
	Brush ApplicationTone,
	Brush AutomationTone) {

	public ElementTheme ElementTheme => IsDark ? ElementTheme.Dark : ElementTheme.Light;

	// The colour of a panel's icon: by the kind of panel it is.
	public Brush GroupBrush(PanelGroup group) {
		return group switch {
			PanelGroup.System => SystemTone,
			PanelGroup.Automation => AutomationTone,
			_ => ApplicationTone
		};
	}
}

public enum TabBarZone {
	// On the strip: Marker is the tab to stack onto (OntoKey), else the slot before BeforeKey.
	Strip,

	// On the group bar: into the open group (OntoKey: its first tab).
	GroupBar
}

// OntoKey: the panel to group the dropped tab with (the tab under the pointer, or a group's front tab).
// BeforeKey: the first panel of the tab the drop lands before (null: at the end). Marker: what to
// highlight, in the coordinates Locate was asked in.
public sealed record TabBarHit(TabBarZone Zone, Rect Marker, object? OntoKey, object? BeforeKey);
