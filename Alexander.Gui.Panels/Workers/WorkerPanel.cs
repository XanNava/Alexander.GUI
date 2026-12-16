using System.Text;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Workers;

// Worker - logic. Shows the .wrk picked in the Workers list (it arrives
// through the shared values, WorkerKeys.Selected) as commands built from
// blocks, saves edits back to the file as you go, and runs them.
//
//   + in the menu bar     a new command at the end
//   + after a command     a new block (part) of that command
//   Run / ▶               every command in order / just that one
//
// The output is also posted (WorkerKeys.Output/ExitCode/Status) for any
// other panel to read, and survives this panel reloading.
[Panel("worker", "Worker", Xaml = "Workers/WorkerPanel.xaml", IsTool = false, Icon = 0xE768, Group = PanelGroup.Automation)]
public sealed partial class WorkerPanel : PanelLogic {

	private readonly StringBuilder output = new();
	private readonly StringBuilder logChunk = new();   // lines not yet sent to the output log

	private readonly StringBuilder runText = new();

	private int activeIndex = -1;
	private readonly List<(Border Entry, Button Run, Brush? Border, Brush? Background, WorkerCommand Command)> entries = [];

	// Each AI step's Permissions button (its response section), repainted
	// when the worker's change.
	private readonly List<(Button Button, WorkerCommand Command)> cardPermissions = [];

	// Each AI step's gear and the line of settings it shows (AiStepSettingsLine - the command window's
	// prompt row has the same one); the steps whose line is showing, for this session.
	private readonly List<(AiStepSettingsLine Line, Button Gear, WorkerCommand Command)> cardSettings = [];
	private readonly HashSet<WorkerCommand> settingsOpen = new(ReferenceEqualityComparer.Instance);

	// Commands whose last output you folded away (▸), for this session.
	private readonly HashSet<WorkerCommand> folded = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<string, string> activity = new(StringComparer.OrdinalIgnoreCase);

	internal static readonly string[] SpinnerFrames = ["◐", "◓", "◑", "◒"];

	// Commands whose answered questions are shown (the toggle), this session.
	private readonly HashSet<WorkerCommand> showAnswered = new(ReferenceEqualityComparer.Instance);

	// Commands whose earlier turns are folded away (this session).
	private readonly HashSet<WorkerCommand> foldedThreads = new(ReferenceEqualityComparer.Instance);

	// Steps whose To do list is folded, this session.
	private readonly HashSet<WorkerCommand> foldedTodos = new(ReferenceEqualityComparer.Instance);

	// Steps whose file log is folded, this session.
	private readonly HashSet<WorkerCommand> foldedFiles = new(ReferenceEqualityComparer.Instance);

	private const int MaxOutput = 200_000;
	private const int MaxShownOutput = 30_000;
	private const int MaxCardOutput = 8_000;
	private const int MaxLog = 300_000;   // the Workers list's output log

	// The run going now: which worker, and what it has printed so far (so
	// its Output still shows if you look at another worker and come back).
	private string? runningPath;

	private bool outputRevealed;   // the output pane was shown for a run (once per load, so hiding it sticks)
	private string? path;
	private WorkerFile? worker;
	private CancellationTokenSource? running;
	private DispatcherQueueTimer? saveTimer;
	private bool outputQueued;
	private bool loading;

	// While running: the runner (Stop command, turning a worker off), the
	// command now running (its entry shows ■), and what every worker in the
	// run is doing (WorkerKeys.Activity), with a spinner to show it's alive.
	private WorkerRunner? activeRunner;

	private DispatcherQueueTimer? spinner;
	private int frame;

	// The run going now is the whole worker (it can Exit and Resume), not one ▶ command.
	private bool runningWhole;
	private WorkerColors? colors;

