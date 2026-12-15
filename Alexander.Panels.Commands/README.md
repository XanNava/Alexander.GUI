# Alexander.Panels.Commands

The command layer every panel package is built on. A small library (net10.0) that depends only on
`Alexander.Contracts`. It has two halves:

- **The command layer**: what a package's `Commands` project uses to turn "everything the panel does" into named
  commands with flags. One run path validates, runs, logs and reports, whether the caller is a terminal, a script, or
  the GUI.
- **The package plumbing**: what the GUI host uses to find, build, version, load and unload packages, and to follow
  their action logs.

For how packages fit into Alexander, read `Panels\README.md`. For where this library sits among the other projects,
read `LAYERS.md` at the root of the working folder. Every public type here has an XML description in
`Docs\Commands.xml` (pulled in with `<include>`), so the IDE shows it on hover.

## A whole commands project

```csharp
public sealed class GitCommands : PanelCommandApp {
    public override string Name => "git";
    public override string Description => "Finds which git repository a folder is in.";

    protected override void Define(PanelCommandBuilder commands) {
        commands
            .Run("repo", "Shows the repository a folder is in.", RepoAsync,
                PanelFlag.Value("--path", "Folder to look from."),
                PanelFlag.Switch("--json", "Print the answer as JSON."))
            .Gui("show", "Points the Git panel at a folder.",
                PanelFlag.Value("--path", "Folder to show."));
    }
}

// Program.cs
using Alexander.Panel.Git;
using Alexander.Panels.Commands;

return await PanelCommandProgram.RunAsync(new GitCommands(), args);
```

## The command layer

| Type | What it is |
|---|---|
| `PanelCommandApp` | Base class of a package's commands. Declares `Name`, `Description` and `Define`; runs commands with `RunAsync` (a line, a token list, or a `ParsedCommand`); raises `Logged` after each one. Also an `IServiceCommandLayer` (`ExecuteAsync`, origin `Terminal`) so Core could mount it; nothing does yet. |
| `PanelCommandBuilder` | What `Define` receives. `Run(text, help, handler, flags)` adds a command the package does itself. `Gui(text, help, flags)` adds a **panel-only** command: it has no handler here and is forwarded to the panel's window. Two commands with one name throw. |
| `PanelCommandContext` | What a handler receives: `Panel`, `Command`, `Origin`, `Gui`, and the helpers `Has`, `Value`, `Value(flag, fallback)`, `Required`, `Switch`, `Int` and `ToGuiAsync`. `Required` and `Int` throw `CommandValidationException`, which becomes a **rejected** result. |
| `PanelCommandResult` | `Ok(text)`, `Fail(message)` and `Reject(message)`, plus `Outcome`, `Text`, `Succeeded` and `ExitCode`. |
| `PanelFlag` | `Value(name, help)` for a flag that takes a value, `Switch(name, help)` for one that doesn't. Names include the dashes (`--path`). |
| `PanelCommandProgram` | The `Main` of the exe: `help`, `help <command>`, `--version`, then a run with origin `Exe`. Prints the text to stdout on success and stderr on failure, and returns the exit code. |
| `ArgumentLine` | Parses tokens into a `ParsedCommand`, turns a command back into a loggable line, and hides secrets. |

### What happens when a command runs

1. The line or tokens are parsed (`ParsedCommand`). A parse error is a **rejected** result.
2. The command is looked up by name, ignoring case. An unknown name is **rejected** ("Unknown command ... Try 'help'").
3. Flags are validated against the command's declared flags: an unknown flag is **rejected**; a bare `--flag` on a
   flag that needs a value is **rejected**; a flag given twice is **rejected**.
4. A `Run` command calls its handler. A `Gui` command is sent through the `IGuiChannel` instead.
5. Whatever happens, one `PanelActionRecord` is written to the action log and `Logged` is raised. A log that can't be
   written never fails the command, and neither does a `Logged` handler that throws.

A handler that throws becomes a **failed** result with the exception's message. A cancelled run is logged as failed
("Cancelled.") and the cancellation is rethrown.

### Result and exit codes

| Outcome | Exit code | Meant for |
|---|---|---|
| `Ok` | 0 | it worked |
| `Failed` | 1 | the command ran and couldn't do it (no such folder, no repo) |
| `Rejected` | 2 | the call was wrong (unknown command or flag, bad value) |
| `NotDelivered` | 3 | a panel-only command but the panel's window isn't open (or there is no GUI at all) |

### Flags

`--name=value`, `--name value`, or a bare `--name` (a switch, value `"true"`). The words before the first flag are the
command's name, so a command may have several words (`branch list`). Flag names are compared ignoring case. A value
with spaces must be quoted by the caller's shell.

`<exe> help` (or no arguments) lists the commands, with panel-only ones marked; `<exe> help <command>` lists that
command's flags.

### The action log

Every run writes one JSON line to `%AppData%\Alexander\panels\logs\<panel>.jsonl` (set `ALEXANDER_PANEL_LOGS` to move
the folder). Many processes may write the same file: a named mutex per file serialises them. At 4 MB the file is moved
to `<panel>.1.jsonl` (one older generation is kept).

```json
{"at":"2026-12-13T04:00:13-08:00","panel":"git","command":"repo","line":"repo --path=C:\\work\\Alexander.GUI","kind":"run","origin":"exe","outcome":"ok","message":"Repo: Alexander.GUI","milliseconds":26,"version":"1.0.0","processId":25212}
```

