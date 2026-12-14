using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.Gui.Panels.Workers;

public sealed partial class WorkerRunner
{
	// The run paused because an AI step is waiting on you (not Exit).
	private bool pausedForYou;

	private const int MaxThreadSent = 20;
	private const int MaxThreadEntry = 6000;

	private static void AddToThread(WorkerCommand command, string role, string text) {
		if (text.Trim().Length == 0) {
			return;
		}

		// A new conversation: a new version.
		if (command.Thread is not { Count: > 0 }) {
			command.Thread = [];
			command.ThreadNumber ??= command.NextThreadNumber();
			command.ThreadStarted ??= DateTimeOffset.Now;
		}

		// All of it is kept (only the last MaxThreadSent are sent).
		command.Thread.Add(new ThreadEntry { Role = role, Text = text.Trim(), At = DateTimeOffset.Now });
	}

	// Nothing to go on (no answer, no reply): a whole-worker run pauses
	// here, to carry on when you reply under the output. A run of just this
	// step (▶, Send on the card) ends waiting instead - there's nothing to resume.
	private (int ExitCode, string? Output) WaitForYou(string why) {
		if (TrackState && workerPath is not null) {
			Emit($"    {why} - the worker pauses here: reply under this command's output, then Send & continue", true);
			exiting = true;
			pausedForYou = true;
			throw new WorkerPausedException(why);
		}

		Emit($"    {why} - reply under this command's output, then Send", true);
		return (NeedsAnswersExitCode, null);
	}

	// One question step: asks you its question (AskQuestion) and keeps the answer - on the step (Questions: the box starts
	// with it next time), in the run (RunAnswers, which AI steps are told) and, when the step names a variable, in that
	// (Variables, so {name} is the answer in the steps after it). An empty answer is a skip: the step goes on without one.
	// With nobody to ask (no window - the phone's runs) the last answer is used; with none either, the step ends with
	// NeedsAnswersExitCode. capture: keep the answer for the next command (a pipe).
	private async Task<(int ExitCode, string? Output)> RunQuestionAsync(WorkerCommand command, string question, bool capture, CancellationToken token) {
		question = question.Trim();

		var last = command.Questions?.FirstOrDefault(known => string.Equals(known.Text, question, StringComparison.OrdinalIgnoreCase))?.Answer;
		last = string.IsNullOrWhiteSpace(last) ? null : last.Trim();

		Emit($"    ? {question}", false);

		var reply = AskQuestion is null
			? new QuestionReply(null, false)
			: await AskQuestion(command, question, last, token);

		var answer = string.IsNullOrWhiteSpace(reply.Answer) ? null : reply.Answer.Trim();

		if (!reply.Asked) {
			if (last is null) {
				Emit("    nobody to ask here, and no earlier answer - run this worker in the Worker window to answer it", true);
				return (NeedsAnswersExitCode, null);
			}

			Emit("    nobody to ask here - the last answer is used", false);
			answer = last;
		} else if (answer is null) {
			Emit("    skipped - no answer given", false);
			return (0, null);
		}

		Emit($"    answer: {answer.ReplaceLineEndings(" / ")}", false);

		command.Questions = [new AiQuestion { Text = question, Answer = answer }];
		RunAnswers[question] = new AiQuestion { Text = question, Answer = answer };

		// An AI step of this run that asked the same thing is told this answer, not an older one.
		foreach (var step in runSteps.Where(other => other.IsAi && other.Questions is not null)) {
			foreach (var asked in step.Questions!.Where(item => string.Equals(item.Text, question, StringComparison.OrdinalIgnoreCase))) {
				(asked.Answer, asked.Guessed) = (answer, false);
			}
		}

		if (command.AnswerName is { } name) {
			Variables[name] = answer;
			Emit($"    {{{name}}} is now this answer", false);
		}

		return (0, capture ? answer + "\n" : null);
	}

