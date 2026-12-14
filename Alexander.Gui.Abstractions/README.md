# Alexander.Gui.Abstractions

The contract between the GUI and everything it loads while it runs. Panels, the tab bar and the panel packages are written
against these types; the GUI implements them. It is loaded once, by the GUI, and shared with every generation of every
hot-loaded part.

| | |
|---|---|
| Project file | `Alexander.Gui.Abstractions.csproj` (`Uno.Sdk/6.7.30`, `net10.0-desktop`, library) |
| Namespace | `Alexander.Gui.Panels` for the panel types (the project's `RootNamespace`, `Alexander.Gui.Abstractions`, only names Uno's generated types so they don't clash with the Panels project's); `Alexander.Gui.Chrome` for the tab bar types |
| References | nothing |
| Level | 0, contracts |
| Referenced by | the GUI, `Alexander.Gui.Panels`, `Alexander.Gui.Chrome`, and each panel package's `Gui` part |
| Changing it costs | **a GUI restart**. The GUI notices the change itself (`InterfaceChanged`), trial-builds, counts down 10 seconds and relaunches |

## What is in it

| File | What it holds |
|---|---|
| `Panels.PanelLogic.cs` | `[Panel(id, title)]` and the `PanelLogic` base class |
| `Panels.IPanelHost.cs` | `IPanelHost`: what the GUI gives a panel; `SharedKeys`, `ISharedValues`, `PanelTheme`, `CommandWindow`, `ServiceWorker`, `AiAnswer` |
| `Panels.IPanelCommands.cs` | `IPanelCommands`: run a package's terminal commands; `PanelCommandOutput(ExitCode, Text)` |
| `Panels.ICommandSession.cs` | `ICommandSession`: one command window as the panel showing it sees it; `CommandLine`, `CommandLineKind` |
| `Panels.IPanelOutput.cs` | `IPanelOutput`: the panel's output pane (`Write`, `WriteLine`, `Replace`, `Clear`, `AddButton`, ...) |
| `Panels.IPanelLoading.cs` | `IPanelLoading` / `IPanelLoad`: show a loading bar and hold input while something loads |
| `Panels.IPanelInput.cs` | `IPanelInput`, `PanelInputKind`, `PanelInput`: the user-input pipe |
| `Panels.PanelInputHooks.cs` | `PanelInputHooks`: what the woven `+=` subscriptions call |
| `Panels.PanelSettings.cs` | `PanelSettingsPage`, `PanelSetting`, `PanelIcon`: the gear's pages |
| `Panels.PanelTabIcon.cs` | `PanelGroup` (`System`, `Application`, `Automation`) and `PanelTabIcon` |
| `Chrome.TabBar.cs` | `ITabBarFactory`, `ITabBar`, `ITabBarHost`, `ITabDragHost` (the pointer side of a tab drag reports through it), `TabBarModel`, `TabEntry`, `TabCommand`: everything the GUI and the tab bar know of each other |

## The shape of a panel

A panel is a class that derives from `PanelLogic`, tagged `[Panel("id", "Title", Xaml = "Folder/X.xaml", ...)]`, and a `.xaml`
file for its visuals. The GUI creates the logic, gives it its root element and a host, and calls `OnAttached`.

`[Panel]` takes: `Xaml`, `IsTool` (default true: tool panels dock at the sides, documents in the main area), `Dock`
(`left`, `right`, `bottom`), `Below` (open under another panel), `Listed` (shown in View > Panels), `Icon` (a code point of
Segoe MDL2 Assets) and `Group`, `Documents`. The `id` is what the saved layout refers to, so it must stay stable.

`PanelLogic` gives a panel `View`, `Host`, `Part<T>(name)`, `OptionalPart<T>(name)` and `PartOf<T>(root, name)` to find
elements by `x:Name`, and virtual hooks: `TabIcon`, `SettingsPage`, `SettingsKey`, `CanRefresh` / `RefreshAsync`, `IsLocked`,
`CanCloseAsync`, `OnSettingChanged`, and `OnGuiCommandAsync` for a package's panel-only commands (the base throws
`NotSupportedException`). Use `OptionalPart` for anything new, so an older `.xaml` still loads.

`IPanelHost` is the whole of what a panel may ask of the GUI. The main groups:

- **Talking to other panels:** `Shared` (`Post`, `Read`, `TryRead`; values outlive reloads, so only BCL and Abstractions
  types may go in), `ShowPanel(id)`, `OpenDocument(path)`, `LoadVisual(relativePath)`.
- **Talking to the Shell:** `CallAsync(name, json)` (a named Core call), `RunCommandAsync`, `RunInWindowAsync`,
  `CommandWindows`, `OpenCommandWindow`, `AskAiAsync`, `AskAiForCommandsAsync`, `ServiceWorkers`, `ActiveFolder`.
- **Talking to its own package:** `Commands` (`IPanelCommands`, null for a panel that isn't a package).
- **State and look:** `LoadState<T>` / `SaveState<T>`, `Theme`, `Style<T>(section)`, `Settings<T>()`, `ThemeChanged`.
- **What every panel has:** `Output`, `Loading`, `Input`, `Report(message, isError)`, `OpenPath`, `RevealInFileManager`,
  `CopyText`, `ShowDialogAsync`.

## Rules for changing it

- **Edit `PanelHost` in the GUI first and this project last.** The GUI watches this folder; as soon as it sees a change it
  starts its own trial build, so the host must already implement what you add.
- **Prefer not to change it at all.** If a panel needs something from the Shell, add a Core named call. If it needs
  something from another panel, post a shared value. Both stay hot.
- Only interfaces, records and plain data. No behaviour worth the name.
- A type that goes into `Host.Shared` must come from the BCL or from here: anything from a reloadable assembly pins the old
  generation and is not the same type after the next reload.
- Nothing here may name a type from `Alexander.Gui.Panels`, `Alexander.Gui.Chrome` or a package.
