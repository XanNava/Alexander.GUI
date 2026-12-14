using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.Gui.Panels.Workers;

// One line passed to the terminal, built from blocks.
public sealed class WorkerCommand {
	public List<CommandBlock> Blocks { get; set; } = [new CommandBlock { Kind = BlockKinds.Command }];
	public string Next { get; set; } = WorkerNext.Then;

	// An AI step's own permissions (its card's Permissions menu): what it may
	// do to existing files. Null = the worker's (header / Permissions panel).
	public AiPermissions? Permissions { get; set; }

	// An AI step's own settings (the gear at the end of its line): autocompact, and its own say on
	// sub-workers and best-guess answers. Null = none set (the defaults, the worker's permissions).
	public AiStepSettings? Settings { get; set; }

	// An AI step split off another worker's TODO list: what that step knew
	// (its instruction, answers, conversation, TODO list), sent with every
	// ask of this one as background. Null for ordinary steps.
	public string? Context { get; set; }

	// An AI step's end goal (the optional second box on its card): what success looks like for
	// the task. Sent with every ask, so the AI knows what it's working towards - and, when the
	// worker's permissions allow sub-workers, the step asks the AI for the steps that reach it,
	// makes a sub-worker for each and runs them in order (WorkerRunner.RunGoalAsync). Null = none.
	public string? Goal { get; set; }

	// The goal the TODO list's sub-workers were planned for: while some of them are still open and
	// the goal is the same, a run carries on with them instead of planning again.
	public string? PlanGoal { get; set; }

	// An AI step's file log: every file its runs made or changed, oldest
	// first (the card shows the latest per file, newest first). Kept to the
	// last MaxFileLog. Null when there's none.
	public List<FileLogEntry>? Files { get; set; }

	public const int MaxFileLog = 1000;

	// A command with an AI block is an AI step: its text goes to the AI,
	// not to the terminal.
	// The last time it ran: what it printed (an AI step's answer; a Worker
	// step's whole run), its exit code and when. Saved in the .wrk, so it's
	// there the next time the worker is opened. Not written until it has run.
	public string? LastOutput { get; set; }
	public int? LastExitCode { get; set; }
	public DateTimeOffset? LastRun { get; set; }

	// Clear on the card: its output from before this time isn't shown (the
	// worker's log keeps it - History).
	public DateTimeOffset? ClearedAt { get; set; }

	[JsonIgnore]
	public bool OutputCleared => LastRun is { } ran && ClearedAt is { } cleared && ran <= cleared;

	// An AI step's questions for you, with your answers once given. Sent
	// with every later ask of this step as context, so answer once; remove
	// one (✕) to stop sending it. Null when it has none.
	public List<AiQuestion>? Questions { get; set; }

	// What an AI step says is still left to do (a ```todo block at the end
	// of its answer), with what you've ticked off. Null when it has none.
	public List<TodoItem>? Todos { get; set; }

	// What an AI step says the user has to download (a ```downloads block at the end of its answer):
	// each with a button that opens it, and a tick when it's got. Null when it has none.
	public List<DownloadItem>? Downloads { get; set; }

	[JsonIgnore]
	public int OpenTodos => Todos?.Count(todo => !todo.Done) ?? 0;

	[JsonIgnore]
	public int OpenDownloads => Downloads?.Count(download => !download.Done) ?? 0;

	// An AI step's conversation while it waits on you: what the AI said
	// each round, and your replies. Sent whole every time it asks again;
	// cleared once the step completes. Null when there's none.
	public List<ThreadEntry>? Thread { get; set; }

	// Earlier conversations of this step, oldest first - filed here when a
	// fresh run or New conversation starts a new one, never deleted. Thread
	// above is the current one.
	public List<PastThread>? PastThreads { get; set; }

	// The current conversation (and its questions and TODO list) filed
	// under PastThreads; the next ask starts afresh. fresh: also clears the
	// questions and TODOs (New conversation), else they stay as context.
	public void ArchiveThread(bool fresh) {
		var hasThread = Thread is { Count: > 0 };

		if (hasThread || fresh && (Questions is { Count: > 0 } || Todos is { Count: > 0 } || Downloads is { Count: > 0 })) {
			PastThreads ??= [];
			PastThreads.Add(new PastThread {
				Number = ThreadNumber ?? NextThreadNumber(),
				Started = ThreadStarted ?? Thread?.FirstOrDefault()?.At,
				Ended = DateTimeOffset.Now,
				Entries = Thread ?? [],
				Questions = Questions?.ToList(),
				Todos = Todos?.ToList(),
				Downloads = Downloads?.ToList()
			});
		}

		Thread = null;
		ThreadNumber = null;
		ThreadStarted = null;

		if (fresh) {
			Questions = null;
			Todos = null;
			PendingReply = null;
		}
	}