	protected override void OnAttached() {
		saveTimer = View.DispatcherQueue.CreateTimer();
		saveTimer.Interval = TimeSpan.FromMilliseconds(500);
		saveTimer.IsRepeating = false;
		saveTimer.Tick += (_, _) => Save();

		Part<Button>("AddCommand").Click += (_, _) => {
			if (worker is null) {
				return;
			}

			worker.Commands.Add(new WorkerCommand());
			Changed(render: true);
		};

		// + after the last command: the same, then down to the new one.
		if (OptionalPart<Button>("AddCommandEnd") is { } addAtEnd) {
			addAtEnd.Click += (_, _) => {
				if (worker is null) {
					return;
				}

				worker.Commands.Add(new WorkerCommand());
				Changed(render: true);

				if (OptionalPart<ScrollViewer>("CommandsScroll") is { } commandsScroll) {
					commandsScroll.UpdateLayout();
					commandsScroll.ChangeView(null, commandsScroll.ScrollableHeight, null, disableAnimation: true);
				}
			};
		}

		// Run / Resume (paused) / Stop all (running). Failures are reported in
		// the output; nothing to wait for here.
		Part<Button>("Run").Click += (_, _) => {
			if (worker is not null) {
				var resume = running is null && worker.IsPaused;
				_ = RunAsync(worker.Commands.ToList(), $"{(resume ? "Resume" : "Run")} {FileStem(worker.Name)}", resume: resume);
			}
		};

		// Exit: stop at this command and remember it (paused).
		if (OptionalPart<Button>("ExitRun") is { } exitRun) {
			exitRun.Click += (_, _) => activeRunner?.Exit();
		}

		// ↺: forget the paused place, run from the first command.
		if (OptionalPart<Button>("RunFromTop") is { } fromTop) {
			fromTop.Click += (_, _) => {
				if (worker is not null && running is null) {
					_ = RunAsync(worker.Commands.ToList(), $"Run {FileStem(worker.Name)} from the top");
				}
			};
		}

		// The header's colour by state, from theme.json - repainted when it's saved.
		colors = new WorkerColors(View.DispatcherQueue);
		colors.Changed += ShowRunState;
		Host.ThemeChanged += ShowRunState;   // the idle header is the theme's surface colour

		spinner = View.DispatcherQueue.CreateTimer();
		spinner.Interval = TimeSpan.FromMilliseconds(150);
		spinner.Tick += (_, _) => {
			frame = (frame + 1) % SpinnerFrames.Length;
			ShowActivity();
			ShowLastOutputAt(activeIndex, running: true);
		};

		// Results saved to a .wrk (by any run) reach the one on screen. The
		// runner can save from any thread; the controls are this one's.
		WorkerFile.ResultSaved += OnResultSavedAnyThread;

		// Optional parts, so older visuals without them still load.
		if (OptionalPart<Button>("StopCommand") is { } stopCommand) {
			stopCommand.Click += (_, _) => {
				if (activeRunner?.StopCommand() != true) {
					Append("    (nothing to stop right now)");
				}
			};
		}

		// The worker's versions (the header): pick one, New, Fork - the whole
		// tree of sub-workers moves with it (WorkerVersions).
		if (OptionalPart<Button>("WorkerVersion") is { } versionButton) {
			versionButton.Click += (_, _) => ShowWorkerVersions(versionButton);
		}

		if (OptionalPart<Button>("NewWorkerVersion") is { } newVersion) {
			newVersion.Click += (_, _) => ChangeVersion(file => $"Started v{WorkerVersions.New(file)}: a fresh version of the worker and its sub-workers.");
		}

		if (OptionalPart<Button>("ForkWorkerVersion") is { } forkVersion) {
			forkVersion.Click += (_, _) => ChangeVersion(file => $"Forked into v{WorkerVersions.Fork(file)}: a copy of this version, sub-workers too.");
		}

		// Permissions (the header): a drop-down with a switch for each thing
		// this worker's AI steps may do to existing files (PermissionsMenu).
		// Steps with their own (their card's menu) keep theirs. Read fresh by
		// each AI step, so a change counts from the next one.
		if (OptionalPart<Button>("UnsafeMode") is { } unsafeButton) {
			PermissionsMenu.Attach(unsafeButton,
				() => {
					var current = worker?.EffectivePermissions ?? AiPermissions.Default();
					return (current, current);
				},
				permissions => {
					if (path is null || worker is null || permissions is null) {
						return;
					}

					worker.SetPermissions(permissions);
					WorkerFile.UpdateState(path, file => file.SetPermissions(permissions));
					Append($"    Permissions for {FileStem(Path.GetFileName(path))}: {permissions.Names()}.");
					ShowEnabled();
				});
		}

		// Users (the header): who this worker - and its sub-workers - is shown to on the web app (WorkerUsers).
		if (OptionalPart<Button>("WorkerUsers") is { } usersButton) {
			usersButton.Click += (_, _) => {
				if (path is not null && worker is not null) {
					WorkerUsers.EditAsync(View.XamlRoot, path, text => Append($"    {text}")).Forget(Host, "Worker users");
				}
			};
		}

		if (OptionalPart<Button>("Enabled") is { } eye) {
			eye.Click += (_, _) => {
				if (path is not null && worker is not null) {
					Toggle(path, !worker.Disabled);
				}
			};
		}

		// The output pane is every panel's (its output button in the tab bar shows it; it has Copy and Clear).
		// Clear notes the time: Output then shows runs after it. The worker's log keeps everything (History).
		Host.Output.Cleared += () => {
			if (worker is not null) {
				worker.OutputClearedAt = DateTimeOffset.Now;
				Changed(render: false);
			}

			output.Clear();
		};

		// History: every run of this worker, its whole life - to read or copy.
		Host.Output.AddButton("History", "Every run of this worker, its whole life, to read or copy", () => {
			if (path is not null && worker is not null) {
				var runs = WorkerLog.Read(path).Where(entry => entry.Type == WorkerLogEntry.RunType).ToList();
				WorkerHistory.ShowAsync(View.XamlRoot, $"History: {FileStem(worker.Name)}", runs).ContinueWith(_ => { }, TaskScheduler.Default);
			}
		});

		var name = Part<TextBox>("WorkerName");
		TextArea.Apply(name, Host);

		if (OptionalPart<ScrollViewer>("CommandsScroll") is { } commandList) {
			ScrollArea.Apply(commandList, Host);
		}

		name.TextChanged += (_, _) => {
			if (!loading && worker is not null) {
				worker.Name = name.Text;
				Changed(render: false);
			}
		};

		// The file follows the name once you're done typing it.
		name.LostFocus += (_, _) => RenameFile();

		Host.Shared.Posted += key => {
			if (key == WorkerKeys.Selected) {
				Open(Host.Shared.Read<string>(WorkerKeys.Selected));
			} else if (key == WorkerKeys.Toggled && Host.Shared.Read<string>(WorkerKeys.Toggled) is { } toggled) {
				OnToggled(toggled);
			} else if (key == WorkerKeys.RunRequest) {
				HandleRunRequest();
			}
		};


		// Right-click the worker (its header, its commands' empty space - not a box you can type in, which keeps its own menu):
		// Copy worker, as in the Workers list and the terminal.
		View.AddHandler(UIElement.RightTappedEvent, new Microsoft.UI.Xaml.Input.RightTappedEventHandler((_, e) => {
			if (path is null || worker is null || InTextBox(e.OriginalSource as DependencyObject)) {
				return;
			}

			var shown = path;
			var menu = new MenuFlyout();
			var copy = new MenuFlyoutItem { Text = WorkerClipboard.Label(shown) };
			ToolTipService.SetToolTip(copy, "Copies this worker: paste it in a Workers list (a clone) or in a project's Workers tab (the worker itself, by its file).");
			copy.Click += (_, _) => WorkerClipboard.Copy(Host, shown);
			menu.Items.Add(copy);
			menu.ShowAt(View, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(View) });
			e.Handled = true;
		}), handledEventsToo: false);

