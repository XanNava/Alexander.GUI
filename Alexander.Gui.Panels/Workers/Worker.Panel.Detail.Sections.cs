using System.Text;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Workers;

public sealed partial class WorkerPanel
{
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
}
