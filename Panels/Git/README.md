# Git package

Shows which git repository a folder is in. The first panel moved onto the package model, so it is also the template
to copy (see `Panels\README.md`). It reads the `.git` folder itself, so no git program is needed.

| Part | Project | What it is |
|---|---|---|
| `Commands\` | `Alexander.Panel.Git` (exe, net10.0) | the commands `repo` and `show`; `GitRepo.cs` is the logic |
| `Gui\` | `Alexander.Panel.Git.Gui` (library, net10.0-desktop) | the panel `git` ("Git repo", an Application tab) |

## Commands

```
git - Finds which git repository a folder is in.
  repo  Shows the repository a folder is in: name, root, branch, commit and remote.
  show  Points the Git panel at a folder.  [panel only]
```

| Command | Flags | Result |
|---|---|---|
| `repo` | `--path <folder>` (default: the current folder), `--json` | the repository the folder is in, found by looking at the folder and each one above it |
| `show` | `--path <folder>` | **panel only**: points the open Git panel at the folder. Nothing runs in the package; the panel's window does it. With no panel open the result is "not delivered" (exit code 3) |

`repo`, in plain text and as JSON:

```
Repo: Alexander.GUI
Root: C:\work\Alexander.GUI
Branch: main
Commit: 0cd6501d
Remote: https://example.com/you/Alexander.GUI.git
```

```json
{"name":"Alexander.GUI","root":"C:\\work\\Alexander.GUI","branch":"main","remote":"https://example.com/you/Alexander.GUI.git","commit":"0cd6501d"}
```

Results and exit codes (from a real run of the built exe):

| Call | Exit | Output |
|---|---|---|
| `repo --path=<folder in a repo>` | 0 | the five lines above (`Remote` only when there is one) |
| `repo --path=C:\no\such\folder` | 1 | `There is no folder C:\no\such\folder.` |
| `repo` in a folder with no repository above it | 1 | `No .git folder here or in any folder above it.` |
| `repo --bogus` | 2 | `repo does not accept --bogus.` |
| `nope` | 2 | `Unknown command 'nope'. Try 'help'.` |
| `show --path=C:\x` (exe alone) | 3 | `The panel's window isn't open here, so there is nothing to show it in.` |

The built exe is `Commands\bin\Debug\net10.0\Alexander.Panel.Git.exe` (the GUI builds it). `help`, `help <command>` and
`--version` work too.

### How the repository is read (`GitRepo.Find`)

- It looks at the folder and then each folder above it for `.git`. A `.git` **folder** is the repository; a `.git`
  **file** (worktrees, submodules) holds a `gitdir:` line that points at the real one.
- A worktree keeps its config in the main repository's folder (`commondir`); the remote comes from that config. The
  `origin` remote wins, otherwise the first remote.
- The **name** comes from the remote's address (the last part, without `.git`), otherwise the repository folder's name.
- The **branch** is the name in `HEAD`, or `(detached at <8 characters>)`. The **commit** is HEAD's first 8 characters,
  read from the branch's ref file, else from `packed-refs`; it is empty for a repository with no commits.

## The panel

`git` is shown as **Git repo**, with a refresh button (⟳). It follows the folder picked in the Folders panel
(`Host.Shared` key `explorer.folder`), else the active command window's folder.

| `x:Name` | Shows |
|---|---|
| `RepoName` | `Repo: <name>` (or `Repo: None`) |
| `RepoInfo` | branch and commit; the tooltip spells them out |
| `Folder` | the folder it looked at |
| `RepoDetail` | the root and the remote, or the reason nothing was found |

How it works, in order:

1. `OnAttached` and every `Host.Changed` event call `Refresh`. It asks again **only when the folder changed**, or when
   forced (⟳, attaching, or `show`), so moving focus around doesn't write a log line each time.
2. To ask, the panel calls `Host.Commands.RunAsync(["repo", "--path=<folder>", "--json"])` and reads the JSON with
   `System.Text.Json`. It shares no type with the commands.
3. A `ticket` number makes sure a slow answer for an old folder can't overwrite a newer one.
4. `show --path` arrives as `OnGuiCommandAsync("show", {path})`: it pins that folder until another is picked in Folders.
   Any other command goes to the base class, which throws "doesn't handle".

What you see in the panel's output pane for each ask (or in `%AppData%\Alexander\panels\logs\git.jsonl`):

```
04:00:13  git repo --path=C:\work\Alexander.GUI --json  -> ok  (3 ms)
```

## Changing it

| To... | Edit |
|---|---|
| read more from the repository (tags, dirty files, ...) | `Commands\GitRepo.cs`, then add the field to the dictionary `repo --json` builds in `GitCommands.RepoAsync`, then read it in `GitPanel.Show` |
| add a command | `Commands\GitCommands.cs`, `Define` (a `Run`, or a `Gui` plus a case in `GitPanel.OnGuiCommandAsync`), then a check in `Panels\Tests` |
| change the layout | `Gui\GitPanel.xaml` (keep the `x:Name`s; saving reloads it at once, no build) |
| describe a class | `Commands\Docs\Git.xml` or `Gui\Docs\Git.Gui.xml`; the class carries only an `<include>` line |

Keep `GitCommands.RepoAsync` building its JSON from a `Dictionary<string, string?>` and **never** from `GitRepo`: a type
of the package handed to `JsonSerializer` is cached for good and the old generation of the package could then never be
unloaded (a test checks it).

## Checks

`Tools\Check-PanelPackages.ps1` runs the Git checks in `Panels\Tests`: reading repositories (plain, scp-style
remote, worktree, detached, packed refs, no commits, no repository), running `repo` and `show` through the exe path and the service-layer
face, the JSON output, secrets never logged, and that an unloaded generation of this package is collected after a
`--json` run.

## Not done

- A Core `/git` command or a Link endpoint, so `show` can reach a running panel from the exe. (Phase 3.)
- Nothing here reads dirty files, stashes or tags; it is deliberately only "which repository is this folder in".
- The panel has not been seen on screen yet (compiled, loaded in a probe, and the commands run by the checks).
