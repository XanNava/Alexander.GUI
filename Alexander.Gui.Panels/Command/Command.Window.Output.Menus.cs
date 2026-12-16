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

public sealed partial class CommandWindowPanel
{
	private OutputLine Row(CommandLine source, string text, Brush brush, Windows.UI.Text.FontWeight weight, OutputLine? owner) {
		return new OutputLine(source, text, brush, weight, font, fontSize, owner, Severity.Of(text, source.Kind)) {
			Backdrop = source.Kind == CommandLineKind.Echo ? Host.Theme.Background : null
		};
	}

	// A row under a command added (+1) or dropped (-1): its command's counts.
	private static void Count(OutputLine row, int by) {
		if (row.Command is not { } command) {
			return;
		}

		command.Children += by;

		// A worker heading's counts are the worker's own (its summary).
		if (command.FixedCounts) {
			return;
		}

		if (row.Severity == Severity.Error) {
			command.Errors += by;
		} else if (row.Severity == Severity.Warning) {
			command.Warnings += by;
		}

		// An AI request's usage line: what it cost goes on the command.
		if (AiCost.Of(row.Text) is { } spent) {
			command.Cost += by * spent;
		}
	}

	// Searching with only the matching lines shown (H off).
	private bool Filtering => search.Length > 0 && highlightOnly.IsChecked != true;

	// Shown: while filtering, every match (collapsed or not); otherwise
	// every line but those under a collapsed command.
	private bool Visible(OutputLine line) {
		// The "…loading" line at the end belongs to no search.
		if (ReferenceEquals(line, tailRow)) {
			return !Filtering;
		}

		return Filtering ? Matches(line.Text) : line.AllOpen;
	}

	// ▾ / ▸ after a command: hide or show the output under it, in place (the
	// list stays where it's scrolled to).
	private void ToggleCollapsed(OutputLine command) {
		// The start-up group opened or closed by hand stays as you left it (it opens and folds by itself otherwise).
		if (!autoToggling && ReferenceEquals(command.Source, startSource)) {
			startUpTouched = true;
		}

		command.Collapsed = !command.Collapsed;

		if (command.Collapsed) {
			collapsed.Add(command.Source);
		} else {
			collapsed.Remove(command.Source);
		}

		// A worker (or its Output) in the list: remembered open, and its
		// output read the first time Output is opened.
		if (command.WorkerPath is { } workerPath) {
			var key = OpenKey(command);

			var changed = command.Collapsed ? openWorkers.Remove(key) : openWorkers.Add(key);

			if (changed) {
				SaveOpenWorkers();
			}

			if (!command.Collapsed) {
				LoadWorkerOutputIfNeeded(command);

				// A worker opened before its details are in: its turn is now (its "…loading" shows till then).
				if (!command.IsWorkerOutput && DetailsPending(workerPath)) {
					PrioritizeWorker(workerPath, withOutput: false);
				}
			}

			// Which workers show changed: their shading takes turns again.
			if (!command.IsWorkerOutput) {
				LayoutWorkerCells();
			}
		}

		// A TL;DR's row: remembered open or closed.
		if (command.StateKey is { } stateKey) {
			RememberOpen(stateKey, !command.Collapsed);
		}

		// The [wrk] sum row: folded is remembered (open is the default).
		if (ReferenceEquals(command, workerSum)) {
			if (command.Collapsed ? openWorkers.Add(SumClosedKey) : openWorkers.Remove(SumClosedKey)) {
				SaveOpenWorkers();
			}

			LayoutWorkerCells();
		}

		// While filtering, collapsing doesn't hide matches: nothing moves.
		if (Filtering || lines.IndexOf(command) is not (>= 0 and var at)) {
			return;
		}

		// Everything inside it (groups can hold groups: a worker's sub-workers
		// and Output) goes, or comes back where nothing it's in is folded.
		if (command.Collapsed) {
			while (at + 1 < lines.Count && lines[at + 1].IsInside(command)) {
				lines.RemoveAt(at + 1);
			}
		} else {
			var start = allLines.IndexOf(command);

			for (var index = start + 1; index < allLines.Count && allLines[index].IsInside(command); index++) {
				if (allLines[index].AllOpen) {
					lines.Insert(++at, allLines[index]);
				}
			}
		}

		UpdateSearchCount();
	}

