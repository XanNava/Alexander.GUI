using System.Collections.ObjectModel;

using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Alexander.Gui.Panels.Command;

// Whether a line of output is a warning or an error - counted once per
// line, however many such words it has; an error line isn't also counted
// as a warning. Build summaries that say there are none ("0 Error(s)",
// "no warnings") don't count. A line the window marks as an error
// (the Shell's error output) is one.
internal static partial class Severity {
	public const int None = 0;
	public const int Warning = 1;
	public const int Error = 2;

	[System.Text.RegularExpressions.GeneratedRegex(@"\b(?:0|no)\s+(?:warnings?|errors?)(?:\(s\))?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
	private static partial System.Text.RegularExpressions.Regex NoneSaid();

	[System.Text.RegularExpressions.GeneratedRegex(@"\b(?:errors?|err|fail(?:ed|s|ure)?|exceptions?|fatal|unhandled)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
	private static partial System.Text.RegularExpressions.Regex ErrorWords();

	[System.Text.RegularExpressions.GeneratedRegex(@"\b(?:warn(?:ing|ings)?|wrn)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
	private static partial System.Text.RegularExpressions.Regex WarningWords();

	// Where the warning and error words are in text (what Of counts), to
	// highlight them: start, length and which.
	public static IEnumerable<(int Start, int Length, int Level)> Words(string text) {
		// Blanked, not removed, so positions stay where they are in text.
		var said = NoneSaid().Replace(text, match => new string(' ', match.Length));

		foreach (System.Text.RegularExpressions.Match match in ErrorWords().Matches(said)) {
			yield return (match.Index, match.Length, Error);
		}

		foreach (System.Text.RegularExpressions.Match match in WarningWords().Matches(said)) {
			yield return (match.Index, match.Length, Warning);
		}
	}

	public static int Of(string text, CommandLineKind kind) {
		if (kind == CommandLineKind.Echo) {
			return None;
		}

		if (kind == CommandLineKind.Error) {
			return Error;
		}

		var said = NoneSaid().Replace(text, " ");
		return ErrorWords().IsMatch(said) ? Error : WarningWords().IsMatch(said) ? Warning : None;
	}
}

// Command window - logic: what you see and type into in a command window.
// The GUI's CommandPanel keeps the Shell, the output and the history, and
// shows this inside itself (IPanelHost.CommandSession is that window), so
// this reloads while the Shell keeps running. Not in View > Panels: it
// only makes sense inside a command window.
//
// The output: search (only matching lines, each match highlighted;
// Aa for match case), lines that slide sideways, picking and copying lines.
// The input: Enter runs, ↑/↓ history, and the Shell's suggestions as grey
// text after the caret (Tab takes the next word, Shift+Tab the next
// suggestion, Shift+Space all of it, Esc dismisses).
[Panel("command", "Command window", Xaml = "Command/CommandWindowPanel.xaml", IsTool = false, Listed = false, Icon = 0xE756, Group = PanelGroup.Application)]
public sealed partial class CommandWindowPanel : PanelLogic {

	private Grid headerBar = null!;
	private TextBlock headerText = null!;
	private TextBlock searchCount = null!;
	private TextBox searchBox = null!;
	private ToggleButton matchCase = null!;
	private ToggleButton highlightOnly = null!;
	private Button previousMatch = null!;
	private Button nextMatch = null!;
	private Button copyButton = null!;
	private Button restartButton = null!;
	private Button viewsButton = null!;
	private ListView output = null!;
	private TextBlock measurer = null!;
	private Grid inputBar = null!;
	private TextBlock prompt = null!;
	private TextBox input = null!;
	private Grid ghostHost = null!;
	private TextBlock ghost = null!;
	private readonly Run ghostTyped = new();
	private readonly Run ghostRest = new();
	private readonly TranslateTransform ghostScroll = new();

	// Every line (allLines) and the ones shown: all, or the search's matches.
	private readonly List<OutputLine> allLines = [];
	private ObservableCollection<OutputLine> lines = [];

	// The start-up entry's own line (not one of the window's): the Shell and
	// Core starting go under it, collapsed until opened.
	private readonly CommandLine startSource = new("Shell start-up", CommandLineKind.Echo);

	// The commands whose output is hidden (by the window's own lines, so it
	// lasts through a theme change; a reload of this panel forgets it).
	private readonly HashSet<CommandLine> collapsed = new(ReferenceEqualityComparer.Instance);

	// Worker-run groups already folded once (TerminalGroups), so a rebuild
	// doesn't fold one you opened.
	private readonly HashSet<CommandLine> autoFolded = new(ReferenceEqualityComparer.Instance);

	private string search = "";
	private FontFamily font = new("Consolas");
	private double fontSize = 13;

	private IReadOnlyList<string> candidates = [];

	private string lastPaint = "";

	// --- the services and the desktop (first in the output) --------------------------

	// Two groups above the worker list, kept up to date by themselves:
	//   [svc] services - what the Shell is running (the game capture, the
	//                    encoder, folder services...): a row each, with a
	//                    dot (running / off / can't) and what it's doing.
	//   [app] desktop  - the applications with a window on the desktop: a
	//                    facade over each (its name, state, memory, title,
	//                    and what Alexander knows about it).
	// Like the worker rows they aren't the window's lines: they stay when it
	// is cleared and are left out of trimming. They're read only while this is
	// the window showing and Alexander is in front - never while you're in a game.
	private readonly List<OutputLine> systemRows = [];
	private readonly HashSet<OutputLine> systemRowSet = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<string, OutputLine> systemByKey = new(StringComparer.Ordinal);
	private readonly Dictionary<string, bool> systemFolded = new(StringComparer.Ordinal);
	private List<DesktopAppInfo> desktopApps = [];

	private string systemShape = "";

	// --- the worker list (at the top of the output) ------------------------------

	// Every worker (.wrk) in this window's folder, as a folded group at the
	// top: its name, version and last run, with its saved ERR / TODO / Q
	// counts at the right (WorkerFile.Summary). Its output - the last run in
	// its log - is read only when you first open it. Kept up to date as
	// workers are saved, added or removed, and when the folder changes.
	// These rows aren't the window's lines: they're the panel's own, kept
	// first in allLines (workerRows) and left out of trimming.
	private readonly List<OutputLine> workerRows = [];
	private readonly HashSet<OutputLine> workerRowSet = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<string, DateTimeOffset?> workerRunsSeen = new(StringComparer.OrdinalIgnoreCase);

	// Read once per change of the file (the terminal rebuilds its rows often).
	private readonly Dictionary<string, (DateTime Written, string Prompt, bool SettingsSet)> promptCache = new(StringComparer.OrdinalIgnoreCase);

	// The workers whose gear (at the end of the prompt row) is open: their settings row shows under it.
	// Kept when the rows are made again (the terminal does that often), not between sessions.
	private readonly HashSet<string> openSettings = new(StringComparer.OrdinalIgnoreCase);

	private readonly Dictionary<OutputLine, (bool Disabled, Workers.WorkerSummary Summary)> workerInfos = new(ReferenceEqualityComparer.Instance);

	// The workers table's columns and their sizing (Shared\TableView.cs: the same grips as every TableView): its own
	// width per column is measured in LayoutWorkerCells, dragged widths live in ColumnWidths.Widths.
	private readonly TableColumns workerColumnSet = new();

	// The columns at the right of each worker: its label in the ledger (cut
	// to the column's width), what it means (the ledger's hover tip), and
	// each worker's value and tip.
	private static readonly (string Label, string Meaning, Func<(bool Disabled, Workers.WorkerSummary Summary), string> Value, Func<(bool Disabled, Workers.WorkerSummary Summary), string> Tip)[] WorkerColumns = [
		("Version", "Version: the worker's own version once it has versions (New / Fork in the Worker window - every step and sub-worker together); before that, the conversation version of its AI step that ran last. - when it has none yet.",
			info => info.Summary.Version is { } version ? $"v{version} ▾" : "-",
			info => info.Summary.Version is not { } version ? "No AI step has run yet"
				: info.Summary.OwnVersion ? $"The worker's version {version} - click to switch it (and its sub-workers) to another"
				: $"Version {version} of its last-run AI step - click for its other versions"),
		("Last run", "Last run: when any of its commands last ran.",
			info => info.Summary.LastRun is { } ran ? ran.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "never",
			info => info.Summary.LastRun is { } ran ? $"Last ran {ran.LocalDateTime:dddd yyyy-MM-dd HH:mm:ss}" : "Never run"),
		("State", "State: on, or off (turned off with the eye: it won't run).",
			info => info.Disabled ? "off" : "on",
			info => info.Disabled ? "Turned off: it won't run, not even from another worker" : "On"),
		("Errors", "Errors: how many of its commands failed the last time they ran.",
			info => info.Summary.Errors.ToString("N0"),
			info => $"{info.Summary.Errors:N0} command{(info.Summary.Errors == 1 ? "" : "s")} failed last time"),
		("To do", "To do: TODO steps its AI steps left open.",
			info => info.Summary.Todos.ToString("N0"),
			info => $"{info.Summary.Todos:N0} open TODO step{(info.Summary.Todos == 1 ? "" : "s")}"),
		("Questions", "Questions: questions its AI steps asked that wait on your answer.",
			info => info.Summary.Questions.ToString("N0"),
			info => $"{info.Summary.Questions:N0} unanswered question{(info.Summary.Questions == 1 ? "" : "s")}"),
		("Cost", "Cost: what all its runs' AI requests cost (its log's usage lines added up; runs of its sub-workers from it included).",
			info => info.Summary.Cost is decimal spent and > 0 ? AiCost.Money(spent) : "-",
			info => info.Summary.Cost is decimal spent and > 0 ? $"Its runs' AI requests cost {AiCost.Money(spent)} in all" : "No AI request cost yet"),
		("Time", "Time: spent on its runs - each run's own time plus half of the gap before and after it (a gap longer than the gear's limit is a break; sleep mode never counts). Runs from before start times were kept count only their gaps.",
			info => info.Summary.Stats is { Time: var time } && time > TimeSpan.Zero ? WorkTime.Format(time) : "-",
			info => info.Summary.Stats is { Time: var time } && time > TimeSpan.Zero ? $"{WorkTime.Format(time)} spent on its runs (its own time plus half of each gap around them)" : "No time counted yet")
	];

	private double columnsNameEnd = 300;

	private (double Cells, double Slots, double Err) columnsAt = (300, 600, 700);

	private DateTime lastWorkerAdded = DateTime.MinValue;

	public override PanelSettingsPage? SettingsPage { get; } = new("Terminal", PanelIcon.Gear, [
		new PanelSetting(AutoShowErrorsKey, "Auto show errors", "on", [
			new PanelSettingChoice("on", "On", "A TL;DR's Errors open by themselves"),
			new PanelSettingChoice("off", "Off", "They stay closed until you click them")
		], "In a TL;DR, its Errors (n). One you opened or closed by hand stays as you left it."),
		new PanelSetting(GapLimitKey, "Time between steps", "30", [
			new PanelSettingChoice("10", "Up to 10 minutes"),
			new PanelSettingChoice("30", "Up to 30 minutes"),
			new PanelSettingChoice("60", "Up to an hour"),
			new PanelSettingChoice("all", "All of it", "Every gap counts, however long")
		], "Half the time between two commands (or two runs of a worker) counts for each. A longer gap is a break. Sleep mode (top right of the window) never counts."),
		new PanelSetting(ClaudeAppKey, "Claude app", "on", [
			new PanelSettingChoice("on", "Use its window when it's open", "AI steps and TL;DRs are pasted into the chat showing in the Claude app, and its reply is read back - no API request"),
			new PanelSettingChoice("off", "Always the API", "The Claude app is left alone")
		], "For every window: workers' AI steps and TL;DRs. It takes the Claude window to the front only to paste and press Enter, then gives the front back to the window you were in and lets Claude answer behind it (a minimized window is put back, without the focus: it has to stay drawn). If the chat shows no sign of life, or a long reply has to be scrolled to be read, Claude comes forward again until it's read. The answer shows here once Claude has finished."),
		new PanelSetting(CopyLimitKey, "Long copies", ClipboardFile.DefaultLimit.ToString(), [
			new PanelSettingChoice("20000", "Over 20,000 characters"),
			new PanelSettingChoice("50000", "Over 50,000 characters"),
			new PanelSettingChoice("200000", "Over 200,000 characters"),
			new PanelSettingChoice("off", "Never", "Always the clipboard, however long")
		], "Copying more than this many characters (Copy all output, or picked lines) saves them as a .txt file in Alexander's clipboard folder (%AppData%\\Alexander\\clipboard) and copies the file's path instead - a huge paste freezes or cuts a chat box or an editor. Files there are cleared after a week.")
	]);

	// The cost / time slots of command rows: how wide (LayoutWorkerCells
	// sets them with the columns), the longest texts they hold now, and the
	// longest the last layout made room for.
	private (double Cost, double Time) slotWidths = (60, 60);

	private (int Cost, int Time) slotLaidOut = (-1, -1);

	// For the debug snapshot: how the output list is scrolled (offset, how far it can go, the extent, the viewport), kept
	// up to date as it scrolls and resizes - so "where did the top rows go" can be answered from app-state.json.
	private string listScroll = "(not measured yet)";

	private const double DragThreshold = 6;
	private const double WheelStep = 48;
	private const int MaxMarksPerLine = 200;

	private ICommandSession? session;

	private ScrollViewer? inputScroller;
	private Brush? matchBrush;
	private Brush? errorWordBrush;
	private Brush? warningWordBrush;

	private OutputLine? currentCommand;   // the latest command: new output goes under it

	public CommandWindowPanel() {
		collapsed.Add(startSource);
	}

	private int historyIndex;

	private int candidateIndex;
	private int completionRequest;
	private int copyFeedback;

	// What the highlighting has done (read in the GUI's state snapshot).
	private int rowsPrepared;
	private int rowsWaitedFor;
	private int rowsNotFound;
	private int marksPainted;

	private Action<IReadOnlyList<CommandLine>, int>? onLinesAdded;
	private Action? onLinesCleared;
	private Action? onStateChanged;

	protected override void OnAttached() {
		headerBar = Part<Grid>("HeaderBar");
		headerText = Part<TextBlock>("HeaderText");
		searchCount = Part<TextBlock>("SearchCount");
		searchBox = Part<TextBox>("SearchBox");
		matchCase = Part<ToggleButton>("MatchCase");
		highlightOnly = Part<ToggleButton>("HighlightOnly");
		previousMatch = Part<Button>("PreviousMatch");
		nextMatch = Part<Button>("NextMatch");
		copyButton = Part<Button>("CopyButton");
		restartButton = Part<Button>("RestartButton");
		viewsButton = Part<Button>("ViewsButton");
		output = Part<ListView>("Output");
		measurer = Part<TextBlock>("Measurer");
		inputBar = Part<Grid>("InputBar");
		prompt = Part<TextBlock>("Prompt");
		input = Part<TextBox>("Input");
		ghostHost = Part<Grid>("GhostHost");
		ghost = Part<TextBlock>("Ghost");
		Brush? Resource(string key) => View.Resources.TryGetValue(key, out var found) ? found as Brush : null;

		matchBrush = Resource("MatchBrush");
		errorWordBrush = Resource("ErrorWordBrush");
		warningWordBrush = Resource("WarningWordBrush");

		session = Host.CommandSession;

		if (session is null) {
			headerText.Text = "This view belongs inside a command window (File > New command window).";
			input.IsEnabled = false;
			return;
		}

		// The Shell is starting: its start-up group shows open, so what it and Core do is seen as it happens.
		if (Starting) {
			collapsed.Remove(startSource);
		}

		ApplyLook();
		Host.ThemeChanged += () => {
			ApplyLook();
			Rebuild();
		};

		HookHeader();
		HookOutput();
		HookInput();
		WireOutputArea();
		HookWorkers();
		HookColumnDrag();
		WatchListScroll();
		HookTimes();
		HookSystem();
		HookTail();

		// The window's own events: unhooked in Dispose (only the host's are
		// dropped by themselves), so a replaced generation can unload.
		onLinesAdded = OnLinesAdded;
		onLinesCleared = () => {
			allLines.Clear();
			lines.Clear();
			collapsed.Clear();
			currentCommand = null;
			tailRow = null;

			// The worker list stays (it isn't the window's output).
			LoadWorkers();
			ShowMatching();
			UpdateTimes();
			SyncTail();
		};
		onStateChanged = () => {
			ShowState();
			UpdateTimes();   // a command may have finished
		};
		session.LinesAdded += onLinesAdded;
		session.LinesCleared += onLinesCleared;
		session.StateChanged += onStateChanged;

		// Not shown until the list has settled at the newest output (below):
		// otherwise the first frames are rows still being built (black, or
		// the top of the output) before it jumps to the end.
		output.Opacity = 0;
		Rebuild(staged: true);
		ShowState();

		// Docking re-parents the window: back at the newest output, typing.
		View.Loaded += (_, _) => {
			RevealWhenSettled();
			input.Focus(FocusState.Programmatic);
		};

		// Loading (the Shell starting, Core building) takes no input and disables the window,
		// which drops the keyboard focus: typing again when it's over.
		Host.Input.BlockedChanged += () => {
			if (!Host.Input.IsBlocked) {
				input.Focus(FocusState.Programmatic);
			}
		};

		// Never left hidden, whatever happens to the events above.
		_ = Task.Delay(700).ContinueWith(_ => View.DispatcherQueue.TryEnqueue(() => output.Opacity = 1), TaskScheduler.Default);
	}

	// The output hidden, scrolled to the end once the list has laid out its
	// rows, painted, then shown - no flash of half-built rows or a jump.
	private void RevealWhenSettled() {
		output.Opacity = 0;
		ScrollToEnd();
		var queue = View.DispatcherQueue;

		queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => {
			output.UpdateLayout();
			ScrollToEnd();

			queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => {
				RepaintShownRows();
				output.Opacity = 1;
			});
		});
	}

	// --- the output's bar (like the Worker window's) ------------------------------

	private const string OutputAreaKey = "command.outputArea";
	private const double MinOutputHeight = 60;

	internal sealed class OutputAreaState {
		public double? Height { get; set; }
		public bool Minimized { get; set; }
	}

	// OutputGrip: drag to set the output's height (up = taller; the room
	// left goes above it, under the input). OutputMinimize folds it to its
	// bar. Clear empties this window's output; History opens the folder's
	// .terminal.log. Size and folding are kept (for every command window).
	private void WireOutputArea() {
		if (View is not Grid { RowDefinitions.Count: >= 5 } root) {
			return;
		}

		var state = Host.LoadState<OutputAreaState>(OutputAreaKey);
		var spaceRow = root.RowDefinitions[2];
		var outputRow = root.RowDefinitions[4];
		var defaultHeight = outputRow.Height;
		var defaultSpace = spaceRow.Height;

		// Folded, the bar goes up under the input line (the room left is
		// below it); open, the output fills down from the bar as before.
		void Apply() {
			if (OptionalPart<FrameworkElement>("OutputBox") is { } box) {
				box.Visibility = state.Minimized ? Visibility.Collapsed : Visibility.Visible;
			}

			spaceRow.Height = state.Minimized ? new GridLength(0) : defaultSpace;
			outputRow.Height = state.Minimized ? new GridLength(1, GridUnitType.Star)
				: state.Height is { } height ? new GridLength(height)
				: defaultHeight;

			if (OptionalPart<Button>("OutputMinimize") is { } button) {
				// Like the command groups: ▾ open, ▸ folded.
				button.Content = state.Minimized ? "▸" : "▾";
				ToolTipService.SetToolTip(button, state.Minimized ? "Show the output again" : "Fold the output up to this line");
			}

			if (OptionalPart<FrameworkElement>("OutputGrip") is { } gripBar) {
				gripBar.Visibility = state.Minimized ? Visibility.Collapsed : Visibility.Visible;
			}
		}

		if (OptionalPart<Button>("OutputMinimize") is { } minimize) {
			minimize.Click += (_, _) => {
				state.Minimized = !state.Minimized;
				Apply();
				Host.SaveState(OutputAreaKey, state);

				if (!state.Minimized) {
					ScrollToEnd();
				}
			};
		}

		if (OptionalPart<Button>("ClearOutput") is { } clear) {
			clear.Click += (_, _) => session?.ClearLines();
		}

		if (OptionalPart<Button>("OutputHistory") is { } history) {
			history.Click += (_, _) => {
				var log = Host.ActiveFolder is { Length: > 0 } folder ? Path.Combine(folder, ".terminal.log") : null;

				if (log is not null && File.Exists(log)) {
					PanelActions.OpenInEditor(Host, log);
				} else {
					Host.Report(log is null ? "No folder yet, so there's no .terminal.log to open." : $"There's no .terminal.log in {Path.GetDirectoryName(log)} yet.", isError: false);
				}
			};
		}

		// Dragging the bar above the output: up makes it taller.
		if (OptionalPart<FrameworkElement>("OutputGrip") is { } grip) {
			double? startY = null;
			var startHeight = 0.0;

			grip.PointerPressed += (_, e) => {
				startY = e.GetCurrentPoint(root).Position.Y;
				startHeight = OptionalPart<FrameworkElement>("OutputBox")?.ActualHeight ?? 200;
				grip.CapturePointer(e.Pointer);
				e.Handled = true;
			};

			grip.PointerMoved += (_, e) => {
				if (startY is not { } from) {
					return;
				}

				var most = Math.Max(MinOutputHeight, root.ActualHeight - headerBar.ActualHeight - inputBar.ActualHeight - 50);
				state.Height = Math.Clamp(startHeight - (e.GetCurrentPoint(root).Position.Y - from), MinOutputHeight, most);
				state.Minimized = false;
				Apply();
				e.Handled = true;
			};

			void EndDrag(PointerRoutedEventArgs e) {
				if (startY is null) {
					return;
				}

				startY = null;
				grip.ReleasePointerCapture(e.Pointer);
				Host.SaveState(OutputAreaKey, state);
			}

			grip.PointerReleased += (_, e) => EndDrag(e);
			grip.PointerCaptureLost += (_, e) => EndDrag(e);

			// Double-click: back to filling the window.
			grip.DoubleTapped += (_, _) => {
				state.Height = null;
				state.Minimized = false;
				Apply();
				Host.SaveState(OutputAreaKey, state);
			};
		}

		Apply();
	}

	public override void Dispose() {
		timesTimer?.Stop();
		systemTimer?.Stop();
		tailTimer?.Stop();
		CancelStaged();

		if (session is not null) {
			session.LinesAdded -= onLinesAdded;
			session.LinesCleared -= onLinesCleared;
			session.StateChanged -= onStateChanged;
		}

		Workers.WorkerFile.ResultSaved -= OnWorkerSavedAnyThread;
		workersTimer?.Stop();
		workersWatcher?.Dispose();
		workersWatcher = null;
		base.Dispose();
	}

	private bool desktopKnown;

	private OutputLine? servicesHeading;
	private OutputLine? desktopHeading;
	private DispatcherTimer? systemTimer;
	private int systemBusy;

	private void HookSystem() {
		systemTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
		systemTimer.Tick += (_, _) => _ = RefreshSystemAsync();
		systemTimer.Start();
		_ = RefreshSystemAsync();
	}

	private bool IsActiveWindow() {
		return SessionFolder() is { } folder && string.Equals(Host.ActiveFolder, folder, StringComparison.OrdinalIgnoreCase);
	}

	private async Task RefreshSystemAsync() {
		if (!IsActiveWindow() || !DesktopFeed.AlexanderIsInFront() || Interlocked.Exchange(ref systemBusy, 1) == 1) {
			return;
		}

		List<DesktopAppInfo>? apps = null;

		try {
			apps = await DesktopFeed.FetchAsync(Host, CancellationToken.None);
		}
		finally {
			var fetched = apps;

			if (!View.DispatcherQueue.TryEnqueue(() => {
				try {
					if (fetched is not null) {
						desktopApps = fetched;
						desktopKnown = true;
					}

					ApplySystem();
				}
				finally {
					Interlocked.Exchange(ref systemBusy, 0);
				}
			})) {
				Interlocked.Exchange(ref systemBusy, 0);
			}
		}
	}

	private List<DesktopAppInfo> SortedApps() {
		return [.. desktopApps.OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase)];
	}

	// What there is now: the same rows only say it differently (in place); other rows are made again.
	private void ApplySystem() {
		var services = Host.ServiceWorkers;
		var apps = SortedApps();

		if (ShapeOf(services, apps) != systemShape) {
			RememberSystemFolds();
			LoadSystemGroups();
			SyncShown();
			return;
		}

		UpdateSystemTexts(services, apps);
	}

	// The same services and apps: the rows say it differently, in place.
	private void UpdateSystemTexts(IReadOnlyList<ServiceWorker> services, List<DesktopAppInfo> apps) {
		if (servicesHeading is not null) {
			servicesHeading.Text = ServicesHeading(services);
		}

		if (desktopHeading is not null) {
			desktopHeading.Text = DesktopHeading(apps);
		}

		foreach (var service in services) {
			if (systemByKey.TryGetValue("s:" + service.Name, out var row)) {
				row.Text = ServiceText(service);
				row.Suffix = ServiceSuffix(service);
			}
		}

		foreach (var app in apps) {
			if (systemByKey.TryGetValue("a:" + app.Key, out var row)) {
				row.Suffix = AppSuffix(app);
			}
		}
	}

	private string ShapeOf(IReadOnlyList<ServiceWorker> services, List<DesktopAppInfo> apps) {
		return string.Join('\n', services.Select(service => "s:" + service.Name))
			+ "\n"
			+ (desktopKnown ? string.Join('\n', apps.Select(app => "a:" + app.Key)) : "-");
	}

	private void RememberSystemFolds() {
		if (servicesHeading is not null) {
			systemFolded["svc"] = servicesHeading.Collapsed;
		}

		if (desktopHeading is not null) {
			systemFolded["app"] = desktopHeading.Collapsed;
		}
	}

	private static string ServicesHeading(IReadOnlyList<ServiceWorker> services) {
		var running = services.Count(service => service.IsRunning);
		return $"[svc] services · {running} of {services.Count} running";
	}

	private static string DesktopHeading(List<DesktopAppInfo> apps) {
		return $"[app] desktop · {apps.Count} application{(apps.Count == 1 ? "" : "s")}";
	}

	private static string ServiceText(ServiceWorker service) {
		var dot = service.Status switch {
			"Running" => "●",
			"Faulted" => "✕",
			_ => "○"
		};

		return $"{dot} {service.Name}";
	}

	private static string ServiceSuffix(ServiceWorker service) {
		return $"{service.Type} · {service.Status.ToLowerInvariant()}" + (service.Folder.Length > 0 ? $" · {service.Folder}" : "");
	}

	private static string AppSuffix(DesktopAppInfo app) {
		var text = app.State;

		if (app.Windows > 1) {
			text += $" · {app.Windows} windows";
		}

		text += $" · {app.MemoryMb:N0} MB";

		if (app.Title.Length > 0 && !string.Equals(app.Title, app.Name, StringComparison.OrdinalIgnoreCase)) {
			text += $" · {app.Title}";
		}

		return app.Note is { } note ? $"{text} · {note}" : text;
	}

	// The two groups afresh, first in allLines (the worker rows go under them).
	private void LoadSystemGroups() {
		// The same services and apps as when the rows were made, in the same look: the same rows, put back where they
		// were (their text brought up to date) - so the list doesn't draw them again.
		var madeFor = CurrentLook();

		if (systemRows.Count > 0 && systemMadeFor == madeFor && ShapeOf(Host.ServiceWorkers, SortedApps()) == systemShape) {
			allLines.RemoveAll(systemRowSet.Contains);
			allLines.InsertRange(0, systemRows);
			workerRowSet.UnionWith(systemRows);
			UpdateSystemTexts(Host.ServiceWorkers, SortedApps());
			return;
		}

		var old = new HashSet<OutputLine>(systemRows, ReferenceEqualityComparer.Instance);
		allLines.RemoveAll(old.Contains);
		workerRowSet.ExceptWith(old);
		systemRows.Clear();
		systemRowSet.Clear();
		systemByKey.Clear();
		servicesHeading = null;
		desktopHeading = null;

		var theme = Host.Theme;
		var services = Host.ServiceWorkers;
		var apps = SortedApps();

		OutputLine Heading(string text, string key, bool foldedByDefault) {
			// A group that has a look of its own (GroupLooks: "svc", "app") draws its heading as a table's header line.
			var look = GroupLooks.Has(Host, key) ? GroupLooks.For(Host, key) : null;

			var row = new OutputLine(new CommandLine(text, CommandLineKind.Echo), text, look?.HeaderText ?? theme.Accent, FontWeights.SemiBold, font, fontSize, null, Severity.None) {
				Backdrop = look?.Header ?? theme.Background,
				RowBackground = look?.Header,
				FixedCounts = true
			};

			row.Collapsed = systemFolded.TryGetValue(key, out var folded) ? folded : foldedByDefault;
			systemRows.Add(row);
			return row;
		}

		void Child(OutputLine heading, string key, string text, string suffix) {
			var row = new OutputLine(new CommandLine(text, CommandLineKind.Output), text, theme.Text, FontWeights.Normal, font, fontSize, heading, Severity.None) {
				Depth = 1,
				Suffix = suffix
			};

			Count(row, +1);
			systemRows.Add(row);
			systemByKey[key] = row;
		}

		if (services.Count > 0) {
			servicesHeading = Heading(ServicesHeading(services), "svc", foldedByDefault: false);

			foreach (var service in services) {
				Child(servicesHeading, "s:" + service.Name, ServiceText(service), ServiceSuffix(service));
			}
		}

		if (desktopKnown) {
			desktopHeading = Heading(DesktopHeading(apps), "app", foldedByDefault: true);

			foreach (var app in apps) {
				Child(desktopHeading, "a:" + app.Key, app.Name, AppSuffix(app));
			}
		}

		systemShape = ShapeOf(services, apps);
		systemMadeFor = madeFor;
		systemRowSet.UnionWith(systemRows);
		workerRowSet.UnionWith(systemRows);
		allLines.InsertRange(0, systemRows);
	}

	private string? workersFolder;
	private FileSystemWatcher? workersWatcher;
	private Microsoft.UI.Dispatching.DispatcherQueueTimer? workersTimer;

	// What gets read for this window: its Shell's folder (the header's first part).
	private string? SessionFolder() {
		var folder = session?.Header.Split("   ·   ")[0].Trim();
		return folder is { Length: > 0 } && Directory.Exists(folder) ? folder : null;
	}

	private bool IsWorkerRow(OutputLine row) => workerRowSet.Contains(row);

	private void HookWorkers() {
		Workers.WorkerFile.ResultSaved += OnWorkerSavedAnyThread;
		workersTimer = View.DispatcherQueue.CreateTimer();
		workersTimer.Interval = TimeSpan.FromMilliseconds(400);
		workersTimer.IsRepeating = false;
		workersTimer.Tick += (_, _) => RefreshWorkers();
	}

	private void OnWorkerSavedAnyThread(string path) {
		if (workersFolder is { } folder && string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), folder, StringComparison.OrdinalIgnoreCase)) {
			View.DispatcherQueue.TryEnqueue(() => workersTimer?.Start());
		}
	}

	// Watches the folder for workers added, removed, renamed or saved from outside.
	private void WatchWorkers(string? folder) {
		workersWatcher?.Dispose();
		workersWatcher = null;

		if (folder is null) {
			return;
		}

		try {
			var watcher = new FileSystemWatcher(folder, "*" + Workers.WorkerFile.Extension) {
				IncludeSubdirectories = false,
				NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
			};

			void Changed(object sender, FileSystemEventArgs e) => View.DispatcherQueue.TryEnqueue(() => workersTimer?.Start());

			watcher.Created += Changed;
			watcher.Deleted += Changed;
			watcher.Changed += Changed;
			watcher.Renamed += (sender, e) => Changed(sender, e);
			watcher.EnableRaisingEvents = true;
			workersWatcher = watcher;
		}
		catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException) {
			// Not watched: the list still updates on saves made here.
		}
	}