		// Another command window became active: if the worker shown isn't in
		// its folder, clear it at once - the Workers list then says which
		// one to show here.
		activeFolder = Host.ActiveFolder;
		Host.Changed += () => {
			var active = Host.ActiveFolder;

			if (string.Equals(active, activeFolder, StringComparison.OrdinalIgnoreCase)) {
				return;
			}

			activeFolder = active;

			if (path is not null && !InActiveFolder(path)) {
				Open(null);
			}

			// The Workers list sets the pick when it hears of the change; read
			// it straight away rather than wait for its notice to come round.
			View.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, () => {
				if (!disposedPanel && Host.Shared.Read<string>(WorkerKeys.Selected) is { } pick && InActiveFolder(pick)) {
					Open(pick);
				}
			});
		};

		// Output comes from the open worker's log (Open), so a reload loses nothing.
		Open(Host.Shared.Read<string>(WorkerKeys.Selected));

		// A run asked for while this window was being made.
		HandleRunRequest();
	}

	// Whether this element is in a box you type in (or is one).
	private static bool InTextBox(DependencyObject? at) {
		for (; at is not null; at = VisualTreeHelper.GetParent(at)) {
			if (at is TextBox or RichEditBox or PasswordBox) {
				return true;
			}
		}

		return false;
	}

	// The terminal's ▶ on a worker's prompt row: run that worker, if it's the one shown.
	private void HandleRunRequest() {
		if (Host.Shared.Read<string>(WorkerKeys.RunRequest) is not { Length: > 0 } request) {
			return;
		}

		Host.Shared.Post(WorkerKeys.RunRequest, "");
		var split = request.LastIndexOf('|');

		if (split < 0 || !long.TryParse(request[(split + 1)..], out var ticks)
			|| DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc) > TimeSpan.FromSeconds(15)) {

			return;
		}

		if (worker is null || path is null || !string.Equals(path, request[..split], StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		if (running is not null) {
			Host.Report($"{FileStem(worker.Name)} is already running.", isError: true);
			return;
		}

		_ = RunAsync(worker.Commands.ToList(), $"Run {FileStem(worker.Name)}", resume: false);
	}

	public override void Dispose() {
		disposedPanel = true;
		// Reloading mid-edit: nothing typed is lost. Mid-run: the run stops.
		if (saveTimer?.IsRunning == true) {
			saveTimer.Stop();
			Save();
		}

		running?.Cancel();
		spinner?.Stop();
		WorkerFile.ResultSaved -= OnResultSavedAnyThread;
		fileWatcher?.Dispose();
		colors?.Dispose();
		Host.Shared.Post(WorkerKeys.Activity, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
		base.Dispose();
	}

	// --- on / off (the eye) -------------------------------------------------------

	private void Toggle(string target, bool disabled) {
		WorkerEye.Toggle(Host, target, disabled);
	}

	// A worker was turned on or off somewhere: the open one follows the file
	// (so autosave keeps the flag), and one that's running now stops.
	private void OnToggled(string target) {
		var disabled = WorkerFile.IsDisabled(target);

		if (worker is not null && path is not null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) {
			worker.Disabled = disabled;
			ShowEnabled();
		}

		if (disabled && activeRunner?.StopWorker(target) == true) {
			Append($"--- {Path.GetFileNameWithoutExtension(target)} was turned off: stopping it ---");
		}
	}

	// Run's label, Exit and ↺, and the header's colour, by state: playing
	// (running), paused (Exit, waiting to Resume), error (its last run
	// failed) or normal.
	private void ShowRunState() {
		var paused = worker?.IsPaused == true;
		var run = Part<Button>("Run");

		run.Content = running is not null ? "Stop all" : paused ? "▶ Resume" : "Run";
		ToolTipService.SetToolTip(run,
			running is not null ? "Stop the whole run (Exit instead keeps the place)"
			: worker?.Disabled == true ? "This worker is turned off - turn it on with the eye to run it"
			: paused ? $"Carry on from command {worker!.ResumeAt + 1}{(worker.ResumeWorker is { } inside ? $" (in {Path.GetFileNameWithoutExtension(inside)})" : "")}"
			: "Run every command, in order");

		if (OptionalPart<Button>("ExitRun") is { } exitRun) {
			exitRun.Visibility = running is not null && runningWhole ? Visibility.Visible : Visibility.Collapsed;
		}

		if (OptionalPart<Button>("RunFromTop") is { } fromTop) {
			fromTop.Visibility = running is null && paused ? Visibility.Visible : Visibility.Collapsed;
		}

		// The cards show the state too (where it's at or stopped, what ran).
		ShowActiveCommand();

		if (colors is null || OptionalPart<Border>("Header") is not { } header) {
			return;
		}

		var look = running is not null ? WorkerLook.Playing
			: paused ? WorkerLook.Paused
			: worker?.Failed == true ? WorkerLook.Error
			: WorkerLook.Normal;

		// Idle: the panel's own surface colour (what the output area used to be); the other states keep theirs.
		var plain = look == WorkerLook.Normal;
		header.Background = plain ? Host.Theme.Surface : colors.Background(look);

		// The name box and buttons follow the strip: light-theme controls on a
		// light colour, dark ones on a dark colour - else on white they're
		// white-on-white until focused.
		header.RequestedTheme = plain ? Host.Theme.ElementTheme : colors.IsLight(look) ? ElementTheme.Light : ElementTheme.Dark;
		var text = plain ? Host.Theme.Text : colors.Text(look);

		foreach (var name in new[] { "WorkerPath", "Activity" }) {
			if (OptionalPart<TextBlock>(name) is { } block) {
				block.Foreground = text;
			}
		}

		// Paused and not running: say where it'll carry on.
		if (running is null && OptionalPart<TextBlock>("Activity") is { } activityText) {
			activityText.Text = paused
				? $"⏸ Paused at command {worker!.ResumeAt + 1}{(worker.ResumeWorker is { } within ? $" (in {Path.GetFileNameWithoutExtension(within)})" : "")} - Resume carries on from there, ↺ starts over"
				: "";
			activityText.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
		}
	}

	// A run of the shown worker that this window isn't running: one started
	// before the panels were reloaded (the file says it's going).
	// A mark left behind (the file saved over after its run ended - its log
	// has a run that ended since the mark) doesn't count.
	private bool RunningElsewhere => running is null && worker?.RunIsGoing == true && path is not null
		&& !(WorkerLog.LastRunEnded(path) is { } ended && ended >= worker.RunningSince!.Value);

	private void ShowEnabled() {
		var off = worker?.Disabled == true;
		var run = Part<Button>("Run");
		run.IsEnabled = worker is not null && (!off || running is not null);
		ShowRunState();

		if (RunningElsewhere) {
			run.Content = "Running…";
			run.IsEnabled = false;
			ToolTipService.SetToolTip(run, $"A run of this worker is going (since {worker!.RunningSince!.Value.LocalDateTime:HH:mm:ss}; started before this window was loaded again) - its answer shows here when it's done");
		}

		if (OptionalPart<Button>("UnsafeMode") is { } unsafeButton) {
			unsafeButton.IsEnabled = worker is not null;
			PermissionsMenu.Paint(unsafeButton, worker?.EffectivePermissions ?? AiPermissions.Default());
		}

		// Users: the count on the button, so a shared worker can be told from one that isn't.
		if (OptionalPart<Button>("WorkerUsers") is { } usersButton) {
			usersButton.IsEnabled = worker is not null;
			usersButton.Content = worker?.Users is { Count: > 0 } listed ? $"Users ({listed.Count})" : "Users";
		}

		// The version buttons: not while it runs (the steps would move under it).
		var canVersion = worker is not null && running is null;

		if (OptionalPart<Button>("WorkerVersion") is { } versionButton) {
			versionButton.Content = worker is null ? "v1 ▾" : $"v{WorkerVersions.Current(worker)} ▾";
			versionButton.IsEnabled = canVersion;
		}

		foreach (var name in (string[])["NewWorkerVersion", "ForkWorkerVersion"]) {
			if (OptionalPart<Button>(name) is { } button) {
				button.IsEnabled = canVersion;
			}
		}

		// Steps that follow the worker's permissions show them too.
		foreach (var (button, command) in cardPermissions) {
			PermissionsMenu.Paint(button, command.Permissions ?? worker?.EffectivePermissions ?? AiPermissions.Default(), follows: command.Permissions is null);
		}

		// The gear lines too: "worker's (on)" follows the worker's permissions.
		foreach (var (line, gear, command) in cardSettings) {
			line.Refresh();
			AiStepSettingsLine.PaintGear(gear, command.Settings, settingsOpen.Contains(command));
		}

		if (OptionalPart<Button>("Enabled") is { } eye) {
			eye.IsEnabled = worker is not null;
			eye.Content = off ? WorkerEye.OffGlyph : WorkerEye.OnGlyph;
			eye.Opacity = off ? 0.55 : 1;
			ToolTipService.SetToolTip(eye, off
				? "Turned off: it won't run, not even from another worker. Click to turn it on."
				: "On. Click to turn it off: it won't run, and stops if it's running.");
		}
	}

	// --- attached files (📎) ----------------------------------------------------------

	// The Windows Open dialog (several files at once), starting in the worker's folder.
	private async Task<List<string>?> PickAttachmentsAsync() {
		try {
			var picked = await FilePicker.PickFilesAsync("Attach files", path is null ? null : Path.GetDirectoryName(path));

			if (picked is null) {
				Host.Report("There's no file dialog here - drop files on the box or the card instead.", isError: true);
			}

			return picked;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			Host.Report($"Couldn't open the file dialog: {exception.Message} - drop files on the box or the card instead.", isError: true);
			return null;
		}
	}

	// The list with the new files added (each once), or null when it's empty.
	private static List<string>? Merge(List<string>? had, IEnumerable<string> added) {
		var all = (had ?? []).Concat(added).Where(file => !string.IsNullOrWhiteSpace(file)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		return all.Count > 0 ? all : null;
	}

	// One chip per file: its name (the full path as its tip), ✕ takes it off.
	private void ShowAttachments(StackPanel panel, List<string>? files, Action<List<string>?> set) {
		panel.Children.Clear();
		panel.Visibility = files is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;

		foreach (var file in files ?? []) {
			var chip = new Button {
				Content = $"📎 {Path.GetFileName(file)}  ✕",
				FontSize = 11,
				Height = 24,
				MinHeight = 0,
				Padding = new Thickness(6, 0, 6, 0)
			};

			ToolTipService.SetToolTip(chip, $"{file}{(File.Exists(file) ? "" : " (not found)")} - click to take it off");
			var gone = file;

			chip.Click += (_, _) => {
				var left = (files ?? []).Where(other => !string.Equals(other, gone, StringComparison.OrdinalIgnoreCase)).ToList();
				var now = left.Count > 0 ? left : null;
				set(now);
				ShowAttachments(panel, now, set);
			};

			panel.Children.Add(chip);
		}
	}

	// Files dragged from Explorer (or Files) onto an element: attached.
	private static void AcceptDroppedFiles(UIElement target, Action<IEnumerable<string>> attach, Func<bool> accepts, string caption) {
		target.AllowDrop = true;

		target.DragOver += (_, e) => {
			if (accepts() && e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) {
				e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
				e.DragUIOverride.Caption = caption;
				e.Handled = true;
			}
		};

		target.Drop += async (_, e) => {
			if (!accepts() || !e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) {
				return;
			}

			e.Handled = true;
			var items = await e.DataView.GetStorageItemsAsync();
			var files = items.Select(item => item.Path).Where(File.Exists).ToList();

			if (files.Count > 0) {
				attach(files);
			}
		};
	}

	// --- the worker's versions (WorkerVersions) -----------------------------------

	// Every version: when it began, how (new / fork of vN), steps that have
	// answers; the current one ticked. Picking one switches the worker and its
	// sub-workers to it.
	private void ShowWorkerVersions(FrameworkElement anchor) {
		if (worker is null || path is null) {
			return;
		}

		var menu = new MenuFlyout();
		var current = WorkerVersions.Current(worker);

		foreach (var version in WorkerVersions.List(worker).Reverse()) {
			var answered = version.Steps.Count(step => step.Thread is not null && step.LastOutput is { Length: > 0 });
			var item = new ToggleMenuFlyoutItem {
				Text = $"v{version.Number}  {version.Created.LocalDateTime:yyyy-MM-dd HH:mm}{(version.From is { } from ? "  · " + from : "")}" +
					(version.Steps.Count > 0 ? $"  · {answered} answered" : "") +
					(version.Subs is { Count: > 0 } subs ? $"  · {subs.Count} sub-worker{(subs.Count == 1 ? "" : "s")}" : ""),
				IsChecked = version.Number == current
			};

			var number = version.Number;
			item.Click += (_, _) => {
				if (number != current) {
					ChangeVersion(file => WorkerVersions.Switch(file, number) ? $"Switched to v{number} - its sub-workers too." : $"There's no v{number}.");
				}
			};

			menu.Items.Add(item);
		}

		menu.Items.Add(new MenuFlyoutSeparator());

		var help = new MenuFlyoutItem { Text = "New: a fresh version · Fork: a copy of this one", IsEnabled = false };
		menu.Items.Add(help);
		menu.ShowAt(anchor);
	}

	// Runs a version change on the file (and its sub-workers'), then shows
	// the worker afresh. What's typed is saved first, so it goes with this version.
	private void ChangeVersion(Func<string, string> change) {
		if (path is not { } file || worker is null || running is not null) {
			return;
		}

		if (saveTimer?.IsRunning == true) {
			saveTimer.Stop();
			Save();
		}

		string said;

		try {
			said = change(file);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			Host.Report($"Couldn't change the version: {exception.Message}", isError: true);
			return;
		}

		worker = null;
		Open(file);
		Host.Report(said, isError: false);
	}

	// --- the file ------------------------------------------------------------

	private void Open(string? selected) {
		if (selected is not null && worker is not null && string.Equals(selected, path, StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		if (saveTimer?.IsRunning == true) {
			saveTimer.Stop();
			Save();
		}

		path = selected;
		worker = null;

		if (selected is not null) {
			try {
				worker = WorkerFile.Load(selected);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
				Host.Report($"Couldn't open {Path.GetFileName(selected)}: {exception.Message}", isError: true);
			}
		}

		loading = true;
		Part<TextBox>("WorkerName").Text = worker?.Name ?? "";
		loading = false;

		WatchFile();
		ShowPath();
		Part<TextBox>("WorkerName").IsEnabled = worker is not null;
		Part<Button>("AddCommand").IsEnabled = worker is not null;

		if (OptionalPart<Button>("AddCommandEnd") is { } addAtEnd) {
			addAtEnd.Visibility = worker is not null ? Visibility.Visible : Visibility.Collapsed;
		}

		ShowEnabled();

		// The old worker's cards and output go at once (cards first, so no
		// layout is spent on them); this one's log is read once the first
		// card is up (a long log takes a moment).
		Render(chunked: true);
		output.Clear();
		ShowOutput();

		var opened = path;
		View.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => {
			if (!disposedPanel && string.Equals(opened, path, StringComparison.OrdinalIgnoreCase)) {
				LoadOutput();
			}
		});
	}

	// The open worker's runs since its last Clear, from its log - plus the
	// run going now, if it's this one.
	private void LoadOutput() {
		output.Clear();

		if (path is not null && worker is not null) {
			var runs = WorkerLog.Read(path, worker.OutputClearedAt).Where(entry => entry.Type == WorkerLogEntry.RunType);
			output.Append(WorkerHistory.Text(runs));

			if (output.Length > 0) {
				output.AppendLine().AppendLine();
			}

			if (running is not null && SamePath(runningPath, path)) {
				output.Append(runText);
			}

			if (output.Length > MaxOutput) {
				output.Remove(0, output.Length - MaxOutput);
			}
		}

		ShowOutput();
	}

	private static bool SamePath(string? a, string? b) {
		return a is not null && b is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
	}

	// render: the list's shape changed (not just text in it).
	private void Changed(bool render) {
		if (render) {
			Render();
		}

		saveTimer?.Stop();
		saveTimer?.Start();
	}

	private void Save() {
		if (worker is null || path is null) {
			return;
		}

		try {
			// A run saves its results to the file itself (a run this window
			// didn't start - from before a panels reload - too). This copy may
			// not have them yet: what the file has that's newer is kept, not
			// written over with older state.
			if (running is null) {
				KeepNewerRunState();
			}

			worker.Save(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't save {Path.GetFileName(path)}: {exception.Message}", isError: true);
		}
	}

	// The file's run state, where it's newer than this copy's: the worker's
	// (running mark, last result, pause, versions, TL;DRs) and each step's
	// results (output, conversation, questions, TODOs, files) when the file's
	// step ran later. Edits made here (the steps' text, a reply being typed)
	// stay this copy's.
	private void KeepNewerRunState() {
		if (worker is null || path is null || !File.Exists(path)) {
			return;
		}

		WorkerFile disk;

		try {
			disk = WorkerFile.Load(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return;
		}

		if (disk.LastResultAt is { } ended && (worker.LastResultAt is null || ended > worker.LastResultAt)) {
			(worker.LastResult, worker.LastResultAt, worker.ResumeAt, worker.ResumeWorker, worker.ResumeVariables) =
				(disk.LastResult, disk.LastResultAt, disk.ResumeAt, disk.ResumeWorker, disk.ResumeVariables);
		}

		(worker.RunningSince, worker.RunningProcess) = (disk.RunningSince, disk.RunningProcess);
		(worker.Version, worker.Versions, worker.Tldrs) = (disk.Version, disk.Versions, disk.Tldrs);

		for (var index = 0; index < Math.Min(disk.Commands.Count, worker.Commands.Count); index++) {
			var (mine, theirs) = (worker.Commands[index], disk.Commands[index]);

			if (mine.Render() != theirs.Render() || theirs.LastRun is not { } ran || mine.LastRun is { } had && had >= ran) {
				continue;
			}

			(mine.LastOutput, mine.LastExitCode, mine.LastRun, mine.Questions, mine.Todos) = (theirs.LastOutput, theirs.LastExitCode, theirs.LastRun, theirs.Questions, theirs.Todos);
			mine.Downloads = theirs.Downloads;
			(mine.Thread, mine.PastThreads, mine.ThreadNumber, mine.ThreadStarted, mine.Files) = (theirs.Thread, theirs.PastThreads, theirs.ThreadNumber, theirs.ThreadStarted, theirs.Files);

			// A reply the run sent: gone from the file - gone here too, unless a new one's been typed.
			if (theirs.PendingReply is null && mine.PendingReply is { } typed
				&& theirs.Thread?.LastOrDefault(turn => turn.Role == ThreadEntry.You) is { } sent
				&& sent.Text.Trim().StartsWith(typed.Trim(), StringComparison.Ordinal)) {

				mine.PendingReply = null;
				mine.PendingAttachments = null;
			}
		}
	}

	// The file name for a worker's name: a file name can't hold line breaks,
	// so its lines (and any run of spaces or tabs) become single spaces; it's
	// cut to MaxFileStem characters, and can't end in a space or dot. The
	// name itself, line breaks and all, is kept in the file.
	private const int MaxFileStem = 150;

	private static string FileStem(string name) {
		var flat = System.Text.RegularExpressions.Regex.Replace(name, @"\s+", " ").Trim();
		return (flat.Length <= MaxFileStem ? flat : flat[..MaxFileStem]).TrimEnd(' ', '.');
	}

	// The path line under the name; a sub-worker also says whose.
	private void ShowPath() {
		Part<TextBlock>("WorkerPath").Text = worker is null ? ""
			: worker.Parent is { } parent ? $"{path}   ·   sub-worker of {Path.GetFileNameWithoutExtension(parent)}"
			: path!;
	}

	private void RenameFile() {
		if (worker is null || path is null) {
			return;
		}

		var name = FileStem(worker.Name);

		if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) {
			Host.Report("The name is also the file name, so it can't be empty or use \\ / : * ? \" < > |.", isError: true);
			return;
		}

		var renamed = Path.Combine(Path.GetDirectoryName(path)!, name + WorkerFile.Extension);

		if (string.Equals(renamed, path, StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		if (File.Exists(renamed)) {
			Host.Report($"There's already a {Path.GetFileName(renamed)} here; the file keeps its old name.", isError: true);
			return;
		}

		try {
			saveTimer?.Stop();
			Save();
			File.Move(path, renamed);
			WorkerLog.Rename(path, renamed);
			WorkerFile.LinksRenamed(path, renamed);
			path = renamed;
			WatchFile();
			ShowPath();
			Host.Shared.Post(WorkerKeys.Selected, renamed);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't rename the file: {exception.Message}", isError: true);
		}
	}
}
