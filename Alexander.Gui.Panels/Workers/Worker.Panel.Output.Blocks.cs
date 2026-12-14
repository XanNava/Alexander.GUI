using System.Text;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Workers;

public sealed partial class WorkerPanel
{
	// A question step's own prompt (the runner's AskQuestion): its question and a box that starts with your last
	// answer. Answer gives it; Skip (or an empty box) goes on with no answer; Stop all / Stop command closes it.
	// Asked: false when no dialog could be shown (this window isn't on screen, or another dialog is open) - the
	// step then uses its last answer.
	private async Task<QuestionReply> AskQuestionAsync(WorkerCommand command, string question, string? last, CancellationToken token) {
		if (View.XamlRoot is null) {
			return new QuestionReply(null, false);
		}

		var box = new TextBox { Text = last ?? "", PlaceholderText = "Your answer", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72 };
		var panel = new StackPanel { Spacing = 8 };
		panel.Children.Add(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, IsTextSelectionEnabled = true });
		panel.Children.Add(box);

		if (last is not null) {
			panel.Children.Add(new TextBlock { Text = "Your last answer is filled in.", FontSize = 11, Opacity = 0.6 });
		}

		var dialog = new ContentDialog {
			Title = worker is null ? "Question" : $"Question - {FileStem(worker.Name)}",
			Content = new ScrollViewer {
				Content = panel,
				MaxHeight = 420,
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
			},
			PrimaryButtonText = "Answer",
			CloseButtonText = "Skip",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = View.XamlRoot
		};

		dialog.Resources["ContentDialogMaxWidth"] = 720.0;
		dialog.Opened += (_, _) => box.Focus(FocusState.Programmatic);

		// Stop all / Stop command closes it.
		using var closing = token.Register(() => View.DispatcherQueue.TryEnqueue(dialog.Hide));
		ContentDialogResult result;

		try {
			result = await dialog.ShowAsync();
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			// Another dialog is open.
			return new QuestionReply(null, false);
		}

		return new QuestionReply(result == ContentDialogResult.Primary && !token.IsCancellationRequested ? box.Text : null, true);
	}

	// The questions the AI asked in the run that just ended, as question steps of this worker (WorkerFile.AddQuestionSteps):
	// above the AI step that asked, so the next run asks you first and the step is told the answers. Not the ones the
	// AI itself answered as best guesses (those workers run unattended), and not when another worker is showing now.
	private void AddQuestionSteps(WorkerRunner runner, string? ranPath) {
		if (worker is null || path is null || !SamePath(ranPath, path) || runner.AskedByAi.Count == 0) {
			return;
		}

		// The run's pause place and last result are the file's (the runner saved them): take them in before the
		// steps move, so the pause place moves with them.
		KeepNewerRunState();

		var added = 0;

		foreach (var asker in runner.AskedByAi.Select(item => item.Step).Distinct().ToList()) {
			var asked = runner.AskedByAi.Where(item => ReferenceEquals(item.Step, asker) && !item.Question.Guessed).Select(item => item.Question).ToList();
			added += worker.AddQuestionSteps(asker, asked);
		}

		if (added == 0) {
			return;
		}

		Append($"--- added {added} question step{(added == 1 ? "" : "s")} next to the AI step that asked: the next run asks {(added == 1 ? "it" : "them")} before that step, which is then told the answer{(added == 1 ? "" : "s")} ---");
		Changed(render: true);

		// Saved now, not by the timer: the file watcher reads the run state back from the file shortly after a run ends, and
		// would put the old pause place over the one moved with the steps.
		saveTimer?.Stop();
		Save();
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
				BlockKinds.Question => "the question to ask when the worker runs",
				_ => command.IsQuestion ? "name for the answer, e.g. folder (optional)" : "value, or name=value for a variable"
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
			var was = block.Kind;
			block.Kind = BlockKinds.All[Math.Max(0, kind.SelectedIndex)];
			Paint();
			updatePreview();

			// A Question part changes what the other parts mean (a Value part names the answer's variable): redrawn.
			Changed(render: was == BlockKinds.Question || block.Kind == BlockKinds.Question);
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
			AskQuestion = AskQuestionAsync,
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

		// What the AI asked in this run becomes steps of the worker (the run is over, so no step moves under it).
		AddQuestionSteps(runner, runningPath);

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
