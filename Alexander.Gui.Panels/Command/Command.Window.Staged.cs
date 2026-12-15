using System.Collections.Concurrent;
using System.Diagnostics;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;

using Priority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace Alexander.Gui.Panels.Command;

// Loading in pieces: the window shows at once and fills in, instead of building everything before the first frame.
//
//   * The worker list: its structure (which worker is under which) is read off the UI thread, then every worker is a
//     heading (its name, its columns from the summary saved in its file) with the dropdown - nothing else. The slow
//     parts (a worker's log for its time, its prompt, the lines of an Output that was left open) are read in the
//     background and put in a few workers at a time. A worker opened (or its Output) before its turn has a
//     "…loading" line under it and goes to the front of the queue.
//   * Shell start-up: the "Shell start-up" group is open while the Shell and Core start, so what they do shows as it
//     happens, and folds once the Shell is ready (if you didn't open or close it yourself).
//   * The last line of the output, while something is being waited for: "…initializing" while the Shell starts,
//     "…loading workers 12 of 30", "…loading" while a command you typed runs - with a bar moving (or filling, when
//     how far it is is known). Gone as soon as that is over.
public sealed partial class CommandWindowPanel
{
	// What the background reads of one worker, handed to the UI thread.
	private sealed record WorkerDetail(string Path, DateTime Written, string Prompt, bool SettingsSet, bool PromptRead, List<Workers.WorkerLogEntry>? Entries);

	// Each load of the list takes the next number: a step of an older one finds it changed and drops itself.
	private int stagedRun;

	// While true, LoadWorkerRows leaves out what is slow for a worker whose details haven't come yet.
	private bool deferDetails;

	private readonly HashSet<string> detailsReady = new(StringComparer.OrdinalIgnoreCase);

	// The "…loading" rows: under a worker (key: its path) or under its Output (its path + "|output").
	private readonly Dictionary<string, OutputLine> pendingRows = new(StringComparer.OrdinalIgnoreCase);

	// Workers asked for (opened early): read next. And those whose Output lines were asked for too.
	private readonly ConcurrentQueue<string> wantedFirst = new();
	private readonly ConcurrentDictionary<string, byte> wantedOutput = new(StringComparer.OrdinalIgnoreCase);

	private (int Done, int Total)? stagedProgress;

	// For the debug snapshot: how long each piece of the last staged load took.
	private string stagedTimings = "(not staged yet)";
	private long stagedFillMs;
	private int stagedPieces;

	// --- the worker list, in pieces --------------------------------------------------------

	private void CancelStaged() {
		stagedRun++;
		deferDetails = false;
		stagedProgress = null;
		pendingRows.Clear();
		wantedFirst.Clear();
		wantedOutput.Clear();
	}

	// The worker list afresh, in pieces (the window attached, or its folder changed). Nothing is read here but the
	// folder's name and a few settings; the rest is a background task and then short steps on the UI thread.
	private void BeginStagedWorkers() {
		CancelStaged();
		var run = stagedRun;
		detailsReady.Clear();
		stagedFillMs = 0;
		stagedPieces = 0;
		var folder = SessionFolder();

		if (folder is null) {
			LoadWorkers();
			ShowMatching();
			return;
		}

		if (!string.Equals(folder, workersFolder, StringComparison.OrdinalIgnoreCase)) {
			workersFolder = folder;
			WatchWorkers(folder);
		}

		var order = WorkerOrderNames(folder);
		var cap = GapCap;
		var open = new HashSet<string>(openWorkers, StringComparer.OrdinalIgnoreCase);
		stagedTimings = "reading the worker list…";
		StageWorkersAsync(run, folder, order, cap, open).Forget(Host, "Loading the worker list");
	}

	private async Task StageWorkersAsync(int run, string folder, List<string> order, TimeSpan? cap, HashSet<string> open) {
		var queue = View.DispatcherQueue;
		var timer = Stopwatch.StartNew();

		// A step on the UI thread; dropped when a newer load (or Dispose) has come since.
		void Ui(Priority priority, Action step) {
			queue.TryEnqueue(priority, () => {
				if (run == stagedRun) {
					step();
				}
			});
		}

		List<(string Path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) Info)> structure;

		try {
			structure = await Task.Run(() => ReadWorkerStructure(folder, order)).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			structure = [];
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			// Something unexpected: the list the plain way (all at once), so it is never left empty.
			Ui(Priority.Normal, () => {
				LoadWorkers();
				SyncShown();
				stagedTimings = $"the background read failed ({exception.GetType().Name}); loaded all at once";
			});

			return;
		}

