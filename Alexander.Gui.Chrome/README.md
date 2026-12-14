# Alexander.Gui.Chrome (the tab bar)

How a group of tabs looks and lays itself out: the strip of tabs, the group bar under it, the list of every tab, and the
showing panel's buttons. It is hot-loaded like the panels, so a saved `.cs` swaps in a new tab bar while the GUI runs.

| | |
|---|---|
| Project file | `Alexander.Gui.Chrome.csproj` (`Uno.Sdk/6.7.30`, `net10.0-desktop`, library) |
| Namespace | `Alexander.Gui.Chrome` (the project's `RootNamespace`, `Alexander.Gui.TabBarProject`, only names Uno's generated types) |
| References | `Alexander.Gui.Abstractions` |
| Level | 2, implementation |
| Loaded by | the GUI, into a collectible context (`Gui.HotChrome`: `ChromeCatalog`) |
| Changing it costs | nothing: a save rebuilds just this project and every window's tab bars are made again; the panels aren't touched |

## What is in it

| File | What it holds |
|---|---|
| `TabBar.cs` | `TabChrome` (the entry the GUI finds: an `ITabBarFactory`) and `TabBar` (one group's bar) |
| `TabStripPanel.cs` | the strip's layout: one scrolling row, or wrapped rows |
| `StackLooks.cs` | the icon and colour choices for a group of tabs, and the popup that offers them |
| `TabDrag.cs` | the pointer side of dragging a tab: a press, how far counts as a drag, capture, the poll when Windows takes capture away, click versus drag; it reports to `ITabDragHost` |

## What it does and what it leaves to the GUI

The contract is `Alexander.Gui.Abstractions\Chrome.TabBar.cs`: plain data going in (`TabBarModel`: the tabs, the groups of
tabs, the one showing, the rows, the theme, the tool buttons) and callbacks going out (what the user did). Tabs are opaque
keys the GUI gives; the bar keeps them, compares them by reference and hands them back.

| This project | The GUI (`Gui.DockHost`, `Gui.Docking`) |
|---|---|
| draws the strip, the group bar and the list button | owns the dock tree: groups, splits, floating windows |
| lays tabs out, scrolls or wraps them | turns a `TabGroup` into a `TabBarModel` (`DockHost.BuildModel`) |
| asks where a dragged tab would land (`Locate`) | does the hit test and the drop (`DockHost.HitTest`, `TabDragDrop`), the highlight and the preview window |
| follows the pointer of a drag (`TabDrag`) and reports: held over, dropped, clicked | says what a place is, through `ITabDragHost` (`GroupBarHost`) |
| draws the right-click menus it is given | decides what each menu entry does (`CommandsFor`, `TabCommand`) |
| offers the icon and colour popup for a group | stores the choice (`SetStackLook`) |

**Groups.** Tabs dropped on each other become a group, drawn as one tab: an icon (the open or closed folder, or its own),
a name and a count. It is plain until it is clicked open; open, it is underlined and filled in its colour and its tabs
show in a row under the strip.

**Tabs that don't fit** follow `GuiSettings.TabOverflow`: `menu` (the default) keeps one row in a scroller with the showing
tab scrolled into view and a list button; `rows` starts a new row whenever the next tab doesn't fit. The setting is applied
on every update, so changing it needs no restart.

## While it runs

- A saved `.cs` rebuilds this project with `dotnet build -p:BuildProjectReferences=false` in the background and swaps it in. A
  failed build keeps the last good bar running; its errors are the tooltip of View > Panels > Rebuild tab bar and the
  `hotChrome` entry of the state snapshot.
- With no tab bar loaded yet, or one that throws, the GUI falls back to `Gui.BasicTabBar`, so there are always tabs.
- It is **not woven** like the panels: it hooks its events directly.
- While a tab is pressed, `TabDrag` holds one handler on the window's root (the host's `Space`) to catch a release that is routed
  elsewhere. It is removed when the press ends, so a swapped-out bar can unload.
- `Gui.BasicTabBar` (the fallback) still uses the host's own `AttachDrag` (`DockHost.AttachTabDrag`): the same gesture, built in.

## Rules

- Don't build this project by hand, not even to another output folder: the GUI rebuilds it into the same `obj\` on every
  save and the loser fails with CS2012. Check it with `Tools\Check-Panels.ps1`, which builds a copy.
- Nothing here may touch the dock tree. If the bar needs something new from the host, it is a member of `ITabBarHost` or a
  field of `TabBarModel` in Abstractions, which restarts the GUI: edit the host first, Abstractions last.
