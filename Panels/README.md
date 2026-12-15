# Panel packages

A **panel package** is how a panel is built from now on: everything the panel *does* is a terminal command, and
everything it *shows* is a separate view that asks for those commands. A package is one folder here:

```
Panels\
  README.md                       this file
  Git\                            one package
    README.md                     its own notes
    Commands\                     the command package: an exe
      Alexander.Panel.Git.csproj    net10.0, references Alexander.Panels.Commands
      Program.cs                    one line: PanelCommandProgram.RunAsync(new GitCommands(), args)
      GitCommands.cs                the commands (a PanelCommandApp)
      GitRepo.cs                    the logic they use
      Docs\Git.xml                  XML descriptions of the classes
    Gui\                          the GUI package: what is shown inside Alexander
      Alexander.Panel.Git.Gui.csproj  net10.0-desktop, references Alexander.Gui.Abstractions
      GitPanel.cs                   the [Panel] logic (a PanelLogic)
      GitPanel.xaml                 the visuals; read from disk at run time, not compiled
      Docs\Git.Gui.xml
  Tests\                          the checks for the framework and the packages (not a package)
```

The two parts are **separate projects that build, load and reload separately**. They share no compile-time type: the
view calls `Host.Commands.RunAsync([...])` and reads back text or JSON. The framework they are built on is
`Alexander.Panels.Commands` (see its README); where packages sit among the other projects is in `LAYERS.md`.

## What the GUI does with a package

| You... | What happens |
|---|---|
| start the GUI | each package is found by its folder; each part whose sources changed since its last build is built, then loaded into its **own collectible load context**; a part with an up-to-date stamp loads without a build |
| save a `.cs`, `.csproj`, `.props`, `.xml` or `.resx` in a package | after 500 ms of quiet, that package's parts are checked (a fingerprint of their sources): a part that really changed is rebuilt and swapped; **only that package's panels reload** |
| save a `.xaml` in a package | that panel's visuals reload in 150 ms; nothing builds |
| break the build | the last good version keeps running; the panel's status line shows the compiler errors |
| change the panel interface or the framework | the packages can't build against it until the GUI is rebuilt and restarted (the panel says so); View > Panels > Rebuild and restart GUI |
| run a command (from the panel, an exe or a script) | one line is appended to `%AppData%\Alexander\panels\logs\<name>.jsonl`; the panel's **output pane** shows it |
| View > Panels > Rebuild panels | rebuilds the panels project and then every part of every package, whether or not it changed |

A package's panel wins over a panel of the same `[Panel]` id in `Alexander.Gui.Panels`, so a panel can move over without
a gap: build the package, check it, then delete the old one.

## Running a package from a terminal

Its exe is built by the GUI into `Panels\<Name>\Commands\bin\Debug\net10.0\`:

```powershell
.\Alexander.Panel.Git.exe                       # lists the commands
.\Alexander.Panel.Git.exe help repo             # one command's flags
.\Alexander.Panel.Git.exe repo --path=C:\work --json
```

Exit code 0 is ok, 1 failed, 2 rejected (a wrong call), 3 not delivered (a panel-only command with no panel window to
send it to). The result is also in the log, with who asked (`exe`, `gui`, `terminal`, `script`).

## Writing a new package

1. **Copy `Git`** to `Panels\<Name>` and rename: the folder, the two project files (`Alexander.Panel.<Name>.csproj`
   and `Alexander.Panel.<Name>.Gui.csproj`), their `RootNamespace` and `AssemblyName`, and the namespaces.
2. **Commands**: derive `PanelCommandApp`. `Name` is the log file's name and **should equal the `[Panel]` id of the
   package's main panel**: that is how a panel-only command finds the open window. Declare each command in `Define`
   with `Run` (the package does the work) or `Gui` (it only changes what the panel shows):

   ```csharp
   using Alexander.Panels.Commands;

   public sealed class NotesCommands : PanelCommandApp {
       public override string Name => "notes";
       public override string Description => "Reads the notes in a folder.";

       protected override void Define(PanelCommandBuilder commands) {
           commands
               .Run("list", "Lists the note files in a folder.", ListAsync,
                   PanelFlag.Value("--path", "Folder to read."),
                   PanelFlag.Switch("--json", "Print the answer as JSON."))
               .Gui("open", "Opens one note in the panel.", PanelFlag.Value("--name", "The note's file name."));
       }

       private static Task<PanelCommandResult> ListAsync(PanelCommandContext context, CancellationToken cancellationToken) {
           var folder = context.Value("--path", Directory.GetCurrentDirectory());

           if (!Directory.Exists(folder)) {
               return Task.FromResult(PanelCommandResult.Fail($"There is no folder {folder}."));
           }

           var names = Directory.EnumerateFiles(folder, "*.txt").Select(file => Path.GetFileName(file));
           return Task.FromResult(PanelCommandResult.Ok(string.Join(Environment.NewLine, names)));
       }
   }
   ```

3. **Gui**: a `PanelLogic` with a `[Panel("notes", "Notes", Xaml = "NotesPanel.xaml", Icon = ..., Group = ...)]`. Ask the
   commands, then draw the answer. Handle each `Gui` command in `OnGuiCommandAsync` and send anything else to the base,
   which throws "doesn't handle":

   ```csharp
   protected override void OnAttached() { Load(); }

   private async void Load() {
       var answer = Host.Commands is { } commands ? await commands.RunAsync(["list", "--json"]) : new PanelCommandOutput(1, "No commands.");
       Part<TextBlock>("Body").Text = answer.Text;
   }

   public override Task<string?> OnGuiCommandAsync(string command, IReadOnlyDictionary<string, string> arguments) {
       if (command != "open") {
           return base.OnGuiCommandAsync(command, arguments);
       }

       // flag names arrive without the dashes: arguments["name"]
       return Task.FromResult<string?>(null);
   }
   ```

4. **No inline comments.** Describe each class once in `Docs\<Name>.xml` and point to it:
   `/// <include file="Docs/Notes.xml" path="docs/member[@name='NotesCommands']/*" />`. A longer explanation goes in the
   package's `README.md`.
