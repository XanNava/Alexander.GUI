# Alexander.Gui (the host)

The program window. It owns the docking, the command windows (one Shell process each), and the loading of everything that
reloads while it runs: the panels, the tab bar and the panel packages. It never touches Core.

| | |
|---|---|
| Project file | `Alexander.Gui.csproj` (`Uno.Sdk/6.7.30`, `net10.0-desktop`, exe; assembly and namespace `Alexander.Gui`) |
| References | `Alexander.Hosting`, `Alexander.Graphics`, `Alexander.Gui.Abstractions`, `Alexander.Panels.Commands`; package `Mono.Cecil` 0.11.6 |
| Builds but does not reference | `Alexander.Gui.Panels` and `Alexander.Gui.Chrome` (`ReferenceOutputAssembly="false"`): it loads them at run time |
| Level | 3, host |
| Changing it costs | **a GUI restart**: View > Panels > Rebuild and restart GUI, or write `%AppData%\Alexander\Gui\restart-request` |

For how to run and publish it, see `..\README.md`. In short: `dotnet run --project Alexander.Gui -f net10.0-desktop`, with the
.NET 10 SDK and the main Alexander solution beside this one (`Directory.Build.props` sets `AlexanderRoot`,
`AlexanderShellProject`, `AlexanderPanelsProject` and `AlexanderChromeProject`; they are baked into the GUI as assembly
metadata and read by `BuildDefaults`).

## How it fits

```
Alexander.Gui.exe
 ├─ one Shell per command window    dotnet run --project <Shell> -- --host      stdin/stdout JSON (Alexander.Hosting)
 ├─ hot panels                      Alexander.Gui.Panels.dll, collectible PanelsLoadContext
 ├─ hot tab bar                     Alexander.Gui.Chrome.dll, collectible context (BasicTabBar until it loads)
 └─ panel packages                  Panels\<Name>\Commands and \Gui, a collectible PackageLoadContext per part
```

The GUI talks to the Shell with `Gui.ShellSession`. Panels reach Core with `Host.CallAsync`, which becomes a `call` message.
Panels see the host only through `Alexander.Gui.Abstractions`.

## What is in it