		var readMs = timer.ElapsedMilliseconds;
		long headingsMs = 0;

		// The headings: every worker with its name, its columns, its dropdown.
		Ui(Priority.Normal, () => {
			var step = Stopwatch.StartNew();
			deferDetails = true;
			stagedProgress = (0, structure.Count);
			RememberSystemFolds();
			LoadWorkerRows(structure);
			LoadSystemGroups();
			SyncShown();
			SyncTail();
			headingsMs = step.ElapsedMilliseconds;
			stagedTimings = $"structure {readMs} ms (background), {structure.Count} headings {headingsMs} ms (UI), details…";
		});

		// The details, a few workers at a time, the ones asked for first.
		var todo = structure.Select(item => item.Path).ToList();
		var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var batch = new List<WorkerDetail>();

		// Each piece is small (a few workers), so Normal: at Low it waited behind everything else a start-up does
		// (seven windows loading at once made it ten seconds or more) while input still gets its turn between pieces.
		void Flush() {
			if (batch.Count == 0) {
				return;
			}

			var send = batch.ToList();
			var count = done.Count;
			batch.Clear();
			Ui(Priority.Normal, () => FillWorkerDetails(send, count, todo.Count));
		}

		while (run == stagedRun) {
			var asked = wantedFirst.TryDequeue(out var first) && !done.Contains(first);
			var next = asked ? first : todo.FirstOrDefault(path => !done.Contains(path));

			if (next is null) {
				if (wantedFirst.IsEmpty) {
					break;
				}

				continue;
			}

			batch.Add(ReadDetail(next, cap, open.Contains(next + "|output") || wantedOutput.ContainsKey(next)));
			done.Add(next);

			if (asked || batch.Count >= 3) {
				Flush();
			}
		}

		Flush();
		var backgroundMs = timer.ElapsedMilliseconds - readMs;

