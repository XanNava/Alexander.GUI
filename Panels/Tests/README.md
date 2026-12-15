# Panel package tests

The checks for the panel command framework and the packages built on it. This folder is not a package: the GUI doesn't
load it.

| | |
|---|---|
| Project | `Alexander.Panels.Commands.Tests\Alexander.Panels.Commands.Tests.csproj` (net10.0, exe) |
| References | `Alexander.Panels.Commands` and the Git package's Commands project (`Alexander.Panel.Git`) |
| Style | no test framework: one console program, `Check(name, condition)` counting passes and failures |
| Exit code | 0 when nothing failed, 1 otherwise; the last line is `N passed, M failed.` |

## What it covers

`Program.cs` runs these groups in order:

| Group | What it checks |
|---|---|
| `ParsingParity` | the framework parses a line the same way the Shell's `ParsedCommand` does |
| `DispatchAndLog` | a command runs, is validated, and leaves exactly one log line with the right outcome |
| `SecretsNeverLogged` | secret flags (`--api-key`, `--password`, `--token`, ...) are logged as `(hidden)` |
| `GuiCommands` | panel-only commands are delivered to the panel, or come back as "not delivered" (exit 3) |
| `FileLogBehaviour` | the JSON-lines log file: format, rolling at its size, reading the tail |
| `GitRepoReading` | reading a repository: plain, scp-style remote, detached HEAD, packed refs, no commits, a worktree, no repository |
| `GitCommandsRun` | the Git package's commands end to end |
| `Fingerprints`, `PackageLayouts` | how sources are hashed to decide a rebuild, and how a package folder is discovered |
| `LogTailing` | following another process's log lines |
| `Building`, `LoadingCommandApps` | building a part and loading its command app into its own context |
| `ServiceLayerFace` | the app as an `IServiceCommandLayer` (origin terminal) |
| `ExeMode` | running the built Git exe: help, `--version`, exit codes. Skipped, with a note, when no path to `Alexander.Panel.Git.dll` is given |

## Running it

Don't build it by hand while the GUI runs: the GUI builds the packages into the same `obj` folders. Use the checker:

```powershell
.\Tools\Check-PanelPackages.ps1
```

It copies the framework, the packages and these tests (no `obj` or `bin`) to a scratch folder, builds them there at idle
priority with no build server left behind, and runs the tests with the Git dll's path as the argument. Nothing in the real
tree is written. The last run on the real tree: Git, Git.Gui and the tests built with 0 warnings, 123 passed, 0 failed.

## Adding a check

Add a `Check("name", condition, detail)` inside the group it belongs to (or a new method called from `Main`). When a new
package arrives, give it its own group; the framework's checks should not need to know any package.