	// The current conversation's version number and when it started (set
	// when its first turn is added); null while there's none yet.
	public int? ThreadNumber { get; set; }
	public DateTimeOffset? ThreadStarted { get; set; }

	public int NextThreadNumber() {
		return Math.Max(ThreadNumber ?? 0, PastThreads?.Select(past => past.Number).DefaultIfEmpty(0).Max() ?? 0) + 1;
	}

	// Every version, in the order they were started: number, when, how many
	// turns, the start of its last answer, and whether it's the current one.
	[JsonIgnore]
	public IReadOnlyList<(int Number, DateTimeOffset? Started, int Turns, string Gist, bool Current)> Versions {
		get {
			var all = (PastThreads ?? [])
				.Select(past => (past.Number, past.Started ?? past.Entries.FirstOrDefault()?.At, past.Entries.Count, Gist(past.Entries), Current: false))
				.ToList();

			if (Thread is { Count: > 0 } || Questions is { Count: > 0 } || Todos is { Count: > 0 }) {
				all.Add((ThreadNumber ?? NextThreadNumber(), ThreadStarted ?? Thread?.FirstOrDefault()?.At, Thread?.Count ?? 0, Gist(Thread ?? []), true));
			}

			return all.OrderBy(version => version.Item1).ToList();
		}
	}

	private static string Gist(List<ThreadEntry> entries) {
		var last = entries.LastOrDefault(entry => entry.Role == ThreadEntry.Ai)?.Text.Trim() ?? "";
		var line = last.Split('\n').FirstOrDefault(part => part.Trim().Length > 0)?.Trim() ?? "";
		return line.Length <= 60 ? line : line[..60] + "…";
	}

	// Back to an earlier version: the current one is filed (nothing's lost),
	// that one becomes current - its turns, questions and TODO list - and
	// the card shows its last answer.
	public bool SwitchToVersion(int number) {
		if (PastThreads?.FirstOrDefault(past => past.Number == number) is not { } target) {
			return false;
		}

		ArchiveThread(fresh: true);
		PastThreads!.Remove(target);

		Thread = target.Entries.Count > 0 ? target.Entries : null;
		ThreadNumber = target.Number;
		ThreadStarted = target.Started;
		Questions = target.Questions;
		Todos = target.Todos;
		Downloads = target.Downloads;
		ShowLastAnswer();
		return true;
	}

	// A new version that keeps the current conversation up to (and with)
	// that AI answer - the full one is filed, untouched. Its questions and
	// TODO list are the ones that answer gave.
	public bool ForkAt(int turn) {
		if (Thread is not { } entries || turn < 0 || turn >= entries.Count || entries[turn].Role != ThreadEntry.Ai) {
			return false;
		}

		var kept = entries.Take(turn + 1)
			.Select(entry => new ThreadEntry { Role = entry.Role, Text = entry.Text, At = entry.At })
			.ToList();

		var (withoutQuestions, asked) = WorkerRunner.TakeQuestions(kept[^1].Text);
		var (withoutDownloads, links) = WorkerRunner.TakeDownloads(withoutQuestions);
		var (_, steps) = WorkerRunner.TakeTodos(withoutDownloads);

		ArchiveThread(fresh: true);

		Thread = kept;
		ThreadNumber = NextThreadNumber();
		ThreadStarted = DateTimeOffset.Now;
		Questions = asked.Count > 0 ? asked.Select(question => new AiQuestion { Text = question }).ToList() : null;
		Todos = steps is { Count: > 0 } ? steps.Select(step => new TodoItem { Text = step }).ToList() : null;
		Downloads = links is { Count: > 0 } ? links : null;
		ShowLastAnswer();
		return true;
	}

	// New: the current conversation is filed and a fresh one starts with the
	// next run - nothing from the old one shows on the card (its answer is
	// hidden, not deleted: the version list and History still have it).
	public void StartNewThread() {
		ArchiveThread(fresh: true);
		ClearedAt = DateTimeOffset.Now;
	}