	// The folder's workers, in the Workers list's order (saved per folder),
	// then the rest by name.
	private List<string> WorkerPaths(string folder) => WorkerPathsIn(folder, WorkerOrderNames(folder));

	// The Workers list's saved order for a folder: the file names, top first (read from the host, on the UI thread).
	private List<string> WorkerOrderNames(string folder) {
		var key = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
		return Host.LoadState<Workers.WorkerOrderState>("workers.order").Folders.TryGetValue(key, out var names) ? names : [];
	}

	// Reads only the folder: also run off the UI thread.
	private static List<string> WorkerPathsIn(string folder, List<string> order) {
		List<string> files;

		try {
			files = Directory.EnumerateFiles(folder, "*" + Workers.WorkerFile.Extension).ToList();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return [];
		}

		return files
			.OrderBy(file => order.FindIndex(name => string.Equals(name, Path.GetFileName(file), StringComparison.OrdinalIgnoreCase)) is var at and >= 0 ? at : int.MaxValue)
			.ThenBy(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	// The workers with their summaries, each sub-worker right under its
	// parent (as the Workers list shows them).
	private List<(string Path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) Info)> WorkersInOrder(string folder) {
		return ReadWorkerStructure(folder, WorkerOrderNames(folder));
	}

	// Only reads the files (nothing of the window's): it also runs on a background thread (BeginStagedWorkers).
	private static List<(string Path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) Info)> ReadWorkerStructure(string folder, List<string> order) {
		var all = WorkerPathsIn(folder, order)
			.Select(path => (Path: path, Info: Workers.WorkerFile.ReadSummary(path)))
			.Where(item => item.Info is not null)
			.Select(item => (item.Path, Info: item.Info!.Value))
			.ToList();

		// As in the Workers list: a sub-worker split off a TODO item of a
		// version of its parent that isn't the one shown now is left out (and
		// whatever is under it) - it comes back when that version does.
		var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var parent in all.Where(item => all.Any(other => string.Equals(other.Info.Parent, Path.GetFileName(item.Path), StringComparison.OrdinalIgnoreCase)))) {
			try {
				var elsewhere = Workers.WorkerFile.OtherVersionSubs(Workers.WorkerFile.Load(parent.Path));
				hidden.UnionWith(all
					.Where(child => string.Equals(child.Info.Parent, Path.GetFileName(parent.Path), StringComparison.OrdinalIgnoreCase) && elsewhere.Contains(Path.GetFileName(child.Path)))
					.Select(child => Path.GetFileName(child.Path)));
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
				// Unreadable: its sub-workers stay shown.
			}
		}

