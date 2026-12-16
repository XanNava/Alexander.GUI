# Alexander.Gui.Panels (the hot panels)

The panels the GUI shows: Workers, Storage, Files, the Database, the Text editor, the Services panel and the rest. Each is a
`.xaml` file for what it looks like and a `PanelLogic` class for what it does, and both reload while the GUI runs.

| | |
|---|---|
| Project file | `Alexander.Gui.Panels.csproj` (`Uno.Sdk/6.7.30`, `net10.0-desktop`, library; namespace `Alexander.Gui.Panels`) |
| References | `Alexander.Gui.Abstractions` |
| Level | 2, implementation |
| Loaded by | the GUI, from bytes into a collectible `PanelsLoadContext` (`Gui.HotPanels`: `PanelCatalog`) |
| Changing it costs | nothing: a saved `.xaml` reloads that panel's visuals at once; a saved `.cs` rebuilds this project and swaps in the new logic |

A big panel is several files of one `partial class`, 500 to 1000 lines each, named from the broadest idea to the narrowest: `Command\CommandWindowPanel.cs` (the main part, keeps the old name) and `Command.Window.Worker.Rows.cs`, `Command.Window.Input.Keys.cs`, and so on. Nothing lists the files; the project takes every `.cs`.

The `.xaml` files are not compiled. The project excludes them (`DefaultItemExcludes`) so Uno doesn't treat them as pages, and
the GUI reads them from this folder at run time.

## The panels

Sixteen panels live here. The newer way to build one is a panel package (`..\Panels\README.md`); Git is the first, and these
are the ones still to move.

| Folder | `[Panel]` id | What it is |
|---|---|---|
| `Command\` | `command` | a command window: the Shell's output, history and input (not listed in View > Panels; one per window). It loads in pieces (`Command.Window.Staged.cs`): the window and a `…initializing` line first, the start-up lines live, the worker headings next and their details after, with a `…loading` tail line only while something runs |
| `Explorer\` | `storage`, `files` | the folder tree (`FoldersPanel`) and the files of the folder picked in it (`FilesPanel`) |
| `Editor\` | `editor` | the Text editor, including the notes format |
| `Workers\` | `workers`, `worker`, `permissions` | the workers list, one worker's window, and a worker's AI permissions |
| `Database\` | `database` | the database panel (tables, rows, SQL, search, relation fan) over the `db.*` calls; its tabs are a `MiniDock` the user can rearrange and split; the Table view has an Active / Selected toggle (does a Visualizer click change its table); the Visualizer fans a table's bubbles in layers (`FanRings.cs`), draws lines edge to edge behind solid bubbles, and keeps key names and colours in a `Meta` table (`DatabasePanel.KeyMeta.cs`) |
| `Services\` | `services` | AI usage, router and connection health, and the page reader's data; it only calls named Core calls |
| `Projects\` | `projects` | `.apj` projects: tasks, users and workers |
| `Relay\` | `relay` | the PC side of the cloud relay, and sharing with friends |
| `Users\`, `User\` | `users`, `user` | the people workers are shared with (their tokens and requests), and the user's own page (AI spending, working time) |
| `Security\` | `security` | sign-in sessions, running applications, and network capture (which needs Wireshark) |
| `Hardware\` | `hardware.audio.playback`, `hardware.audio.recording` | audio devices (Windows, macOS and Linux backends) |
| `Phone\` | none | the phone app's API (`PhoneApi`, friends, notifications, runs); used by the GUI's gateway |
| `Shared\` | none | helpers panels use: `PanelKit`, `TableView`, `TextArea`, `ScrollArea`, `PanelKeys`, `PanelDialog` (a dialog drawn inside the panel, covering only it, where `IPanelHost.ShowDialogAsync` covers the window), `PanelPaste` (click focus and Ctrl+V for a panel with no focusable rows), `ClaudeApp`, `PanelTrace`, `MiniDock` (tab groups inside one panel: drag, split, resize; its groups are `DockTree`, which has no UI types), ... |
| `Templates\` | none | `.xaml` templates shared by panels (`ScrollArea`, `TextArea`) |

`ARCHITECTURE.md` section 6 describes each in detail (in the folder above both solutions).

## Writing a panel

1. A `.xaml` with `x:Name` on every element the logic needs, and a class
   `[Panel("id", "Title", Xaml = "Folder/X.xaml", Icon = 0xE..., Group = PanelGroup.System)] class XPanel : PanelLogic`.
2. In `OnAttached`, find elements with `Part<T>("name")` (`OptionalPart<T>` for anything new) and hook them.
3. Keep what the panel needs from the Shell in a Core named call, reached with `Host.CallAsync("area.verb", json)`.
4. Share values with other panels through `Host.Shared`, with keys in `Shared\PanelKeys.cs` (or a `WorkerKeys`-style class).
   Only BCL and Abstractions types may go in: they must survive a reload.

Every panel also gets, without doing anything: a refresh button and a gear (its settings page), an output pane
(`Host.Output`), a loading state (`Host.Loading`), an input pipe (`Host.Input`; the GUI weaves your `+=` handlers into it),
a notepad button, an icon and group colour in its tab, and saving between runs (`SaveState` / `LoadState`).

## Rules

- **Never `dotnet build` this project by hand**, not even to another output folder. The GUI rebuilds it into the same `obj\`
  on every save, and the loser fails with CS2012 (the panel then shows "Panel logic failed to build"). Use
  `Tools\Check-Panels.ps1`, which builds a copy, or just save and read the result the GUI shows.
- **Keep ids stable** and written as string literals: the saved layout refers to a panel by its id, and the package
  discovery reads `[Panel("id", ...)]` with a pattern that needs a literal. Files, Storage and Editor use constants today.
- A burst of saves can leave the panels on an intermediate build. One more save reloads the newest; check new behaviour in the
  state snapshot, not by assuming.
- The files here are a mix of CRLF and LF per file, not per folder. Check a file's line endings before editing it, and write
  it back in the same style.
- Prefer a Core call to a new `IPanelHost` member. A panel feature that needs the Shell side should stay hot.