	// The output area shows this version's last answer (blocks taken out);
	// a version with no answer yet shows none.
	private void ShowLastAnswer() {
		if (Thread?.LastOrDefault(entry => entry.Role == ThreadEntry.Ai) is not { } last) {
			ClearedAt = DateTimeOffset.Now;
			return;
		}

		var (withoutQuestions, _) = WorkerRunner.TakeQuestions(last.Text);
		var (withoutDownloads, _) = WorkerRunner.TakeDownloads(withoutQuestions);
		var (text, _) = WorkerRunner.TakeTodos(withoutDownloads);
		LastOutput = ClipOutput(text.Trim());
		LastExitCode = 0;
		LastRun = last.At;
		ClearedAt = null;
	}

	// What you typed under the output for this step, not yet sent: it goes
	// at the end of the next ask (Send & continue), then joins the thread.
	public string? PendingReply { get; set; }

	// Files attached (📎): to the step's prompt - sent with every ask, read
	// afresh each time - and to the reply not yet sent (they join it: kept in
	// the conversation as sent). Full paths. Null when none.
	public List<string>? Attachments { get; set; }
	public List<string>? PendingAttachments { get; set; }

	// A command made only of Value blocks like "url=C:\Projects" sets
	// variables (VariableBlocks) instead of running: shared by the whole run
	// - this worker, the workers it runs and the one that ran it - sent to
	// every AI step as context, and put in for {url} in terminal commands.
	[JsonIgnore]
	public bool IsVariable => Blocks.Count > 0 && Blocks.All(block => block.Kind == BlockKinds.Value && WorkerVariables.Parse(block.Text) is not null);

	[JsonIgnore]
	public IEnumerable<(string Name, string Value)> VariableBlocks => IsVariable
		? Blocks.Select(block => WorkerVariables.Parse(block.Text)!.Value)
		: [];

	// Kept to the last part of a long output.
	public const int MaxSavedOutput = 20_000;

	public static string ClipOutput(string text) {
		return text.Length <= MaxSavedOutput ? text : $"(earlier output not kept)\n{text[^MaxSavedOutput..]}";
	}

	[JsonIgnore]
	public bool IsAi => Blocks.Any(block => block.Kind == BlockKinds.Ai);

	// A command with a Worker block (and no AI block) runs other workers:
	// its text names them, or is * for all the others in the folder.
	[JsonIgnore]
	public bool IsWorker => !IsAi && Blocks.Any(block => block.Kind == BlockKinds.Worker);

	// A command with a Call block calls Alexander's Core by name (ai.budget,
	// calls.list...) instead of the terminal.
	[JsonIgnore]
	public bool IsCall => !IsAi && !IsWorker && Blocks.Any(block => block.Kind == BlockKinds.Call);

	// A step made only of Folder parts names the project of the AI steps (AiProject): the whole worker's -
	// the first one counts from the start, like variables - and any after it from where it is. It doesn't
	// run anything. With other parts, a Folder part is that step's own project (an AI step's) and isn't
	// part of the line.
	[JsonIgnore]
	public bool IsFolder => Blocks.Count > 0 && Blocks.All(block => block.Kind == BlockKinds.Folder);

	// The folder a Folder part names, as typed (variables not yet put in); null when there's none.
	[JsonIgnore]
	public string? FolderText => Blocks.FirstOrDefault(block => block.Kind == BlockKinds.Folder && block.Text.Trim().Length > 0)?.Text.Trim();

	// A command with a Question part (and no AI, Worker or Call part) is a question step: when the worker reaches it,
	// it asks you its text and waits for the answer (WorkerRunner.RunQuestionAsync). The answer goes to the steps after
	// it: AI steps are told it, and - when a Value part beside the Question names a variable - {name} is it in commands.
	// The last answer is kept in Questions (one entry), and is what the box starts with next time.
	[JsonIgnore]
	public bool IsQuestion => !IsAi && !IsWorker && !IsCall && Blocks.Any(block => block.Kind == BlockKinds.Question);

	// What a question step asks, as typed (variables not yet put in).
	[JsonIgnore]
	public string QuestionText => string.Join(' ', Blocks.Where(block => block.Kind == BlockKinds.Question).Select(block => block.Text.Trim()).Where(part => part.Length > 0));