		Ui(Priority.Normal, () => {
			deferDetails = false;
			stagedProgress = null;

			foreach (var left in pendingRows.Values.ToList()) {
				RemovePendingRow(left);
			}

			pendingRows.Clear();
			SyncTail();
			stagedTimings = $"structure {readMs} ms (background); {todo.Count} headings {headingsMs} ms (UI); details read in {backgroundMs} ms (background), put in over {stagedPieces} steps = {stagedFillMs} ms (UI); all there {timer.ElapsedMilliseconds} ms after the start";
		});
	}

	// What can be read for a worker with no UI object: its log (its time, cached by the log itself), its prompt, and,
	// when its Output is open, the log's lines. Never throws.
	private static WorkerDetail ReadDetail(string path, TimeSpan? cap, bool outputOpen) {
		var written = default(DateTime);
		var prompt = "";
		var set = false;
		var read = false;
		List<Workers.WorkerLogEntry>? entries = null;

		try {
			Workers.WorkerLog.StatsOf(path, cap);
			written = File.GetLastWriteTimeUtc(path);
			var file = Workers.WorkerFile.Load(path);
			prompt = PromptOf(file);
			set = Workers.AiStepSettingsStore.FirstAiStep(file)?.Settings is { IsDefault: false };
			read = true;

			if (outputOpen) {
				entries = Workers.WorkerLog.Read(path);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException) {
			// What couldn't be read stays empty; the worker shows as it would without it.
		}

		return new WorkerDetail(path, written, prompt, set, read, entries);
	}

	// A few workers' details are in: their label, prompt, time and, if their Output was left open, its lines.
	private void FillWorkerDetails(List<WorkerDetail> batch, int done, int total) {
		var piece = Stopwatch.StartNew();
		stagedProgress = (done, total);
		var cap = GapCap;
		var changed = false;

		foreach (var detail in batch) {
			var path = detail.Path;

			if (detail.PromptRead) {
				promptCache[path] = (detail.Written, detail.Prompt, detail.SettingsSet);
			}

			detailsReady.Add(path);

			if (pendingRows.Remove(path, out var pending)) {
				RemovePendingRow(pending);
			}

			var heading = workerInfos.Keys.FirstOrDefault(row => string.Equals(row.WorkerPath, path, StringComparison.OrdinalIgnoreCase));

			if (heading is null) {
				continue;
			}

			var info = workerInfos[heading];
			info.Summary.Stats = Workers.WorkerLog.StatsOf(path, cap);
			heading.Text = WorkerHeading(WorkerLabel(path), info.Disabled, heading.Depth, info.Summary);

			if (workerRows.FirstOrDefault(row => string.Equals(row.PromptWorker, path, StringComparison.OrdinalIgnoreCase)) is { } promptRow) {
				var (text, settingsSet) = WorkerPromptInfo(path);
				promptRow.ShowPrompt(text);
				promptRow.ShowGear(openSettings.Contains(path), settingsSet);
			}

			changed = true;
		}

		// Outputs that were open: their lines, one worker at a time (the rows are many).
		foreach (var detail in batch) {
			var path = detail.Path;

			if (workerRows.FirstOrDefault(row => row.IsWorkerOutput && row.Lazy && !row.Collapsed && string.Equals(row.WorkerPath, path, StringComparison.OrdinalIgnoreCase)) is not { } output) {
				continue;
			}

			if (pendingRows.Remove(path + "|output", out var waiting)) {
				RemovePendingRow(waiting);
			}

			ShowStagedOutput(output, detail.Entries);
			changed = true;
		}

		if (changed) {
			LayoutWorkerCells();
			UpdatePromptWidths();
		}

		SyncTail();
		stagedFillMs += piece.ElapsedMilliseconds;
		stagedPieces++;
	}

	// An Output left open comes back: its lines go under it, in the list.
	private void ShowStagedOutput(OutputLine output, List<Workers.WorkerLogEntry>? entries) {
		var rows = WorkerOutputRows(output, entries);
		var at = workerRows.IndexOf(output);

		if (at < 0) {
			return;
		}

		workerRows.InsertRange(at + 1, rows);
		workerRowSet.UnionWith(rows);
		allLines.InsertRange(allLines.IndexOf(output) + 1, rows);
		ApplyCachedTldrs(output);
		SyncShown();
	}

	// The "…loading" line of a worker (or of its Output): muted, indented one level under it.
	private OutputLine MakePendingRow(OutputLine owner) {
		var row = new OutputLine(new CommandLine("…loading", CommandLineKind.Notice), "…loading", Host.Theme.Muted, FontWeights.Normal, font, fontSize, owner, Severity.None) {
			Depth = owner.Depth + 1
		};

		Count(row, +1);
		return row;
	}

	private void RemovePendingRow(OutputLine row) {
		Count(row, -1);
		workerRows.Remove(row);
		workerRowSet.Remove(row);
		allLines.Remove(row);
		lines.Remove(row);
	}

	// A worker (or its Output) was opened before its details came: its turn is now.
	private void PrioritizeWorker(string path, bool withOutput) {
		if (withOutput) {
			wantedOutput[path] = 0;
		}

		wantedFirst.Enqueue(path);
	}

	// Whether a worker's details are still to come (its row shows as a skeleton).
	private bool DetailsPending(string path) => deferDetails && !detailsReady.Contains(path);

	// --- the last line: what's being waited for ---------------------------------------------

	private OutputLine? tailRow;
	private DispatcherTimer? tailTimer;
	private int tailFrame;

	// The "Shell start-up" group is shown open while the Shell starts and folds when it is ready - unless you opened
	// or closed it yourself, which is left as it is.
	private bool startUpTouched;
	private bool autoToggling;
	private bool wasStarting;

	private void HookTail() {
		tailTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };

		tailTimer.Tick += (_, _) => {
			tailFrame++;
			StepStartUp();
			SyncTail();
		};
	}

	// The window's last part of the header ("Starting the Shell…", "Building Core…", "Loading Core…", or what went
	// wrong); empty once everything's up.
	private string HeaderStatus() {
		var parts = session?.Header.Split("   ·   ");
		return parts is { Length: > 1 } ? parts[^1].Trim() : "";
	}

	// The Shell (and Core) is starting. A failure says so in the header, with no "…": that isn't waiting any more.
	private bool Starting => session is { IsReady: false } && HeaderStatus().EndsWith('…');

	// The Shell is up but busy with Core (a rebuild after a saved change).
	private bool CoreBusy => session is { IsReady: true } && HeaderStatus().EndsWith('…');

	// The command you typed last is still running (the window stamps its echo when it ends).
	private bool CommandRunning() {
		if (session is not { IsReady: true } || session.History.Count == 0) {
			return false;
		}

		for (var index = allLines.Count - 1; index >= 0; index--) {
			var row = allLines[index];

			if (ReferenceEquals(row, tailRow) || !row.IsCommand || row.Command is not null || workerRowSet.Contains(row) || ReferenceEquals(row.Source, startSource)) {
				continue;
			}

			return row.Source.Ended is null && string.Equals(row.Source.Text, "cmd> " + session.History[^1], StringComparison.Ordinal);
		}

		return false;
	}

	private string? TailText() {
		var parts = new List<string>();
		var known = false;

		if (Starting) {
			parts.Add("…initializing");
		} else if (CoreBusy) {
			parts.Add("…loading");
		}

		if (stagedProgress is { } progress && progress.Done < progress.Total) {
			parts.Add($"…loading workers {progress.Done} of {progress.Total}");
			known = parts.Count == 1;
		}

		if (parts.Count == 0 && CommandRunning()) {
			parts.Add("…loading");
		}

		if (parts.Count == 0) {
			return null;
		}

		return string.Join("  ", parts) + "  " + (known && stagedProgress is { } counted ? FilledBar(counted.Done, counted.Total) : MovingBar(tailFrame));
	}

	// A bar that fills (how far is known), and one that sweeps back and forth (it isn't).
	private static string FilledBar(int done, int total, int width = 10) {
		var filled = total <= 0 ? 0 : (int)Math.Round((double)Math.Clamp(done, 0, total) / total * width);
		return new string('█', filled) + new string('░', width - filled);
	}

	private static string MovingBar(int frame, int width = 10) {
		var cycle = width * 2 - 2;
		var at = frame % cycle;

		if (at >= width) {
			at = cycle - at;
		}

		return string.Concat(Enumerable.Range(0, width).Select(index => index == at ? '█' : '░'));
	}

	// The start-up group's row, if there is one.
	private OutputLine? StartUpRow() => allLines.FirstOrDefault(row => row.IsCommand && ReferenceEquals(row.Source, startSource));

	// Starting: the group is there (even before the first line) and open. Started: folded, as it always was.
	private void StepStartUp() {
		if (session is null) {
			return;
		}

		var starting = Starting;

		if (starting && StartUpRow() is null) {
			var theme = Host.Theme;
			var startUp = Row(startSource, startSource.Text, theme.Accent, FontWeights.SemiBold, owner: null);
			startUp.Collapsed = collapsed.Contains(startSource);
			currentCommand ??= startUp;
			allLines.Add(startUp);

			if (Visible(startUp)) {
				lines.Add(startUp);
			}
		}

		if (starting) {
			wasStarting = true;

			if (!startUpTouched) {
				SetStartUpOpen(true);
			}
		} else if (wasStarting && session.IsReady) {
			// Up and ready: folded again. A start that failed isn't ready: its lines (why) stay open.
			wasStarting = false;

			if (!startUpTouched) {
				SetStartUpOpen(false);
			}
		}
	}

	private void SetStartUpOpen(bool open) {
		if (StartUpRow() is not { } startUp || startUp.Collapsed == !open) {
			return;
		}

		autoToggling = true;

		try {
			ToggleCollapsed(startUp);
		}
		finally {
			autoToggling = false;
		}
	}

	// The tail goes while lines are added (they go before it) and comes back after.
	private void DropTail() {
		if (tailRow is null) {
			return;
		}

		allLines.Remove(tailRow);
		lines.Remove(tailRow);
		tailRow = null;
	}

	// Shows, moves to the end, changes or removes the tail line to match what is being waited for now.
	private void SyncTail() {
		if (session is null) {
			return;
		}

		var text = TailText();

		if (text is null) {
			DropTail();
			tailTimer?.Stop();
			return;
		}

		if (tailRow is null) {
			tailRow = new OutputLine(new CommandLine(text, CommandLineKind.Notice), text, Host.Theme.Muted, FontWeights.Normal, font, fontSize, null, Severity.None);
		}

		tailRow.Text = text;

		if (allLines.Count == 0 || !ReferenceEquals(allLines[^1], tailRow)) {
			allLines.Remove(tailRow);
			allLines.Add(tailRow);
		}

		if (!Filtering && (lines.Count == 0 || !ReferenceEquals(lines[^1], tailRow))) {
			lines.Remove(tailRow);
			lines.Add(tailRow);
			ScrollToEnd();
		}

		if (tailTimer is { IsEnabled: false }) {
			tailTimer.Start();
		}
	}
}