	private void ShowState() {
		if (session is null) {
			return;
		}

		headerText.Text = session.Header;
		prompt.Text = session.Prompt;
		restartButton.Visibility = session.CanRestart ? Visibility.Visible : Visibility.Collapsed;

		// Another folder (/cd): its workers, in pieces.
		if (!string.Equals(SessionFolder(), workersFolder, StringComparison.OrdinalIgnoreCase)) {
			BeginStagedWorkers();
			ShowMatching();
		}

		// The Shell starting or started: its start-up group, and the line at the end.
		StepStartUp();
		SyncTail();
	}

	// --- header: search, copy, restart, views ------------------------------------

	private void HookHeader() {
		searchBox.TextChanged += (_, _) => {
			if (searchBox.Text != search) {
				search = searchBox.Text;
				ShowMatching();
			}
		};

		searchBox.KeyDown += (_, e) => {
			if (e.Key == VirtualKey.Escape && searchBox.Text.Length > 0) {
				searchBox.Text = "";
				e.Handled = true;
			} else if (e.Key == VirtualKey.Enter) {
				GoToMatch(forward: !KeyDown(VirtualKey.Shift));
				e.Handled = true;
			}
		};

		matchCase.Click += (_, _) => {
			if (search.Length > 0) {
				ShowMatching();
			}
		};

		highlightOnly.Click += (_, _) => {
			if (search.Length > 0) {
				// Keep the picked line in sight across the switch.
				var picked = output.SelectedItem as OutputLine;
				ShowMatching(keepAtEnd: picked is null);

				if (picked is not null && lines.Contains(picked)) {
					output.SelectedItem = picked;
					output.ScrollIntoView(picked);
				}
			}
		};

		previousMatch.Click += (_, _) => GoToMatch(forward: false);
		nextMatch.Click += (_, _) => GoToMatch(forward: true);

		copyButton.Click += (_, _) => CopyAllAsync().Forget(Host, "Copying output");
		restartButton.Click += (_, _) => session?.Restart();
		viewsButton.Click += (_, _) => ShowViewsMenu();

		if (OptionalPart<Button>("AddButton") is { } addButton) {
			addButton.Click += (_, _) => ShowAddMenu(addButton);
		}
	}

	// The + beside the input: Commands, Workers, Services, Utilities. Only
	// Workers > Create worker does anything yet.
	private void ShowAddMenu(FrameworkElement anchor) {
		var menu = new MenuFlyout();

		foreach (var name in (string[])["Commands", "Services", "Utilities"]) {
			menu.Items.Add(new MenuFlyoutItem { Text = name, IsEnabled = false });
		}

		var workers = new MenuFlyoutSubItem { Text = "Workers" };
		var create = new MenuFlyoutItem { Text = "Create worker" };
		ToolTipService.SetToolTip(create, "A new, empty worker (.wrk) in this window's folder, opened in the Worker window - like + in the Workers list.");
		create.Click += (_, _) => CreateWorker();
		workers.Items.Add(create);
		menu.Items.Insert(1, workers);
		menu.ShowAt(anchor);
	}

	// As the Workers list's +: a new worker in this window's folder, picked and opened.
	private void CreateWorker() {
		if (SessionFolder() is not { } folder) {
			Host.Report("This window has no folder yet, so there's nowhere to make a worker.", isError: true);
			return;
		}

		try {
			var path = Workers.WorkerFile.CreateIn(folder);
			Workers.WorkerOrder.AppendLast(Host, path);
			Host.Shared.Post(Workers.WorkerKeys.Selected, path);
			Host.ShowPanel("worker");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't create a worker in {folder}: {exception.Message}", isError: true);
		}
	}

	// The worker a line belongs to: its own heading, or the one above it (its prompt, its Output, a
	// response, a line of its output). Null for the terminal's own lines.
	private static string? OwningWorkerPath(OutputLine? line) {
		for (var at = line; at is not null; at = at.Command) {
			if (at.WorkerPath is { } path) {
				return path;
			}
		}

		return null;
	}

	// A worker's whole output - every run, its sub-workers' too, the AI's answers in them - onto the
	// clipboard; or, when it's long (Terminal settings: Long copies), into a .txt in Alexander's clipboard
	// folder with its path copied.
	private async Task CopyWorkerOutputAsync(string workerPath) {
		var name = Path.GetFileNameWithoutExtension(workerPath);
		var subs = Workers.WorkerTree.WithSubWorkers(workerPath).Count - 1;
		var text = await Task.Run(() => Workers.WorkerTree.AllOutput(workerPath));
		var file = ClipboardFile.Copy(Host, text, $"output of {name}", CopyLimit);
		var what = $"the output of {name}{(subs > 0 ? $" and {subs} sub-worker{(subs == 1 ? "" : "s")}" : "")}";

		Host.Report(file is null
			? $"Copied {what}"
			: $"{what}: {text.Length:N0} characters, saved to {file} (its path is copied)", isError: false);
	}