	// The variable a question step keeps its answer in: its Value part when that is just a name. Null: none.
	[JsonIgnore]
	public string? AnswerName => Blocks.Where(block => block.Kind == BlockKinds.Value).Select(block => block.Text.Trim()).FirstOrDefault(text => AnswerNameShape.IsMatch(text));

	private static readonly System.Text.RegularExpressions.Regex AnswerNameShape = new(@"^[A-Za-z_][\w.-]*$");

	// The blocks joined into one command line - or, for an AI, worker or
	// call step, into the instruction, names or call, as typed (nothing quoted).
	public string Render() {
		if (IsQuestion) {
			return QuestionText;
		}

		var parts = IsFolder ? Blocks : Blocks.Where(block => block.Kind != BlockKinds.Folder).ToList();

		return IsAi || IsWorker || IsCall
			? string.Join(' ', parts.Select(block => block.Text.Trim()).Where(part => part.Length > 0))
			: string.Join(' ', parts.Select(block => block.Render()).Where(part => part.Length > 0));
	}
}

public static class BlockKinds {
	public const string Command = "command";     // the program or verb: git, dotnet, dir
	public const string Flag = "flag";           // -v, --name, /s
	public const string Value = "value";         // an id, a path, a flag's value - quoted when it has spaces
	public const string Operator = "operator";   // | > >> && || ; - passed through as typed
	public const string Ai = "ai";               // an instruction for the AI; makes the whole command an AI step
	public const string Worker = "worker";       // other workers to run: names (comma-separated) or * for all the others
	public const string Call = "call";           // a named Alexander (Core) call, e.g. ai.budget, then optional JSON
	public const string Folder = "folder";       // the project: AI steps may read anything in it; what they make or change goes in its Alexander folder (AiProject)
	public const string Question = "question";   // asks you this when the worker runs; the answer goes to the steps after it (a Value part beside it names a variable to keep it in)

	// New kinds go at the end: the kind list shows them in this order and a saved block is found by its name.
	public static readonly string[] All = [Command, Flag, Value, Operator, Ai, Worker, Call, Folder, Question];

	public static string Label(string kind) {
		return kind switch {
			Command => "Command",
			Flag => "Flag",
			Operator => "Operator",
			Ai => "AI",
			Worker => "Worker",
			Call => "Call",
			Folder => "Folder",
			Question => "Question",
			_ => "Value"
		};
	}
}

// One part of a command line.
public sealed class CommandBlock {
	public string Kind { get; set; } = BlockKinds.Value;
	public string Text { get; set; } = "";

	public string Render() {
		var text = Text.Trim();

		// Values with spaces become one argument; already-quoted ones stay as they are.
		return Kind == BlockKinds.Value && text.Contains(' ') && !(text.StartsWith('"') && text.EndsWith('"'))
			? $"\"{text.Replace("\"", "\\\"")}\""
			: text;
	}
}

// One turn of an AI step's conversation: "ai" (its answer) or "you".
public sealed class ThreadEntry {
	public const string Ai = "ai";
	public const string You = "you";

	public string Role { get; set; } = Ai;
	public string Text { get; set; } = "";
	public DateTimeOffset At { get; set; }
}

// One thing an AI step asked you, and your answer (null until given).
// One thing an AI step says is still left to do - something it couldn't
// do itself, for you or a later step.
// Done when you tick it; ticked or not, the list goes back with the step's
// next ask, so it knows what's been done.
// An AI step's earlier conversation, kept: its turns, and the questions
// and TODO list it had then.
public sealed class PastThread {
	// Its version number (1, 2, ...: the order they were started) and when.
	public int Number { get; set; }
	public DateTimeOffset? Started { get; set; }

	// When it was filed away.
	public DateTimeOffset Ended { get; set; }
	public List<ThreadEntry> Entries { get; set; } = [];
	public List<AiQuestion>? Questions { get; set; }
	public List<TodoItem>? Todos { get; set; }
	public List<DownloadItem>? Downloads { get; set; }
}

// One file an AI step made or changed (its file tools): where, what
// happened ("created", "copied", "edited, replaced"...) and when.
public sealed class FileLogEntry {
	public string Path { get; set; } = "";
	public string Action { get; set; } = "";
	public DateTimeOffset At { get; set; }
}

public sealed class TodoItem {
	public string Text { get; set; } = "";
	public bool Done { get; set; }