		for (var grew = hidden.Count > 0; grew;) {
			var before = hidden.Count;
			hidden.UnionWith(all.Where(item => item.Info.Parent is { } above && hidden.Contains(above)).Select(item => Path.GetFileName(item.Path)));
			grew = hidden.Count > before;
		}

		all = all.Where(item => !hidden.Contains(Path.GetFileName(item.Path))).ToList();

		var names = all.Select(item => Path.GetFileName(item.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var ordered = new List<(string Path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) Info)>();
		var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		void Place((string Path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) Info) item) {
			if (!placed.Add(item.Path)) {
				return;
			}

			ordered.Add(item);

			foreach (var child in all.Where(other => string.Equals(other.Info.Parent, Path.GetFileName(item.Path), StringComparison.OrdinalIgnoreCase))) {
				Place(child);
			}
		}

		// Top-level ones (or whose parent isn't here), in order; each brings its sub-workers.
		foreach (var item in all.Where(item => item.Info.Parent is null || !names.Contains(item.Info.Parent))) {
			Place(item);
		}

		// Anything left (a loop of parents): at the end.
		foreach (var item in all) {
			Place(item);
		}

		return ordered;
	}

	// Every worker, sub-workers too (indented under their parent): "[wrk] name".
	private static string WorkerHeading(string name, bool disabled, int depth, Workers.WorkerSummary summary) {
		// The rest (version, last run, on/off, counts) is in its columns at the right.
		return $"{TerminalGroups.WorkerPrefix}{name}";
	}

	private static void ApplySummary(OutputLine heading, Workers.WorkerSummary summary) {
		heading.Errors = summary.Errors;
		heading.Todos = summary.Todos;
		heading.Questions = summary.Questions;
	}

	// The worker rows afresh (start, a new folder, workers added / removed):
	// put first in allLines. The caller shows the list. Each worker is a
	// group: its sub-workers first (groups too, one deeper), then "Output"
	// last - its last run, read when Output is first opened.
	private void LoadWorkers() {
		// Whole and at once: a load in pieces that was going on is over.
		CancelStaged();
		RememberSystemFolds();
		LoadWorkerRows();
		LoadSystemGroups();
	}
}