5. **Save.** Nothing is registered anywhere: the GUI finds the folder, builds both parts, and the panel appears in
   View > Panels. Read the panel's status line if it doesn't.
6. **Check it** with `Tools\Check-PanelPackages.ps1` (below). Add checks to `Tests\` for what the commands do.
7. **Write the package's `README.md`** (copy `Git\README.md`): what it is, its commands, what its panel shows.

## Moving a panel over from `Alexander.Gui.Panels`

Sixteen panels are still there (see the list below). Move them one at a time:

1. Sort what the panel does. Reading and writing files, computing, parsing, calling programs: **commands**. Drawing,
   focus, selection, scroll position, which tab is open: the **view**; anything the user (or a script) should be able
   to do to the view without a mouse becomes a `Gui` command.
2. Move the logic that needs no Uno types into the Commands project and give each action a command. Commands return
   text, or JSON for the view to read.
3. Rewrite the panel to call the commands and draw the results. Keep its `[Panel]` id so saved layouts still find it.
4. When it works, delete the old panel files. Strip the comments as you go, with the descriptions in `Docs\*.xml`.
5. Run `Tools\Check-PanelPackages.ps1`, save, and look at the panel and its output pane.

Know before you start:

- **The shared helpers are in the old project.** `PanelKit`, `TableView`, `ScrollArea`, `PanelKeys` and the rest of
  `Alexander.Gui.Panels\Shared` aren't visible to a package, which references only `Alexander.Gui.Abstractions`. A panel
  that needs them waits for a decision on where they live.
- **The Commands part has no host.** It can't call Core. Work that is a Core named call stays in the view
  (`Host.CallAsync`); that call is not in the action log yet.
- **A panel id must be a string literal** in `[Panel("id", ...)]`; the GUI finds ids by reading the sources.
- **Never hand a type of your own to a static cache** (a serializer, a shared value). Build JSON from a
  `Dictionary<string, string?>`. See the framework README.

## Checking

```powershell
.\Tools\Check-PanelPackages.ps1
```

Run from `Alexander.GUI`. It copies the framework, the panel interface, Contracts and `Panels\` to `%TEMP%`, builds every
package part and the tests at idle priority, runs the tests, and prints `N passed, M failed` (exit code 1 on any
failure). It writes nothing in the real tree, so it is safe while the GUI runs. **Never `dotnet build` a package project
yourself while the GUI is running**: the GUI rebuilds the same `obj\` on every save and the loser fails with CS2012.

## Packages today

| Package | Panel id | Commands | What the panel shows |
|---|---|---|---|
| `Git` | `git` | `repo`, `show` (panel-only) | which repository the picked folder is in |

Still in `Alexander.Gui.Panels` (not packages yet): `command` (command window), `database`, `editor` (Text editor),
`files`, `folders` (Storage), `hardware.audio.playback`, `hardware.audio.recording`, `projects`, `relay`, `security`,
`services`, `user`, `users`, `permissions`, `worker`, `workers`.

## Not done

- The other panels (above).
- A route for a program **outside** the GUI to send a panel-only command to a running window (a Core `/panel` command
  and a Link endpoint). Until then such a command run from the exe alone ends as "not delivered".
- A place for the helpers every panel uses (see above).