	// Split off into a sub-worker (its file name, in the same folder): that
	// worker does this step, with this one's context.
	public string? SplitTo { get; set; }
}

// One thing an AI step says the user has to download (a ```downloads block, or DOWNLOAD-BLOCK in the
// Claude app's window): a name and an http(s) address. Alexander downloads nothing itself - the card
// opens the address in the browser when the user presses Open, and Done is the user's own tick.
public sealed class DownloadItem {
	public string Name { get; set; } = "";
	public string Url { get; set; } = "";
	public bool Done { get; set; }
}

public sealed class AiQuestion {
	public string Text { get; set; } = "";
	public string? Answer { get; set; }

	// The answer is the AI's best guess (the "Generate best guess answers" permission), not
	// something the user said. Cleared when the user types an answer of their own. Only written when true.
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool Guessed { get; set; }

	[JsonIgnore]
	public bool IsAnswered => !string.IsNullOrWhiteSpace(Answer);

	// "A: ..." as the AI is shown it: a best guess says so (the user hasn't confirmed it).
	public string AnswerLine() => Guessed
		? $"A (your own best guess - the user has not confirmed it): {Answer!.Trim()}"
		: $"A: {Answer!.Trim()}";
}

// What the question box shows: the step, what the AI said before asking
// (its output so far - the context), and the questions to answer.
public sealed record WorkerQuestion(WorkerCommand Command, string Instruction, string Context, IReadOnlyList<AiQuestion> Questions);

// What a question step got back from asking you: your answer (null / empty: you skipped it), and whether you were
// asked at all (false: nobody could be - no window to show it in).
public sealed record QuestionReply(string? Answer, bool Asked);

// An AI step asked something and got nothing to go on: the worker pauses
// there (like Exit) until you reply under the step's output.
public sealed class WorkerPausedException(string reason) : OperationCanceledException(reason);

// A whole run of a worker ended (WorkerRunner.RunEnded): where, how it ended (Kind: "done", "failed", "stopped",
// "needs-answers", "needs-reply", "paused", "usage-stopped"), its exit code, how long it took, whether it was the whole
// worker (not one step), and whether it carried on from a pause.
public sealed record WorkerRunEnded(string Path, string Name, string Kind, int? ExitCode, TimeSpan Took, bool Whole, bool Resumed);

// What a worker's (or one AI step's) AI steps may do with files, each
// setting split into internal (inside AI folders) and external (anywhere
// else): Create, Overwrite, Edit, Rename, Move, Delete. A new one is the
// default: everything internal, nothing external. All on = unsafe mode.
// Sent as "permissions" in ai.step. What a step made in that step may
// always be changed.
public sealed class AiPermissions {
	public AiScope Create { get; set; } = AiScope.InternalOnly();
	public AiScope Overwrite { get; set; } = AiScope.InternalOnly();
	public AiScope Edit { get; set; } = AiScope.InternalOnly();
	public AiScope Rename { get; set; } = AiScope.InternalOnly();
	public AiScope Move { get; set; } = AiScope.InternalOnly();
	public AiScope Delete { get; set; } = AiScope.InternalOnly();

	// Not about files, but kept with the permissions (the same menu, the same step-or-worker
	// rule): what a worker's AI steps may do beyond them. Written only when they differ from the default.
	//
	// SubWorkers: an AI step that has a goal may ask the AI for the steps that reach it, make a
	// sub-worker for each and run them in order. StopAtPercent: those sub-workers aren't run once the
	// Claude usage (the Claude app's, or the AI budget) is at this share. GuessAnswers: when an AI
	// step asks questions, the AI is asked for its best guess at each answer instead of waiting for you.
	public const int DefaultStopAtPercent = 50;

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool SubWorkers { get; set; }

	public int StopAtPercent { get; set; } = DefaultStopAtPercent;

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool GuessAnswers { get; set; }

	[JsonIgnore]
	public bool ExtrasDefault => !SubWorkers && !GuessAnswers && StopAtPercent == DefaultStopAtPercent;

	// Takes the three settings above from other (the file settings stay as they are): a menu button
	// that sets the file permissions (All on / Default / All off) leaves them alone.
	public AiPermissions WithExtrasOf(AiPermissions other) {
		SubWorkers = other.SubWorkers;
		StopAtPercent = other.StopAtPercent;
		GuessAnswers = other.GuessAnswers;
		return this;
	}

