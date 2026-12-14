using System.Text;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Workers;

public sealed partial class WorkerPanel
{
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
				: command.IsQuestion ? $"Question ▸ {text}   (asks you when the worker runs; the AI steps after it are told your answer{(command.AnswerName is { } keep ? $", and {{{keep}}} is the answer in the steps after it" : " - add a Value part holding a name to keep the answer in a variable")})"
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
}
