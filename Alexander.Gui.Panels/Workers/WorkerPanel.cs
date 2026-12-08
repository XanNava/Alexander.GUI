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
public sealed class WorkerPanel : PanelLogic {
	private const int MaxOutput = 200_000;
	private const int MaxShownOutput = 30_000;
	private const int MaxCardOutput = 8_000;
	private const int MaxLog = 300_000;   // the Workers list's output log

	private readonly StringBuilder output = new();
	private readonly StringBuilder logChunk = new();   // lines not yet sent to the output log

	// The run going now: which worker, and what it has printed so far (so
	// its Output still shows if you look at another worker and come back).
	private string? runningPath;
	private readonly StringBuilder runText = new();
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
	private DispatcherQueueTimer? spinner;
	private int frame;

	// The run going now is the whole worker (it can Exit and Resume), not one ▶ command.
	private bool runningWhole;
	private WorkerColors? colors;

	internal static readonly string[] SpinnerFrames = ["◐", "◓", "◑", "◒"];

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

	// --- building the commands -------------------------------------------------

	// The active command window's folder, as last seen (Host.Changed).
	private string? activeFolder;

	private bool InActiveFolder(string file) {
		return activeFolder is not null
			&& string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), Path.GetFullPath(activeFolder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
	}

	// Bumped by every Render: a chunked one still going stops when another starts.
	private int renderGeneration;
	private bool disposedPanel;

	// chunked (opening a worker): the first card now, the rest one per turn
	// of the UI thread at low priority - the window shows the new worker at
	// once and stays responsive while a long one fills in.
	private void Render(bool chunked = false) {
		var generation = ++renderGeneration;
		var commands = Part<StackPanel>("Commands");
		commands.Children.Clear();
		entries.Clear();
		cardPermissions.Clear();
		cardSettings.Clear();

		if (OptionalPart<TextBlock>("EmptyText") is { } empty) {
			empty.Visibility = worker is null ? Visibility.Visible : Visibility.Collapsed;
		}

		if (worker is null) {
			return;
		}

		if (chunked) {
			var shown = worker;
			var next = 0;

			void Step() {
				if (disposedPanel || generation != renderGeneration || !ReferenceEquals(shown, worker)) {
					return;
				}

				if (next < shown.Commands.Count) {
					try {
						commands.Children.Add(BuildCommand(shown, next));
					}
					catch (InvalidOperationException exception) {
						Host.Report(exception.Message, isError: true);
						return;
					}

					next++;
				}

				if (next < shown.Commands.Count) {
					View.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Step);
				} else {
					ShowActiveCommand();
				}
			}

			Step();
			return;
		}

		try {
			for (var index = 0; index < worker.Commands.Count; index++) {
				commands.Children.Add(BuildCommand(worker, index));
			}
		}
		catch (InvalidOperationException exception) {
			// A broken CommandEntry/CommandBlock.xaml: say so, show what's built.
			Host.Report(exception.Message, isError: true);
		}