	// The settings in menu order: name, what it covers, the scope.
	[JsonIgnore]
	public IReadOnlyList<(string Name, string Label, AiScope Scope)> Settings => [
		("Create", "Create - new files and folders", Create),
		("Overwrite", "Overwrite - replace a whole file", Overwrite),
		("Edit", "Edit - change text in a file", Edit),
		("Rename", "Rename - in the same folder", Rename),
		("Move", "Move - to another folder", Move),
		("Delete", "Delete - to Alexander's trash", Delete)
	];

	public static AiPermissions Default() => new();

	public static AiPermissions All() => With(AiScope.Both);

	public static AiPermissions None() => With(AiScope.Off);

	private static AiPermissions With(Func<AiScope> make) => new() { Create = make(), Overwrite = make(), Edit = make(), Rename = make(), Move = make(), Delete = make() };

	[JsonIgnore]
	public bool IsAll => Settings.All(setting => setting.Scope.Internal && setting.Scope.External);

	[JsonIgnore]
	public bool IsDefault => Settings.All(setting => setting.Scope.Internal && !setting.Scope.External);

	// Anything allowed outside AI folders - the button shows ⚠ for it.
	[JsonIgnore]
	public bool AnyExternal => Settings.Any(setting => setting.Scope.External);

	public AiPermissions Copy() => new() {
		Create = Create.Copy(), Overwrite = Overwrite.Copy(), Edit = Edit.Copy(),
		Rename = Rename.Copy(), Move = Move.Copy(), Delete = Delete.Copy(),
		SubWorkers = SubWorkers, StopAtPercent = StopAtPercent, GuessAnswers = GuessAnswers
	};

	public System.Text.Json.Nodes.JsonObject ToJson() {
		var json = new System.Text.Json.Nodes.JsonObject();

		foreach (var (name, _, scope) in Settings) {
			json[name.ToLowerInvariant()] = scope.ToJson();
		}

		return json;
	}

	// For the button and output: "default (inside AI folders only)", "all
	// on (unsafe)", or what's different - "external: Edit, Delete; internal
	// off: Create".
	public string Names() {
		var files = FileNames();
		var more = new List<string>();

		if (SubWorkers) {
			more.Add($"sub-workers allowed (not run past {StopAtPercent}% Claude usage)");
		}

		if (GuessAnswers) {
			more.Add("best-guess answers");
		}

		return more.Count == 0 ? files : $"{files}; {string.Join("; ", more)}";
	}

	// The file settings in words (Names without the rest).
	private string FileNames() {
		if (IsAll) {
			return "all on (unsafe)";
		}

		if (IsDefault) {
			return "default (inside AI folders only)";
		}

		var external = Settings.Where(setting => setting.Scope.External).Select(setting => setting.Name).ToList();
		var internalOff = Settings.Where(setting => !setting.Scope.Internal).Select(setting => setting.Name).ToList();
		var parts = new List<string>();

		if (external.Count > 0) {
			parts.Add($"external: {string.Join(", ", external)}");
		}

		if (internalOff.Count > 0) {
			parts.Add($"internal off: {string.Join(", ", internalOff)}");
		}

		return string.Join("; ", parts);
	}
}

