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
	// known: the folder's workers when they were read already (a load in pieces reads them off the UI thread).
	// While deferDetails is on, a worker whose details haven't come yet (DetailsPending) is a skeleton: its name and
	// the columns of its saved summary, a "…loading" row under it, nothing read for it - FillWorkerDetails does that.
	private void LoadWorkerRows(List<(string Path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) Info)>? known = null) {
		var folder = SessionFolder();

		if (!string.Equals(folder, workersFolder, StringComparison.OrdinalIgnoreCase)) {
			workersFolder = folder;
			WatchWorkers(folder);
		}

		// What the last rows were, to hand back where they still stand for the same thing (see rowsMadeFor).
		var madeFor = CurrentLook();
		var sameLook = rowsMadeFor == madeFor;
		var kept = new Dictionary<string, OutputLine>(StringComparer.OrdinalIgnoreCase);
		var keptInner = new Dictionary<OutputLine, List<OutputLine>>(ReferenceEqualityComparer.Instance);
		var keptRuns = new Dictionary<string, DateTimeOffset?>(workerRunsSeen, StringComparer.OrdinalIgnoreCase);
		var carried = new HashSet<OutputLine>(ReferenceEqualityComparer.Instance);
		rowsKept = 0;
		rowsNew = 0;

		if (sameLook) {
			foreach (var old in workerRows) {
				if (KeptKey(old) is { } oldKey) {
					kept[oldKey] = old;
				}
			}

			// An Output that was read: the lines under it (its TL;DRs, responses...).
			foreach (var oldOutput in workerRows.Where(row => row.IsWorkerOutput && !row.Lazy).ToList()) {
				keptInner[oldOutput] = workerRows.Where(row => row.IsInside(oldOutput)).ToList();
			}
		}

		allLines.RemoveAll(workerRowSet.Contains);
		workerRows.Clear();
		workerRowSet.Clear();
		workerRunsSeen.Clear();
		workerInfos.Clear();
		workerLedger = null;
		workerSum = null;
		workerAdd = null;

		if (!sameLook) {
			workersLook = null;
		}

		if (folder is null) {
			return;
		}

		var theme = Host.Theme;
		var all = known ?? WorkersInOrder(folder);
		var names = all.Select(item => Path.GetFileName(item.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		void AddWorker(string path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) info, OutputLine? parent, int depth) {
			if (!placed.Add(path)) {
				return;
			}

			// Its prompt, its log and the lines of an open Output are read later (a label from a prompt too).
			var skeleton = DetailsPending(path);
			var text = WorkerHeading(skeleton ? ListName(path) : WorkerLabel(path), info.Disabled, depth, info.Summary);
			OutputLine heading;

			if (kept.TryGetValue("h|" + path, out var keptHeading)) {
				// The same worker: its place, text and counts are set again below.
				heading = keptHeading;
				heading.Command = parent;
				heading.Depth = depth;
				heading.Text = text;
				heading.Children = 0;
				rowsKept++;
			} else {
				heading = new OutputLine(new CommandLine(text, CommandLineKind.Echo), text, theme.Accent, FontWeights.SemiBold, font, fontSize, parent, Severity.None) {
					Backdrop = theme.Background,
					WorkerPath = path,
					FixedCounts = true,
					Depth = depth
				};

				rowsNew++;
			}

			heading.Collapsed = !openWorkers.Contains(OpenKey(heading));
			info.Summary.Stats = skeleton ? null : Workers.WorkerLog.StatsOf(path, GapCap);
			ApplySummary(heading, info.Summary);
			workerInfos[heading] = (info.Disabled, info.Summary);
			workerRunsSeen[path] = info.Summary.LastRun;
			workerRows.Add(heading);

			if (parent is not null) {
				Count(heading, +1);
			}

			// Opened before its details are in: this shows under it.
			if (skeleton) {
				var waiting = MakePendingRow(heading);
				workerRows.Add(waiting);
				pendingRows[path] = waiting;
			}

			// Its prompt (a text box and a play button), above its Output.
			var prompt = kept.TryGetValue("p|" + path, out var keptPrompt)
				? keptPrompt
				: new OutputLine(new CommandLine("prompt", CommandLineKind.Output), "prompt", theme.Accent, FontWeights.Normal, font, fontSize, heading, Severity.None) {
					Backdrop = theme.Background,
					PromptWorker = path,
					Depth = depth + 1
				};

			prompt.Command = heading;
			prompt.Depth = depth + 1;
			var (promptText, settingsSet) = skeleton ? ("", false) : WorkerPromptInfo(path);
			prompt.ShowPrompt(promptText);
			prompt.PromptEdited = text => SetWorkerPrompt(path, text);
			prompt.ShowGear(openSettings.Contains(path), settingsSet);
			Count(prompt, +1);
			workerRows.Add(prompt);

			// Its gear is open: the settings of its first AI step, in a row of their own under the prompt.
			if (openSettings.Contains(path)) {
				var settings = kept.TryGetValue("s|" + path, out var keptSettings)
					? keptSettings
					: new OutputLine(new CommandLine("settings", CommandLineKind.Output), "settings", theme.Accent, FontWeights.Normal, font, fontSize, heading, Severity.None) {
						Backdrop = theme.Background,
						SettingsWorker = path,
						Depth = depth + 1
					};

				settings.Command = heading;
				settings.Depth = depth + 1;
				Count(settings, +1);
				workerRows.Add(settings);
			}

			// Its Output first (read when opened), then its sub-workers.
			List<OutputLine>? inner = null;
			OutputLine output;

			if (kept.TryGetValue("o|" + path, out var keptOutput)) {
				output = keptOutput;
				var sameDepth = output.Depth == depth + 1;
				output.Command = heading;
				output.Depth = depth + 1;
				output.Collapsed = !openWorkers.Contains(OpenKey(output));

				// Read, shown, and its log not changed since (no new run): the lines under it are still right - they
				// come back as they were, with their TL;DRs and counts. Anything else: read again when it is shown.
				if (!output.Lazy && !output.Collapsed && sameDepth && keptInner.TryGetValue(output, out inner)
					&& keptRuns.TryGetValue(path, out var ran) && ran == info.Summary.LastRun) {
					carried.Add(output);
				} else {
					inner = null;

					if (!output.Lazy) {
						output.HasTldr = false;
						output.Children = 0;
						output.Warnings = 0;
						output.Errors = 0;
						output.Cost = 0;
						output.ShownVersion = null;
						output.Lazy = true;
					}
				}

				output.Empty = !HasWorkerLog(path);
			} else {
				output = new OutputLine(new CommandLine("Output", CommandLineKind.Echo), "Output", theme.Accent, FontWeights.SemiBold, font, fontSize, heading, Severity.None) {
					Backdrop = theme.Background,
					WorkerPath = path,
					IsWorkerOutput = true,
					Lazy = true,
					Empty = !HasWorkerLog(path),
					Depth = depth + 1
				};

				output.Collapsed = !openWorkers.Contains(OpenKey(output));
			}

			Count(output, +1);
			workerRows.Add(output);

			if (inner is not null) {
				workerRows.AddRange(inner);
			} else if (!output.Collapsed && skeleton) {
				// Left open: its lines come with the worker's details.
				var waiting = MakePendingRow(output);
				workerRows.Add(waiting);
				pendingRows[path + "|output"] = waiting;
			} else if (!output.Collapsed) {
				workerRows.AddRange(WorkerOutputRows(output));
			}

			foreach (var child in all.Where(other => string.Equals(other.Info.Parent, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))) {
				AddWorker(child.Path, child.Info, heading, depth + 1);
			}
		}

		// Top-level ones (or whose parent isn't here), in order; each brings its sub-workers.
		foreach (var (path, info) in all.Where(item => item.Info.Parent is null || !names.Contains(item.Info.Parent))) {
			AddWorker(path, info, null, 0);
		}

		// Anything left (a loop of parents): at the top level.
		foreach (var (path, info) in all) {
			AddWorker(path, info, null, 0);
		}

		// The ledger: what each column is, above the workers; then the sum
		// row, which holds the top-level workers (and so everything under them).
		if (workerRows.Count > 0) {
			// The header line, drawn like a database table's (the group's look: Shared\GroupLooks.cs).
			var look = WorkersLook;

			var ledger = kept.TryGetValue("ledger", out var keptLedger)
				? keptLedger
				: new OutputLine(new CommandLine(LedgerText, CommandLineKind.Notice), LedgerText, look.HeaderText, FontWeights.SemiBold, font, fontSize, null, Severity.None) {
					Backdrop = look.Header,
					RowBackground = look.Header
				};

			var tops = workerRows.Where(row => row.Command is null && row.WorkerPath is not null && !row.IsWorkerOutput).ToList();
			var sumText = $"[wrk] all {workerInfos.Count} worker{(workerInfos.Count == 1 ? "" : "s")}";
			OutputLine sum;

			if (kept.TryGetValue("sum", out var keptSum)) {
				sum = keptSum;
				sum.Text = sumText;
				sum.Children = 0;
			} else {
				sum = new OutputLine(new CommandLine(sumText, CommandLineKind.Echo), sumText, theme.Accent, FontWeights.SemiBold, font, fontSize, null, Severity.None) {
					Backdrop = theme.Background,
					FixedCounts = true,
					Depth = 0
				};
			}

			sum.Collapsed = openWorkers.Contains(SumClosedKey);

			foreach (var top in tops) {
				top.Command = sum;
				Count(top, +1);
			}

			// The blank line at the end, with a + (the add line of a database table): a click makes a new worker.
			var add = kept.TryGetValue("add", out var keptAdd)
				? keptAdd
				: new OutputLine(new CommandLine("add", CommandLineKind.Output), "", theme.Muted, FontWeights.Normal, font, fontSize, sum, Severity.None) {
					Backdrop = theme.Background,
					IsAddLine = true,
					AddBrush = look.Add,
					Depth = 0
				};

			add.Command = sum;
			workerRows.Add(add);
			workerRows.Insert(0, sum);
			workerRows.Insert(0, ledger);
			workerLedger = ledger;
			workerSum = sum;
			workerAdd = add;
		}

		workerRowSet.UnionWith(workerRows);
		allLines.InsertRange(0, workerRows);

		// Outputs open already: their TL;DRs back (as opening one does) - but not those whose rows were handed back
		// whole, with their TL;DRs.
		foreach (var open in workerRows.Where(row => row.IsWorkerOutput && !row.Lazy && !carried.Contains(row)).ToList()) {
			ApplyCachedTldrs(open);
		}

		rowsMadeFor = madeFor;

		// Laid out once the rows are in place (it places the cost and time
		// slots too): before, the worker rows only got theirs at the next
		// update, up to 15 s later.
		LayoutWorkerCells();
		UpdatePromptWidths();
	}

	// --- a worker's prompt (its first AI step's instruction) --------------------------

	// Each prompt box fills its row to the right: the output's width less the
	// indent, the fold slot, the "prompt" label, the ▶, the ERR room and a scrollbar.
	private void UpdatePromptWidths() {
		var available = output.ActualWidth;

		if (available <= 0) {
			return;
		}

		// The boxes end where the table does (its last column - and its sheet scrolls, so that may be past the panel's
		// right edge), not at the panel's right edge.
		if (columnsTotal > 0) {
			available = columnsAt.Err + Math.Ceiling(fontSize * 0.6 * 7 + 16) + 32;
		}

		foreach (var row in workerRows.Where(row => row.PromptWorker is not null)) {
			var label = Math.Ceiling(row.Size * 0.6 * 6);
			var play = Math.Ceiling(row.Size * 0.6) + 16;
			var gear = Math.Ceiling(row.Size) + 14 + 6;
			var used = 16 + row.Depth * 18 + 24 + label + play + gear + 12 + row.ErrorSlotWidth + 20;
			row.PromptWidth = Math.Max(160, available - used);
		}
	}

	private static string PromptOf(Workers.WorkerFile file) {
		return file.Commands.SelectMany(command => command.Blocks).FirstOrDefault(block => block.Kind == Workers.BlockKinds.Ai)?.Text ?? "";
	}

	private string WorkerPrompt(string path) => WorkerPromptInfo(path).Prompt;

	// The prompt, and whether its step has settings of its own (the gear shows blue).
	private (string Prompt, bool SettingsSet) WorkerPromptInfo(string path) {
		try {
			var written = File.GetLastWriteTimeUtc(path);

			if (promptCache.TryGetValue(path, out var known) && known.Written == written) {
				return (known.Prompt, known.SettingsSet);
			}

			var file = Workers.WorkerFile.Load(path);
			var prompt = PromptOf(file);
			var set = Workers.AiStepSettingsStore.FirstAiStep(file)?.Settings is { IsDefault: false };
			promptCache[path] = (written, prompt, set);
			return (prompt, set);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return ("", false);
		}
	}

	// Keep a prompt in the .wrk: the first AI step's instruction. A worker with
	// none gets one - the first command if it's still empty, else a new one.
	private void SetWorkerPrompt(string path, string text) {
		try {
			var file = Workers.WorkerFile.Load(path);

			if (file.Commands.SelectMany(command => command.Blocks).FirstOrDefault(block => block.Kind == Workers.BlockKinds.Ai) is { } block) {
				if (block.Text == text) {
					return;
				}

				block.Text = text;
			}
			else if (text.Trim().Length == 0) {
				return;
			}
			else if (file.Commands.Count > 0 && file.Commands[0].Blocks.All(part => part.Text.Trim().Length == 0)) {
				file.Commands[0].Blocks = [new Workers.CommandBlock { Kind = Workers.BlockKinds.Ai, Text = text }];
			}
			else {
				file.Commands.Add(new Workers.WorkerCommand { Blocks = [new Workers.CommandBlock { Kind = Workers.BlockKinds.Ai, Text = text }] });
			}

			file.Save(path);
			promptCache.Remove(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			Host.Report($"Couldn't keep the prompt of {Path.GetFileNameWithoutExtension(path)}: {exception.Message}", isError: true);
		}
	}

	// ▶: keep what's typed, then run the worker in the Worker window.
	private void PlayWorker(OutputLine promptRow, FrameworkElement play) {
		var path = promptRow.PromptWorker!;

		for (var at = VisualTreeHelper.GetParent(play); at is not null and not ListViewItem; at = VisualTreeHelper.GetParent(at)) {
			if (at is Panel panel && panel.Children.OfType<TextBox>().FirstOrDefault(box => box.Tag is "prompt") is { } box) {
				SetWorkerPrompt(path, box.Text);
				break;
			}
		}

		Host.Shared.Post(Workers.WorkerKeys.Selected, path);
		Host.ShowPanel("worker");
		Host.Shared.Post(Workers.WorkerKeys.RunRequest, $"{path}|{DateTime.UtcNow.Ticks}");
	}

	// The gear on a prompt row: show or hide the settings row under it. The rows are made again (a
	// beat later, so the click that did it has finished with the row it was on).
	private void ToggleSettings(string path) {
		if (!openSettings.Remove(path)) {
			openSettings.Add(path);
		}

		View.DispatcherQueue.TryEnqueue(() => {
			LoadWorkers();
			SyncShown();
		});
	}

	// A worker's settings row (SettingsWorker): the line of toggles for its first AI step in the row's
	// "aisettings" part - the same line (Workers.AiStepSettingsLine) the Worker window has under an AI
	// step, reading and writing the same settings in the .wrk. Another row (or none, a recycled one):
	// the part is emptied.
	private void FillSettings(Grid row, OutputLine? line) {
		if (Body(row)?.Children.OfType<Border>().FirstOrDefault(part => part.Tag is "aisettings") is not { } host) {
			return;
		}

		if (line?.SettingsWorker is not { } path) {
			host.Child = null;
			return;
		}

		var settings = Workers.AiStepSettingsStore.Read(path, out var hasStep);

		if (!hasStep) {
			host.Child = new TextBlock {
				Text = "This worker has no AI step yet - type a prompt above first.",
				FontFamily = line.Font, FontSize = line.Size, Foreground = line.Brush, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center
			};

			return;
		}

		host.Child = new Workers.AiStepSettingsLine(
			() => Workers.AiStepSettingsStore.Read(path, out _),
			changed => {
				if (!Workers.AiStepSettingsStore.Write(path, changed)) {
					Host.Report($"Couldn't keep the settings of {Path.GetFileNameWithoutExtension(path)}.", isError: true);
				}

				promptCache.Remove(path);

				// The gear on its prompt row turns blue (or not) as the settings do.
				foreach (var prompt in workerRows.Where(candidate => string.Equals(candidate.PromptWorker, path, StringComparison.OrdinalIgnoreCase))) {
					prompt.ShowGear(openSettings.Contains(path), changed is { IsDefault: false });
				}
			},
			() => Workers.WorkerFile.ReadPermissions(path),
			line.Font, line.Size, line.Brush).Element;
	}

	// A worker's name as the Workers list shows it: its file's name, whole -
	// a sub-worker's too ("Test package… - New worker", not just "New worker").
	private static string ListName(string path) {
		return Path.GetFileNameWithoutExtension(path);
	}

	// How many letters of its step a sub-worker's file name keeps before the … (WorkerFile.CreatePlanStep and Split), and
	// the most a label shows of a step.
	private const int StepNameLetters = 40;
	private const int MaxLabelChars = 400;

	// What a worker is called in the table: its file name - except a sub-worker made from a step (a plan's, a split TODO),
	// whose file name has only the first 40 letters of the step and ends in "…": its label gives the whole step, so the
	// text fills its column and the column cuts it with its own … where the column ends (a wider column shows more). The
	// step is its AI step's instruction as it stands (read with the prompt rows, cached by the file's write time). A
	// worker whose name no longer starts its step (renamed, its step edited) keeps its file name. Only what is shown
	// changes: renaming, opening and running go by the file's path, never by this label.
	private string WorkerLabel(string path) {
		var name = ListName(path);

		if (!name.EndsWith('…')) {
			return name;
		}

		// The step as the file name was made from it: file name characters out, spaces collapsed.
		var invalid = Path.GetInvalidFileNameChars();
		var step = new string(WorkerPrompt(path).Trim().Select(character => invalid.Contains(character) ? ' ' : character).ToArray());
		step = string.Join(' ', step.Split(' ', StringSplitOptions.RemoveEmptyEntries));

		if (step.Length <= StepNameLetters) {
			return name;
		}

		var kept = step[..StepNameLetters].TrimEnd();
		var stem = name[..^1];

		if (!stem.EndsWith(kept, StringComparison.Ordinal)) {
			return name;
		}

		return stem[..^kept.Length] + (step.Length <= MaxLabelChars ? step : step[..MaxLabelChars].TrimEnd() + "…");
	}

	// What's remembered as open: a worker by its path, its Output by "path|output".
	private static string OpenKey(OutputLine heading) {
		return heading.IsWorkerOutput ? heading.WorkerPath + "|output" : heading.WorkerPath ?? "";
	}

	// How the worker runner writes what you say to the AI's thread
	// (WorkerRunner: a reply; your answers to its questions, after its list
	// of them).
	private const string ReplyMark = "    you reply: ";
	private const string AnswerMark = "    ? ";
	private const string AsksMark = "    ? the AI asks ";
	private const string YourAnswerMark = "      your answer: ";
	private const int ResponseChars = 140;

	// A worker's current output: its thread as it stands - the last run you
	// started ("Run …") and the replies and resumes after it (else its last
	// command result), one row per line under its Output. Each thing you
	// said to the AI (a reply, a round of answers) starts a "[rsp]" group
	// there, holding everything up to the next one - folded but for the
	// latest, each with its own TL;DR. Read now, the first time Output is
	// opened.
	private List<OutputLine> WorkerOutputRows(OutputLine output, List<Workers.WorkerLogEntry>? preRead = null) {
		output.Lazy = false;
		var theme = Host.Theme;
		var rows = new List<OutputLine>();

		// preRead: the log's entries, read in the background (a load in pieces).
		var entries = preRead ?? (output.WorkerPath is { } path ? Workers.WorkerLog.Read(path) : []);
		var runs = entries.Where(entry => entry.Type == Workers.WorkerLogEntry.RunType).ToList();
		var from = runs.FindLastIndex(entry => entry.Title?.StartsWith("Run ", StringComparison.Ordinal) == true);
		var shown = runs.Count > 0 ? runs.Skip(Math.Max(0, from)).ToList() : entries.Count > 0 ? [entries[^1]] : [];
		var last = shown.FirstOrDefault();

		// What the Output's TL;DRs are kept by: the run that started the thread.
		output.OutputDate = last?.At;

		OutputLine? response = null;
		var responses = new List<OutputLine>();

		void Add(string text, Brush brush) {
			var owner = response ?? output;
			var source = new CommandLine(text, CommandLineKind.Output);
			var row = new OutputLine(source, text, brush, FontWeights.Normal, font, fontSize, owner, Severity.Of(text, CommandLineKind.Output)) {
				Depth = owner.Depth + 1
			};

			Count(row, +1);

			// In a response: the Output counts it too (all its lines, errors, cost).
			if (!ReferenceEquals(owner, output)) {
				output.Children++;

				if (row.Severity == Severity.Error) {
					output.Errors++;
				} else if (row.Severity == Severity.Warning) {
					output.Warnings++;
				}

				if (AiCost.Of(text) is { } spent) {
					output.Cost += spent;
				}
			}

			rows.Add(row);
		}

		static string Clip(string text) {
			return text.Length > ResponseChars ? text[..(ResponseChars - 1)] + "…" : text;
		}

		// A new response: its heading under the Output; what follows goes in it.
		void Respond(Workers.WorkerLogEntry entry, int number, string what) {
			var key = $"rsp:{entry.At:o}#{number}";
			var text = Clip(TerminalGroups.ResponsePrefix + what);
			response = null;

			var heading = new OutputLine(new CommandLine(text, CommandLineKind.Echo), text, theme.Accent, FontWeights.SemiBold, font, fontSize, output, Severity.None) {
				Backdrop = theme.Background,
				ResponseWorker = output.WorkerPath,
				ResponseKey = key,
				StateKey = $"rsp|{output.WorkerPath}|{key}",
				Depth = output.Depth + 1
			};

			Count(heading, +1);
			rows.Add(heading);
			responses.Add(heading);
			response = heading;
		}

		// An earlier version: its conversation (the worker's own file).
		if (output.ShownVersion is { } number && output.WorkerPath is { } file) {
			output.Empty = false;

			try {
				var past = VersionedStep(Workers.WorkerFile.Load(file))?.PastThreads?.FirstOrDefault(thread => thread.Number == number);

				if (past is null) {
					Add($"(version {number} isn't in the worker any more)", theme.Muted);
					return rows;
				}

				output.OutputDate = past.Started ?? past.Ended;
				Add($"v{number}: {(past.Started is { } started ? started.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") : "?")} to {past.Ended.LocalDateTime:yyyy-MM-dd HH:mm:ss}", theme.Muted);

				foreach (var entry in past.Entries) {
					Add(entry.Role == Workers.ThreadEntry.Ai ? "AI:" : "You:", entry.Role == Workers.ThreadEntry.Ai ? theme.Accent : theme.Muted);

					foreach (var text in entry.Text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n')) {
						Add("  " + text, theme.Text);
					}
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
				Add($"(couldn't read version {number}: {exception.Message})", theme.Muted);
			}

			return rows;
		}

		output.Empty = last is null;

		if (last is null) {
			Add("(nothing in its log yet - run it in the Worker window)", theme.Muted);
			return rows;
		}

		foreach (var entry in shown) {
			// Each run's heading is the Output's, not the response before it.
			response = null;
			Add($"{entry.At.LocalDateTime:yyyy-MM-dd HH:mm:ss}  {(entry.Type == Workers.WorkerLogEntry.RunType ? entry.Title : $"command {entry.Index + 1}: {entry.Command} (exit {entry.Exit})")}", theme.Muted);

			var said = 0;
			List<string>? answers = null;

			foreach (var line in entry.Output.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n')) {
				if (line.StartsWith(ReplyMark, StringComparison.Ordinal)) {
					Respond(entry, said++, line[ReplyMark.Length..].Trim());
					answers = null;
				} else if (line.StartsWith(AnswerMark, StringComparison.Ordinal) && !line.StartsWith(AsksMark, StringComparison.Ordinal)) {
					// A round of answers: "? question" / "your answer: …" pairs.
					if (answers is null) {
						Respond(entry, said++, "your answers");
						answers = [];
					}
				} else if (answers is not null && line.StartsWith(YourAnswerMark, StringComparison.Ordinal)) {
					answers.Add(line[YourAnswerMark.Length..].Trim());
					response!.Text = Clip($"{TerminalGroups.ResponsePrefix}{answers.Count} answer{(answers.Count == 1 ? "" : "s")}: {string.Join(" / ", answers)}");
				} else {
					answers = null;
				}

				Add(line, theme.Text);
			}
		}

		// Folded but for the latest - or as you left each.
		for (var index = 0; index < responses.Count; index++) {
			responses[index].Collapsed = !IsOpen(responses[index].StateKey!, index == responses.Count - 1);
		}

		return rows;
	}

	// An Output's TL;DRs made before come back: its responses', then its own.
	private void ApplyCachedTldrs(OutputLine output) {
		foreach (var response in workerRows.Where(row => row.ResponseKey is not null && row.IsInside(output)).ToList()) {
			ApplyCachedTldr(response, show: false);
		}

		ApplyCachedTldr(output, show: false);
	}

	// Opening a worker's Output for the first time: its output is read and
	// put under it.
	private void LoadWorkerOutputIfNeeded(OutputLine heading) {
		if (!heading.Lazy || !heading.IsWorkerOutput) {
			return;
		}

		// Opened before the worker's details are in (the list is still loading in pieces): "…loading" under it, and
		// this worker is read next - FillWorkerDetails puts its lines in.
		if (heading.WorkerPath is { } workerPath && DetailsPending(workerPath)) {
			if (!pendingRows.ContainsKey(workerPath + "|output")) {
				var waiting = MakePendingRow(heading);
				var after = workerRows.IndexOf(heading);
				workerRows.Insert(after + 1, waiting);
				workerRowSet.Add(waiting);
				allLines.Insert(allLines.IndexOf(heading) + 1, waiting);
				pendingRows[workerPath + "|output"] = waiting;
			}

			PrioritizeWorker(workerPath, withOutput: true);
			return;
		}

		var rows = WorkerOutputRows(heading);
		var at = workerRows.IndexOf(heading);
		workerRows.InsertRange(at + 1, rows);
		workerRowSet.UnionWith(rows);
		allLines.InsertRange(allLines.IndexOf(heading) + 1, rows);
		ApplyCachedTldrs(heading);
		UpdateTimes();

		// The new rows are in the sheet: where it is scrolled to.
		PlaceColumns();
	}

	// --- TL;DR (Shared\OutputTldr) -------------------------------------------------

	// A group's own output, as text (what its TL;DR is of).
	private string GroupText(OutputLine group) {
		return string.Join('\n', allLines.Where(row => row.IsInside(group) && !row.IsCommand && !row.IsTldr).Select(row => row.Text));
	}

	// A group's lines flagged as errors (what ERR counts), in order.
	private List<string> ErrorLines(OutputLine group) {
		return allLines.Where(row => row.IsInside(group) && !row.IsCommand && !row.IsTldr && row.Severity == Severity.Error).Select(row => row.Text).ToList();
	}

	// A third of the output's width, in characters (at least OutputTldr.MinLine).
	private int TldrLineChars() {
		measurer.FontFamily = font;
		measurer.FontSize = fontSize;
		measurer.FontWeight = FontWeights.Normal;
		measurer.Text = new string('0', 20);
		measurer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
		var charWidth = measurer.DesiredSize.Width > 0 ? measurer.DesiredSize.Width / 20 : fontSize * 0.6;
		return Math.Max(OutputTldr.MinLine, (int)(output.ActualWidth / 3 / charWidth) - 7);
	}

	// The TL;DR button: one AI request for this group's output (a worker's
	// Output is read first), then its TL;DR goes in as the group's first row.
	private async Task MakeTldrAsync(OutputLine group) {
		if (group.TldrState is "TL;DR…") {
			return;
		}

		if (group.IsWorkerOutput && group.Lazy) {
			LoadWorkerOutputIfNeeded(group);
		}

		var text = GroupText(group);

		if (text.Trim().Length == 0) {
			group.TldrState = "nothing to sum up";
			return;
		}

		group.TldrState = "TL;DR…";

		try {
			// Again (it has one): a new version, not the one kept.
			var result = await OutputTldr.MakeAsync(Host, text, TldrLineChars(), CancellationToken.None, fresh: group.HasTldr, errorLines: ErrorLines(group));

			// A worker's run: kept in the worker too (the first time, with any made before).
			if (RunKey(group) is { } run && RunWorker(group) is { } workerPath) {
				var kept = Workers.WorkerFile.ReadTldrs(workerPath, run);
				var serialized = OutputTldr.Serialize(result);
				Workers.WorkerFile.AddTldrs(workerPath, run, kept.Count == 0 ? OutputTldr.Stored(Host, text) : kept.Any(version => version.SequenceEqual(serialized)) ? [] : [serialized]);
			}

			group.TldrState = null;
			group.TldrCount = TldrVersionsOf(group, text).Count;
			group.TldrIndex = group.TldrCount - 1;
			ReplaceTldr(group, result);
		}
		catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException or TimeoutException) {
			group.TldrState = "TL;DR failed";
			Host.Report($"TL;DR failed: {exception.Message}", isError: true);
		}
	}

	// Its TL;DR as the group's first row: "TL;DR <one line>", folded; inside
	// it the points, then "Full output" (folded) with the group's lines.
	private void ApplyTldr(OutputLine group, TldrResult result, bool show) {
		if (group.HasTldr) {
			return;
		}

		var theme = Host.Theme;
		// Its lines go under "Full output"; its responses ([rsp]) stay its
		// own, after the TL;DR, so each still shows (with its own TL;DR).
		var lines = allLines.Where(row => ReferenceEquals(row.Command, group) && row.ResponseKey is null).ToList();
		var responses = allLines.Where(row => ReferenceEquals(row.Command, group) && row.ResponseKey is not null).ToList();
		var depth = group.Depth;

		// Its rows' open/closed state is kept by the output they sum up.
		var key = "tldr:" + OutputTldr.KeyOf(GroupText(group))[..16];

		var line = new OutputLine(new CommandLine("TL;DR", CommandLineKind.Echo), $"TL;DR  {result.Line}", theme.Accent, FontWeights.SemiBold, font, fontSize, group, Severity.None) {
			Backdrop = theme.Background,
			IsTldr = true,
			Depth = depth + 1,
			StateKey = key + "|line",
			Collapsed = !IsOpen(key + "|line", false),
			Suffix = $"{(group.OutputDate ?? result.Made).LocalDateTime:yyyy-MM-dd HH:mm}",
			Cost = result.Cost ?? 0,
			CostUnknown = result.Cost is null
		};

		var rows = new List<OutputLine> { line };

		foreach (var point in result.Points) {
			rows.Add(new OutputLine(new CommandLine(point, CommandLineKind.Output), $"• {point}", theme.Text, FontWeights.Normal, font, fontSize, line, Severity.Of(point, CommandLineKind.Output)) {
				IsTldr = true,
				Depth = depth + 2
			});
		}

		// Each error line: its explanation, opening to the line itself (the
		// same lines, in the same order, as ErrorLines sent for explaining -
		// a response's inside it too).
		var errorLines = allLines.Where(row => row.IsInside(group) && !row.IsCommand && !row.IsTldr && row.Severity == Severity.Error).ToList();

		if (result.Errors.Count > 0 && errorLines.Count > 0) {
			var errorsGroup = new OutputLine(new CommandLine("Errors", CommandLineKind.Echo), $"Errors ({errorLines.Count})", theme.Danger, FontWeights.SemiBold, font, fontSize, line, Severity.None) {
				Backdrop = theme.Background,
				IsTldr = true,
				Depth = depth + 2,
				StateKey = key + "|errors",
				Collapsed = !IsOpen(key + "|errors", AutoShowErrors)
			};

			rows.Add(errorsGroup);

			for (var index = 0; index < errorLines.Count; index++) {
				var explained = index < result.Errors.Count ? result.Errors[index] : "(not explained)";
				var error = new OutputLine(new CommandLine(explained, CommandLineKind.Echo), $"✕ {explained}", theme.Danger, FontWeights.Normal, font, fontSize, errorsGroup, Severity.None) {
					Backdrop = theme.Background,
					IsTldr = true,
					Depth = depth + 3,
					StateKey = key + $"|err{index}",
					Collapsed = !IsOpen(key + $"|err{index}", false)
				};

				var original = new OutputLine(new CommandLine(errorLines[index].Text, CommandLineKind.Output), errorLines[index].Text, theme.Muted, FontWeights.Normal, font, fontSize, error, Severity.None) {
					IsTldr = true,
					Depth = depth + 4
				};

				error.Children = 1;
				rows.Add(error);
				rows.Add(original);
			}

			errorsGroup.Children = errorLines.Count;
		}

		var full = new OutputLine(new CommandLine("Full output", CommandLineKind.Echo), "Full output", theme.Muted, FontWeights.SemiBold, font, fontSize, line, Severity.None) {
			Backdrop = theme.Background,
			IsTldr = true,
			Depth = depth + 2,
			StateKey = key + "|full",
			Collapsed = !IsOpen(key + "|full", false)
		};

		rows.Add(full);
		line.Children = rows.Count(row => ReferenceEquals(row.Command, line));

		// The group's lines move under "Full output" (a response with its own).
		foreach (var moved in lines) {
			Reparent(moved, full, depth + 3);
			full.Children++;

			if (moved.IsCommand) {
				full.Errors += moved.Errors;
				full.Warnings += moved.Warnings;
			} else if (moved.Severity == Severity.Error) {
				full.Errors++;
			} else if (moved.Severity == Severity.Warning) {
				full.Warnings++;
			}
		}

		allLines.InsertRange(allLines.IndexOf(group) + 1, rows);

		// In the worker list: the TL;DR's rows are the list's too.
		if (workerRowSet.Contains(group)) {
			workerRows.InsertRange(workerRows.IndexOf(group) + 1, rows);
			workerRowSet.UnionWith(rows);
		}

		// The responses after everything else in it (the TL;DR and its Full
		// output), in their order, each with what's inside it.
		foreach (var response in responses) {
			MoveToEnd(allLines, group, response);

			if (workerRowSet.Contains(group)) {
				MoveToEnd(workerRows, group, response);
			}
		}

		group.HasTldr = true;

		// Its rows' cost slots at once (not at the next update).
		PlaceSlots();

		if (!show) {
			return;
		}

		// Shown: the group open, its TL;DR line in place of its lines.
		if (Filtering) {
			ShowMatching(keepAtEnd: false);
		} else if (group.Collapsed) {
			ToggleCollapsed(group);
		} else {
			foreach (var moved in this.lines.Where(row => row.IsInside(group)).ToList()) {
				this.lines.Remove(moved);
			}

			// Its TL;DR rows that show (some may be remembered open).
			if (this.lines.IndexOf(group) is >= 0 and var at) {
				for (var index = allLines.IndexOf(group) + 1; index < allLines.Count && allLines[index].IsInside(group); index++) {
					if (allLines[index].AllOpen) {
						this.lines.Insert(++at, allLines[index]);
					}
				}
			}
		}
	}

	// A TL;DR made before for exactly this output comes back (no request).
	private void ApplyCachedTldr(OutputLine group, bool show) {
		if (group.HasTldr || group.IsTldr || group.FixedCounts || !group.IsCommand) {
			return;
		}

		var text = GroupText(group);

		if (text.Trim().Length > 0 && TldrVersionsOf(group, text) is { Count: > 0 } versions) {
			group.TldrCount = versions.Count;
			group.TldrIndex = versions.Count - 1;
			ApplyTldr(group, versions[^1], show);
		}
	}

	// Which run of a worker its Output shows - what its TL;DRs are kept by in
	// the worker: "run:<when it ran>", or "v<n>" for an earlier conversation;
	// a response under it: "rsp:<when its run ended>#<which>".
	private static string? RunKey(OutputLine group) {
		return group.ResponseKey is { } response ? (group.ResponseWorker is null ? null : response)
			: !group.IsWorkerOutput || group.WorkerPath is null ? null
			: group.ShownVersion is { } number ? $"v{number}"
			: group.OutputDate is { } at ? "run:" + at.ToString("o")
			: null;
	}

	// The worker whose file keeps the group's TL;DRs (its Output's, or a response's).
	private static string? RunWorker(OutputLine group) {
		return group.WorkerPath ?? group.ResponseWorker;
	}

	// A group's TL;DR versions: a worker run's from the worker (made before
	// they were kept there: from the TL;DR store, then copied into the
	// worker), anything else's from the TL;DR store (by its text).
	private List<TldrResult> TldrVersionsOf(OutputLine group, string text) {
		if (RunKey(group) is { } run && RunWorker(group) is { } workerPath) {
			if (Workers.WorkerFile.ReadTldrs(workerPath, run) is { Count: > 0 } kept) {
				return OutputTldr.FromStored(kept, TldrLineChars());
			}

			if (OutputTldr.Stored(Host, text) is { Count: > 0 } earlier) {
				Workers.WorkerFile.AddTldrs(workerPath, run, earlier);
			}
		}

		return OutputTldr.Versions(Host, text, TldrLineChars()).ToList();
	}
}