	private async Task CopyAllAsync() {
		var text = string.Join(Environment.NewLine, session?.Lines.Select(line => line.Text) ?? []);
		var mine = ++copyFeedback;

		if (text.Length == 0) {
			copyButton.Content = "Nothing to copy";
		} else {
			var file = ClipboardFile.Copy(Host, text, "terminal output", CopyLimit);
			copyButton.Content = file is null ? "Copied ✓" : "Saved as .txt ✓";

			if (file is not null) {
				Host.Report($"The output is {text.Length:N0} characters - saved to {file} (its path is copied)", isError: false);
			}
		}

		await Task.Delay(1500);

		if (mine == copyFeedback) {
			copyButton.Content = "Copy";
		}
	}

	private void ShowViewsMenu() {
		var menu = new MenuFlyout();
		var views = session?.Views ?? [];

		if (views.Count == 0) {
			menu.Items.Add(new MenuFlyoutItem {
				Text = session?.IsReady == true ? "No service views" : "Waiting for the Shell…",
				IsEnabled = false
			});
		}

		foreach (var view in views) {
			var item = new MenuFlyoutItem { Text = view.Title };
			ToolTipService.SetToolTip(item, view.Description);
			item.Click += (_, _) => session?.OpenView(view.Id);
			menu.Items.Add(item);
		}

		menu.ShowAt(viewsButton);
	}

	// --- the tab bar: settings (the gear) and refresh ------------------------------

	private const string AutoShowErrorsKey = "autoShowErrors";

	private const string GapLimitKey = "gapLimit";

	private const string ClaudeAppKey = "claudeApp";

	private const string CopyLimitKey = "copyLimit";

	// The most characters Copy puts on the clipboard as text; more goes into a file (0: no limit).
	private int CopyLimit => ClipboardFile.LimitOf(Setting(CopyLimitKey));

	private bool AutoShowErrors => Setting(AutoShowErrorsKey) != "off";

	// The longest gap between steps that still counts as working (null: any).
	private TimeSpan? GapCap => int.TryParse(Setting(GapLimitKey), out var minutes) ? TimeSpan.FromMinutes(minutes) : null;

	protected override void OnSettingChanged(string key) {
		if (key == GapLimitKey) {
			LoadWorkers();
			SyncShown();
			UpdateTimes();
			return;
		}

		if (key == ClaudeAppKey) {
			ClaudeApp.Use = Setting(ClaudeAppKey) != "off";
			return;
		}

		if (key != AutoShowErrorsKey) {
			return;
		}

		// The TL;DRs shown now follow it too (all but those set by hand).
		foreach (var row in allLines.Where(row => row.StateKey is { } state && state.EndsWith("|errors", StringComparison.Ordinal) && !TldrOpen.Open.ContainsKey(state))) {
			row.Collapsed = !AutoShowErrors;
		}

		ShowMatching(keepAtEnd: false);
	}

	// --- time spent (WorkTime) and the totals under the output ---------------------

	private DispatcherTimer? timesTimer;
	private TextBlock? totals;

	// The worker list's Cost and Time columns (by place: the last two).
	private static int CostColumn => WorkerColumns.Length - 2;
	private static int TimeColumn => WorkerColumns.Length - 1;

	private (int Cost, int Time) slotChars;

	private bool updatingTimes;