// An AI step's own settings: the toggles on the line the gear (at the end of the step's
// line in the Worker window, and of the worker's prompt row in the command window) shows
// under it - AiStepSettingsLine builds that line, the same in both places. Saved on the step
// in the .wrk; null on the step = all of them at their defaults. Not about files (those are
// the Permissions).
//
// Autocompact (what Claude's "Autocompact now defaults to 400K tokens" asks): once the
// conversation is estimated at CompactAtTokens, its older parts are shortened before the
// step is sent (Core: AiCompactor) - 0 keeps the model's whole window (1M). CompactModelOnly:
// only on the model the step answers with (CompactModel, noted from its first answer; edit it
// by hand to name another), not on every model. Goes to Core as "compact" in ai.step. It
// doesn't reach the Claude app's window: that chat does its own.
//
// SubWorkers and GuessAnswers are the Permissions' two switches of the same names, for this step
// alone: null follows the worker's permissions (the Permissions menu), a value overrides them.
public sealed class AiStepSettings {
	public const int Autocompact400K = 400_000;

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public int CompactAtTokens { get; set; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool CompactModelOnly { get; set; }

	public string? CompactModel { get; set; }

	public bool? SubWorkers { get; set; }

	public bool? GuessAnswers { get; set; }

	[JsonIgnore]
	public bool Autocompact => CompactAtTokens > 0;

	[JsonIgnore]
	public bool IsDefault => CompactAtTokens <= 0 && !CompactModelOnly && CompactModel is null && SubWorkers is null && GuessAnswers is null;

	public AiStepSettings Copy() => new() {
		CompactAtTokens = CompactAtTokens, CompactModelOnly = CompactModelOnly, CompactModel = CompactModel,
		SubWorkers = SubWorkers, GuessAnswers = GuessAnswers
	};

	// The permissions that count for the step: these two overridden where this step has its own say.
	public AiPermissions Over(AiPermissions permissions) {
		permissions.SubWorkers = SubWorkers ?? permissions.SubWorkers;
		permissions.GuessAnswers = GuessAnswers ?? permissions.GuessAnswers;
		return permissions;
	}

	// ai.step's "compact": {atTokens, model?}, or null (keep the window).
	public System.Text.Json.Nodes.JsonObject? CompactJson() {
		if (CompactAtTokens <= 0) {
			return null;
		}

		var json = new System.Text.Json.Nodes.JsonObject { ["atTokens"] = CompactAtTokens };

		if (CompactModelOnly && !string.IsNullOrEmpty(CompactModel)) {
			json["model"] = CompactModel;
		}

		return json;
	}

	// For the tooltips and the step's output: "autocompact at 400K (claude-sonnet-5-5 only), sub-workers on, ...".
	public string Names() {
		var parts = new List<string>();

		if (Autocompact) {
			parts.Add($"autocompact at {CompactAtTokens / 1000}K tokens{(CompactModelOnly ? $" ({(string.IsNullOrEmpty(CompactModel) ? "this model" : CompactModel)} only)" : " (every model)")}");
		}
		else {
			parts.Add("keeps the model's whole window (no autocompact)");
		}

		if (SubWorkers is { } sub) {
			parts.Add($"sub-workers {(sub ? "on" : "off")}");
		}

		if (GuessAnswers is { } guess) {
			parts.Add($"best-guess answers {(guess ? "on" : "off")}");
		}

		return string.Join(", ", parts);
	}
}

// Where one permission applies: inside AI folders (internal - folders AI
// steps made, marked with a hidden .alexander-ai file) and/or anywhere
// else in the step's folders (external). In a .wrk: {"internal": true,
// "external": false}; a plain true / false (older files) means both.
[JsonConverter(typeof(AiScopeConverter))]
public sealed class AiScope {
	public bool Internal { get; set; }
	public bool External { get; set; }

	public static AiScope InternalOnly() => new() { Internal = true };
	public static AiScope Both() => new() { Internal = true, External = true };
	public static AiScope Off() => new();

	public AiScope Copy() => new() { Internal = Internal, External = External };

	public bool Same(AiScope other) => Internal == other.Internal && External == other.External;

	public System.Text.Json.Nodes.JsonObject ToJson() => new() { ["internal"] = Internal, ["external"] = External };
}

public sealed class AiScopeConverter : JsonConverter<AiScope> {
	public override AiScope Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
		switch (reader.TokenType) {
			case JsonTokenType.True: return AiScope.Both();
			case JsonTokenType.False: return AiScope.Off();
			case JsonTokenType.StartObject:
				var scope = new AiScope();

				while (reader.Read() && reader.TokenType != JsonTokenType.EndObject) {
					var name = reader.GetString() ?? "";
					reader.Read();
					var on = reader.TokenType == JsonTokenType.True;

					if (name.Equals("internal", StringComparison.OrdinalIgnoreCase)) {
						scope.Internal = on;
					} else if (name.Equals("external", StringComparison.OrdinalIgnoreCase)) {
						scope.External = on;
					} else {
						reader.Skip();
					}
				}

				return scope;
			default:
				reader.Skip();
				return AiScope.InternalOnly();
		}
	}

	public override void Write(Utf8JsonWriter writer, AiScope value, JsonSerializerOptions options) {
		writer.WriteStartObject();
		writer.WriteBoolean("internal", value.Internal);
		writer.WriteBoolean("external", value.External);
		writer.WriteEndObject();
	}
}