	// What question steps asked you in this run and what you answered, for an AI step's prompt - without what the step
	// asked itself (it has those answers already, in its own list: "You asked earlier ...").
	private string QuestionStepsText(WorkerCommand command) {
		var told = RunAnswers.Values
			.Where(item => command.Questions?.Any(own => own.IsAnswered && string.Equals(own.Text, item.Text, StringComparison.OrdinalIgnoreCase)) != true)
			.ToList();

		if (told.Count == 0) {
			return "";
		}

		var text = new StringBuilder("\n\nThe user was asked these questions earlier in this run, and answered:");

		foreach (var item in told) {
			text.Append($"\nQ: {item.Text}\n{item.AnswerLine()}");
		}

		return text.ToString();
	}

	// One Call step: "name" or "name {json}". Shows the result's "text" (or
	// the JSON); exit code is its "exitCode" (0 when it has none), or 1 when
	// the call fails (shown why).
	private async Task<(int ExitCode, string? Output)> RunCallAsync(string text, bool capture, CancellationToken token) {
		if (Call is null) {
			Emit("    Call steps can't run here (no connection to Alexander's Core).", true);
			return (1, null);
		}

		var trimmed = text.Trim();
		var space = trimmed.IndexOfAny([' ', '\t']);
		var name = space < 0 ? trimmed : trimmed[..space];
		var payload = space < 0 ? null : trimmed[(space + 1)..].Trim();

		string? result;

		try {
			result = await Call(name, payload, token);
		}
		catch (InvalidOperationException exception) {
			Emit($"    call failed: {exception.Message}", true);
			return (1, null);
		}

		var shown = result ?? "";
		var exitCode = 0;

		try {
			if (!string.IsNullOrWhiteSpace(result) && JsonDocument.Parse(result).RootElement is { ValueKind: JsonValueKind.Object } root) {
				if (root.TryGetProperty("text", out var said) && said.ValueKind == JsonValueKind.String) {
					shown = said.GetString() ?? "";
				}

				if (root.TryGetProperty("exitCode", out var code) && code.TryGetInt32(out var number)) {
					exitCode = number;
				}
			}
		}
		catch (JsonException) {
			// Not JSON: shown as it came.
		}

		if (!capture) {
			foreach (var part in shown.Split('\n')) {
				Emit(part.TrimEnd('\r'), exitCode != 0);
			}
		}

		return (exitCode, capture ? shown.TrimEnd() + "\n" : null);
	}

	private void EmitAnswers(IEnumerable<AiQuestion> questions) {
		foreach (var question in questions) {
			Emit($"    ? {question.Text}", false);
			Emit($"      {(question.Guessed ? "best guess" : "your answer")}: {(question.IsAnswered ? question.Answer!.Trim().ReplaceLineEndings(" / ") : "(none)")}", false);
		}
	}

	// How an AI step ends its answer: what's left to do (```todo), then what
	// it needs to know (```questions) - both taken out of the answer and
	// shown on the command instead.
	private const string EndingInstructions =
		"\n\nEnd your reply like this, leaving out a block you don't need:\n" +
		"- If anything is still left to do that you couldn't do yourself - " +
		"steps for the user, or work for a later step - list it in a block\n```todo\none step per line, in order\n```\n" +
		"  It replaces any earlier list: keep the steps still open, drop the ones that are done. Leave the block out when the job is fully done.\n" +
		"  When you write a todo block, put a short wrap-up just above it, in plain words:\n" +
		"  **What's left** - simple bullet points, one short line each.\n" +
		"  **Needed for a first release** and **Optional (can wait)** - the same items split in two, each with a few words on why.\n" +
		"  Start each optional step in the todo block with \"Optional:\".\n" +
		"- If you can't do this properly without more information from the user, ask for it in a block\n```questions\none question per line\n```\n" +
		"  Only ask what you really need, and nothing already given above.\n" +
		"- If the user has to download something you can't fetch yourself (an installer, a mod file, a tool), list each one in a block\n```downloads\nname | https://the-full-address\n```\n" +
		"  One per line: a name, a bar, then the real address of the file or its download page, written out in full (no Markdown link). " +
		"Only addresses you are sure about; it replaces any earlier list. Leave the block out when there is nothing to download.\n" +
		"Nothing after the blocks.";