| Area | Files |
|---|---|
| Window and docking | `Gui.MainWindow.cs` (+ `Gui.Main.Window.Restart.cs`: restarting the Shells, layout, theme, shutdown), `Gui.Docking.cs` (+ `Gui.Dock.Manager.Layout.cs`: docking, persistence), `Gui.DockHost.cs` (+ `Gui.Dock.Host.Tabs.cs`: the tab bar's host side, and where a dragged tab can land; following the pointer is the hot tab bar's, `Alexander.Gui.Chrome\TabDrag.cs`), `Gui.DragPreview.cs`, `Gui.BasicTabBar.cs`, `Gui.Workbench.cs` |
| Panel hosts | `Gui.CommandPanel.cs` (a command window), `Gui.ServiceViewPanel.cs` (a service's window), `Gui.SettingsPanel.cs` |
| Hot loading | `Gui.HotPanels.cs` (`PanelCatalog`, `PanelsLoadContext`, `PanelHost`), `Gui.Hot.Panel.Shared.cs` (`HotPanel`, `SharedValues`, `ScopedSharedValues`), `Gui.HotChrome.cs` (`ChromeCatalog`), `Gui.HotPackages.cs` (`PackageCatalog`), `Gui.PanelWeaver.cs` |
| What every panel gets | `Gui.PanelLoading.cs` (loading state), `Gui.PanelInput.cs` and `Gui.PanelInput.Hooks.cs` (the input pipe), `Gui.PanelOutput.cs` (the output pane), `Gui.PanelTools.cs` (refresh and gear), `Gui.PanelNotes.cs`, `Gui.PanelSaving.cs` |
| Restarting | `Gui.Restart.cs`, `Gui.RestartRequests.cs`, `Gui.Handover.cs`, `Gui.ShellUpdates.cs` |
| The Shell | `Gui.ShellSession.cs`, `Gui.Secrets.cs` (the GUI's copy of `SecretFlags`), `Gui.AiCommandDialog.cs` |
| Other programs and the phone | `Gui.Link.cs` (a local HTTP link), `Gui.PanelApi.cs` (a program with a link key looks at a panel and clicks in it), `Gui.Phone.Gateway.cs`, `Gui.Phone.Http.cs`, `Gui.Phone.Link.cs`, `Gui.Phone.Store.cs`, `Gui.Phone.Wiring.cs` |
| Look and platform | `Gui.Settings.cs`, `Gui.Style.cs`, `Gui.Theme.cs`, `Gui.Fonts.cs`, `Gui.FileIcons.cs`, `Gui.ClearBackdrop.cs`, `Gui.SkiaGraphics.cs`, `Gui.Platform.cs`, `Gui.CaptureGuard.cs`, `Gui.LicenseNotice.cs` |
| Time and recording | `Gui.Recorder.cs`, `Gui.RecordButton.cs`, `Gui.InputTap.cs`, `Gui.Sleep.cs`, `Gui.Usage.cs` |
| Debugging | `Gui.StateDump.cs` |
| Entry | `App.cs` (code-only app: no `App.xaml`), `Platforms\Desktop\Program.cs` (X11, Linux framebuffer, macOS, Win32; with a see-through backdrop it switches to software rendering on Win32) |

## What it does while it runs

- **Hot panels.** A saved `.xaml` in the panels project is read from disk and the panels showing it reload; a saved `.cs`
  rebuilds the project in the background, loads it into a fresh collectible context and unloads the old one when nothing
  uses it. A failed build keeps the last good version and reports the errors.
- **Hot tab bar** (`Gui.HotChrome`): the same for `Alexander.Gui.Chrome`. The host keeps the dock tree and the dragging; the
  bar only draws and reports clicks.
- **Panel packages** (`Gui.HotPackages`): each part of each package is fingerprinted, built only when its sources changed,
  and loaded in its own context. The details are in `Panels\README.md`.
- **Weaving** (`Gui.PanelWeaver`, Mono.Cecil): as the panels assembly loads, every `x.Click += h` style subscription is
  rewritten in memory to go through the panel's input pipe. The build output stays the plain build. A file named `no-weave`
  in `%AppData%\Alexander\Gui` turns it off for the next load.
- **Shell updates** (`Gui.ShellUpdates`): watches the Shell's sources, trial-builds into a scratch folder, waits until
  nothing is running, counts down 10 seconds and restarts every Shell.
- **Restart without a gap** (`Gui.Handover`): a trial build into `%LocalAppData%\Alexander\gui-builds\a` or `b` (the slot
  that isn't running), the new GUI started with `--handover <pipe>`, and the old one closes only once the new one says
  `ready`.
- **The Link** (`Gui.Link`): HTTP on `127.0.0.1` only, from port 47610, listening once a key exists. A program asks for a key
  by writing its name to `link-request`; the key is kept DPAPI-protected and only hashes are stored.
- **First-run license notice** (`Gui.LicenseNotice`): shown before any Shell starts; the text is the `LICENSE.md` beside this
  project, embedded in the build.

## Files it keeps

`settings.json`, `state.json`, `theme.json`, `gui.log` and the request files live in `Alexander\Gui` under the per-user
application-data folder (`%AppData%` on Windows, `~/.config` on Linux, `~/Library/Application Support` on macOS).
Notes for each panel are in `%AppData%\Alexander\notes`, outside any repository.

To see what a running GUI is doing without clicking in it: write any text to `%AppData%\Alexander\Gui\state-request` and read
`app-state.json` (every field of every Alexander object, found by reflection; secrets hidden).

## Export and import the layout

File > **Export layout...** writes one JSON file (`layout-bundle`, version 1) with the window layout and look: `Gui\state.json`, `Gui\settings.json`,
`Gui\theme.json` and `view-settings.json`, and nothing else (no keys, no databases, no worker files). The layout is saved first. The two
machine-bound settings (`shellPath`, `effectiveShellPath`) are left out. File > **Import layout...** reads such a file, asks, and only STAGES it
(`Gui\layout-import`); the next start applies it (`LayoutTransfer.ApplyPendingAtStart`, the first thing `Program.Main` does), after copying what it
replaces to `Gui\layout-backups\<yyyyMMdd-HHmmss>` (the newest 10 are kept). The exporter's data folder is rewritten to this machine's in every path
and `Alexander.adb` / `BetterOS.adb` to the local name, so the same file moves Alexander's setup into BetterOS (which has the same two menu items).
Files: `Gui.LayoutBundle.cs` (the format: pure code), `Gui.LayoutTransfer.cs` (menu actions and dialogs), `Gui.LayoutFileDialog.cs` (the Windows file dialogs).

## Rules

- Anything new should be hot if it can be: panel code plus, if it needs the Shell side, a Core named call. A new member on
  `IPanelHost` restarts the GUI.
- If you must change the panel interface: edit `PanelHost` here first and `Alexander.Gui.Abstractions` **last**. The GUI
  notices an interface change, trial-builds itself, counts down and relaunches.
- The host can't reference the panels (they are reloadable), so it reaches them through Abstractions, shared values, or files
  beside the settings (as `Gui.PanelApi` does).
- Build to a scratch folder, never over the running GUI's `bin`: `dotnet build <project> -p:OutDir=<scratch>\`.
- The panels, the tab bar and the packages are built by the running GUI into their own `obj` folders. A second build of the
  same project fails with CS2012. Check them with `Tools\Check-Panels.ps1` and `Tools\Check-PanelPackages.ps1` instead.