		ShowActiveCommand();
	}

	// The running command's card stands out and its ▶ is ■; the others'
	// ▶ wait until the run is over. The command a whole run is on, or
	// stopped at (paused there, or failed there), takes the header's state
	// colour; the ones before it, already run, are dimmed.
	private void ShowActiveCommand() {
		var (stopAt, look) = StopPoint();

		for (var index = 0; index < entries.Count; index++) {
			var (entry, run, idle, idleBackground, _) = entries[index];
			var active = index == activeIndex;

			run.Content = active ? "■" : "▶";
			run.IsEnabled = running is null || active;
			ToolTipService.SetToolTip(run, active ? "Stop this command (the worker carries on)" : "Run just this command");

			// The highlight is ActiveBorder in CommandEntry.xaml's resources.
			entry.BorderBrush = active && entry.Resources.TryGetValue("ActiveBorder", out var brush) && brush is Brush color ? color : idle;
			entry.BorderThickness = new Thickness(active ? 2 : 1);

			// Light-theme controls on a light colour (e.g. a white error),
			// as the header does; back to the panel's own look otherwise.
			if (index == stopAt && colors is not null) {
				entry.Background = colors.Background(look);
				entry.RequestedTheme = colors.IsLight(look) ? ElementTheme.Light : ElementTheme.Dark;
			} else {
				entry.Background = idleBackground;
				entry.ClearValue(FrameworkElement.RequestedThemeProperty);
			}

			entry.Opacity = stopAt >= 0 && index < stopAt ? 0.5 : 1;
			ApplyContrast(entry);
		}
	}

	// A card in a light state colour (the step a run stopped at, with a
	// light colour such as the grey "error"): ShowActiveCommand gives it
	// light-theme controls.
	private static bool OnLightCard(FrameworkElement entry) {
		return entry.RequestedTheme == ElementTheme.Light;
	}

	// On a light card, faded text at full strength and the coloured text in
	// darker shades (CommandEntry.xaml's ...OnLight brushes), so it all
	// reads; elsewhere, back to the usual. Safe to call any time.
	private static void ApplyContrast(FrameworkElement entry) {
		var light = OnLightCard(entry);

		Brush? Pick(string key) {
			if (entry is not Border card) {
				return null;
			}

			if (light && card.Resources.TryGetValue(key + "OnLight", out var dark) && dark is Brush darkBrush) {
				return darkBrush;
			}

			return card.Resources.TryGetValue(key, out var usual) ? usual as Brush : null;
		}

		foreach (var (name, faded) in new[] { ("Index", 0.6), ("Preview", 0.7), ("ReplyNote", 0.6) }) {
			if (entry.FindName(name) is UIElement part) {
				part.Opacity = light ? 1 : faded;
			}
		}

		var waiting = Pick("Waiting") ?? Pick("WaitingBorder");

		foreach (var name in new[] { "ReplyTitle", "QuestionsHeader" }) {
			if (entry.FindName(name) is TextBlock heading && waiting is not null) {
				heading.Foreground = waiting;

				if (light) {
					heading.Opacity = 1;
				}
			}
		}

		// The output's ✓ / ✕ line, in the matching shade.
		if (entry.FindName("OutputSummary") is TextBlock summary && summary.Text.Length > 0
			&& (summary.Text[0] == '✓' ? Pick("OkBrush") : summary.Text[0] == '✕' ? Pick("FailBrush") : null) is { } mark) {
			summary.Foreground = mark;
		}
	}

	// Where the whole run is or stopped, in this worker's commands, and the
	// state's look: the command running, the one it's paused at (Resume
	// carries on there), or the one that failed (the most recently run, when
	// it exited non-zero). (-1, Normal) when there's none - after a run that
	// finished, or while just one command runs.
	private (int Index, WorkerLook Look) StopPoint() {
		if (worker is null) {
			return (-1, WorkerLook.Normal);
		}

		if (running is not null) {
			return runningWhole && activeIndex >= 0 ? (activeIndex, WorkerLook.Playing) : (-1, WorkerLook.Normal);
		}

		if (worker.ResumeAt is { } pausedAt) {
			return (pausedAt, WorkerLook.Paused);
		}

		if (worker.Failed) {
			var last = worker.Commands
				.Select((command, index) => (command, index))
				.Where(item => item.command.LastRun is not null)
				.OrderByDescending(item => item.command.LastRun)
				.FirstOrDefault();

			if (last.command is { LastExitCode: { } code } && code != 0) {
				return (last.index, WorkerLook.Error);
			}
		}

		return (-1, WorkerLook.Normal);
	}

	// Spinner and a line on what's going on: which workers, and whether
	// the AI is the one being waited on.
	private void ShowActivity() {
		if (OptionalPart<TextBlock>("Activity") is not { } text) {
			return;
		}

		// Not running: ShowRunState owns the line (paused, or nothing).
		if (running is null) {
			return;
		}

		if (activity.Count == 0) {
			text.Visibility = Visibility.Collapsed;
			return;
		}

		var names = activity.Keys.Select(Path.GetFileNameWithoutExtension).ToList();
		var waitingOnAi = activity.Values.Any(state => state == WorkerStates.Ai);
		var where = activeIndex >= 0 && names.Count == 1 ? $" - command {activeIndex + 1}" : "";

		text.Text = $"{SpinnerFrames[frame]} {(waitingOnAi ? "AI is working" : "Running")}: {string.Join(" › ", names)}{where}";
		text.Visibility = Visibility.Visible;
	}

	// Runner callbacks arrive on the UI thread (the run is awaited there).
	private void OnWorkerState(string worker, string? state) {
		if (state is null) {
			activity.Remove(worker);
		} else {
			activity[worker] = state;
		}

		Host.Shared.Post(WorkerKeys.Activity, new Dictionary<string, string>(activity, StringComparer.OrdinalIgnoreCase));
		ShowActivity();
	}

	private void OnCommandChanged(int index, bool started) {
		activeIndex = started ? index : -1;
		ShowActiveCommand();
		ShowActivity();

		if (started) {
			ShowLastOutputAt(index, running: true);
		}
	}

	private FrameworkElement BuildCommand(WorkerFile file, int index) {
		var command = file.Commands[index];
		var entry = Host.LoadVisual("Workers/CommandEntry.xaml");
		var preview = PartOf<TextBlock>(entry, "Preview");

		// The output's scroll bars: the shared drawn ones (Templates/ScrollArea.xaml).
		// The parts row: + and this command's buttons follow it straight away,
		// and it gets what room they leave (scrolling sideways past that).
		if (entry.FindName("BlocksScroll") is ScrollViewer blocksScroll
			&& entry.FindName("HeaderRow") is Grid headerRow
			&& entry.FindName("Actions") is FrameworkElement actions
			&& entry.FindName("AddBlock") is FrameworkElement addBlock
			&& entry.FindName("Index") is FrameworkElement number) {

			void FitBlocks() {
				var room = headerRow.ActualWidth - number.ActualWidth - headerRow.ColumnSpacing
					- addBlock.ActualWidth - actions.ActualWidth - 2 * 4;

				if (room > 0 && Math.Abs(blocksScroll.MaxWidth - Math.Max(80, room)) > 0.5) {
					blocksScroll.MaxWidth = Math.Max(80, room);
				}
			}

			headerRow.SizeChanged += (_, _) => FitBlocks();
			actions.SizeChanged += (_, _) => FitBlocks();
			addBlock.SizeChanged += (_, _) => FitBlocks();
			ScrollArea.Apply(blocksScroll, Host);
		}

		if (entry.FindName("OutputScroll") is ScrollViewer stepOutput) {
			ScrollArea.Apply(stepOutput, Host);
		}

		void UpdatePreview() {
			var text = command.Render();

			preview.Text = text.Length == 0 ? "(empty - add parts with +)"
				: command.IsVariable ? $"Variable ▸ {string.Join(", ", command.VariableBlocks.Select(variable => $"{variable.Name} = {variable.Value}"))}   (for the whole run: sent to every AI step, and {{name}} in commands)"
				: command.IsFolder ? $"Folder ▸ project {text}   (AI steps may read anything in it; the files in it stay as they are - what they make goes in {Path.Combine(text, AiProject.OutputName)}, whole new versions of changed files in {Path.Combine(text, AiProject.OutputName, AiProject.CopiesName)})"
				: command.IsAi ? $"AI ▸ {text}   (sent to your default AI client, not the terminal{(worker?.Parent is { } above ? $" - with what {Path.GetFileNameWithoutExtension(above)} (and the workers above it) asked and said, as background" : "")}){(command.FolderText is { } own ? $"   project: {own}" : "")}"
				: command.IsWorker ? (text.Trim() is "*" || text.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)
					? "Worker ▸ every other worker in this folder, in list order"
					: $"Worker ▸ {text}   (runs that worker in full, then carries on)")
				: text;

			// 📎 and its files: an AI step's (they go with its prompt).
			if (entry.FindName("StepAttach") is Button attachButton) {
				attachButton.Visibility = command.IsAi ? Visibility.Visible : Visibility.Collapsed;
			}

			// The gear at the end of an AI step's line, and the line of settings under it (while it's open).
			if (entry.FindName("StepSettings") is Button gearButton) {
				gearButton.Visibility = command.IsAi ? Visibility.Visible : Visibility.Collapsed;
			}

			if (entry.FindName("SettingsRow") is FrameworkElement settingsLine) {
				settingsLine.Visibility = command.IsAi && settingsOpen.Contains(command) ? Visibility.Visible : Visibility.Collapsed;
			}

			// The end goal box: an AI step's.
			if (entry.FindName("GoalRow") is FrameworkElement goal) {
				goal.Visibility = command.IsAi ? Visibility.Visible : Visibility.Collapsed;
			}

			if (entry.FindName("StepAttachments") is StackPanel stepFiles) {
				ShowAttachments(stepFiles, command.IsAi ? command.Attachments : null, files => {
					command.Attachments = files;
					Changed(render: false);
				});
			}
		}

		// Attaching files to the step's prompt: 📎, or files dropped on the card.
		void AttachToStep(IEnumerable<string> picked) {
			command.Attachments = Merge(command.Attachments, picked);
			Changed(render: false);
			UpdatePreview();
		}

		if (entry.FindName("StepAttach") is Button stepAttach) {
			stepAttach.Click += async (_, _) => {
				if (await PickAttachmentsAsync() is { Count: > 0 } picked) {
					AttachToStep(picked);
				}
			};
		}

		AcceptDroppedFiles(entry, AttachToStep, () => command.IsAi, "Attach to this AI step's prompt");

		// An AI step's end goal (the optional second box, under its instruction): what success looks
		// like. Sent with every ask; with sub-workers allowed (Permissions) the step plans the steps
		// to it. Shown for AI steps only; saved as you type.
		if (entry.FindName("GoalRow") is FrameworkElement goalRow && entry.FindName("GoalBox") is TextBox goalBox) {
			TextArea.Apply(goalBox, Host);
			goalBox.Text = command.Goal ?? "";
			goalRow.Visibility = command.IsAi ? Visibility.Visible : Visibility.Collapsed;

			goalBox.TextChanged += (_, _) => {
				var typed = string.IsNullOrWhiteSpace(goalBox.Text) ? null : goalBox.Text.Trim();

				// Filling the box when the card is built raises this too: that's no edit, and saving for
				// it could put this copy over a run's newer results.
				if (string.Equals(typed, command.Goal, StringComparison.Ordinal)) {
					return;
				}

				command.Goal = typed;
				Changed(render: false);
			};
		}

		// The gear at the end of an AI step's line: shows a line of its settings under it - autocompact,
		// this model only, sub-workers, best guesses. The same line (AiStepSettingsLine) as under the
		// prompt in the command window, and the same settings (the step's, in the .wrk).
		if (entry.FindName("StepSettings") is Button gear && entry.FindName("SettingsRow") is Panel settingsRow) {
			var line = new AiStepSettingsLine(
				() => command.Settings,
				settings => {
					command.Settings = settings;
					Changed(render: false);
					Append($"    Settings for command {index + 1}: {settings?.Names() ?? "all at their defaults"}.");
					AiStepSettingsLine.PaintGear(gear, command.Settings, settingsOpen.Contains(command));
				},
				() => worker?.EffectivePermissions ?? AiPermissions.Default());

			settingsRow.Children.Add(line.Element);
			cardSettings.Add((line, gear, command));
			AiStepSettingsLine.PaintGear(gear, command.Settings, settingsOpen.Contains(command));

			gear.Click += (_, _) => {
				if (!settingsOpen.Remove(command)) {
					settingsOpen.Add(command);
				}

				settingsRow.Visibility = command.IsAi && settingsOpen.Contains(command) ? Visibility.Visible : Visibility.Collapsed;
				AiStepSettingsLine.PaintGear(gear, command.Settings, settingsOpen.Contains(command));
			};
		}

		PartOf<TextBlock>(entry, "Index").Text = $"{index + 1}";

		var blocks = PartOf<Panel>(entry, "Blocks");

		foreach (var block in command.Blocks) {
			blocks.Children.Add(BuildBlock(command, block, UpdatePreview, entry.FindName("WideText") as Border));
		}

		PartOf<Button>(entry, "AddBlock").Click += (_, _) => {
			command.Blocks.Add(new CommandBlock { Kind = command.Blocks.Count == 0 ? BlockKinds.Command : BlockKinds.Value });
			Changed(render: true);
		};

		// ▶ runs just this one; while it's the one running, it's ■ and stops it.
		var runOne = PartOf<Button>(entry, "RunCommand");
		runOne.Click += (_, _) => {
			if (running is null) {
				_ = RunAsync([command], $"Run {FileStem(file.Name)}, command {index + 1}", firstIndex: index);
			} else if (index == activeIndex) {
				activeRunner?.StopCommand();
			}
		};

		if (entry is Border card) {
			entries.Add((card, runOne, card.BorderBrush, card.Background, command));
		}

		var up = PartOf<Button>(entry, "MoveUp");
		up.IsEnabled = index > 0;
		up.Click += (_, _) => Move(file, index, index - 1);

		var down = PartOf<Button>(entry, "MoveDown");
		down.IsEnabled = index < file.Commands.Count - 1;
		down.Click += (_, _) => Move(file, index, index + 1);

		PartOf<Button>(entry, "Remove").Click += (_, _) => {
			file.Commands.RemoveAt(index);
			Changed(render: true);
		};

		// The connector to the next command; the last has none.
		var next = PartOf<ComboBox>(entry, "Next");
		next.ItemsSource = WorkerNext.All.Select(WorkerNext.Label).ToList();
		next.SelectedIndex = Math.Max(0, Array.IndexOf(WorkerNext.All, command.Next));
		next.SelectionChanged += (_, _) => {
			command.Next = WorkerNext.All[Math.Max(0, next.SelectedIndex)];
			Changed(render: false);
		};

		if (entry.FindName("NextRow") is FrameworkElement nextRow) {
			nextRow.Visibility = index < file.Commands.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
		}

		// Permissions next to every send to the AI on this card: the reply's
		// Send and the TODO list's Carry on (the questions dialog has its own).
		foreach (var name in new[] { "ReplyPermissions", "TodoPermissions" }) {
			if (entry.FindName(name) is Button stepPermissions) {
				AttachStepPermissions(stepPermissions, command, $"command {index + 1}");
			}
		}

		// Copy / Clear / History for this command's output.
		if (entry.FindName("OutputCopy") is Button copyOutput) {
			copyOutput.Click += async (_, _) => {
				var text = command.OutputCleared ? "" : command.LastOutput ?? "";

				if (text.Length == 0) {
					copyOutput.Content = "Nothing";
				} else {
					var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
					package.SetText(text);
					Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
					copyOutput.Content = "Copied ✓";
				}

				await Task.Delay(1500);
				copyOutput.Content = "Copy";
			};
		}

		// Clear notes the time; the log keeps everything (History).
		if (entry.FindName("OutputClear") is Button clearOutput) {
			clearOutput.Click += (_, _) => {
				command.ClearedAt = DateTimeOffset.Now;
				ShowLastOutput(entry, command, running: index == activeIndex);
				Changed(render: false);
			};
		}

		if (entry.FindName("OutputHistory") is Button history) {
			history.Click += (_, _) => {
				if (path is null) {
					return;
				}

				// By its text, so a command keeps its history when it moves.
				var text = command.Render();
				var entries = WorkerLog.Read(path)
					.Where(item => item.Type == WorkerLogEntry.CommandType && item.Command == text)
					.ToList();

				WorkerHistory.ShowAsync(View.XamlRoot, $"History: {FileStem(file.Name)}, command {index + 1}", entries).ContinueWith(_ => { }, TaskScheduler.Default);
			};
		}

		// ▾ / ▸ folds the last output away (or back).
		if (entry.FindName("OutputToggle") is Button toggle) {
			toggle.Click += (_, _) => {
				if (!folded.Remove(command)) {
					folded.Add(command);
				}

				ShowLastOutput(entry, command, running: false);
			};
		}

		// Your reply under the output (kept as you type), and Send & continue.
		if (entry.FindName("ReplyBox") is TextBox replyBox && entry.FindName("ReplySend") is Button send) {
			TextArea.Apply(replyBox, Host);
			replyBox.Text = command.PendingReply ?? "";
			replyBox.TextChanged += (_, _) => {
				var typed = string.IsNullOrWhiteSpace(replyBox.Text) ? null : replyBox.Text;

				// Filling the box when the card is built raises this too (later,
				// not at once): that's no edit, and saving for it could put this
				// copy over a run's newer results.
				if (typed == command.PendingReply) {
					return;
				}

				command.PendingReply = typed;
				Changed(render: false);
			};

			// 📎 (or files dropped on the box): attached to this reply.
			var replyFiles = entry.FindName("ReplyAttachments") as StackPanel;

			void ShowReplyFiles() {
				if (replyFiles is not null) {
					ShowAttachments(replyFiles, command.PendingAttachments, files => {
						command.PendingAttachments = files;
						Changed(render: false);
					});
				}
			}

			void AttachToReply(IEnumerable<string> picked) {
				command.PendingAttachments = Merge(command.PendingAttachments, picked);
				Changed(render: false);
				ShowReplyFiles();
			}

			ShowReplyFiles();

			if (entry.FindName("ReplyAttach") is Button replyAttach) {
				replyAttach.Click += async (_, _) => {
					if (await PickAttachmentsAsync() is { Count: > 0 } picked) {
						AttachToReply(picked);
					}
				};
			}

			AcceptDroppedFiles(replyBox, AttachToReply, () => true, "Attach to this reply");

			void Send() {
				var note = entry.FindName("ReplyNote") as TextBlock;

				if (running is not null || RunningElsewhere) {
					if (note is not null) {
						note.Text = RunningElsewhere
							? "Your last reply is still running (it started before this window was loaded again) - its answer shows here when it's done."
							: "A run is going - send once it's paused or done.";
					}

					Host.Report(note?.Text ?? "A run is going - send once it's done.", isError: false);
					return;
				}

				var answeredAny = command.Questions?.Any(question => question.IsAnswered) == true;

				// Only files attached: they're the reply.
				if (string.IsNullOrWhiteSpace(command.PendingReply) && command.PendingAttachments is { Count: > 0 }) {
					command.PendingReply = "I've attached some files (below).";
				}

				if (string.IsNullOrWhiteSpace(command.PendingReply)) {
					if (!answeredAny) {
						if (note is not null) {
							note.Text = "Type a reply, or answer a question below, first.";
						}

						return;
					}

					// Only answers: say so, so the AI reads them as the reply.
					command.PendingReply = "I've answered your questions.";
				}

				saveTimer?.Stop();
				Save();

				// Paused here: carry the worker on from this step. Otherwise
				// run just this step again with the reply.
				if (worker is not null && worker.IsPaused && worker.ResumeAt == index) {
					_ = RunAsync(worker.Commands.ToList(), $"Resume {FileStem(file.Name)} with your reply", resume: true, reply: true);
				} else {
					_ = RunAsync([command], $"Reply: {FileStem(file.Name)}, command {index + 1}", firstIndex: index, reply: true);
				}
			}

			send.Click += (_, _) => Send();
			replyBox.KeyDown += (_, e) => {
				var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
					.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

				if (e.Key == Windows.System.VirtualKey.Enter && ctrl) {
					e.Handled = true;
					Send();
				}
			};
		}

		if (entry.FindName("AnsweredToggle") is Button answeredToggle) {
			answeredToggle.Click += (_, _) => {
				if (!showAnswered.Remove(command)) {
					showAnswered.Add(command);
				}

				ShowQuestions(entry, command);
			};
		}

		// Versions: pick one to go back to it; New starts a fresh one. The
		// current one is kept either way - nothing's deleted.
		void VersionChanged() {
			ShowLastOutput(entry, command, running: false);
			ShowQuestions(entry, command);
			Changed(render: false);
		}

		if (entry.FindName("VersionNew") is Button newVersion) {
			newVersion.Click += (_, _) => {
				if (running is null) {
					command.StartNewThread();
					VersionChanged();
				}
			};
		}

		if (entry.FindName("VersionPick") is ComboBox pick) {
			pick.SelectionChanged += (_, _) => {
				if (showingVersions || running is not null || pick.SelectedItem is not VersionChoice { Current: false } choice) {
					return;
				}

				if (command.SwitchToVersion(choice.Number)) {
					VersionChanged();
				}
			};
		}

		// Fork at the latest answer (the output); earlier ones fork in ThreadList.
		if (entry.FindName("OutputFork") is Button outputFork) {
			outputFork.Click += (_, _) => {
				if (running is null && command.Thread is { } thread && thread.FindLastIndex(turn => turn.Role == ThreadEntry.Ai) is var last and >= 0 && command.ForkAt(last)) {
					VersionChanged();
				}
			};
		}

		if (entry.FindName("ThreadToggle") is Button threadToggle) {
			threadToggle.Click += (_, _) => {
				if (!foldedThreads.Remove(command)) {
					foldedThreads.Add(command);
				}

				ShowThread(entry, command);
			};
		}

		// The To do list: its title line folds it.
		if (entry.FindName("TodoToggle") is Button todoToggle) {
			todoToggle.Click += (_, _) => {
				if (!foldedTodos.Remove(command)) {
					foldedTodos.Add(command);
				}

				ShowTodos(entry, command);
			};
		}

		// The file log: fold it, or empty it (the files stay as they are).
		if (entry.FindName("FilesToggle") is Button filesToggle) {
			filesToggle.Click += (_, _) => {
				if (!foldedFiles.Remove(command)) {
					foldedFiles.Add(command);
				}

				ShowFiles(entry, command);
			};
		}

		if (entry.FindName("FilesClear") is Button filesClear) {
			filesClear.Click += (_, _) => {
				command.Files = null;
				ShowFiles(entry, command);
				Changed(render: false);
			};
		}

		// Carry on: run this step again, asking it to get on with the open
		// TODO steps (your reply, if you've typed one, goes instead).
		if (entry.FindName("TodoContinue") is Button carryOn) {
			carryOn.Click += (_, _) => {
				if (running is not null || command.OpenTodos == 0) {
					return;
				}

				command.PendingReply ??= "Please carry on with the open steps on your TODO list - I've ticked off the ones I've done.";
				saveTimer?.Stop();
				Save();
				_ = RunAsync([command], $"Continue: {FileStem(file.Name)}, command {index + 1}", firstIndex: index, reply: true);
			};
		}

		UpdatePreview();
		ShowLastOutput(entry, command, running: index == activeIndex);
		ShowQuestions(entry, command);
		return entry;
	}

	// The card's TODO area: what the AI says is left to do, a tick box each
	// (saved as you tick) and ✕ to drop one. Hidden when there's none.
	private void ShowTodos(FrameworkElement entry, WorkerCommand command) {
		if (entry.FindName("TodoRow") is not FrameworkElement row || entry.FindName("TodoList") is not Panel list) {
			return;
		}

		list.Children.Clear();

		if (command.Todos is not { Count: > 0 } todos) {
			row.Visibility = Visibility.Collapsed;
			return;
		}

		row.Visibility = Visibility.Visible;

		// Folded: just its title line (the rows aren't built).
		var todosFolded = foldedTodos.Contains(command);

		if (entry.FindName("TodoArrow") is TextBlock arrow) {
			arrow.Text = todosFolded ? "▸" : "▾";
		}

		list.Visibility = todosFolded ? Visibility.Collapsed : Visibility.Visible;

		void Header() {
			if (entry.FindName("TodoHeader") is TextBlock header) {
				header.Text = command.OpenTodos == 0
					? $"☑ All done ({todos.Count})"
					: $"☐ To do - {command.OpenTodos} of {todos.Count} open";
			}

			if (entry.FindName("TodoContinue") is Button carryOn) {
				carryOn.Visibility = command.OpenTodos > 0 ? Visibility.Visible : Visibility.Collapsed;
			}

			if (entry.FindName("TodoPermissions") is Button todoPermissions) {
				todoPermissions.Visibility = command.OpenTodos > 0 ? Visibility.Visible : Visibility.Collapsed;
			}
		}

		if (todosFolded) {
			Header();
			return;
		}

		// Rows alternate darker / lighter grey (see-through, so it works on
		// light and dark cards), to tell the steps apart.
		var stripe = 0;

		foreach (var todo in todos) {
			var item = new Grid { ColumnSpacing = 4 };
			item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

			var box = new CheckBox {
				IsChecked = todo.Done,
				MinHeight = 0,
				Padding = new Thickness(6, 0, 0, 0),
				Content = new TextBlock { Text = todo.Text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = todo.Done ? 0.55 : 1 }
			};

			box.Click += (_, _) => {
				todo.Done = box.IsChecked == true;

				if (box.Content is TextBlock text) {
					text.Opacity = todo.Done ? 0.55 : 1;
				}

				Header();
				Changed(render: false);
			};

			var remove = new Button { Content = "✕", FontSize = 10, Padding = new Thickness(4, 0, 4, 1), MinWidth = 0, MinHeight = 0, VerticalAlignment = VerticalAlignment.Top };
			ToolTipService.SetToolTip(remove, "Drop this step from the list");
			remove.Click += (_, _) => {
				todos.Remove(todo);

				if (todos.Count == 0) {
					command.Todos = null;
				}

				ShowTodos(entry, command);
				Changed(render: false);
			};

			Grid.SetColumn(remove, 2);
			item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			item.Children.Add(box);
			item.Children.Add(remove);

			// Split: a sub-worker does this item, with this step's context;
			// once split, the item links to it.
			if (todo.SplitTo is { } child && path is not null) {
				var childPath = Path.Combine(Path.GetDirectoryName(path)!, child);
				var open = new Button {
					Content = $"→ {Path.GetFileNameWithoutExtension(child)}",
					FontSize = 11,
					Padding = new Thickness(6, 0, 6, 1),
					MinWidth = 0,
					MinHeight = 0,
					MaxWidth = 220,
					VerticalAlignment = VerticalAlignment.Top
				};

				ToolTipService.SetToolTip(open, File.Exists(childPath)
					? "Split into this sub-worker - click to open it"
					: "Split into this sub-worker, but its file isn't there any more");
				open.Click += (_, _) => {
					if (File.Exists(childPath)) {
						Host.Shared.Post(WorkerKeys.Selected, childPath);
					} else {
						Host.Report($"{child} isn't in this folder any more.", isError: true);
					}
				};

				Grid.SetColumn(open, 1);
				item.Children.Add(open);
			} else if (!todo.Done && path is not null && worker is not null) {
				var split = new Button {
					Content = "Split",
					FontSize = 11,
					Padding = new Thickness(6, 0, 6, 1),
					MinWidth = 0,
					MinHeight = 0,
					VerticalAlignment = VerticalAlignment.Top
				};

				ToolTipService.SetToolTip(split, "Make a sub-worker for this step: an AI step with this as its instruction and this step's context (shown under this worker in the list)");
				split.Click += (_, _) => {
					if (running is not null) {
						Append("    (wait for the run to finish before splitting)");
						return;
					}

					try {
						var made = WorkerFile.Split(path, worker, command, todo);
						Append($"    Split \"{todo.Text}\" into the sub-worker {Path.GetFileNameWithoutExtension(made)} - open it from here or the Workers list, and Run it.");
						ShowTodos(entry, command);
						Changed(render: false);
					}
					catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
						Host.Report($"Couldn't make the sub-worker: {exception.Message}", isError: true);
					}
				};

				Grid.SetColumn(split, 1);
				item.Children.Add(split);
			}

			list.Children.Add(new Border {
				Child = item,
				CornerRadius = new CornerRadius(3),
				Padding = new Thickness(2, 3, 3, 3),
				Background = new SolidColorBrush(stripe++ % 2 == 0
					? Windows.UI.Color.FromArgb(0x30, 0x80, 0x80, 0x80)
					: Windows.UI.Color.FromArgb(0x14, 0x80, 0x80, 0x80))
			});
		}

		Header();
	}

	// The card's Downloads area: what the AI says you have to download (a ```downloads block), a tick
	// box each (saved as you tick), the address, an Open button that opens it in the browser - Alexander
	// downloads nothing itself, you do, from the page it opens - and ✕ to drop one. Hidden when there's none.
	private void ShowDownloads(FrameworkElement entry, WorkerCommand command) {
		if (entry.FindName("DownloadRow") is not FrameworkElement row || entry.FindName("DownloadList") is not Panel list) {
			return;
		}

		list.Children.Clear();

		if (command.Downloads is not { Count: > 0 } downloads) {
			row.Visibility = Visibility.Collapsed;
			return;
		}

		row.Visibility = Visibility.Visible;

		void Header() {
			if (entry.FindName("DownloadHeader") is TextBlock header) {
				header.Text = command.OpenDownloads == 0
					? $"☑ Downloaded ({downloads.Count})"
					: $"⬇ To download - {command.OpenDownloads} of {downloads.Count} open";
			}
		}

		var stripe = 0;

		foreach (var download in downloads) {
			var item = new Grid { ColumnSpacing = 4 };
			item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

			var label = new StackPanel { Spacing = 0 };
			label.Children.Add(new TextBlock { Text = download.Name, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = download.Done ? 0.55 : 1 });
			label.Children.Add(new TextBlock { Text = download.Url, TextWrapping = TextWrapping.Wrap, FontSize = 10, Opacity = 0.55, IsTextSelectionEnabled = true });

			var box = new CheckBox { IsChecked = download.Done, MinHeight = 0, Padding = new Thickness(6, 0, 0, 0), Content = label };

			box.Click += (_, _) => {
				download.Done = box.IsChecked == true;
				label.Children[0].Opacity = download.Done ? 0.55 : 1;
				Header();
				Changed(render: false);
			};

			var open = new Button { Content = "Open", FontSize = 11, Padding = new Thickness(6, 0, 6, 1), MinWidth = 0, MinHeight = 0, VerticalAlignment = VerticalAlignment.Top };
			ToolTipService.SetToolTip(open, $"Open this address in your browser: {download.Url}");

			open.Click += (_, _) => {
				// Only a web page: the address was checked when the answer was read, and again here.
				if (!Uri.TryCreate(download.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) {
					Host.Report($"Not opened - {download.Url} isn't a web address.", isError: true);
					return;
				}

				try {
					System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
					Append($"    Opened {download.Name}: {uri.AbsoluteUri}");
				}
				catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException) {
					Host.Report($"Couldn't open {download.Url}: {exception.Message}", isError: true);
				}
			};

			var remove = new Button { Content = "✕", FontSize = 10, Padding = new Thickness(4, 0, 4, 1), MinWidth = 0, MinHeight = 0, VerticalAlignment = VerticalAlignment.Top };
			ToolTipService.SetToolTip(remove, "Drop this one from the list");

			remove.Click += (_, _) => {
				downloads.Remove(download);

				if (downloads.Count == 0) {
					command.Downloads = null;
				}

				ShowDownloads(entry, command);
				Changed(render: false);
			};

			Grid.SetColumn(open, 1);
			Grid.SetColumn(remove, 2);
			item.Children.Add(box);
			item.Children.Add(open);
			item.Children.Add(remove);

			list.Children.Add(new Border {
				Child = item,
				CornerRadius = new CornerRadius(3),
				Padding = new Thickness(2, 3, 3, 3),
				Background = new SolidColorBrush(stripe++ % 2 == 0
					? Windows.UI.Color.FromArgb(0x30, 0x80, 0x80, 0x80)
					: Windows.UI.Color.FromArgb(0x14, 0x80, 0x80, 0x80))
			});
		}

		Header();
	}

	// Commands whose answered questions are shown (the toggle), this session.
	private readonly HashSet<WorkerCommand> showAnswered = new(ReferenceEqualityComparer.Instance);

	// The card's reply area, under the output: on every AI step that has
	// run, to ask about its answer or why it stopped; marked "waiting on
	// you" for one with unanswered questions, a reply not yet sent, or that
	// the worker is paused at. The reply box first, then every unanswered
	// question (an answer box and ✕ each), then the answered ones (sent as
	// context) behind a toggle.
	// One line of the version list: "v3 · 2026-11-07 19:13 · 4 turns · current · <start of its last answer>".
	private sealed record VersionChoice(int Number, bool Current, string Label) {
		public override string ToString() => Label;
	}

	// Filling the list sets its selection: not a pick.
	private bool showingVersions;

	// Commands whose earlier turns are folded away (this session).
	private readonly HashSet<WorkerCommand> foldedThreads = new(ReferenceEqualityComparer.Instance);

	// The version line: every conversation this step has had, the current
	// one selected. Shown once there's one.
	private void ShowVersions(FrameworkElement entry, WorkerCommand command) {
		if (entry.FindName("VersionRow") is not FrameworkElement row || entry.FindName("VersionPick") is not ComboBox pick) {
			return;
		}

		var versions = command.Versions;
		row.Visibility = command.IsAi && (versions.Count > 0 || command.LastRun is not null) ? Visibility.Visible : Visibility.Collapsed;

		var choices = versions
			.Select(version => new VersionChoice(version.Number, version.Current,
				$"v{version.Number} · {(version.Started is { } started ? started.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "-")} · " +
				$"{version.Turns} turn{(version.Turns == 1 ? "" : "s")}{(version.Current ? " · current" : "")}" +
				(version.Gist.Length > 0 ? $" · {version.Gist}" : "")))
			.ToList();

		// A fresh one not started yet (after New): say so.
		if (!choices.Any(choice => choice.Current)) {
			choices.Add(new VersionChoice(command.NextThreadNumber(), true, $"v{command.NextThreadNumber()} · new - starts with the next run"));
		}

		showingVersions = true;
		pick.ItemsSource = choices;
		pick.SelectedItem = choices.First(choice => choice.Current);
		showingVersions = false;
	}

	// The conversation's turns before the latest answer (that one is the
	// output): your replies, and each AI answer with Fork.
	private void ShowThread(FrameworkElement entry, WorkerCommand command) {
		if (entry.FindName("ThreadRow") is not FrameworkElement row || entry.FindName("ThreadList") is not Panel list) {
			return;
		}

		list.Children.Clear();
		var thread = command.Thread ?? [];
		var last = thread.FindLastIndex(turn => turn.Role == ThreadEntry.Ai);
		var earlier = last > 0 ? thread.Take(last).ToList() : [];

		ShowOutputFork(entry, command, running: false);

		if (earlier.Count == 0) {
			row.Visibility = Visibility.Collapsed;
			return;
		}

		row.Visibility = Visibility.Visible;
		// Folded unless opened (the set holds the opened ones): a long
		// conversation's text is slow to lay out, and it's rarely needed.
		var folded = !foldedThreads.Contains(command);

		if (entry.FindName("ThreadToggle") is Button toggle) {
			toggle.Content = FoldLabel(folded, $"Earlier in this conversation ({earlier.Count} turn{(earlier.Count == 1 ? "" : "s")})");
		}

		list.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;

		if (folded) {
			return;
		}

		for (var turn = 0; turn < earlier.Count; turn++) {
			var item = earlier[turn];
			var isAi = item.Role == ThreadEntry.Ai;
			var (withoutQuestions, _) = WorkerRunner.TakeQuestions(item.Text);
			var (withoutDownloads, _) = WorkerRunner.TakeDownloads(withoutQuestions);
			var (shown, _) = WorkerRunner.TakeTodos(withoutDownloads);

			var card = new Border {
				CornerRadius = new CornerRadius(3),
				Padding = new Thickness(4, 2, 4, 2),
				BorderThickness = new Thickness(1),
				BorderBrush = new SolidColorBrush(isAi ? Microsoft.UI.ColorHelper.FromArgb(0x40, 0x4E, 0xC9, 0xB0) : Microsoft.UI.ColorHelper.FromArgb(0x40, 0x80, 0x80, 0x80))
			};

			var body = new StackPanel { Spacing = 2 };
			body.Children.Add(new TextBlock {
				Text = $"{(isAi ? "AI" : "You")} · {item.At.LocalDateTime:yyyy-MM-dd HH:mm}",
				FontSize = 11,
				Opacity = 0.7
			});
			body.Children.Add(new ScrollViewer {
				MaxHeight = 120,
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
				Content = new TextBlock { Text = shown.Trim(), TextWrapping = TextWrapping.Wrap, FontSize = 12, IsTextSelectionEnabled = true }
			});

			// Fork after every AI answer: a new version up to here.
			if (isAi) {
				var at = turn;
				var fork = new Button {
					Content = "Fork from here",
					FontSize = 11,
					Height = 22,
					Padding = new Thickness(6, 0, 6, 0),
					MinWidth = 0,
					MinHeight = 0,
					HorizontalAlignment = HorizontalAlignment.Right
				};

				ToolTipService.SetToolTip(fork, "A new version that keeps the conversation up to this answer (the full one stays in the list)");
				fork.Click += (_, _) => {
					if (running is null && command.ForkAt(at)) {
						ShowLastOutput(entry, command, running: false);
						ShowQuestions(entry, command);
						Changed(render: false);
					}
				};

				body.Children.Add(fork);
			}

			card.Child = body;
			list.Children.Add(card);
		}
	}

	// Steps whose To do list is folded, this session.
	private readonly HashSet<WorkerCommand> foldedTodos = new(ReferenceEqualityComparer.Instance);

	// Steps whose file log is folded, this session.
	private readonly HashSet<WorkerCommand> foldedFiles = new(ReferenceEqualityComparer.Instance);

	private const int MaxFilesShown = 300;
	private const int MaxFilesOpen = 15;

	// The step's file log: each file its AI runs made or changed (the latest
	// entry per file), newest first. A click shows it in Folders / Files - or
	// its folder, if it's gone (deleted, moved).
	private void ShowFiles(FrameworkElement entry, WorkerCommand command) {
		if (entry.FindName("FilesRow") is not FrameworkElement row || entry.FindName("FilesList") is not Panel list) {
			return;
		}

		list.Children.Clear();

		if (command.Files is not { Count: > 0 } files) {
			row.Visibility = Visibility.Collapsed;
			return;
		}

		row.Visibility = Visibility.Visible;

		var latest = files.AsEnumerable().Reverse()
			.GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
			.Select(group => group.First())
			.ToList();

		// A long list starts folded (the set flips it): hundreds of rows are slow to lay out.
		var folded = (latest.Count > MaxFilesOpen) != foldedFiles.Contains(command);

		if (entry.FindName("FilesToggle") is Button toggle) {
			toggle.Content = FoldLabel(folded, $"File Changes ({latest.Count})");
		}

		if (entry.FindName("FilesScroll") is FrameworkElement scroll) {
			scroll.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
		}

		if (folded) {
			return;
		}

		var root = path is null ? null : Path.GetDirectoryName(Path.GetFullPath(path));
		var link = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x37, 0x94, 0xFF));

		foreach (var file in latest.Take(MaxFilesShown)) {
			var exists = File.Exists(file.Path) || Directory.Exists(file.Path);
			var shown = root is not null && file.Path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
				? Path.GetRelativePath(root, file.Path)
				: file.Path;

			var line = new Grid { ColumnSpacing = 6 };
			line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
			line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

			line.Children.Add(new TextBlock {
				Text = file.Action,
				FontSize = 11,
				Opacity = 0.65,
				TextTrimming = TextTrimming.CharacterEllipsis,
				VerticalAlignment = VerticalAlignment.Center
			});

			var open = new Button {
				Content = new TextBlock { Text = shown, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = exists ? link : null, Opacity = exists ? 1 : 0.55 },
				HorizontalAlignment = HorizontalAlignment.Stretch,
				HorizontalContentAlignment = HorizontalAlignment.Left,
				Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
				BorderThickness = new Thickness(0),
				Padding = new Thickness(2, 1, 2, 1),
				MinHeight = 0
			};

			ToolTipService.SetToolTip(open, $"{file.Path}\n{file.Action} · {file.At.LocalDateTime:yyyy-MM-dd HH:mm:ss}\n" +
				(exists ? "Click to show it in Folders / Files" : "It isn't there now - click to show its folder"));

			var target = file.Path;
			open.Click += (_, _) => PanelActions.ShowInFoldersAndFiles(Host,
				File.Exists(target) || Directory.Exists(target) ? target : Path.GetDirectoryName(target) ?? target);

			Grid.SetColumn(open, 1);
			line.Children.Add(open);
			list.Children.Add(line);
		}

		if (latest.Count > MaxFilesShown) {
			list.Children.Add(new TextBlock { Text = $"… and {latest.Count - MaxFilesShown} more", FontSize = 11, Opacity = 0.6 });
		}
	}

	private void ShowQuestions(FrameworkElement entry, WorkerCommand command) {
		// The TODO area, the downloads, the versions and the conversation change with the same answers.
		ShowTodos(entry, command);
		ShowDownloads(entry, command);
		ShowFiles(entry, command);
		ShowVersions(entry, command);
		ShowThread(entry, command);

		if (entry.FindName("QuestionsRow") is not FrameworkElement row || entry.FindName("QuestionsList") is not Panel list) {
			return;
		}

		list.Children.Clear();

		var index = worker?.Commands.IndexOf(command) ?? -1;
		var pausedHere = worker is not null && worker.IsPaused && worker.ResumeAt == index;
		var questions = command.Questions ?? [];
		var unanswered = questions.Where(question => !question.IsAnswered).ToList();
		var answered = questions.Where(question => question.IsAnswered).ToList();
		var waiting = command.IsAi && (unanswered.Count > 0 || pausedHere);

		if (!command.IsAi || !waiting && command.LastRun is null && string.IsNullOrWhiteSpace(command.PendingReply)) {
			row.Visibility = Visibility.Collapsed;
			return;
		}

		row.Visibility = Visibility.Visible;

		if (row is Border frame) {
			var key = waiting ? "WaitingBorder" : "ReplyBorder";
			frame.BorderBrush = entry.Resources.TryGetValue(key, out var found) && found is Brush brush
				? brush
				: new SolidColorBrush(waiting ? Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xA2, 0x3C) : Windows.UI.Color.FromArgb(0x40, 0x80, 0x80, 0x80));
		}

		if (entry.FindName("ReplyTitle") is TextBlock title) {
			title.Text = waiting ? "↩ The AI is waiting on you" : "↩ Respond";
			title.Opacity = waiting ? 1 : 0.75;
		}

		if (entry.FindName("ReplySend") is Button sendButton) {
			sendButton.Content = pausedHere ? "Send & continue" : "Send";
		}

		if (entry.FindName("ReplyNote") is TextBlock note) {
			note.Text = pausedHere
				? "The worker is paused here. Send & continue sends this step's whole conversation, your answers and your reply, then carries the worker on."
				: waiting
					? "Send runs this step again with its whole conversation, your answers and your reply."
					: "";
			note.Visibility = note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
		}

		ApplyContrast(entry);

		if (entry.FindName("QuestionsHeader") is FrameworkElement header) {
			header.Visibility = unanswered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
		}

		if (entry.FindName("AnsweredToggle") is Button toggle) {
			var open = showAnswered.Contains(command);
			toggle.Visibility = answered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
			toggle.Content = $"{(open ? "▾" : "▸")} {answered.Count} answered question{(answered.Count == 1 ? "" : "s")} (sent as context)";

			if (entry.FindName("AnsweredList") is Panel answeredList) {
				answeredList.Children.Clear();
				answeredList.Visibility = open && answered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

				if (open) {
					foreach (var question in answered) {
						answeredList.Children.Add(QuestionRow(entry, command, question));
					}
				}
			}
		}

		foreach (var question in unanswered) {
			list.Children.Add(QuestionRow(entry, command, question));
		}
	}

	// One question: its text, an answer box (saved as you type), ✕ to drop it.
	private Grid QuestionRow(FrameworkElement entry, WorkerCommand command, AiQuestion question) {
		var questions = command.Questions!;

		{
			var item = new Grid { ColumnSpacing = 4, RowSpacing = 2 };
			item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			item.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			item.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

			var text = new TextBlock { Text = question.Text, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
			var answer = new TextBox {
				Text = question.Answer ?? "",
				PlaceholderText = "Your answer",
				AcceptsReturn = true,
				TextWrapping = TextWrapping.Wrap,
				MinHeight = 0,
				FontSize = 12
			};

			// A best guess (the AI's) says so above its box; typing your own answer makes it yours.
			if (question.Guessed) {
				answer.Header = new TextBlock { Text = "Best guess - edit it to give your own answer", FontSize = 10, Opacity = 0.65 };
			}

			answer.TextChanged += (_, _) => {
				var typed = answer.Text.Length == 0 ? null : answer.Text;

				if (!string.Equals(typed, question.Answer, StringComparison.Ordinal)) {
					question.Guessed = false;
				}

				question.Answer = typed;
				Changed(render: false);
			};

			var remove = new Button { Content = "✕", FontSize = 10, Padding = new Thickness(4, 0, 4, 1), MinWidth = 0, MinHeight = 0, VerticalAlignment = VerticalAlignment.Top };
			ToolTipService.SetToolTip(remove, "Remove this question (and its answer): it's no longer sent");
			remove.Click += (_, _) => {
				questions.Remove(question);

				if (questions.Count == 0) {
					command.Questions = null;
				}

				ShowQuestions(entry, command);
				Changed(render: false);
			};

			Grid.SetRow(answer, 1);
			Grid.SetColumn(remove, 1);
			item.Children.Add(text);
			item.Children.Add(answer);
			item.Children.Add(remove);
			return item;
		}
	}

	// A Permissions button for one AI step (beside a send to the AI): its
	// own permissions, or the worker's while "Use the worker's" is ticked.
	// Every such button for the step is repainted when one changes.
	private void AttachStepPermissions(Button button, WorkerCommand command, string label) {
		PermissionsMenu.Attach(button,
			() => (command.Permissions?.Copy() ?? worker?.EffectivePermissions ?? AiPermissions.Default(), command.Permissions),
			permissions => {
				command.Permissions = permissions?.Copy();
				Changed(render: false);
				Append($"    Permissions for {label}: {(permissions is null ? "the worker's" : permissions.Names())}.");
				ShowEnabled();
			},
			() => worker?.EffectivePermissions ?? AiPermissions.Default());
		cardPermissions.Add((button, command));
	}

	// The runner's AskUser: the worker waits while you answer. True when
	// you chose to ask again; false (later) leaves them on the card.
	private async Task<bool> AskUserAsync(WorkerQuestion asked, CancellationToken token) {
		var (command, instruction, context, questions) = (asked.Command, asked.Instruction, asked.Context, asked.Questions);

		if (View.XamlRoot is null) {
			return false;
		}

		var boxes = new List<(AiQuestion Question, TextBox Box)>();

		// No fixed width: wider than a dialog may be, it was cut off on the
		// right - the Copy button and the ends of the questions with it.
		var panel = new StackPanel { Spacing = 10 };
		panel.Children.Add(new TextBlock { Text = $"For: {instruction}", TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });

		// Copy (the AI's answer so far) and Copy all (that, then each question
		// with what's typed for it) - at the left, where they can't be cut off.
		Button CopyButton(string label, string tip, Func<string> text) {
			var button = new Button { Content = label, FontSize = 11, Padding = new Thickness(8, 0, 8, 1), MinHeight = 0 };
			ToolTipService.SetToolTip(button, tip);
			button.Click += async (_, _) => {
				var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
				package.SetText(text());
				Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
				button.Content = "Copied ✓";
				await Task.Delay(1500);
				button.Content = label;
			};

			return button;
		}

		string AllText() {
			var all = new System.Text.StringBuilder();

			if (context.Trim().Length > 0) {
				all.AppendLine(context.Trim()).AppendLine();
			}

			foreach (var (question, box) in boxes) {
				all.AppendLine($"Q: {question.Text}").AppendLine($"A: {(string.IsNullOrWhiteSpace(box.Text) ? "(not answered yet)" : box.Text.Trim())}").AppendLine();
			}

			return all.ToString().TrimEnd();
		}

		var copies = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

		if (context.Trim().Length > 0) {
			copies.Children.Add(new TextBlock { Text = "The AI's answer so far", FontSize = 12, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
			copies.Children.Add(CopyButton("Copy", "Copy the AI's answer so far", () => context.Trim()));
		}

		copies.Children.Add(CopyButton("Copy all", "Copy the AI's answer so far and every question, with what you've typed", AllText));
		panel.Children.Add(copies);

		// What the AI said before asking - the question's context - to read
		// (or copy) while you answer.
		if (context.Trim().Length > 0) {

			panel.Children.Add(new Border {
				CornerRadius = new CornerRadius(4),
				Padding = new Thickness(8, 6, 8, 6),
				BorderThickness = new Thickness(1),
				BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x44, 0x80, 0x80, 0x80)),
				Child = new ScrollViewer {
					MaxHeight = 260,
					VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
					HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
					Content = new TextBlock {
						Text = context.Trim(),
						TextWrapping = TextWrapping.Wrap,
						IsTextSelectionEnabled = true,
						FontSize = 12
					}
				}
			});
		}

		foreach (var question in questions) {
			var box = new TextBox { Text = question.Answer ?? "", PlaceholderText = "Your answer", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
			var item = new StackPanel { Spacing = 4 };
			item.Children.Add(new TextBlock { Text = question.Text, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
			item.Children.Add(box);
			panel.Children.Add(item);
			boxes.Add((question, box));
		}

		panel.Children.Add(new TextBlock {
			Text = "Your answers are added to this step's context and it's asked again. Later keeps the questions on the command.",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 11,
			Opacity = 0.6
		});

		// This step's permissions, set before it's asked again.
		var dialogPermissions = new Button { Content = "Permissions", FontSize = 12, Height = 28, MinHeight = 0, Padding = new Thickness(8, 0, 8, 0), HorizontalAlignment = HorizontalAlignment.Left };
		AttachStepPermissions(dialogPermissions, command, "this step");
		panel.Children.Add(dialogPermissions);

		var dialog = new ContentDialog {
			Title = questions.Count == 1 ? "The AI has a question" : $"The AI has {questions.Count} questions",
			Content = new ScrollViewer {
				Content = panel,
				MaxHeight = 480,
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
			},
			PrimaryButtonText = "Ask again",
			CloseButtonText = "Later",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = View.XamlRoot
		};

		// Room to read: wider than a dialog's usual 548 (the text wraps to it).
		dialog.Resources["ContentDialogMaxWidth"] = 860.0;

		// Stop all / Stop command closes it.
		using var closing = token.Register(() => View.DispatcherQueue.TryEnqueue(dialog.Hide));
		ContentDialogResult result;

		try {
			result = await dialog.ShowAsync();
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			// Another dialog is open: leave them on the card.
			return false;
		}

		var accepted = result == ContentDialogResult.Primary && !token.IsCancellationRequested;

		if (accepted) {
			foreach (var (question, box) in boxes) {
				question.Answer = string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
				question.Guessed = false;
			}
		}

		// The card shows them either way (answered or waiting).
		var index = entries.FindIndex(item => ReferenceEquals(item.Command, command));

		if (index >= 0) {
			ShowQuestions(entries[index].Entry, command);
		}

		return accepted;
	}

	// The card's last-output area: a summary line (✓/✕, exit code, when,
	// how long) and the output itself - an AI step's answer, a Worker step's
	// whole run. Optional parts, so an older CommandEntry.xaml still loads.
	private void ShowLastOutput(FrameworkElement entry, WorkerCommand command, bool running) {
		if (entry.FindName("OutputRow") is not FrameworkElement row) {
			return;
		}

		var summary = entry.FindName("OutputSummary") as TextBlock;
		var text = entry.FindName("OutputText") as TextBlock;
		var scroll = entry.FindName("OutputScroll") as ScrollViewer;
		var toggle = entry.FindName("OutputToggle") as Button;

		// Nothing to show: never run, or a new conversation (New) that hasn't
		// answered yet - the old answer stays out of sight.
		var newThreadWaiting = command.IsAi && command.Thread is not { Count: > 0 }
			&& (command.OutputCleared || command.PastThreads?.Any(past => past.Ended >= command.LastRun) == true);

		if (!running && (command.LastRun is null || newThreadWaiting)) {
			row.Visibility = Visibility.Collapsed;
			return;
		}

		row.Visibility = Visibility.Visible;
		var cleared = !running && command.OutputCleared;
		var isFolded = folded.Contains(command) || cleared;

		if (toggle is not null) {
			toggle.Content = isFolded ? "▸" : "▾";
		}

		if (summary is not null) {
			var lines = string.IsNullOrEmpty(command.LastOutput) ? 0 : command.LastOutput.Split('\n').Length;
			var ok = command.LastExitCode == 0;

			summary.Text = running
				? $"{SpinnerFrames[frame]} running…{(command.LastRun is { } before ? $"   (last run {before.LocalDateTime:HH:mm})" : "")}"
				: cleared ? $"Cleared {command.ClearedAt!.Value.LocalDateTime:yyyy-MM-dd HH:mm} - History has every output"
				: $"{(ok ? "✓" : "✕")} {(command.IsAi ? "AI answer" : "Output")} · exit {command.LastExitCode} · {command.LastRun!.Value.LocalDateTime:yyyy-MM-dd HH:mm:ss} · " +
					(lines == 0 ? "no output" : $"{lines} line{(lines == 1 ? "" : "s")}");

			var onLight = OnLightCard(entry) ? "OnLight" : "";

			if (!running && !cleared && entry is Border card
				&& (card.Resources.TryGetValue((ok ? "OkBrush" : "FailBrush") + onLight, out var brush) || card.Resources.TryGetValue(ok ? "OkBrush" : "FailBrush", out brush))
				&& brush is Brush color) {
				summary.Foreground = color;
			} else {
				summary.ClearValue(TextBlock.ForegroundProperty);
			}
		}

		if (text is not null) {
			// The end of a long one (Copy and History have all of it): long
			// text is slow to lay out, and every card would wait for it.
			var last = command.LastOutput ?? "";
			last = last.Length <= MaxCardOutput ? last : "(earlier part: Copy or History)" + System.Environment.NewLine + last[^MaxCardOutput..];
			TextLinks.Show(text, last.Length == 0 ? "(nothing printed)" : last, Host);   // file paths as links
			text.Opacity = running ? 0.5 : 1;
		}

		ShowOutputFork(entry, command, running);

		// The whole frame folds (an older visual without it: the scroll area),
		// and the row is measured again - hiding only the inside left the
		// frame on screen at its old size, empty.
		if (entry.FindName("OutputFrame") is FrameworkElement outputFrame) {
			outputFrame.Visibility = isFolded ? Visibility.Collapsed : Visibility.Visible;
			row.InvalidateMeasure();
		}

		if (scroll is not null) {
			scroll.Visibility = isFolded ? Visibility.Collapsed : Visibility.Visible;

			// The end of it is the interesting part - scrolled to once it's
			// been laid out again: straight after unfolding, its size is the
			// old one, and scrolling by that left it blank.
			if (!isFolded) {
				ScrollToEnd(scroll);
			}
		}
	}

	// Fork from here, under the shown answer: only when it is the current
	// conversation's latest AI answer, and it's showing (not folded, cleared
	// or being replaced by a run).
	private void ShowOutputFork(FrameworkElement entry, WorkerCommand command, bool running) {
		if (entry.FindName("OutputFork") is not Button fork) {
			return;
		}

		var hasAnswer = command.IsAi && command.Thread is { } thread && thread.Any(turn => turn.Role == ThreadEntry.Ai);
		var showing = !running && !command.OutputCleared && !folded.Contains(command);
		fork.Visibility = hasAnswer && showing ? Visibility.Visible : Visibility.Collapsed;
	}

	private void ShowLastOutputAt(int index, bool running) {
		if (index >= 0 && index < entries.Count) {
			ShowLastOutput(entries[index].Entry, entries[index].Command, running);
		}
	}

	// The shown worker's file, watched: a run started before this panel was
	// reloaded (a panels rebuild) saves its results through the old panel
	// code, whose ResultSaved this one never hears - the file changing is
	// how its answer still reaches the card.
	private FileSystemWatcher? fileWatcher;
	private int watchVersion;

	private void WatchFile() {
		fileWatcher?.Dispose();
		fileWatcher = null;

		if (path is not { } watched || Path.GetDirectoryName(Path.GetFullPath(watched)) is not { } folder || !Directory.Exists(folder)) {
			return;
		}

		try {
			fileWatcher = new FileSystemWatcher(folder, Path.GetFileName(watched)) {
				NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
			};

			fileWatcher.Changed += (_, _) => FileChangedSoon(watched);
			fileWatcher.Created += (_, _) => FileChangedSoon(watched);
			fileWatcher.Renamed += (_, _) => FileChangedSoon(watched);
			fileWatcher.EnableRaisingEvents = true;
		}
		catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException) {
			fileWatcher = null;
		}
	}

	// Saves come in bursts (and the file may still be being written): once it's quiet.
	private void FileChangedSoon(string watched) {
		var mine = Interlocked.Increment(ref watchVersion);

		_ = Task.Delay(400).ContinueWith(_ => {
			if (mine == Volatile.Read(ref watchVersion) && !disposedPanel) {
				OnResultSavedAnyThread(watched);
			}
		}, TaskScheduler.Default);
	}

	private void OnResultSavedAnyThread(string saved) {
		var queue = View.DispatcherQueue;

		if (queue.HasThreadAccess) {
			OnResultSaved(saved);
		} else {
			queue.TryEnqueue(() => OnResultSaved(saved));
		}
	}

	private static bool SameSettings(AiStepSettings? a, AiStepSettings? b) {
		a ??= new AiStepSettings();
		b ??= new AiStepSettings();

		return a.CompactAtTokens == b.CompactAtTokens && a.CompactModelOnly == b.CompactModelOnly && a.CompactModel == b.CompactModel
			&& a.SubWorkers == b.SubWorkers && a.GuessAnswers == b.GuessAnswers;
	}

	// A worker run by another (or by this one, from the file) saved results:
	// if it's the one showing, take them in - without touching edits.
	private void OnResultSaved(string saved) {
		if (path is null || worker is null || !string.Equals(Path.GetFullPath(saved), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		WorkerFile disk;

		try {
			disk = WorkerFile.Load(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return;
		}

		// Switched to another version elsewhere (the terminal, a parent
		// worker's switch): every step moved - shown afresh.
		if (disk.Version != worker.Version && running is null) {
			var shown = path;
			worker = null;
			Open(shown);
			return;
		}

		// The run state the runner keeps in the file - so an autosave of
		// this copy never wipes a pause, and the header shows it.
		(worker.ResumeAt, worker.ResumeWorker, worker.ResumeVariables, worker.LastResult, worker.LastResultAt) =
			(disk.ResumeAt, disk.ResumeWorker, disk.ResumeVariables, disk.LastResult, disk.LastResultAt);

		// Permissions changed in the Permissions panel: an autosave of this
		// copy keeps them, and the header shows them.
		(worker.Unsafe, worker.Permissions) = (disk.Unsafe, disk.Permissions);

		// TL;DRs the terminal kept in the file, and its versions: an autosave of this copy keeps them.
		worker.Tldrs = disk.Tldrs;
		(worker.Version, worker.Versions) = (disk.Version, disk.Versions);

		// A run going on (one this window didn't start - from before a
		// panels reload): shown as running until it ends.
		(worker.RunningSince, worker.RunningProcess) = (disk.RunningSince, disk.RunningProcess);
		ShowEnabled();

		for (var index = 0; index < Math.Min(disk.Commands.Count, worker.Commands.Count); index++) {
			var (mine, theirs) = (worker.Commands[index], disk.Commands[index]);

			// The gear line's settings (the command window's prompt row sets the first AI step's):
			// taken in, so an autosave of this copy keeps them, and the line shows them.
			if (mine.Render() == theirs.Render() && !SameSettings(mine.Settings, theirs.Settings)) {
				mine.Settings = theirs.Settings?.Copy();

				foreach (var (line, gear, command) in cardSettings.Where(card => ReferenceEquals(card.Command, mine)).ToList()) {
					line.Refresh();
					AiStepSettingsLine.PaintGear(gear, command.Settings, settingsOpen.Contains(command));
				}
			}

			if (mine.Render() == theirs.Render() && theirs.LastRun is not null && theirs.LastRun != mine.LastRun) {
				(mine.LastOutput, mine.LastExitCode, mine.LastRun, mine.Questions, mine.Todos) = (theirs.LastOutput, theirs.LastExitCode, theirs.LastRun, theirs.Questions, theirs.Todos);
				mine.Downloads = theirs.Downloads;
				(mine.Thread, mine.PastThreads, mine.PendingReply) = (theirs.Thread, theirs.PastThreads, theirs.PendingReply);
				(mine.ThreadNumber, mine.ThreadStarted) = (theirs.ThreadNumber, theirs.ThreadStarted);
				(mine.Thread, mine.PendingReply) = (theirs.Thread, theirs.PendingReply);
				mine.Files = theirs.Files;
				ShowLastOutputAt(index, running: index == activeIndex);

				// The reply it sent: out of the Respond box (one typed since stays).
				if (index < entries.Count && entries[index].Entry.FindName("ReplyBox") is TextBox replyBox
					&& theirs.PendingReply is null && replyBox.Text.Trim().Length > 0
					&& theirs.Thread?.LastOrDefault(turn => turn.Role == ThreadEntry.You) is { } sent
					&& string.Equals(sent.Text.Trim(), replyBox.Text.Trim(), StringComparison.Ordinal)) {

					replyBox.Text = "";
					mine.PendingReply = null;
				}

				// The files that went with it: off the reply too.
				if (theirs.PendingAttachments is null && mine.PendingAttachments is not null) {
					mine.PendingAttachments = null;

					if (index < entries.Count && entries[index].Entry.FindName("ReplyAttachments") is StackPanel replyFiles) {
						replyFiles.Children.Clear();
						replyFiles.Visibility = Visibility.Collapsed;
					}
				}

				if (index < entries.Count) {
					ShowTodos(entries[index].Entry, mine);
					ShowDownloads(entries[index].Entry, mine);
				}
			}
		}

		// Where it's paused (and so which card waits on you) may have moved.
		foreach (var (entry, _, _, _, command) in entries) {
			ShowQuestions(entry, command);
		}
	}

	// wide: the card's place under the line for an AI instruction too long for it (WideText).
	private FrameworkElement BuildBlock(WorkerCommand command, CommandBlock block, Action updatePreview, Border? wide = null) {
		var element = Host.LoadVisual("Workers/CommandBlock.xaml");
		var frame = element.FindName("Frame") as Border ?? element as Border;
		var kind = PartOf<ComboBox>(element, "Kind");
		var text = PartOf<TextBox>(element, "Text");
		ScrollViewer? row = null;   // the sideways-scrolling row the blocks are in (FitWidth)
		Panel? home = null;         // where the text area sits in the part (Place)
		var homeIndex = 0;
		var below = false;          // the area is under the line now
		var rest = 140d;
		var alignment = HorizontalAlignment.Left;

		// Every part is a text area (Templates/TextArea.xaml), so they scroll
		// the same; only an AI instruction takes Enter for a new line.
		var area = TextArea.Apply(text, Host, multiline: block.Kind == BlockKinds.Ai);

		void Paint() {
			if (frame?.Resources.TryGetValue(block.Kind, out var brush) == true && brush is Brush color) {
				frame.BorderBrush = color;
			}

			text.PlaceholderText = block.Kind switch {
				BlockKinds.Command => "program, e.g. git",
				BlockKinds.Flag => "e.g. --name",
				BlockKinds.Operator => "| > >> && ||",
				BlockKinds.Ai => "instruction for the AI",
				BlockKinds.Worker => "worker name(s), or * for all the others",
				BlockKinds.Folder => "project folder, e.g. C:\\Work\\MyGame",
				_ => "value, or name=value for a variable"
			};

			// An AI instruction is prose: Enter starts a new line and the area
			// grows taller; a long line scrolls inside it (as wide as the card
			// allows - FitWidth). The other kinds are one line of a command.
			var prose = block.Kind == BlockKinds.Ai;
			TextArea.SetMultiline(text, prose);
			area.MinWidth = prose ? 240 : 70;
			FitWidth();
		}

		// The blocks sit in a row that scrolls sideways, where an area would
		// just keep getting wider instead of scrolling itself; so an AI area
		// is held to the room the row has (less the kind list, ✕ and +).
		void FitWidth() {
			// The row's room: its MaxWidth (set to what's left beside the
			// buttons - BuildCommand), else how wide it is; less this part's
			// kind list and ✕.
			var room = row is null ? 0
				: !double.IsInfinity(row.MaxWidth) ? row.MaxWidth
				: row.ActualWidth;

			// The rest of the part (kind list, ✕, gaps, frame) as laid out;
			// before that, a guess on the large side so the ✕ isn't cut off.
			// (While the area is under the line, it's what it was before.)
			if (!below && element.ActualWidth > 0 && area.ActualWidth > 0) {
				rest = element.ActualWidth - area.ActualWidth;
			}

			var top = block.Kind == BlockKinds.Ai && room > 0
				? Math.Max(area.MinWidth, Math.Floor(room - rest - 2))
				: double.PositiveInfinity;

			Place(top);

			// Under the line it has the card's whole width.
			var max = below ? double.PositiveInfinity : top;

			if (Math.Abs(area.MaxWidth - max) >= 0.5 || double.IsInfinity(max) != double.IsInfinity(area.MaxWidth)) {
				area.MaxWidth = max;
			}
		}

		// An AI instruction longer than its room in the line (top) goes under
		// the line - the card's WideText - with the card's whole width; its
		// kind list and ✕ stay in the line. Back up once it fits again (a
		// little slack, so it doesn't jump back and forth at the edge).
		void Place(double top) {
			if (wide is null || (wide.Child is not null && !ReferenceEquals(wide.Child, area))) {
				return;
			}

			var want = false;

			if (block.Kind == BlockKinds.Ai && !double.IsInfinity(top)) {
				// The box is as wide as its longest line.
				text.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
				want = text.DesiredSize.Width > (below ? top - 12 : top);
			}

			if (want == below) {
				return;
			}

			var typing = text.FocusState != FocusState.Unfocused;
			var start = text.SelectionStart;
			var length = text.SelectionLength;

			if (want) {
				home ??= area.Parent as Panel;

				if (home is null) {
					return;
				}

				homeIndex = home.Children.IndexOf(area);
				home.Children.Remove(area);
				alignment = area.HorizontalAlignment;
				area.HorizontalAlignment = HorizontalAlignment.Stretch;
				wide.Child = area;
				wide.Visibility = Visibility.Visible;
			} else {
				wide.Child = null;
				wide.Visibility = Visibility.Collapsed;
				area.HorizontalAlignment = alignment;
				home!.Children.Insert(Math.Clamp(homeIndex, 0, home.Children.Count), area);
			}

			below = want;

			// Moved while you type: the caret stays where it was.
			if (typing) {
				text.DispatcherQueue.TryEnqueue(() => {
					text.Focus(FocusState.Programmatic);
					text.Select(Math.Min(start, text.Text.Length), Math.Min(length, Math.Max(0, text.Text.Length - start)));
				});
			}
		}

		// The kind list's width changes with the kind picked.
		kind.SizeChanged += (_, _) => FitWidth();

		area.Loaded += (_, _) => {
			if (row is not null) {
				return;
			}

			// Up past the area's own ScrollViewer to the row's.
			for (DependencyObject? parent = VisualTreeHelper.GetParent(area); parent is not null; parent = VisualTreeHelper.GetParent(parent)) {
				if (parent is ScrollViewer scroller) {
					row = scroller;
					row.SizeChanged += (_, _) => FitWidth();
					break;
				}
			}

			FitWidth();
		};

		kind.ItemsSource = BlockKinds.All.Select(BlockKinds.Label).ToList();
		kind.SelectedIndex = Math.Max(0, Array.IndexOf(BlockKinds.All, block.Kind));
		kind.SelectionChanged += (_, _) => {
			block.Kind = BlockKinds.All[Math.Max(0, kind.SelectedIndex)];
			Paint();
			updatePreview();
			Changed(render: false);
		};

		text.Text = block.Text;
		text.TextChanged += (_, _) => {
			block.Text = text.Text;
			updatePreview();
			Changed(render: false);
			FitWidth();
		};

		PartOf<Button>(element, "Remove").Click += (_, _) => {
			command.Blocks.Remove(block);
			Changed(render: true);
		};

		Paint();
		return element;
	}

	private void Move(WorkerFile file, int from, int to) {
		(file.Commands[from], file.Commands[to]) = (file.Commands[to], file.Commands[from]);
		Changed(render: true);
	}

	// --- running -------------------------------------------------------------

	// Run is Stop all while something runs.
	// firstIndex: where commands[0] is in the worker (one command run alone:
	// it doesn't pause or change the worker's state). resume: carry on from
	// where Exit paused it.
	// reply: you sent a reply (Send, Send & continue), which runs even while
	// the worker is turned off - the eye is for runs nobody's watching.
	private async Task RunAsync(IReadOnlyList<WorkerCommand> commands, string title, int firstIndex = 0, bool resume = false, bool reply = false) {
		if (running is not null) {
			running.Cancel();
			return;
		}

		// A run of it from before this window was loaded again is still going: not a second one.
		if (RunningElsewhere) {
			Host.Report("This worker is still running (a run that started before this window was loaded again) - its answer shows here when it's done.", isError: false);
			return;
		}

		var whole = firstIndex == 0 && worker is not null && commands.Count == worker.Commands.Count;

		if (path is null) {
			return;
		}

		if (worker?.Disabled == true && !reply) {
			Append($"--- {FileStem(worker.Name)} is turned off: turn it on with the eye to run it (replies still go) ---");
			return;
		}

		saveTimer?.Stop();
		Save();

		var source = new CancellationTokenSource();
		running = source;
		runningWhole = whole;
		runningPath = path;
		runText.Clear();

		if (!outputRevealed) {
			outputRevealed = true;
			Host.Output.Show();
		}
		var runButton = Part<Button>("Run");
		ShowRunState();

		if (OptionalPart<Button>("StopCommand") is { } stopCommand) {
			stopCommand.Visibility = Visibility.Visible;
		}

		spinner?.Start();
		Host.Shared.Post(WorkerKeys.Status, "running");

		var queue = View.DispatcherQueue;
		var workerFolder = Path.GetDirectoryName(path)!;

		// Lines written on the UI thread (the runner's own, between commands)
		// go in at once; a process's lines come from other threads and queue
		// up behind them - so every line lands in the order it was written.
		void Line(string text) {
			if (queue.HasThreadAccess) {
				Append(text);
			} else {
				queue.TryEnqueue(() => Append(text));
			}
		}

		var runner = new WorkerRunner(
			workerFolder,
			(line, _) => Line(line),
			(prompt, input, token) => Host.AskAiAsync(prompt, input, workerFolder, token),
			workerPath: path) {
			TrackState = whole,
			FirstIndex = firstIndex,
			IgnoreDisabled = reply,
			RunTitle = title,
			CommandChanged = (index, started) => OnCommandChanged(index + firstIndex, started),
			CommandFinished = index => {
				ShowLastOutputAt(index + firstIndex, running: false);

				if (index + firstIndex < entries.Count) {
					ShowQuestions(entries[index + firstIndex].Entry, entries[index + firstIndex].Command);
				}
			},
			WorkerState = OnWorkerState,
			AskUser = AskUserAsync,
			Call = (name, payload, token) => Host.CallAsync(name, payload, token),

			// "Stop at N% Claude usage": asked before a plan's sub-workers run (the permissions).
			UsageStop = (percent, token) => WorkerUsage.WhyStopAsync(percent, (name, payload, cancel) => Host.CallAsync(name, payload, cancel), token)
		};

		activeRunner = runner;

		// One command on its own (▶, Ask again, a reply) still gets the
		// worker's variables (url=...): they're part of the worker, not of
		// whichever commands happen to run.
		if (worker is not null) {
			foreach (var (name, value) in worker.Commands.SelectMany(command => command.VariableBlocks)) {
				runner.Variables[name] = value;
			}

			// And its project (a Folder step).
			runner.UseProjectOf(worker.Commands);
		}

		Append($"--- {title} ({DateTime.Now:HH:mm:ss}) ---");
		var started = DateTime.Now;
		var ended = "stopped";

		try {
			var exitCode = await runner.RunAsync(commands, source.Token, resume);
			Append($"--- finished, exit code {exitCode} ---");
			Host.Shared.Post(WorkerKeys.ExitCode, exitCode);
			// The Claude usage cap (the permissions' Stop at N%) isn't a failure: it stopped, to run again later.
			var capped = exitCode == WorkerRunner.UsageStoppedExitCode;
			Host.Shared.Post(WorkerKeys.Status, exitCode == 0 ? "done" : capped ? "stopped" : "failed");
			ended = exitCode == 0 ? "done" : capped ? "stopped, Claude usage at the cap" : $"failed, exit {exitCode}";
		}
		catch (WorkerPausedException) when (whole) {
			Append("--- paused: an AI step is waiting on you - reply under its output, then Send & continue ---");
			Host.Shared.Post(WorkerKeys.Status, "paused");
			ended = "paused, waiting on you";
		}
		catch (OperationCanceledException) when (runner.Exited && whole) {
			Append("--- paused: Resume carries on from there ---");
			Host.Shared.Post(WorkerKeys.Status, "paused");
			ended = "paused";
		}
		catch (OperationCanceledException) {
			Append("--- stopped ---");
			Host.Shared.Post(WorkerKeys.Status, "stopped");
			ended = "stopped";
		}
		catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) {
			Append($"--- couldn't run: {exception.Message} ---");
			Host.Shared.Post(WorkerKeys.Status, "failed");
			ended = "couldn't run";
		}
		finally {
			running = null;
			runningWhole = false;
			activeRunner = null;
			activeIndex = -1;
			source.Dispose();
			spinner?.Stop();

			if (OptionalPart<Button>("StopCommand") is { } stopButton) {
				stopButton.Visibility = Visibility.Collapsed;
			}

			// Whatever didn't report its end (stopped mid-way) isn't running.
			activity.Clear();
			Host.Shared.Post(WorkerKeys.Activity, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
			ShowEnabled();
			ShowActiveCommand();
			ShowActivity();
		}

		// Lines still queued from the process land before this.
		var runOutput = runText.ToString();
		var heading = $"{TerminalGroups.WorkerPrefix}{title} · {ended} · {DateTime.Now - started:h\\:mm\\:ss}";
		queue.TryEnqueue(DispatcherQueuePriority.Low, () => {
			Host.Shared.Post(WorkerKeys.Output, output.ToString());
			_ = SendToTerminalAsync(heading, runOutput, workerFolder);
		});
	}

	// The run's output, as its own group in the terminal it ran through
	// (the active command window's Shell - the one its AI steps use): the
	// command window folds it ("terminal.group"; TerminalGroups). Skipped
	// quietly when there's no command window or its Core is older.
	private async Task SendToTerminalAsync(string heading, string text, string folder) {
		if (text.Trim().Length == 0) {
			return;
		}

		var payload = new System.Text.Json.Nodes.JsonObject { ["heading"] = heading, ["text"] = text.TrimEnd(), ["folder"] = folder };

		try {
			await Host.CallAsync("terminal.group", payload.ToJsonString(), CancellationToken.None);
		}
		catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException or TimeoutException) {
			// No command window, or a Core without terminal.group: the Worker window still has it.
		}
	}

	// Lines arrive one by one; the screen catches up once per batch.
	// A line of the run going now (or a note). Shown in Output only while
	// the worker on screen is the one running.
	private void Append(string line) {
		if (running is not null) {
			runText.AppendLine(line);
		}

		logChunk.AppendLine(line);

		if (running is null || SamePath(runningPath, path)) {
			output.AppendLine(line);

			if (output.Length > MaxOutput) {
				output.Remove(0, output.Length - MaxOutput);
			}
		}

		if (!outputQueued) {
			outputQueued = true;
			View.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => {
				outputQueued = false;
				ShowOutput();

				// The same lines onto the output log (the Workers list shows
				// it), kept in the shared values whether or not that's open.
				if (logChunk.Length > 0) {
					var next = (Host.Shared.Read<string>(WorkerKeys.Log) ?? "") + logChunk;
					logChunk.Clear();
					Host.Shared.Post(WorkerKeys.Log, next.Length > MaxLog ? next[^MaxLog..] : next);
				}
			});
		}
	}

	private void ShowOutput() {
		// The end only: a long output takes the window a long time to lay out. History has every run.
		var text = output.Length <= MaxShownOutput
			? output.ToString()
			: "(earlier output: History)" + Environment.NewLine + output.ToString(output.Length - MaxShownOutput, MaxShownOutput);

		Host.Output.Replace(text);   // the panel's output pane: file paths are links, it follows the end
	}

	// To the end of a scroll area after its next layout (not now: its size
	// may not be measured yet, e.g. just shown again).
	private void ScrollToEnd(ScrollViewer scroll) {
		View.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => {
			if (!disposedPanel && scroll.Visibility == Visibility.Visible) {
				scroll.UpdateLayout();
				scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
			}
		});
	}

	// A fold button's label: a large arrow (DOWN open, RIGHT folded), then the text.
	internal static StackPanel FoldLabel(bool folded, string text) {
		var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
		label.Children.Add(new TextBlock { Text = folded ? "▸" : "▾", FontSize = FoldArrowSize, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 2) });
		label.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
		return label;
	}

	internal const double FoldArrowSize = 17;
}
