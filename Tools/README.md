# Tools

PowerShell helpers for working on Alexander. None of them is part of the build. Run them from the `Alexander.GUI` folder, as
`.\Tools\<name>.ps1`.

| Script | What it is for |
|---|---|
| `Check-Panels.ps1` | do the hot projects (the panels and the tab bar) compile? Copies them to a scratch folder and builds the copies |
| `Check-PanelPackages.ps1` | do the panel packages build, and do their tests pass? Same idea, plus runs the tests |
| `Phone.ps1` | the PC side of the phone app: status, enable and disable, pairing codes, API keys for scripts, push notifications |
| `Relay.ps1` | the PC side of the cloud relay: status, pairing code, widget code, enable or disable, revoke a key, the agent's log |
| `Sync-RunningBranch.ps1` | snapshots both repositories to the `running_Alexander` branch and pushes it |
| `Test-PanelClick.ps1` | clicks a row in the running GUI's Storage tree with the real mouse and checks what the panel did |

## Why the check scripts copy

The running GUI rebuilds `Alexander.Gui.Panels`, `Alexander.Gui.Chrome` and every panel package into their own `obj\` folders
on every save. A second build of the same project there, even with another output folder, fights it for the same file; whichever
is second fails with CS2012 and the panel shows "Panel logic failed to build". So these scripts copy the sources (never `obj`
or `bin`) to a scratch folder laid out like the real one, build the copies at idle priority with no build server left behind,
and report. Nothing in the real tree is written, and what the GUI loads is still the saved files.

```powershell
.\Tools\Check-Panels.ps1            # prints the errors and the warning count; exit code 1 on an error
.\Tools\Check-PanelPackages.ps1     # builds the packages, then runs the tests; exit code 1 on any failure
```

## Phone and relay scripts

They never talk to the network themselves. They write a line to a request file in `%AppData%\Alexander\Gui` and read the
answer from a status file; the running GUI (its phone gateway, or the relay agent inside it) does the work. Keys and codes
are put on the clipboard rather than printed unless you ask (`-Show`, `-Print`).

```powershell
.\Tools\Phone.ps1 status
.\Tools\Relay.ps1 status
```

## Sync-RunningBranch

A watcher that keeps the branch `running_Alexander` equal to the files of the running Alexander. It builds each snapshot with a
temporary index and git plumbing, so it never touches what you have checked out: no branch switch, no staging, no change to any
file. It leaves out local state, anything a `.gitignore` ignores, large files, and any file with key-shaped text in it (named
in its log, never pushed). **Both repositories are public, so what it pushes is public.**

```powershell
.\Tools\Sync-RunningBranch.ps1 -Status      # is it running, and how the last snapshots went
.\Tools\Sync-RunningBranch.ps1 -Stop        # stop a running watcher
.\Tools\Sync-RunningBranch.ps1 -Once -NoPush
```

Commit on `main` only; the branch is the watcher's.

## Test-PanelClick

This **takes over the mouse** for about two seconds: it brings Alexander to the front, clicks, and puts the cursor back. Don't
touch the mouse while it runs. Use `-DryRun` first to see what it would click.