| Field | Meaning |
|---|---|
| `at`, `milliseconds` | when it finished, how long it took |
| `panel`, `command`, `line` | the app's `Name`, the command, and the line as typed (secrets hidden, each value clipped at 200 characters) |
| `kind` | `run`, or `gui` for a panel-only command |
| `origin` | who asked: `gui`, `terminal`, `exe` or `script` |
| `outcome` | `ok`, `failed`, `rejected` or `notDelivered` |
| `message` | the first line of the result, clipped |
| `version`, `processId` | the app's version (from its assembly) and the process that ran it |

**Secrets are never logged**: the value of any flag whose name ends in `api-key`, `password`, `passphrase`, `token` or
`secret` is written as `(hidden)`, both when the command is parsed and when a raw line is cleaned (`ArgumentLine.Redact`).

The log types: `IPanelActionLog` (one method, `Write`), `FilePanelActionLog` (the file above, with `Read` for the last
records), `MemoryActionLog` (tests), `CompositeActionLog` (several at once) and `NullActionLog`. `ActionLines.Format`
turns a record into the one line the panel's output pane shows:

```
04:00:13  git repo --path=C:\work\Alexander.GUI  -> ok  (26 ms) [exe]
```

A failure shows its message after the outcome, and a panel-only command ends with `[panel only]`.

### Reaching the panel's window

`IGuiChannel.SendAsync(GuiCommand, ct)` returns a `GuiDelivery(Delivered, Reply, Reason)`. A `GuiCommand` is the panel
name, the command, and its flags as a dictionary **without the dashes** (`path`, not `--path`). The exe alone has
`NoGuiChannel`, which always says "not delivered". The GUI host gives each loaded app a `DelegateGuiChannel` that finds
the open panel and calls its `OnGuiCommandAsync`.

## The package plumbing

Used by the GUI host (`Alexander.Gui\Gui.HotPackages.cs`); also useful from tests.

| Type | What it does |
|---|---|
| `PackageDiscovery.Find(panelsFolder)` | Lists the packages: every folder under `Panels` with a `Gui` and/or `Commands` folder holding a project. Skips `Tests`, `bin` and `obj`. Reads each Gui part's panel ids from `[Panel("id", ...)]` in its sources, so **the id has to be a string literal**. |
| `PackageLayout` | One package: its folder, its two projects, its panel ids, and the paths of the build outputs (`bin\Debug\net10.0` for commands, `bin\Debug\net10.0-desktop` for the Gui part). `IdOf(part)` gives `Git:gui` or `Git:commands`. |
| `PackageFingerprint.Of(folder, shared)` | A 12-character hash of a part's sources (`.cs .xaml .csproj .props .xml .json .resx`, not `bin`, `obj`, `.vs`, `.git`) and of the shared folders it builds against (the panel interface for a Gui part, this framework for a commands part). Changes only when a source really changes. |
| `PackageVersions` | Remembers what each part was loaded from. `Check` says `NotLoaded`, `Current` or `Outdated`; `Pending` names the parts that need a build; a generation counter says how many times a part was reloaded. |
| `PackageStamp` | `bin\gui.stamp` or `bin\commands.stamp` beside a build: the fingerprint it was built from (the host adds what it was built against). A matching stamp plus an existing output means the next start loads without building. |
| `DotnetBuilder` | Builds one project the way the GUI does: `dotnet build <project> -c Debug -f <tfm> -p:BuildProjectReferences=false -nologo -v:q`, and returns `BuildOutcome(Succeeded, Errors)` with at most 20 tidied error lines. |
| `PackageLoadContext` | A collectible load context for one part. Shares `Alexander.Gui.Abstractions`, `Alexander.Panels.Commands`, `Alexander.Contracts`, `Uno*`, `Microsoft.*`, `System.*` and anything already loaded by default; loads everything else from bytes so no file stays locked. An optional transform runs on the entry assembly (the GUI weaves its input hooks there). |
| `CommandAppLoader.Load(dll)` | Loads a commands dll into its own context and creates its `PanelCommandApp` (a non-abstract class with a public parameterless constructor). Returns `LoadedCommands(App, Context)`. Throws a clear message if there is no such class. Unloading is `Context.Unload()`. |
| `PanelLogTail` | Follows the log folder and raises `Appended` for each new record. Doesn't replay old lines, waits for a half-written line, notices a file that started over, and by default skips records from its own process (those arrive through `Logged`). |

## Rules for this library

- **Depend only on `Alexander.Contracts`.** No Uno and no `Alexander.Gui.Abstractions`: a package's exe has to run
  from a plain console.
- **Don't hand your own types to anything static.** `JsonSerializer.Serialize(myRecord)` caches the type's metadata for
  good and keeps the whole unloaded generation alive. Serialize a `Dictionary<string, string?>` or other framework
  types from code that runs in a package. (A test proves an unloaded generation is collected even after a `--json`
  run.)
- **A change here costs a GUI restart.** The GUI project references this library, and the packages build against the
  copy the GUI loaded. Until the GUI is rebuilt and restarted, a package says it can't build against a changed
  framework.
- **Keep `Docs\Commands.xml` in step** with the public types: each `<include ... name='X'>` needs a `<member name="X">`.

## Tests

`Panels\Tests\Alexander.Panels.Commands.Tests` (a console project, no test framework) covers parsing, dispatch and
logging, exit codes, secrets, the exe mode, the service-layer face, package discovery, stamps, the log tail, the builder,
loading command apps (own context, shared framework types, three generations side by side, an unloaded generation
collected) and the Git package itself. Run it with `Tools\Check-PanelPackages.ps1` from `Alexander.GUI`: it builds
copies in `%TEMP%` at idle priority and never touches the real `obj` or `bin` folders. Expect `123 passed, 0 failed` (the
number grows as checks are added).
