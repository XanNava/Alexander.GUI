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
	// Another version in place of the one shown (or the first).
	private void ReplaceTldr(OutputLine group, TldrResult result) {
		RemoveTldr(group);
		ApplyTldr(group, result, show: true);
	}

	// Its TL;DR rows go; its lines go back under it (shown, when it's open).
	private void RemoveTldr(OutputLine group) {
		if (!group.HasTldr) {
			return;
		}

		// Its own TL;DR's rows - not those of a group inside it (a response's).
		var tldrRows = allLines.Where(row => row.IsTldr && ReferenceEquals(TldrOwner(row), group)).ToList();
		var full = tldrRows.FirstOrDefault(row => row.Text == "Full output");
		var moved = full is null ? [] : allLines.Where(row => ReferenceEquals(row.Command, full)).ToList();
		var depth = workerRowSet.Contains(group) ? group.Depth + 1 : group.Depth;

		// Shown again below (what's open), in their places.
		foreach (var row in lines.Where(row => row.IsInside(group)).ToList()) {
			lines.Remove(row);
		}

		foreach (var row in moved) {
			Reparent(row, group, depth);
		}

		foreach (var row in tldrRows) {
			allLines.Remove(row);
			workerRows.Remove(row);
			workerRowSet.Remove(row);
		}

		group.HasTldr = false;

		if (!Filtering && !group.Collapsed && group.AllOpen && lines.IndexOf(group) is >= 0 and var at) {
			for (var index = allLines.IndexOf(group) + 1; index < allLines.Count && allLines[index].IsInside(group); index++) {
				if (allLines[index].AllOpen) {
					lines.Insert(++at, allLines[index]);
				}
			}
		}

		PlaceSlots();
	}

	// A row inside group, with what's inside it, moved to the end of group's rows.
	private static void MoveToEnd(List<OutputLine> list, OutputLine group, OutputLine row) {
		var moving = list.Where(other => ReferenceEquals(other, row) || other.IsInside(row)).ToList();
		var set = new HashSet<OutputLine>(moving, ReferenceEqualityComparer.Instance);
		list.RemoveAll(set.Contains);

		var end = list.IndexOf(group) + 1;

		while (end < list.Count && list[end].IsInside(group)) {
			end++;
		}

		list.InsertRange(end, moving);
	}

	// A TL;DR row's group: the first row above it that isn't a TL;DR's own.
	private static OutputLine? TldrOwner(OutputLine row) {
		var owner = row.Command;

		while (owner is { IsTldr: true }) {
			owner = owner.Command;
		}

		return owner;
	}

	// A row moves into another group, at depth: whatever is inside it (a
	// response's lines, its TL;DR) moves with it, keeping its indent under it.
	private void Reparent(OutputLine row, OutputLine group, int depth) {
		var shift = depth - row.Depth;

		if (row.IsCommand && shift != 0) {
			foreach (var inner in allLines.Where(other => other.IsInside(row))) {
				inner.Depth += shift;
			}
		}

		row.Command = group;
		row.Depth = depth;
	}

	// The versions chip: every TL;DR made for this output - pick one.
	private void ShowTldrVersions(OutputLine group, FrameworkElement anchor) {
		var text = GroupText(group);
		var versions = TldrVersionsOf(group, text);
		var menu = new MenuFlyout();

		for (var index = versions.Count - 1; index >= 0; index--) {
			var version = versions[index];
			var pick = index;
			var item = new ToggleMenuFlyoutItem {
				Text = $"v{index + 1}  {version.Made.LocalDateTime:yyyy-MM-dd HH:mm}  {OutputTldr.Fit(version.Line, 60)}",
				IsChecked = index == group.TldrIndex
			};

			item.Click += (_, _) => {
				group.TldrIndex = pick;
				ReplaceTldr(group, version);
			};

			menu.Items.Add(item);
		}

		menu.ShowAt(anchor);
	}

	// --- a worker's versions (its version cell) --------------------------------------

	// The worker heading a cell belongs to.
	private static OutputLine? WorkerOf(FrameworkElement cell) {
		for (var at = VisualTreeHelper.GetParent(cell); at is not null; at = VisualTreeHelper.GetParent(at)) {
			if (at is FrameworkElement { DataContext: OutputLine { WorkerPath: not null, IsWorkerOutput: false } heading }) {
				return heading;
			}
		}

		return null;
	}

	// The AI step whose versions a worker shows (the one that ran last).
	private static Workers.WorkerCommand? VersionedStep(Workers.WorkerFile file) {
		return file.Commands.Where(command => command.IsAi && command.LastRun is not null).OrderByDescending(command => command.LastRun).FirstOrDefault()
			?? file.Commands.FirstOrDefault(command => command.IsAi);
	}

	// Its versions: the latest run, and each earlier conversation - picking
	// one shows it under the worker's Output (the worker isn't changed).
	private void ShowWorkerVersions(OutputLine worker, FrameworkElement anchor) {
		Workers.WorkerFile file;

		try {
			file = Workers.WorkerFile.Load(worker.WorkerPath!);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			Host.Report($"Couldn't read {Path.GetFileNameWithoutExtension(worker.WorkerPath)}: {exception.Message}", isError: true);
			return;
		}

		// A worker with versions of its own: they're the list - picking one
		// switches the worker and all its sub-workers (WorkerVersions).
		if (file.Versions is { Count: > 0 }) {
			var own = new MenuFlyout();
			var current = Workers.WorkerVersions.Current(file);

			foreach (var version in Workers.WorkerVersions.List(file).Reverse()) {
				var item = new ToggleMenuFlyoutItem {
					Text = $"v{version.Number}  {version.Created.LocalDateTime:yyyy-MM-dd HH:mm}{(version.From is { } from ? "  · " + from : "")}",
					IsChecked = version.Number == current
				};

				var number = version.Number;
				var path = worker.WorkerPath!;

				item.Click += (_, _) => {
					if (number == current) {
						return;
					}

					try {
						Workers.WorkerVersions.Switch(path, number);
						Host.Report($"{Path.GetFileNameWithoutExtension(path)}: switched to v{number}, its sub-workers too.", isError: false);
					}
					catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
						Host.Report($"Couldn't switch: {exception.Message}", isError: true);
					}

					LoadWorkers();
					SyncShown();
				};

				own.Items.Add(item);
			}

			own.ShowAt(anchor);
			return;
		}

		if (VersionedStep(file) is not { } step) {
			return;
		}

		var output = workerRows.FirstOrDefault(row => row.IsWorkerOutput && ReferenceEquals(row.Command, worker));
		var menu = new MenuFlyout();

		void Add(string text, int? version) {
			var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = output?.ShownVersion == version };
			item.Click += (_, _) => ShowWorkerVersion(worker, output, version);
			menu.Items.Add(item);
		}

		Add($"v{step.ThreadNumber ?? 1} (current) - its latest run{(step.LastRun is { } ran ? $", {ran.LocalDateTime:yyyy-MM-dd HH:mm}" : "")}", null);

		foreach (var past in (step.PastThreads ?? []).OrderByDescending(past => past.Number)) {
			Add($"v{past.Number} - {(past.Started is { } started ? started.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "?")} to {past.Ended.LocalDateTime:yyyy-MM-dd HH:mm}", past.Number);
		}

		menu.ShowAt(anchor);
	}

	// A version's output under the worker's Output, opened.
	private void ShowWorkerVersion(OutputLine worker, OutputLine? output, int? version) {
		if (output is null) {
			return;
		}

		if (!output.Collapsed) {
			ToggleCollapsed(output);
		}

		DropWorkerOutput(output);
		output.ShownVersion = version;
		output.Text = version is { } number ? $"Output (v{number})" : "Output";

		if (worker.Collapsed) {
			ToggleCollapsed(worker);
		}

		ToggleCollapsed(output);
	}

	// An Output's rows go (they're read again when it's next opened).
	private void DropWorkerOutput(OutputLine output) {
		var rows = workerRows.Where(row => row.IsInside(output)).ToList();
		output.HasTldr = false;

		foreach (var row in rows) {
			workerRows.Remove(row);
			workerRowSet.Remove(row);
			allLines.Remove(row);
			lines.Remove(row);
		}

		output.Children = 0;
		output.Warnings = 0;
		output.Errors = 0;

		// Its cost too: read again, it was added again (an Output showed
		// every run's cost since the list was made, not its own).
		output.Cost = 0;
		output.Lazy = true;
		output.Empty = output.WorkerPath is not { } path || !HasWorkerLog(path);
	}

	// Whether a worker has written a log (without reading it).
	private static bool HasWorkerLog(string workerPath) {
		try {
			var log = new FileInfo(Workers.WorkerLog.PathOf(workerPath));
			return log.Exists && log.Length > 0;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
			return true;
		}
	}

	// A worker was saved, added or removed: the same workers in the same
	// order are updated in place (heading, counts; an Output that's been
	// read is read again when its last run changed); otherwise the list is
	// made afresh.
	private void RefreshWorkers() {
		var folder = SessionFolder();
		var headings = workerRows.Where(row => row.WorkerPath is not null && !row.IsWorkerOutput).ToList();
		var known = folder is null ? [] : WorkersInOrder(folder);
		var parents = known.ToDictionary(item => item.Path, item => item.Info.Parent, StringComparer.OrdinalIgnoreCase);

		// Same workers, and each still under the same parent: in place.
		var same = string.Equals(folder, workersFolder, StringComparison.OrdinalIgnoreCase)
			&& headings.Count == known.Count
			&& headings.All(heading => parents.TryGetValue(heading.WorkerPath!, out var parent)
				&& string.Equals(parent, heading.Command?.WorkerPath is { } above ? Path.GetFileName(above) : null, StringComparison.OrdinalIgnoreCase));

		if (!same) {
			LoadWorkers();
			SyncShown();
			return;
		}

		var relayout = false;

		foreach (var heading in headings) {
			if (Workers.WorkerFile.ReadSummary(heading.WorkerPath!) is not { } info) {
				continue;
			}

			// Details still to come (a load in pieces): not read here - they are read in the background.
			var skeleton = DetailsPending(heading.WorkerPath!);
			heading.Text = WorkerHeading(skeleton ? ListName(heading.WorkerPath!) : WorkerLabel(heading.WorkerPath!), info.Disabled, heading.Depth, info.Summary);
			info.Summary.Stats = skeleton ? null : Workers.WorkerLog.StatsOf(heading.WorkerPath!, GapCap);
			ApplySummary(heading, info.Summary);
			workerInfos[heading] = (info.Disabled, info.Summary);
			relayout = true;

			if (workerRunsSeen.TryGetValue(heading.WorkerPath!, out var seen) && seen == info.Summary.LastRun) {
				continue;
			}

			workerRunsSeen[heading.WorkerPath!] = info.Summary.LastRun;

			// Its Output, if it's been read: read the new run (folded,
			// dropped, opened again if it was open). Not read yet: its
			// TL;DR button shows once it has a log.
			if (workerRows.FirstOrDefault(row => row.IsWorkerOutput && row.Command == heading) is not { } output) {
				continue;
			}

			if (output.Lazy) {
				output.Empty = !HasWorkerLog(heading.WorkerPath!);
				continue;
			}

			var wasOpen = !output.Collapsed;

			if (wasOpen) {
				ToggleCollapsed(output);
			}

			DropWorkerOutput(output);

			if (wasOpen) {
				ToggleCollapsed(output);
			}
		}

		if (relayout) {
			LayoutWorkerCells();
		}

		if (Filtering) {
			ShowMatching(keepAtEnd: false);
		}
	}

	// --- the worker list's columns ---------------------------------------------------

	private const string LedgerText = "[wrk] workers";

	private OutputLine? workerLedger;

	// Under the ledger: the [wrk] group's sum row - every worker's totals in
	// the columns; it holds the workers, so folding it hides them all.
	// Folded is remembered (openWorkers, SumClosedKey).
	private OutputLine? workerSum;
	private const string SumClosedKey = "[wrk]|closed";

	// The table's last line: a + that makes a new worker.
	private OutputLine? workerAdd;

	// Rows made again, not made new. Whenever the set of workers changes (one added, removed, renamed, moved) the
	// list is made again (LoadWorkerRows); a row that stands for the same thing - the same worker's heading,
	// prompt, settings, Output (and the lines under an Output whose log didn't change), the ledger, the sum
	// and the + line - is handed back as the same object. The output list keeps its container for it (its place, what is
	// picked, how far a line has slid) and only the rows that really changed are drawn again (SyncShown puts them in
	// the list one by one). Not across a change of look (a theme or font: the colours are in the rows, so every
	// one is made new).
	private readonly record struct LookToken(Brush Background, Brush Accent, Brush Text, Brush Muted, FontFamily Font, double Size);

	private LookToken? rowsMadeFor;
	private LookToken? systemMadeFor;

	// What the last LoadWorkerRows did (for the debug snapshot): rows handed back, rows made new.
	private int rowsKept;
	private int rowsNew;

	private LookToken CurrentLook() {
		var theme = Host.Theme;
		return new LookToken(theme.Background, theme.Accent, theme.Text, theme.Muted, font, fontSize);
	}

	// What a worker row stands for (null for the lines under an Output, which come and go with its log).
	private string? KeptKey(OutputLine row) {
		if (ReferenceEquals(row, workerLedger)) {
			return "ledger";
		}

		if (ReferenceEquals(row, workerSum)) {
			return "sum";
		}

		if (ReferenceEquals(row, workerAdd)) {
			return "add";
		}

		if (row.IsTldr) {
			return null;
		}

		if (row.PromptWorker is { } prompted) {
			return "p|" + prompted;
		}

		if (row.SettingsWorker is { } configured) {
			return "s|" + configured;
		}

		if (row.WorkerPath is not { } worker) {
			return null;
		}

		return row.IsWorkerOutput ? "o|" + worker : row.ResponseKey is null ? "h|" + worker : null;
	}

	// How the [wrk] table looks (its header line, shading, grips): the standard TableLook with this group's tint
	// over it - GroupLooks, "wrk". Made again with the rows (a new theme, a changed state).
	private TableLook? workersLook;

	private TableLook WorkersLook => workersLook ??= GroupLooks.For(Host, "wrk");

	// Column widths set by dragging the ledger's grips (column -> width), kept
	// for every command window; a column without one fits its widest value.
	// Which workers (and worker Outputs, "path|output") are open, kept for
	// every command window, so the list opens the same after a panels reload
	// or a restart. Workers are kept by their full path.
	private const string OpenWorkersKey = "command.openWorkers";

	internal sealed class OpenWorkersState {
		public List<string> Open { get; set; } = [];
	}

	private HashSet<string>? openWorkerSet;

	private HashSet<string> openWorkers => openWorkerSet ??= new(Host.LoadState<OpenWorkersState>(OpenWorkersKey).Open ?? [], StringComparer.OrdinalIgnoreCase);

	private void SaveOpenWorkers() {
		Host.SaveState(OpenWorkersKey, new OpenWorkersState { Open = openWorkers.Order(StringComparer.OrdinalIgnoreCase).ToList() });
	}

	// TL;DR rows opened or closed by hand ("tldr:<output's key>|line",
	// "|errors", "|err<n>", "|full" -> open), for every command window. At
	// most MaxRemembered: the oldest go first.
	private const string TldrOpenKey = "command.tldrOpen";
	private const int MaxRemembered = 2000;

	internal sealed class TldrOpenState {
		public Dictionary<string, bool> Open { get; set; } = [];
	}

	private TldrOpenState? tldrOpen;

	private TldrOpenState TldrOpen => tldrOpen ??= Host.LoadState<TldrOpenState>(TldrOpenKey);

	// Open as it was left, else the default.
	private bool IsOpen(string key, bool otherwise) {
		return TldrOpen.Open.TryGetValue(key, out var open) ? open : otherwise;
	}

	private void RememberOpen(string key, bool open) {
		var all = TldrOpen.Open;
		all.Remove(key);
		all[key] = open;

		foreach (var old in all.Keys.Take(Math.Max(0, all.Count - MaxRemembered)).ToList()) {
			all.Remove(old);
		}

		Host.SaveState(TldrOpenKey, TldrOpen);
	}

	private const string ColumnWidthsKey = "command.workerColumns";

	// Dragged widths by column: the column's number as text (a JSON object's keys are text either way, so what
	// was saved as numbers reads back the same), as TableColumns keeps them.
	internal sealed class ColumnWidthsState {
		public Dictionary<string, double> Widths { get; set; } = [];

		// The names column (the worker names, before the columns above) as dragged; null: automatic - as wide as the
		// longest name, as far as the panel has room.
		public double? Names { get; set; }
	}

	private ColumnWidthsState? columnWidths;

	private ColumnWidthsState ColumnWidths => columnWidths ??= Host.LoadState<ColumnWidthsState>(ColumnWidthsKey);

	// Dragging a column's grip: which column, from where, how wide it was.
	private int? dragColumn;
	private double dragFromX;
	private double dragFromWidth;

	// The names column (the worker names, left of the columns) is dragged by the ledger's first grip: it counts as column -1.
	private const int NamesColumn = -1;

	private void HookColumnDrag() {
		int? GripAt(object source) {
			for (var at = source as DependencyObject; at is not null and not ListViewItem; at = VisualTreeHelper.GetParent(at)) {
				if (at is FrameworkElement { Tag: "colgrip", DataContext: OutputCell cell }) {
					return cell.Column;
				}

				if (at is FrameworkElement { Tag: "namegrip" }) {
					return NamesColumn;
				}
			}

			return null;
		}

		output.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) => {
			if (GripAt(e.OriginalSource) is not { } pressed || !e.GetCurrentPoint(output).Properties.IsLeftButtonPressed) {
				return;
			}

			dragColumn = pressed;
			dragFromX = e.GetCurrentPoint(output).Position.X;
			dragFromWidth = pressed == NamesColumn ? columnsAt.Cells : workerColumnSet.WidthOf(pressed);
			output.CapturePointer(e.Pointer);
			e.Handled = true;
		}), handledEventsToo: true);

		output.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) => {
			if (dragColumn is not { } column) {
				return;
			}

			// The columns start at the left and a grip is at a column's right edge: dragging it right widens the
			// column (the ones to its right move right), left narrows it (they move left).
			var moved = e.GetCurrentPoint(output).Position.X - dragFromX;

			if (column == NamesColumn) {
				// The names: only where the columns start changes (they and what they cover move; nothing is made again).
				ColumnWidths.Names = Math.Round(Math.Max(MinNameColumn, dragFromWidth + moved));
				PlaceColumns();
			}
			else {
				workerColumnSet.Resize(column, dragFromWidth + moved);
				LayoutWorkerCells();
			}

			e.Handled = true;
		}), handledEventsToo: true);

		void EndDrag(PointerRoutedEventArgs e) {
			if (dragColumn is null) {
				return;
			}

			dragColumn = null;
			output.ReleasePointerCapture(e.Pointer);
			Host.SaveState(ColumnWidthsKey, ColumnWidths);
		}

		output.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) => EndDrag(e)), handledEventsToo: true);
		output.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, e) => EndDrag(e)), handledEventsToo: true);

		// Double-click a grip: that column fits its widest value again; again, it closes to a sliver; again, it opens
		// (as in every TableView).
		output.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, e) => {
			if (GripAt(e.OriginalSource) is { } grip) {
				if (grip == NamesColumn) {
					// The names: back to automatic - as wide as the longest name, as far as the panel has room.
					ColumnWidths.Names = null;
					columnsStart = null;
				}
				else {
					workerColumnSet.FitOrClose(grip);
				}

				Host.SaveState(ColumnWidthsKey, ColumnWidths);
				LayoutWorkerCells();
				e.Handled = true;
			}
		}), handledEventsToo: true);
	}

	// The sum row's values, by column (as WorkerColumns): the latest run, how
	// many are on, the errors / TODOs / questions added up, and cost and time
	// of the runs each started (a sub-worker's run from its parent is in the
	// parent's - counted once, as under the output).
	private (string Text, string Tip)[] SumValues() {
		var infos = workerInfos.Values.ToList();
		var stats = infos.Select(info => info.Summary.Stats).OfType<Workers.WorkerLog.WorkerStats>().ToList();
		var last = infos.Max(info => info.Summary.LastRun);
		var on = infos.Count(info => !info.Disabled);
		var errors = infos.Sum(info => info.Summary.Errors);
		var todos = infos.Sum(info => info.Summary.Todos);
		var questions = infos.Sum(info => info.Summary.Questions);
		var cost = stats.Sum(worker => worker.DirectCost);
		var time = stats.Aggregate(TimeSpan.Zero, (sum, worker) => sum + worker.DirectTime);

		return [
			("", "All workers"),
			(last is { } ran ? ran.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "never", last is { } at ? $"The latest run of any of them: {at.LocalDateTime:dddd yyyy-MM-dd HH:mm:ss}" : "None has run"),
			($"{on}/{infos.Count}", $"{on} of {infos.Count} on"),
			(errors.ToString("N0"), $"{errors:N0} command{(errors == 1 ? "" : "s")} failed last time, in all"),
			(todos.ToString("N0"), $"{todos:N0} open TODO step{(todos == 1 ? "" : "s")} in all"),
			(questions.ToString("N0"), $"{questions:N0} unanswered question{(questions == 1 ? "" : "s")} in all"),
			(cost > 0 ? AiCost.Money(cost) : "-", $"What all their runs' AI requests cost ({AiCost.Money(cost)}) - each run once"),
			(time > TimeSpan.Zero ? WorkTime.Format(time) : "-", $"Time spent on all their runs ({WorkTime.Format(time)}) - each run once")
		];
	}

	// Every worker's columns, and the ledger's: each column as wide as its
	// widest value (the ledger's labels are cut to that), cells shaded in a
	// checkerboard so each column's and row's edges show.
	private void LayoutWorkerCells() {
		var theme = Host.Theme;
		var headings = workerRows.Where(workerInfos.ContainsKey).ToList();

		var values = headings.Select(heading => WorkerColumns.Select(column => column.Value(workerInfos[heading])).ToArray()).ToList();
		var sums = SumValues();
		var widths = Enumerable.Range(0, WorkerColumns.Length).Select(column => Math.Max(Math.Max(1, values.Count == 0 ? 1 : values.Max(row => row[column].Length)), sums[column].Text.Length)).ToArray();

		// Cost and Time are also the commands' (and Outputs') cost and time
		// slots: wide enough for theirs too, so they line up.
		widths[CostColumn] = Math.Max(widths[CostColumn], slotChars.Cost);
		widths[TimeColumn] = Math.Max(widths[TimeColumn], slotChars.Time);

		measurer.FontFamily = font;
		measurer.FontSize = fontSize;
		measurer.FontWeight = FontWeights.Normal;
		measurer.Text = new string('0', 20);
		measurer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
		var charWidth = measurer.DesiredSize.Width > 0 ? measurer.DesiredSize.Width / 20 : fontSize * 0.6;

		// The same shading as every TableView (Shared\TableView.cs), in this group's look (Shared\GroupLooks.cs).
		var look = WorkersLook;
		Brush Shade(int row, int column) => look.Shade(row, column);

		// Each column is as wide as its widest value, or as it was dragged to (TableColumns, shared with TableView).
		workerColumnSet.Widths = ColumnWidths.Widths;

		workerColumnSet.Set(WorkerColumns.Select((column, index) => new TableColumn {
			Key = index.ToString(),
			Header = column.Label,
			Tip = column.Meaning,
			Right = true,
			Width = Math.Ceiling(widths[index] * charWidth) + 12
		}));

		double Width(int column) => workerColumnSet.WidthOf(column);

		slotWidths = (Width(CostColumn), Width(TimeColumn));
		slotLaidOut = slotChars;

		// Where the columns start: after the longest worker name (the ledger's and the sum row's too), and how much
		// room they take, for PlaceColumns.
		var nameEnd = 0.0;

		foreach (var named in workerRows.Where(candidate => (candidate.WorkerPath is not null && !candidate.IsWorkerOutput) || ReferenceEquals(candidate, workerLedger) || ReferenceEquals(candidate, workerSum))) {
			// A worker counts by its file name, not its label (a sub-worker's label is its whole step, which may be
			// far longer): the automatic width is what the names always were, and a wider column shows more of a label.
			var chars = named.WorkerPath is { } worker ? TerminalGroups.WorkerPrefix.Length + ListName(worker).Length : named.Text.Length;
			nameEnd = Math.Max(nameEnd, 8 + named.Depth * 18 + 24 + chars * charWidth);
		}

		columnsNameEnd = nameEnd + 16;
		columnsTotal = Enumerable.Range(0, WorkerColumns.Length).Sum(Width);
		columnsBeforeCost = Enumerable.Range(0, CostColumn).Sum(Width);

		if (headings.Count == 0) {
			UpdateTimes();
			PlaceColumns();
			return;
		}

		// A label shows as much of itself as its column has room for (at least its widest value's length).
		string Label(string label, int column) {
			var room = Math.Max(1, (int)Math.Floor((Width(column) - 12) / charWidth));
			return label.Length <= room ? label : label[..room];
		}

		if (workerLedger is { } ledger) {
			ledger.Cells = WorkerColumns
				.Select((column, index) => new OutputCell(
					Label(column.Label, index),
					Width(index), look.Header, look.HeaderText, font, fontSize,
					column.Meaning + " (Drag the grey line to resize; double-click it to fit the column, again to close it.)", index, IsLedger: true, GripBrush: look.Grip))
				.ToList();
		}

		// The sum row: every worker's totals, in the same columns.
		if (workerSum is { } sumRow) {
			sumRow.Cells = sums
				.Select((sum, index) => new OutputCell(sum.Text, Width(index), Shade(1, index),
					sum.Text is "" or "0" or "-" ? theme.Muted : index == 3 ? theme.Danger : theme.Text, font, fontSize, sum.Tip, index))
				.ToList();
		}

		// Rows take turns by what's shown (a folded worker's sub-workers don't count).
		var shown = workerSum is null ? 0 : 1;

		for (var row = 0; row < headings.Count; row++) {
			var info = workerInfos[headings[row]];
			var rowIndex = headings[row].AllOpen ? ++shown : shown;

			headings[row].Cells = WorkerColumns
				.Select((column, index) => {
					var text = values[row][index];
					var quiet = text is "0" or "-" or "never" or "on";
					var foreground = index == 2 && info.Disabled ? theme.Danger
						: quiet ? theme.Muted
						: index == 3 ? theme.Danger
						: theme.Text;

					return new OutputCell(text, Width(index), Shade(rowIndex, index), foreground, font, fontSize, column.Tip(info), index);
				})
				.ToList();
		}

		// The add line at the end: the cells take their turn too, with nothing in them.
		if (workerAdd is { } addLine) {
			var addIndex = addLine.AllOpen ? ++shown : shown;

			addLine.Cells = WorkerColumns
				.Select((column, index) => new OutputCell("", Width(index), Shade(addIndex, index), theme.Muted, font, fontSize, "Add a worker to this folder: a new, empty one, opened in the Worker window", index))
				.ToList();
		}

		// The workers' totals under the output follow them.
		UpdateTimes();
		PlaceColumns();
	}

	// --- where the columns sit ------------------------------------------------------------

	// The workers table's columns start at the left, after the longest worker name, and run to the right:
	// make a column narrower and the ones to its right move in after it. (They used to sit at the panel's
	// right edge, so the ones to its left moved.) Cells, the cost / time slots of command rows and the ERR
	// room all follow the same starts, so they line up on every row. In a panel too narrow for the names and
	// the table both, the table keeps its room and covers the ends of the longest names, never starting
	// under MinNames - and what still doesn't fit (the table past the panel's right edge) scrolls sideways,
	// like a database table's: the whole sheet together (sheetOffset, up to sheetMax), by the bar under the
	// output (SheetScroll), Shift+wheel, a tilt wheel or dragging a row.
	private const double MinNames = 160;

	// The narrowest a dragged names column gets (the fold arrow and a few letters).
	private const double MinNameColumn = 56;

	private double columnsTotal;
	private double columnsBeforeCost;

	// Where the table starts is worked out when the panel's width or the names change - to fit the table as it is
	// then - and kept after that, so making a column narrower (or wider, or closing it) moves the columns to its
	// right and never the ones to its left, not even when the rows are made again.
	private double? columnsStart;
	private (double Width, double Names) columnsStartKey;

	// How far the workers table is scrolled sideways, how far it can be, and how wide the rows' room is.
	private double sheetOffset;
	private double sheetMax;
	private double sheetView;
	private ScrollBar? sheetBar;
	private bool settingSheetBar;

	private void PlaceColumns() {
		var errorRoom = Math.Ceiling(fontSize * 0.6 * 7 + 16);

		// What a row can show: the output's width less its paddings and the list's scrollbar.
		sheetView = Math.Max(0, output.ActualWidth - 40);
		var key = (Math.Round(output.ActualWidth), Math.Round(columnsNameEnd));

		if (ColumnWidths.Names is { } dragged) {
			// The names column was dragged to a width: it stays that wide (whatever the panel's, the table scrolls).
			columnsStart = Math.Max(MinNameColumn, dragged);
			columnsStartKey = key;
		}
		else if (columnsStart is null || columnsStartKey != key) {
			var start = columnsNameEnd;

			if (output.ActualWidth > 0 && columnsTotal > 0) {
				start = Math.Min(start, sheetView - columnsTotal - errorRoom);
			}

			columnsStart = Math.Max(MinNames, start);
			columnsStartKey = key;
		}

		var cells = columnsStart.Value;
		columnsAt = (cells, cells + columnsBeforeCost, cells + columnsTotal);

		// The table past the right edge: the sheet scrolls by as much as that.
		sheetMax = output.ActualWidth > 0 && columnsTotal > 0 ? Math.Max(0, Math.Ceiling(columnsAt.Err + errorRoom - sheetView)) : 0;
		sheetOffset = Math.Clamp(sheetOffset, 0, sheetMax);
		OutputLine.RememberColumns(columnsAt.Cells, columnsAt.Slots, columnsAt.Err, sheetMax);

		// The sheet's rows move as scrolled; any other row's slots and ERR room stay at the panel's right edge.
		foreach (var row in allLines) {
			var inSheet = InSheet(row);
			row.PlaceColumns(columnsAt.Cells, columnsAt.Slots, columnsAt.Err, inSheet ? sheetOffset : sheetMax, inSheet);
		}

		ShowSheetBar();
		UpdatePromptWidths();
	}

	// The bar under the output (a template part, SheetScroll): only while the table is wider than the panel.
	private void ShowSheetBar() {
		if (sheetBar is null) {
			return;
		}

		// Only while there is a table to scroll: folded ([wrk] closed), it isn't shown.
		var show = sheetMax > 0 && workerSum is { Collapsed: false };
		sheetBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

		if (!show) {
			return;
		}

		settingSheetBar = true;

		try {
			sheetBar.Minimum = 0;
			sheetBar.Maximum = sheetMax;
			sheetBar.ViewportSize = Math.Max(1, sheetView);
			sheetBar.SmallChange = 48;
			sheetBar.LargeChange = Math.Max(48, sheetView * 0.8);
			sheetBar.Value = sheetOffset;
		}
		finally {
			settingSheetBar = false;
		}
	}

	// Scrolls the workers table (the bar, the wheel, a drag): the rows in the sheet move, nothing is made again.
	private void ScrollSheetTo(double offset) {
		var to = Math.Clamp(offset, 0, sheetMax);

		if (Math.Abs(to - sheetOffset) < 0.5) {
			return;
		}

		sheetOffset = to;

		foreach (var row in workerRowSet) {
			if (InSheet(row)) {
				row.PlaceColumns(columnsAt.Cells, columnsAt.Slots, columnsAt.Err, sheetOffset, inSheet: true);
			}
		}

		ShowSheetBar();
	}

	// The workers table's rows: the worker list's, and what is under them (not the [svc] and [app] groups, which
	// share the list but are tables of their own).
	private bool InSheet(OutputLine row) => workerRowSet.Contains(row) && !systemRowSet.Contains(row);

	// A row of the sheet, when the table has room to scroll: the wheel and a drag move the sheet, not the row's text.
	private bool CanScrollSheet(Grid row) => sheetMax > 0 && row.DataContext is OutputLine line && InSheet(line);

	// --- look ----------------------------------------------------------------

	private void ApplyLook() {
		var theme = Host.Theme;
		font = new FontFamily(theme.MonoFont);
		fontSize = session?.OutputFontSize ?? 13;

		View.RequestedTheme = theme.ElementTheme;
		headerBar.Background = theme.Surface;
		inputBar.Background = theme.Surface;
		output.Background = theme.Background;
		headerText.Foreground = theme.Muted;
		searchCount.Foreground = theme.Muted;
		prompt.Foreground = theme.Accent;

		foreach (var text in new[] { prompt, ghost, measurer }) {
			text.FontFamily = font;
			text.FontSize = fontSize;
		}

		input.FontFamily = font;
		input.FontSize = fontSize;
		ghostTyped.Foreground = theme.Transparent;
		ghostRest.Foreground = theme.Muted;
	}

	// The rows for the next line from the window - one per line of its
	// text - under the command before it. Output before any command (the
	// Shell and Core starting) goes under the start-up entry, which is
	// made first, collapsed until you open it.
	private IEnumerable<OutputLine> MakeLines(CommandLine line) {
		var theme = Host.Theme;
		var isCommand = line.Kind == CommandLineKind.Echo;

		if (!isCommand && currentCommand is null) {
			var startUp = Row(startSource, startSource.Text, theme.Accent, FontWeights.SemiBold, owner: null);
			startUp.Collapsed = collapsed.Contains(startSource);
			currentCommand = startUp;
			yield return startUp;
		}

		var brush = line.Kind switch {
			CommandLineKind.Error => theme.Danger,
			CommandLineKind.Echo => theme.Accent,
			CommandLineKind.Notice => theme.Muted,
			_ => theme.Text
		};

		if (isCommand) {
			// A worker run's output (terminal.group): folded when first shown;
			// after that it stays however you leave it.
			if (TerminalGroups.IsAutoFolded(line.Text) && autoFolded.Add(line)) {
				collapsed.Add(line);
			}

			var command = Row(line, line.Text, brush, FontWeights.SemiBold, owner: null);
			command.Collapsed = collapsed.Contains(line);
			currentCommand = command;
			yield return command;
			yield break;
		}

		foreach (var text in line.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')) {
			var row = Row(line, text, brush, FontWeights.Normal, currentCommand);
			Count(row, +1);
			yield return row;
		}
	}
}