	// The TODO list it gave before, with what the user has ticked off.
	private static string TodoContext(WorkerCommand command) {
		if (command.Todos is not { Count: > 0 } todos) {
			return "";
		}

		var text = new StringBuilder("\n\nYour TODO list from before ([x] = the user has done it):");

		foreach (var todo in todos) {
			text.Append($"\n- [{(todo.Done ? "x" : " ")}] {todo.Text}{(todo.SplitTo is { } child && !todo.Done ? $" (split off: the sub-worker {Path.GetFileNameWithoutExtension(child)} is doing it - leave it to that one)" : "")}");
		}

		return text.ToString();
	}

	// ```todo ... ``` in an answer: the answer without it, and its steps
	// (null when there's no block - the list stays as it was).
	internal static (string Text, List<string>? Todos) TakeTodos(string answer) {
		var match = System.Text.RegularExpressions.Regex.Match(answer, @"```\s*todo\s*\r?\n(?<body>.*?)```",
			System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

		if (!match.Success) {
			return (answer, null);
		}

		var steps = match.Groups["body"].Value
			.Split('\n')
			.Select(line => System.Text.RegularExpressions.Regex.Replace(line.Trim(), @"^(?:[-*•]|\d+[.)]|\[[ xX]?\])\s*", ""))
			.Where(line => line.Length > 0)
			.ToList();

		return ((answer[..match.Index] + answer[(match.Index + match.Length)..]).TrimEnd(), steps);
	}

	// A new list from the AI: steps it kept keep your ticks; an empty block
	// means it's all done.
	private static void MergeTodos(WorkerCommand command, List<string> steps) {
		var before = command.Todos ?? [];

		command.Todos = steps.Count == 0 ? null : steps
			.Select(step => new TodoItem {
				Text = step,
				Done = before.Any(old => old.Done && string.Equals(old.Text, step, StringComparison.OrdinalIgnoreCase)),
				// Still split off, if it was.
				SplitTo = before.FirstOrDefault(old => old.SplitTo is not null && string.Equals(old.Text, step, StringComparison.OrdinalIgnoreCase))?.SplitTo
			})
			.ToList();
	}

	private void EmitTodos(WorkerCommand command) {
		if (command.Todos is not { Count: > 0 } todos) {
			return;
		}

		Emit($"    ☐ to do ({command.OpenTodos} of {todos.Count} open):", false);

		foreach (var todo in todos) {
			Emit($"      {(todo.Done ? "☑" : "☐")} {todo.Text}", false);
		}
	}

	// ```questions ... ``` at the end of an answer: the answer without it, and its lines.
	internal static (string Text, List<string> Questions) TakeQuestions(string answer) {
		var match = System.Text.RegularExpressions.Regex.Match(answer, @"```\s*questions\s*\r?\n(?<body>.*?)```",
			System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

		if (!match.Success) {
			return (answer, []);
		}

		var questions = match.Groups["body"].Value
			.Split('\n')
			.Select(line => System.Text.RegularExpressions.Regex.Replace(line.Trim(), @"^(?:[-*•]|\d+[.)])\s*", ""))
			.Where(line => line.Length > 0)
			.ToList();

		return ((answer[..match.Index] + answer[(match.Index + match.Length)..]).TrimEnd(), questions);
	}

	// ```downloads ... ``` in an answer: the answer without it, and what was in it (null when there's no
	// block - the list stays as it was). A line is "name | https://address" (a dash or a colon for the bar,
	// a bullet or number in front, and a Markdown link all read too). Only http and https addresses count,
	// so nothing but a web page can be opened from the card; a block with no usable line is an empty list
	// (it clears the old one).
	internal static (string Text, List<DownloadItem>? Downloads) TakeDownloads(string answer) {
		var match = System.Text.RegularExpressions.Regex.Match(answer, @"```\s*downloads?\s*\r?\n(?<body>.*?)```",
			System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

		if (!match.Success) {
			return (answer, null);
		}

		var items = new List<DownloadItem>();

		foreach (var raw in match.Groups["body"].Value.Split('\n')) {
			var line = System.Text.RegularExpressions.Regex.Replace(raw.Trim(), @"^(?:[-*•]|\d+[.)]|\[[ xX]?\])\s*", "");
			var found = System.Text.RegularExpressions.Regex.Match(line, @"https?://[^\s<>""]+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

			if (!found.Success) {
				continue;
			}

			var address = found.Value.TrimEnd('.', ',', ';', ')', ']', '>', '\'', '*', '`');

			if (address.Length > 2000 || !Uri.TryCreate(address, UriKind.Absolute, out var uri)
				|| (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0
				|| items.Any(item => string.Equals(item.Url, address, StringComparison.OrdinalIgnoreCase))) {
				continue;
			}

			var name = (line[..found.Index] + line[(found.Index + found.Length)..]).Trim(' ', '\t', '-', '–', '—', ':', '|', '(', ')', '[', ']', '<', '>', '*', '`');
			name = name.Length == 0 ? uri.Host : name.Length <= 120 ? name : name[..120] + "…";
			items.Add(new DownloadItem { Name = name, Url = address });
		}

		return ((answer[..match.Index] + answer[(match.Index + match.Length)..]).TrimEnd(), items);
	}

	// A new list from the AI: an address it kept keeps your tick; an empty block clears the list.
	private static void MergeDownloads(WorkerCommand command, List<DownloadItem> links) {
		var before = command.Downloads ?? [];

		foreach (var link in links) {
			link.Done = before.Any(old => old.Done && string.Equals(old.Url, link.Url, StringComparison.OrdinalIgnoreCase));
		}

		command.Downloads = links.Count == 0 ? null : links;
	}

	private void EmitDownloads(WorkerCommand command) {
		if (command.Downloads is not { Count: > 0 } downloads) {
			return;
		}

		Emit($"    ⬇ to download ({command.OpenDownloads} of {downloads.Count} open) - Alexander downloads nothing itself; open each address (the step's card has an Open button for each):", false);

		foreach (var item in downloads) {
			Emit($"      {(item.Done ? "☑" : "⬇")} {item.Name} - {item.Url}", false);
		}
	}

	// One AI step: exit 0 with the answer, NeedsAnswersExitCode when it has
	// questions you left for later, or 1 with why it stopped. When it asks
	// something, the worker waits for your answers (AskUser) and asks again
	// with them; the questions and answers stay on the command as context.
	// capture: keep the answer for the next command instead of showing it.
	// One AI step. Its project (its own Folder part, else the worker's Folder step) is settled first -
	// with the AI folder in it made - and stays the step's (stepProject: its roots, what the AI is told,
	// the held permissions) until it ends.
	private async Task<(int ExitCode, string? Output)> RunAiAsync(WorkerCommand command, string instruction, string? input, bool capture, CancellationToken token) {
		var (project, problem) = ProjectOf(command);

		if (problem is not null) {
			Emit($"    can't use the project folder: {problem}", true);
			return (1, null);
		}

		stepProject = project;

		try {
			return await RunAiStepAsync(command, instruction, input, capture, token);
		}
		finally {
			stepProject = null;
		}
	}

	private async Task<(int ExitCode, string? Output)> RunAiStepAsync(WorkerCommand command, string instruction, string? input, bool capture, CancellationToken token) {
		if (ask is null) {
			Emit("    AI steps can't run here (no AI connection).", true);
			return (1, null);
		}

		if (stepProject is not null) {
			Emit($"    project: {stepProject} (looked at as it is; new files in {AiProject.OutputOf(stepProject)}, whole new versions of changed files in {AiProject.CopiesOf(stepProject)})", false);
		}

		var permissions = PermissionsFor(command);

		// A goal, and sub-workers allowed: the step doesn't do the work itself - it asks the AI for
		// the steps that reach the goal, makes a sub-worker for each and runs them in order. (A reply
		// you typed goes into the conversation as ever; so does a plan that came back empty.)
		if (permissions.SubWorkers && !string.IsNullOrWhiteSpace(command.Goal) && workerPath is not null
			&& string.IsNullOrWhiteSpace(command.PendingReply)) {

			if (await RunGoalAsync(command, instruction, permissions, token) is { } planned) {
				ranPlan = true;
				return (planned.ExitCode, capture ? planned.Summary : null);
			}
		}

		// Run afresh (no reply waiting, nothing it asked still open): a new
		// conversation - the last one is filed under PastThreads, not lost.
		// A reply carries the current one on, like a chat.
		if (string.IsNullOrWhiteSpace(command.PendingReply) && command.Questions?.Any(question => !question.IsAnswered) != true) {
			command.ArchiveThread(fresh: false);
		}

		// Questions it asked last time and you haven't answered, and no reply
		// typed: ask you again first, rather than spend a request.
		if (command.Questions?.Where(question => !question.IsAnswered).ToList() is { Count: > 0 } open && string.IsNullOrWhiteSpace(command.PendingReply)) {
			var context = command.LastOutput ?? "";

			if (!await GetAnswersAsync(command, instruction, context, open, permissions, token) || open.All(question => !question.IsAnswered)) {
				return WaitForYou($"waiting on your answers to {open.Count} question{(open.Count == 1 ? "" : "s")} - nothing sent");
			}

			EmitAnswers(open);
		}

		for (var round = 1; ; round++) {
			AiAnswer answer;

			// Your reply (if any) is shown, then sent at the end of the thread.
			if (!string.IsNullOrWhiteSpace(command.PendingReply)) {
				Emit($"    you reply: {command.PendingReply.Trim().ReplaceLineEndings(" / ")}", false);

				if (command.PendingAttachments is { Count: > 0 } attached) {
					Emit($"    you attach: {string.Join(", ", attached.Select(Path.GetFileName))}", false);
				}
			}

			try {
				answer = await AskStepAsync(instruction, command, input, token);

				// "This model only" (the gear line): the model it answered with is the one meant.
				if (command.Settings is { CompactModelOnly: true, CompactModel: null } own && answer.ProfileId != ClaudeApp.ProfileId && !string.IsNullOrEmpty(answer.Model)) {
					own.CompactModel = answer.Model;
				}
			}
			catch (InvalidOperationException exception) {
				Emit($"    AI stopped: {exception.Message}", true);
				return (1, null);
			}

			// Sent: the reply joins the thread, and so does the answer.
			if (!string.IsNullOrWhiteSpace(command.PendingReply)) {
				// Its attached files go into the conversation as they were sent.
				AddToThread(command, ThreadEntry.You, command.PendingReply.Trim() + AttachedText(command.PendingAttachments, "Files attached to this message"));
				command.PendingReply = null;
				command.PendingAttachments = null;
			}

			var (withoutQuestions, asked) = TakeQuestions(answer.Text);
			var (withoutDownloads, links) = TakeDownloads(withoutQuestions);
			var (text, steps) = TakeTodos(withoutDownloads);
			AddToThread(command, ThreadEntry.Ai, answer.Text);

			if (!capture || asked.Count > 0) {
				foreach (var part in text.Split('\n')) {
					Emit(part.TrimEnd('\r'), false);
				}
			}

			// What's left to do: on the command, ticked off as you go.
			if (steps is not null) {
				MergeTodos(command, steps);
				EmitTodos(command);
			}

			// What the user has to download: on the command, each with an Open button on the card.
			if (links is not null) {
				MergeDownloads(command, links);
				EmitDownloads(command);
			}

			var cost = answer.Cost is { } value
				? "$" + value.ToString(value < 0.01m ? "0.0000" : "0.00", System.Globalization.CultureInfo.InvariantCulture)
				: "price unknown";

			Emit($"    {answer.Model} ({answer.ProfileId}): {answer.InputTokens:N0} tokens in, {answer.OutputTokens:N0} out" +
				$"{(answer.Estimated ? " (estimated)" : "")} · {cost}", false);

			if (asked.Count == 0) {
				// Done: questions it no longer needs answered go; answered ones
				// stay as context. The conversation stays too, so a reply under
				// the output carries it on (a fresh run starts a new one).
				command.Questions = command.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } kept ? kept : null;
				return (0, capture ? text.TrimEnd() + "\n" : null);
			}

			// New questions join the list; one asked again keeps its place (and any answer).
			command.Questions ??= [];
			var waiting = new List<AiQuestion>();

			foreach (var question in asked) {
				var existing = command.Questions.FirstOrDefault(known => string.Equals(known.Text, question, StringComparison.OrdinalIgnoreCase));

				if (existing is null) {
					existing = new AiQuestion { Text = question };
					command.Questions.Add(existing);
				}

				waiting.Add(existing);

				if (!AskedByAi.Any(item => ReferenceEquals(item.Step, command) && ReferenceEquals(item.Question, existing))) {
					AskedByAi.Add((command, existing));
				}
			}

			Emit($"    ? the AI asks {waiting.Count} question{(waiting.Count == 1 ? "" : "s")}:", false);

			foreach (var question in waiting) {
				Emit($"      - {question.Text}", false);
			}

			if (round > MaxQuestionRounds) {
				return WaitForYou($"still asking after {MaxQuestionRounds} rounds of answers");
			}

			// Your answer to any of them is enough to ask again; none (Later,
			// or nothing typed) pauses the worker until you reply.
			if (!await GetAnswersAsync(command, instruction, text, waiting, permissions, token) || waiting.All(question => !question.IsAnswered)) {
				return WaitForYou("no answer to go on");
			}

			// The answers go in the output too, so it reads as the conversation it was.
			EmitAnswers(waiting);
			Emit(waiting.Any(question => question.Guessed) ? "    asking again with the best guesses…" : "    asking again with your answers…", false);
		}
	}

	// --- goals and plans (sub-workers), best-guess answers --------------------------------------

	// The permissions that count for this step: its own (its card's Permissions menu), else the
	// worker's - read fresh, so a change counts from the next step.
	private AiPermissions PermissionsFor(WorkerCommand command) {
		var permissions = command.Permissions?.Copy() ?? (workerPath is null ? AiPermissions.Default() : WorkerFile.ReadPermissions(workerPath));

		// The gear line's sub-workers and best-guess answers say more than the permissions' (for this step).
		return command.Settings?.Over(permissions) ?? permissions;
	}

	// Why the Claude usage is at the cap in these permissions, or null to go on (or when nothing checks).
	private async Task<string?> UsageStopAsync(AiPermissions permissions, CancellationToken token) {
		if (UsageStop is null) {
			return null;
		}

		try {
			return await UsageStop(Math.Clamp(permissions.StopAtPercent, 1, 100), token);
		}
		catch (Exception exception) when (exception is InvalidOperationException or IOException or JsonException) {
			// Unreadable now: the AI client's own limits still stand.
			return null;
		}
	}

	// One request that isn't part of a step's conversation (a plan, a best guess), made the way the
	// AI steps are: in the Claude app's window when that's what they use, else through the default
	// client. blocks: the answer has a ```todo block - the app's window is told how to write one.
	private async Task<string> AskPlainAsync(string prompt, bool blocks, CancellationToken token) {
		if (AllowClaudeApp && ClaudeApp.Ready) {
			var sent = blocks ? prompt + ClaudeApp.BlockNote : prompt;
			var earlier = ClaudeApp.LastReply;
			var reply = await ClaudeApp.SendAsync(sent, null, token, TimeSpan.FromMinutes(10));
			Emit("    (asked in the Claude app's window)", false);

			// Our own message read back would give a "plan" of the example lines in the note.
			if (ClaudeApp.WhyNotAnAnswer(sent, reply.Reply, earlier) is { } why) {
				throw new InvalidOperationException(why);
			}

			return ClaudeApp.WithFences(reply.Reply);
		}

		var answer = await ask!(prompt, null, token);
		var cost = answer.Cost is { } value
			? "$" + value.ToString(value < 0.01m ? "0.0000" : "0.00", System.Globalization.CultureInfo.InvariantCulture)
			: "price unknown";

		Emit($"    {answer.Model} ({answer.ProfileId}): {answer.InputTokens:N0} tokens in, {answer.OutputTokens:N0} out{(answer.Estimated ? " (estimated)" : "")} · {cost}", false);
		if (AllowClaudeApp) {
			ClaudeApp.NoteUsage();
		}
		return answer.Text;
	}

	// The questions answered - by best guess when the permissions say so (and it works), else by
	// you (AskUser). True when there's something to go on (some answered).
	private async Task<bool> GetAnswersAsync(WorkerCommand command, string instruction, string said, List<AiQuestion> questions, AiPermissions permissions, CancellationToken token) {
		if (permissions.GuessAnswers && await GuessAnswersAsync(command, instruction, said, questions, token)) {
			return true;
		}

		return AskUser is not null && await AskUser(new WorkerQuestion(command, instruction, said, questions), token);
	}

	// "Generate best guess answers": asks the AI what the best guess for each open question is,
	// instead of waiting for you. The answers are marked Guessed (the AI that asked is told they're
	// guesses; edit one to give your own). False when no guess came back - then it asks you after all.
	private async Task<bool> GuessAnswersAsync(WorkerCommand command, string instruction, string said, List<AiQuestion> questions, CancellationToken token) {
		var open = questions.Where(question => !question.IsAnswered).ToList();

		if (open.Count == 0) {
			return true;
		}

		Emit($"    best guess: asking the AI to answer {open.Count} question{(open.Count == 1 ? "" : "s")} itself…", false);

		var prompt = new StringBuilder(
			"An automated worker can't reach the user right now, and one of its AI steps asked some questions. " +
			"Give your best guess for the answer to each: what the user most likely wants, judging from the task and everything below. " +
			"Prefer the most common, least surprising choice; where something really can't be known, say what you would assume. " +
			"Keep each answer short and concrete.\n\nThe task the step was given:\n");

		prompt.Append(WorkerVariables.Substitute(instruction.Trim(), Variables));
		prompt.Append(GoalText(command));

		if (Variables.Count > 0) {
			prompt.Append("\n\nVariables set for this run:");

			foreach (var (name, value) in Variables) {
				prompt.Append($"\n- {name} = {value}");
			}
		}

		prompt.Append(SplitBackground(command));

		if (command.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } known) {
			prompt.Append("\n\nAlready answered:");

			foreach (var question in known) {
				prompt.Append($"\nQ: {question.Text}\n{question.AnswerLine()}");
			}
		}

		if (said.Trim().Length > 0) {
			var shown = said.Trim();
			prompt.Append("\n\nWhat the step said before it asked:\n").Append(shown.Length <= 6000 ? shown : shown[^6000..]);
		}

		prompt.Append("\n\nThe questions:");

		for (var number = 0; number < open.Count; number++) {
			prompt.Append($"\n{number + 1}. {open[number].Text}");
		}

		prompt.Append("\n\nReply with one line per question, numbered the same way (\"1. the answer\"), and nothing else.");

		string reply;

		try {
			reply = await AskPlainAsync(prompt.ToString(), blocks: false, token);
		}
		catch (InvalidOperationException exception) {
			Emit($"    couldn't get a best guess ({exception.Message}) - asking you instead", true);
			return false;
		}

		var guesses = TakeNumbered(reply, open.Count);
		var got = 0;

		for (var number = 0; number < open.Count; number++) {
			if (guesses[number] is { } guess) {
				open[number].Answer = guess;
				open[number].Guessed = true;
				got++;
			}
		}

		if (got == 0) {
			Emit("    the AI gave no usable guesses - asking you instead", true);
			return false;
		}

		return true;
	}

	// "1. answer" lines of a reply, by number (null for one that's missing); an answer that wraps onto
	// the next line is joined.
	internal static string?[] TakeNumbered(string reply, int count) {
		var answers = new string?[count];
		var at = -1;

		foreach (var raw in reply.ReplaceLineEndings("\n").Split('\n')) {
			var line = raw.Trim();
			var match = System.Text.RegularExpressions.Regex.Match(line, @"^(?:[-*•]\s*)?(?<number>\d+)[.)]\s*(?<text>.*)$");

			if (match.Success) {
				// A numbered line out of range isn't an answer, and nothing after it goes with the last one.
				var number = int.Parse(match.Groups["number"].Value, System.Globalization.CultureInfo.InvariantCulture);
				at = number >= 1 && number <= count ? number - 1 : -1;

				if (at >= 0) {
					answers[at] = match.Groups["text"].Value.Trim();
				}
			} else if (at >= 0 && line.Length > 0) {
				answers[at] = $"{answers[at]} {line}".Trim();
			}
		}

		return answers.Select(answer => string.IsNullOrWhiteSpace(answer) ? null : answer).ToArray();
	}

	// An AI step with a goal, where the permissions allow sub-workers: the step doesn't do the work
	// itself. It asks the AI for the steps that reach the goal, makes a sub-worker for each (a child
	// of this worker, listed in this step's TODO list) and runs them in order, checking the Claude
	// usage cap before each. A run again carries on with the sub-workers that are still open (same
	// goal) instead of planning anew. Null: nothing came of planning - the step runs on its own.
	private async Task<(int ExitCode, string Summary)?> RunGoalAsync(WorkerCommand command, string instruction, AiPermissions permissions, CancellationToken token) {
		var goal = command.Goal!.Trim();
		var open = OpenPlan(command, goal);

		Emit($"    goal: {goal.ReplaceLineEndings(" / ")}", false);

		if (open.Count == 0) {
			// Planning is a request too: not past the cap.
			if (await UsageStopAsync(permissions, token) is { } why) {
				Emit($"    stopped: {why} (the cap is {permissions.StopAtPercent}%) - no plan is made now; run this step again later", true);
				return (UsageStoppedExitCode, "");
			}

			List<string> steps;
			Emit("    asking the AI for the steps that reach the goal…", false);

			try {
				steps = await PlanStepsAsync(command, instruction, goal, token);
			}
			catch (InvalidOperationException exception) {
				Emit($"    AI stopped: {exception.Message}", true);
				return (1, "");
			}

			if (steps.Count == 0) {
				Emit("    no steps came back: the step runs on its own", false);
				return null;
			}

			try {
				open = MakePlan(command, instruction, goal, steps);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				Emit($"    couldn't make the sub-workers: {exception.Message}", true);
				return (1, "");
			}
		} else {
			Emit($"    carrying on with the plan: {open.Count} of {command.Todos!.Count(todo => todo.SplitTo is not null)} sub-workers left", false);
		}

		return await RunPlanAsync(command, instruction, goal, open, permissions, token);
	}
}