	// A command row's (or a slow line's) cost and time, in cells lined up
	// under the worker list's Cost and Time columns; empty ones keep the room.
	private List<OutputCell> Slots(string cost, string time, string costTip, string timeTip) {
		var theme = Host.Theme;
		var green = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x36, 0xB3, 0x7E));

		return [
			new OutputCell(cost, slotWidths.Cost, theme.Transparent, green, font, fontSize, costTip, CostColumn),
			new OutputCell(time, slotWidths.Time, theme.Transparent, theme.Muted, font, fontSize, timeTip, TimeColumn)
		];
	}

	// Each command you sent (its echo, "cmd> …"): its time - from when it was
	// sent to when it finished (else its last line; still running: now),
	// plus half of the gap to the commands either side. Each line of output:
	// how long until the next came (that step's time). Then the totals line.
	private void UpdateTimes() {
		var cap = GapCap;
		var groups = new List<OutputLine>();
		var members = new Dictionary<OutputLine, List<OutputLine>>(ReferenceEqualityComparer.Instance);

		// One pass: each line under the top-level command it's in.
		foreach (var row in allLines) {
			if (row.IsTldr || workerRowSet.Contains(row)) {
				continue;
			}

			var top = row;

			while (top.Command is { } above) {
				top = above;
			}

			if (!top.IsCommand || !top.Source.Text.StartsWith("cmd> ", StringComparison.Ordinal)) {
				continue;
			}

			if (ReferenceEquals(top, row)) {
				groups.Add(row);
				members[row] = [];
			} else if (members.TryGetValue(top, out var list) && !row.IsCommand) {
				list.Add(row);
			}
		}

		var spans = new List<(DateTimeOffset Start, DateTimeOffset End)>(groups.Count);

		for (var index = 0; index < groups.Count; index++) {
			var group = groups[index];
			var start = group.Source.At;
			var output = members[group];
			var running = group.Source.Ended is null && index == groups.Count - 1 && session?.IsReady == true && output.Count == 0;
			var end = group.Source.Ended ?? (output.Count > 0 ? output.Max(row => row.Source.At) : running ? DateTimeOffset.Now : start);
			spans.Add((start, end > start ? end : start));

			// Each line: until the next one (the last: until the command ended).
			for (var at = 0; at < output.Count; at++) {
				var next = at + 1 < output.Count ? output[at + 1].Source.At : end;
				output[at].Took = WorkTime.Awake(output[at].Source.At, next);
			}
		}

		var times = WorkTime.Of(spans, cap);

		for (var index = 0; index < groups.Count; index++) {
			groups[index].Spent = times[index];
		}

		PlaceSlots();
		ShowTotals(groups, times);
	}

	// Every group of output (a command, a worker's Output, Shell start-up…)
	// shows its cost and time in the slots under the Cost and Time columns; a
	// slow line, its time there. The columns widen to the longest; then
	// everything is placed again at the new width.
	private void PlaceSlots() {
		var longest = (Cost: 0, Time: 0);

		foreach (var row in allLines) {
			string? cost = null, time = null;
			var costTip = "What the AI requests in it cost (its usage lines added up)";

			if (row.IsTldr && row.StateKey?.EndsWith("|line", StringComparison.Ordinal) == true) {
				// A TL;DR: what its own request cost.
				cost = row.Cost > 0 ? AiCost.Money(row.Cost) : row.CostUnknown ? "?" : "";
				time = "";
				costTip = row.CostUnknown
					? "Not known: this TL;DR was made before TL;DRs kept their cost (a new version - ⟳ TL;DR - keeps it)"
					: "What this TL;DR's AI request cost";
			} else if (row.IsCommand && !row.IsTldr && row.Cells is null && !row.FixedCounts && !ReferenceEquals(row, workerLedger)) {
				cost = row.Cost > 0 ? AiCost.Money(row.Cost) : "";
				time = row.Spent is { } spentTime && spentTime >= TimeSpan.FromSeconds(0.1) ? WorkTime.Format(spentTime) : "";
			} else if (!row.IsCommand && row.Took is { } took && took >= TimeSpan.FromSeconds(1)) {
				cost = "";
				time = "+" + WorkTime.Format(took);
			}

			if (cost is null || time is null) {
				if (row.SlotCells is not null) {
					row.SlotCells = null;
					row.SlotKey = null;
				}

				continue;
			}

			longest = (Math.Max(longest.Cost, cost.Length), Math.Max(longest.Time, time.Length));
			var key = $"{cost}|{time}|{slotWidths.Cost}|{slotWidths.Time}";

			if (row.SlotKey != key) {
				row.SlotKey = key;
				row.SlotCells = Slots(cost, time,
					cost.Length > 0 ? costTip : "",
					time.StartsWith('+') ? "How long until the next line came - this step's time"
						: "Time on it: its own, plus half of the gap before and after it (a gap longer than the gear's limit is a break; sleep mode never counts)");
			}
		}

		slotChars = longest;

		// Wider than the columns were laid out for: lay them out again (which places these again).
		if (slotChars != slotLaidOut && !updatingTimes) {
			updatingTimes = true;

			try {
				LayoutWorkerCells();
			}
			finally {
				updatingTimes = false;
			}
		}
	}

	// Under the output: this window's commands (how many, time, cost) and
	// its folder's workers (their own runs: time, cost); sleeping, if it is.
	private void ShowTotals(List<OutputLine> groups, List<TimeSpan> times) {
		if (totals is null) {
			return;
		}

		var commandTime = times.Aggregate(TimeSpan.Zero, (sum, time) => sum + time);
		var commandCost = groups.Sum(group => group.Cost);
		var stats = workerInfos.Values.Select(info => info.Summary.Stats).OfType<Workers.WorkerLog.WorkerStats>().ToList();
		var workerTime = stats.Aggregate(TimeSpan.Zero, (sum, worker) => sum + worker.DirectTime);
		var workerCost = stats.Sum(worker => worker.DirectCost);

		var text = $"Commands: {groups.Count:N0} · {WorkTime.Format(commandTime)} · {AiCost.Money(commandCost)}";

		if (stats.Count > 0) {
			text += $"      Workers here: {WorkTime.Format(workerTime)} · {AiCost.Money(workerCost)}";
			text += $"      Total: {WorkTime.Format(commandTime + workerTime)} · {AiCost.Money(commandCost + workerCost)}";
		}

		if (SleepLog.Sleeping) {
			text += "      Sleeping - time isn't counted";
		}

		totals.Text = text;
	}

	private void HookTimes() {
		totals = OptionalPart<TextBlock>("Totals");

		// A running command's time, and sleep starting or ending elsewhere.
		timesTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
		timesTimer.Tick += (_, _) => UpdateTimes();
		timesTimer.Start();

		Host.Shared.Posted += key => {
			if (key == SleepLog.SharedKey) {
				LoadWorkers();
				SyncShown();
				UpdateTimes();
			}
		};
	}

	// Refresh: the worker list read again (names, counts, costs, sub-workers).
	public override bool CanRefresh => true;

	public override Task RefreshAsync(CancellationToken cancellationToken) {
		LoadWorkers();
		SyncShown();
		return Task.CompletedTask;
	}

	// --- output ----------------------------------------------------------------

	private void HookOutput() {
		output.ItemsSource = lines;
		output.ContainerContentChanging += OnLineContainer;
		output.KeyDown += OnOutputKeyDown;
		output.SizeChanged += (_, _) => PlaceColumns();

		// The bar under the output scrolls the workers table sideways when it is wider than the panel.
		sheetBar = OptionalPart<ScrollBar>("SheetScroll");

		if (sheetBar is not null) {
			sheetBar.ValueChanged += (_, e) => {
				if (!settingSheetBar) {
					ScrollSheetTo(e.NewValue);
				}
			};
		}

		// A worker picked here (its row, or a row inside it - its Output, a
		// TL;DR): the Workers list narrows to it and its sub-workers. Anything
		// else picked (the sum row, a command): it shows them all again.
		output.SelectionChanged += (_, _) => {
			string? worker = null;

			for (var row = output.SelectedItem as OutputLine; row is not null; row = row.Command) {
				if (row.WorkerPath is { } file && !row.IsWorkerOutput && workerInfos.ContainsKey(row)) {
					worker = file;
					break;
				}
			}

			if (!string.Equals(Host.Shared.Read<string>(Workers.WorkerKeys.TerminalWorker), worker, StringComparison.OrdinalIgnoreCase)) {
				Host.Shared.Post(Workers.WorkerKeys.TerminalWorker, worker);
			}
		};

		// ▾ / ▸ after a command (the part tagged "toggle" in the row).
		output.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, e) => {
			for (var at = e.OriginalSource as DependencyObject; at is not null and not ListViewItem; at = VisualTreeHelper.GetParent(at)) {
				// The + line at the end of the workers table (any of its cells): a new worker.
				if (at is FrameworkElement { DataContext: OutputLine { IsAddLine: true } }) {
					// A double-click is two taps: one worker.
					if (DateTime.UtcNow - lastWorkerAdded > TimeSpan.FromSeconds(1.5)) {
						lastWorkerAdded = DateTime.UtcNow;
						CreateWorker();
					}

					e.Handled = true;
					return;
				}

				// The arrow or the "n lines" on a heading (or anything in its
				// start slot): fold / unfold it.
				// ▶ on a worker's prompt row: run the worker.
				if (at is FrameworkElement { Tag: "promptplay", DataContext: OutputLine { PromptWorker: not null } promptRow } play) {
					PlayWorker(promptRow, play);
					e.Handled = true;
					return;
				}

				// The gear after it: show or hide the row of settings under the prompt.
				if (at is FrameworkElement { Tag: "promptgear", DataContext: OutputLine { PromptWorker: { } gearWorker } }) {
					ToggleSettings(gearWorker);
					e.Handled = true;
					return;
				}

				// TL;DR: sum this group's output up (one AI request; again: a new version).
				if (at is FrameworkElement { Tag: "tldr", DataContext: OutputLine { IsCommand: true } summed }) {
					_ = MakeTldrAsync(summed);
					e.Handled = true;
					return;
				}

				// Its TL;DR versions: pick one.
				if (at is FrameworkElement { Tag: "tldrversion", DataContext: OutputLine { HasTldr: true } versioned } chip) {
					ShowTldrVersions(versioned, chip);
					e.Handled = true;
					return;
				}

				// A worker's version cell: its other versions.
				if (at is FrameworkElement { DataContext: OutputCell { Column: 0, IsLedger: false } } cell && WorkerOf(cell) is { } worker) {
					ShowWorkerVersions(worker, cell);
					e.Handled = true;
					return;
				}

				if (at is FrameworkElement { Tag: "toggle" or "fold", DataContext: OutputLine { IsCommand: true } command }) {
					ToggleCollapsed(command);
					e.Handled = true;
					return;
				}

				// The guide beside a line in an open group: fold that group,
				// and bring its heading into view.
				if (at is FrameworkElement { Tag: "fold", DataContext: OutputLine { Command: { Collapsed: false } owner } }) {
					ToggleCollapsed(owner);
					output.SelectedItems.Clear();
					output.SelectedItem = owner;
					output.ScrollIntoView(owner);
					e.Handled = true;
					return;
				}
			}
		}), handledEventsToo: true);

		// Right-click a line that isn't picked: it becomes the pick (as in a
		// file list); the menu then copies whatever's picked.
		output.AddHandler(UIElement.RightTappedEvent, new RightTappedEventHandler((_, e) => {
			// Which cell of a worker's row was clicked (for Edit value).
			rightClickedCell = null;

			for (var at = e.OriginalSource as DependencyObject; at is not null and not ListViewItem; at = VisualTreeHelper.GetParent(at)) {
				if (at is FrameworkElement { DataContext: OutputCell { IsLedger: false } } cell) {
					rightClickedCell = cell;
					break;
				}
			}

			if ((e.OriginalSource as FrameworkElement)?.DataContext is OutputLine line && !output.SelectedItems.Contains(line)) {
				output.SelectedItems.Clear();
				output.SelectedItem = line;
			}

			BuildOutputMenu().ShowAt(output, new FlyoutShowOptions { Position = e.GetPosition(output) });
			e.Handled = true;
		}), handledEventsToo: true);
	}

	// Every line again (start, theme change).
	private void Rebuild(bool staged = false) {
		allLines.Clear();
		currentCommand = null;
		tailRow = null;

		foreach (var line in session?.Lines ?? []) {
			allLines.AddRange(MakeLines(line));
		}

		// The worker list first (made afresh: a theme change re-colours it). Starting up it comes in pieces:
		// the window shows at once, the headings follow, then each worker's details.
		workerRowSet.Clear();
		workerRows.Clear();

		if (staged) {
			BeginStagedWorkers();
		} else {
			LoadWorkers();
		}

		// TL;DRs made before (for the same output) come back, without a request.
		foreach (var group in allLines.Where(row => row.IsCommand && !row.IsTldr && !row.FixedCounts).ToList()) {
			ApplyCachedTldr(group, show: false);
		}

		StepStartUp();
		ShowMatching();
		UpdateTimes();
		SyncTail();
	}

	// A batch from the window: its rows go in before the line at the end ("…loading"), which comes back after them.
	private void OnLinesAdded(IReadOnlyList<CommandLine> batch, int trimmed) {
		DropTail();
		AddLinesCore(batch, trimmed);
		SyncTail();
	}

	// A batch from the window: added, then the oldest trimmed (the window
	// has already done the same to its own list).
	private void AddLinesCore(IReadOnlyList<CommandLine> batch, int trimmed) {
		foreach (var line in batch) {
			foreach (var row in MakeLines(line)) {
				allLines.Add(row);

				if (Visible(row)) {
					lines.Add(row);
				}
			}
		}

		var lostCollapsed = trimmed > 0 && Trim(trimmed);
		UpdateTimes();

		if (lostCollapsed) {
			ShowMatching();
			return;
		}

		UpdateSearchCount();
		ScrollToEnd();
	}

	// The rows of the window's oldest `count` lines (it dropped them) go too.
	// The start-up entry stays while anything is left under it. True when a
	// collapsed command went (what's left of its output shows again: the
	// caller shows the list afresh).
	private bool Trim(int count) {
		var gone = new HashSet<OutputLine>(ReferenceEqualityComparer.Instance);
		CommandLine? previous = null;
		var consumed = 0;

		foreach (var row in allLines) {
			if (ReferenceEquals(row.Source, startSource) || IsWorkerRow(row) || row.IsTldr) {
				continue;
			}

			// Rows of one window line are together; a new one is the next line.
			if (!ReferenceEquals(row.Source, previous)) {
				if (consumed == count) {
					break;
				}

				consumed++;
				previous = row.Source;
			}

			gone.Add(row);
		}

		var lostCollapsed = false;

		foreach (var row in gone) {
			Count(row, -1);

			if (row.IsCommand && row.Collapsed) {
				collapsed.Remove(row.Source);
				row.Collapsed = false;
				lostCollapsed = true;
			}
		}

		// The start-up entry, once nothing's under it (and output goes elsewhere).
		if (allLines.FirstOrDefault(row => ReferenceEquals(row.Source, startSource)) is { Children: 0 } startUp && currentCommand != startUp) {
			gone.Add(startUp);
		}

		allLines.RemoveAll(gone.Contains);

		// The shown rows are in the same order: the ones going are at the front.
		for (var index = 0; index < lines.Count;) {
			if (gone.Contains(lines[index])) {
				lines.RemoveAt(index);
			} else if (ReferenceEquals(lines[index].Source, startSource) || IsWorkerRow(lines[index]) || lines[index].IsTldr) {
				index++;
			} else {
				break;
			}
		}

		return lostCollapsed;
	}

	private void ScrollToEnd() {
		if (lines.Count > 0) {
			output.ScrollIntoView(lines[^1]);
		}
	}

	private void WatchListScroll() {
		static ScrollViewer? ScrollerIn(DependencyObject root) {
			for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++) {
				var child = VisualTreeHelper.GetChild(root, index);

				if (child is ScrollViewer own) {
					return own;
				}

				if (ScrollerIn(child) is { } inner) {
					return inner;
				}
			}

			return null;
		}

		ScrollViewer? scroller = null;
		var hooked = false;

		void Measure() {
			scroller ??= ScrollerIn(output);

			if (scroller is null) {
				listScroll = "(no ScrollViewer found in the output list)";
				return;
			}

			// The realized rows (the list builds only those in view): how many, the first one, and the tallest.
			var realized = output.ItemsPanelRoot?.Children.OfType<ListViewItem>().ToList() ?? [];
			var tallest = realized.OrderByDescending(item => item.ActualHeight).FirstOrDefault();
			string Name(ListViewItem? item) => item?.Content is OutputLine row ? row.Text[..Math.Min(28, row.Text.Length)] : "?";
			listScroll = $"offset {scroller.VerticalOffset:0} of {scroller.ScrollableHeight:0}, extent {scroller.ExtentHeight:0}, viewport {scroller.ViewportHeight:0}, list {output.ActualHeight:0}, items {lines.Count}; "
				+ $"realized {realized.Count} from '{Name(realized.FirstOrDefault())}' ({realized.FirstOrDefault()?.ActualHeight:0} px), tallest '{Name(tallest)}' ({tallest?.ActualHeight:0} px), together {realized.Sum(item => item.ActualHeight):0} px";

			if (!hooked) {
				hooked = true;
				scroller.ViewChanged += (_, _) => Measure();
			}
		}

		output.SizeChanged += (_, _) => Measure();
		View.Loaded += (_, _) => Measure();
		_ = Task.Delay(1500).ContinueWith(_ => View.DispatcherQueue.TryEnqueue(Measure), TaskScheduler.Default);
	}

	private MenuFlyout BuildOutputMenu() {
		var menu = new MenuFlyout();
		var picked = output.SelectedItems.Count;

		var copySelected = new MenuFlyoutItem {
			Text = picked == 1 ? "Copy line" : $"Copy {picked:N0} selected lines",
			IsEnabled = picked > 0
		};

		copySelected.Click += (_, _) => CopySelected();
		ToolTipService.SetToolTip(copySelected, "Ctrl+C. Pick lines with click, Ctrl+click and Shift+click");

		var copy = new MenuFlyoutItem { Text = "Copy all output" };

		// On a worker's line (its heading, prompt, Output, a response or a line of its output): all of that
		// worker's output - every run, its sub-workers' too, the AI's answers in them - not the whole terminal.
		var owners = output.SelectedItems.OfType<OutputLine>().Select(OwningWorkerPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		var ownWorker = owners.Count == 1 ? owners[0] : null;

		if (ownWorker is not null) {
			var subs = Workers.WorkerTree.WithSubWorkers(ownWorker).Count - 1;
			copy.Text = subs > 0 ? $"Copy all output of this worker (+ {subs} sub-worker{(subs == 1 ? "" : "s")})" : "Copy all output of this worker";
			ToolTipService.SetToolTip(copy, "Every run of this worker" + (subs > 0 ? ", and of its sub-workers under a heading each," : "") + " with the AI's answers in them. A long text is saved as a .txt in Alexander's clipboard folder, and its path is copied.");
			copy.Click += (_, _) => CopyWorkerOutputAsync(ownWorker).Forget(Host, "Copying a worker's output");
		} else {
			copy.Click += (_, _) => CopyAllAsync().Forget(Host, "Copying output");
		}

		var selectAll = new MenuFlyoutItem { Text = "Select all lines" };
		selectAll.Click += (_, _) => output.SelectAll();

		var clear = new MenuFlyoutItem { Text = "Clear" };
		clear.Click += (_, _) => session?.ClearLines();

		menu.Items.Add(copySelected);
		menu.Items.Add(copy);

		// On a worker's line: the worker itself, as the Workers list's and the Worker window's Copy worker do. Paste it in a
		// Workers list (a clone) or in a project's Workers (the worker, by its path).
		if (ownWorker is not null && File.Exists(ownWorker)) {
			var copyWorker = new MenuFlyoutItem { Text = Workers.WorkerClipboard.Label(ownWorker) };
			ToolTipService.SetToolTip(copyWorker, "Copies this worker: paste it in a Workers list (a clone) or in a project's Workers tab (the worker itself, by its file).");
			copyWorker.Click += (_, _) => Workers.WorkerClipboard.Copy(Host, ownWorker);
			menu.Items.Add(copyWorker);
		}

		// On a worker's line: rename it (as its name in the Worker window does).
		if (picked == 1 && output.SelectedItems[0] is OutputLine { WorkerPath: { } workerPath, IsWorkerOutput: false, ResponseKey: null }) {
			var rename = new MenuFlyoutItem { Text = "Rename" };
			ToolTipService.SetToolTip(rename, "Rename this worker: its name is its file name.");
			rename.Click += (_, _) => RenameWorkerAsync(workerPath).Forget(Host, "Renaming a worker");
			menu.Items.Add(new MenuFlyoutSeparator());
			menu.Items.Add(rename);
		}

		// Edit value: a worker's prompt row, a [value] line, or a cell of a worker's row.
		var cell = rightClickedCell;
		var single = picked == 1 ? output.SelectedItems[0] as OutputLine : null;
		Func<Task>? edit = null;

		if (cell is { DataContext: OutputCell workerCell } && WorkerOf(cell) is { } cellWorker) {
			edit = () => EditCellAsync(cellWorker, workerCell, cell);
		}
		else if (single is { PromptWorker: { } promptPath } promptRow) {
			edit = () => EditPromptAsync(promptRow, promptPath);
		}
		else if (single is not null && single.Source.Text.StartsWith("[value] ", StringComparison.Ordinal)) {
			edit = () => EditValueLineAsync(single);
		}

		if (edit is not null) {
			var editValue = new MenuFlyoutItem { Text = "Edit value" };
			editValue.Click += (_, _) => edit().Forget(Host, "Editing a value");
			menu.Items.Add(new MenuFlyoutSeparator());
			menu.Items.Add(editValue);
		}

		menu.Items.Add(new MenuFlyoutSeparator());

		// Create: a line of its own in the output.
		var create = new MenuFlyoutSubItem { Text = "Create" };
		var image = new MenuFlyoutItem { Text = "Image…" };
		var value = new MenuFlyoutItem { Text = "Value…" };
		ToolTipService.SetToolTip(image, "Pick an image file, or paste one from the clipboard: printed here as a [file] line");
		ToolTipService.SetToolTip(value, "A name and a value: printed here as a [value] line");
		image.Click += (_, _) => CreateImageLineAsync().Forget(Host, "Creating an image line");
		value.Click += (_, _) => CreateValueLineAsync().Forget(Host, "Creating a value line");
		create.Items.Add(image);
		create.Items.Add(value);
		menu.Items.Add(create);

		menu.Items.Add(new MenuFlyoutSeparator());
		menu.Items.Add(selectAll);
		menu.Items.Add(clear);
		return menu;
	}
}
