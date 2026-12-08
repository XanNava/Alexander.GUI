using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.Gui.Panels.Workers;

// The keys the Workers panels share (IPanelHost.Shared). Plain strings
// and numbers, so they survive a panels rebuild.
public static class WorkerKeys {
	// Full path of the .wrk picked in the Workers list (string).
	public const string Selected = "workers.selected";

	// The worker picked in a terminal's worker list (its row, or a row inside
	// it) - full path (string), or null when the pick isn't in a worker. The
	// Workers list then shows just that one and its sub-workers.
	public const string TerminalWorker = "terminal.worker";

	// The last run's output (string), exit code (int) and state (string:
	// "running", "done", "failed", "stopped").
	public const string Output = "worker.output";
	public const string ExitCode = "worker.exitCode";
	public const string Status = "worker.status";

	// What's running now (Dictionary<string, string>): worker path ->
	// "running", or "ai" while one of its AI steps is waiting for an answer.
	// Empty when nothing runs.
	public const string Activity = "workers.activity";

	// A worker was turned on or off (string: its path), by the eye.
	public const string Toggled = "workers.toggled";

	// Run a worker in the Worker window (string "<path>|<utc ticks>" - a request
	// older than 15 s is ignored, so one posted before the window existed
	// can't fire later). Posted by the terminal's prompt row ▶, after Selected.
	public const string RunRequest = "workers.run";

	// Stop every running worker now (string: why) - posted when a worker
	// with "stop all on failure" fails, e.g. the budget check.
	public const string StopAll = "workers.stopAll";

	// The output log (string): every line any worker printed, newest last.
	// The Worker window adds to it as runs print; the Workers list shows it
	// and clears it. Kept here, so it survives the panels reloading and
	// fills even while the list isn't open.
	public const string Log = "workers.log";
}

// What the question box shows: the step, what the AI said before asking
// (its output so far - the context), and the questions to answer.
public sealed record WorkerQuestion(WorkerCommand Command, string Instruction, string Context, IReadOnlyList<AiQuestion> Questions);

// One turn of an AI step's conversation: "ai" (its answer) or "you".
public sealed class ThreadEntry {
	public const string Ai = "ai";
	public const string You = "you";

	public string Role { get; set; } = Ai;
	public string Text { get; set; } = "";
	public DateTimeOffset At { get; set; }
}

// An AI step asked something and got nothing to go on: the worker pauses
// there (like Exit) until you reply under the step's output.
public sealed class WorkerPausedException(string reason) : OperationCanceledException(reason);

// A whole run of a worker ended (WorkerRunner.RunEnded): where, how it ended (Kind: "done", "failed", "stopped",
// "needs-answers", "needs-reply", "paused", "usage-stopped"), its exit code, how long it took, whether it was the whole
// worker (not one step), and whether it carried on from a pause.
public sealed record WorkerRunEnded(string Path, string Name, string Kind, int? ExitCode, TimeSpan Took, bool Whole, bool Resumed);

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

// Variables for a run: name=value, set by variable commands, shared by
// every worker in the run.
public static class WorkerVariables {
	private static readonly System.Text.RegularExpressions.Regex Definition =
		new(@"^\s*(?<name>[A-Za-z_][\w.-]*)\s*=(?<value>.*)$", System.Text.RegularExpressions.RegexOptions.Singleline);

	private static readonly System.Text.RegularExpressions.Regex Use =
		new(@"\{(?<name>[A-Za-z_][\w.-]*)\}");

	public static (string Name, string Value)? Parse(string text) {
		var match = Definition.Match(text ?? "");
		return match.Success ? (match.Groups["name"].Value, match.Groups["value"].Value.Trim().Trim('"')) : null;
	}

	// {name} -> its value, for names that are set; other braces stay as typed.
	public static string Substitute(string text, IReadOnlyDictionary<string, string> variables) {
		return variables.Count == 0 ? text : Use.Replace(text, match =>
			variables.TryGetValue(match.Groups["name"].Value, out var value) ? value : match.Value);
	}
}

// What a worker is doing, as WorkerKeys.Activity says it.
public static class WorkerStates {
	public const string Running = "running";
	public const string Ai = "ai";
}

// The eye: turns a worker on or off (WorkerFile.Disabled) and tells every
// panel (WorkerKeys.Toggled) - the Worker window stops it if it's running.
public static class WorkerEye {
	// Segoe MDL2 Assets: View, Hide.
	public const string OnGlyph = "\uE7B3";
	public const string OffGlyph = "\uED1A";

	public static void Toggle(IPanelHost host, string path, bool disabled) {
		try {
			WorkerFile.SetDisabled(path, disabled);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			host.Report($"Couldn't turn {Path.GetFileNameWithoutExtension(path)} {(disabled ? "off" : "on")}: {exception.Message}", isError: true);
			return;
		}

		host.Shared.Post(WorkerKeys.Toggled, path);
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

// A worker at a glance (WorkerFile.Summary, kept on every save): the
// version of its AI step that ran last, when it last ran, and how many of
// its commands failed last time, TODO steps are open and questions wait.
public sealed class WorkerSummary {
	// The worker's own version once it has versions (WorkerVersions; then
	// OwnVersion), else the version of its AI step that ran last.
	public int? Version { get; set; }

	[System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
	public bool OwnVersion { get; set; }
	public DateTimeOffset? LastRun { get; set; }
	public int Errors { get; set; }
	public int Todos { get; set; }
	public int Questions { get; set; }

	// What its runs cost and the time spent on them - from its log
	// (WorkerLog.StatsOf), not saved in the worker.
	[System.Text.Json.Serialization.JsonIgnore]
	public WorkerLog.WorkerStats? Stats { get; set; }

	[System.Text.Json.Serialization.JsonIgnore]
	public decimal? Cost => Stats?.Cost;

	public static WorkerSummary Of(WorkerFile file) {
		var commands = file.Commands ?? [];
		var lastAi = commands.Where(command => command.IsAi && command.LastRun is not null).OrderByDescending(command => command.LastRun).FirstOrDefault()
			?? commands.FirstOrDefault(command => command.IsAi);

		var own = file.Versions is { Count: > 0 };

		return new WorkerSummary {
			Version = own ? file.Version : lastAi?.ThreadNumber,
			OwnVersion = own,
			LastRun = commands.Max(command => command.LastRun),
			Errors = commands.Count(command => command.LastExitCode is { } code && code != 0
				&& code != WorkerRunner.NeedsAnswersExitCode && code != WorkerRunner.StoppedExitCode && code != WorkerRunner.UsageStoppedExitCode),
			Todos = commands.Sum(command => command.OpenTodos),
			Questions = commands.Sum(command => command.Questions?.Count(question => !question.IsAnswered) ?? 0)
		};
	}
}

// A .wrk file: a named list of commands run in order. JSON, so it can be
// edited by hand and kept with the folder it works on.
public sealed class WorkerFile {
	public const string Extension = ".wrk";

	// Its own instance: the shared default options cache type info for
	// good, which would keep an old panels generation in memory.
	private static readonly JsonSerializerOptions Json = new() {
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	};

	public string Name { get; set; } = "";

	// Its current version and counts, worked out on every save (Save) and
	// written near the top of the file, so the terminal's worker list can
	// read them without reading the whole file (ReadSummary).
	public WorkerSummary? Summary { get; set; }

	// A sub-worker (split off a TODO item): its parent's file name, in the
	// same folder. The list shows it under the parent; * doesn't run it.
	public string? Parent { get; set; }

	// Turned off (the eye): it doesn't run - not from Run, not from another
	// worker - and turning it off stops it if it's running. Only written
	// when true, so files stay as they were.
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool Disabled { get; set; }

	// Unsafe mode (the header's Unsafe button): its AI steps may change,
	// move, rename and delete existing files in their folders, not just make
	// new ones. Each change is backed up, and /undo puts it back. Only
	// written when true.
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool Unsafe { get; set; }

	// Permissions set in a Permissions menu, when they're neither all on
	// (then Unsafe) nor the default (internal only) - then null.
	public AiPermissions? Permissions { get; set; }

	// What its AI steps may do, whichever way it's stored.
	[JsonIgnore]
	public AiPermissions EffectivePermissions => Permissions?.Copy() ?? (Unsafe ? AiPermissions.All() : AiPermissions.Default());

	// Stores a set of permissions: all on = Unsafe, the default = nothing, else Permissions.
	// The sub-worker, usage-cap and best-guess settings (AiPermissions) ride along: they're kept
	// whenever any of them isn't the default, whatever the file settings are.
	public void SetPermissions(AiPermissions permissions) {
		Unsafe = permissions.IsAll;
		Permissions = (permissions.IsAll || permissions.IsDefault) && permissions.ExtrasDefault ? null : permissions.Copy();
	}

	public List<WorkerCommand> Commands { get; set; } = [];

	// Paused (Exit): the command to carry on from (it runs again, since it
	// was cut short), the worker a Worker step there was inside of, and the
	// run's variables then. Resume picks it up; a run from the top clears it.
	public int? ResumeAt { get; set; }
	public string? ResumeWorker { get; set; }
	public Dictionary<string, string>? ResumeVariables { get; set; }

	// The last whole run's exit code and when it ended; the list shows an
	// error state for a failed one (not for one you stopped).
	public int? LastResult { get; set; }
	public DateTimeOffset? LastResultAt { get; set; }

	// Clear in the Worker window: its Output shows runs after this time
	// (the log keeps every one - History).
	public DateTimeOffset? OutputClearedAt { get; set; }

	// Runs by itself every this many minutes (the Workers list starts it,
	// while the GUI is open), counted from when its last run ended.
	public int? RepeatMinutes { get; set; }

	// When a run of it fails, every running worker is stopped (e.g. a
	// budget check that fails once the budget's spent).
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool StopAllOnFail { get; set; }

	// TL;DRs of its runs (the terminal's TL;DR on its Output), kept with the
	// worker so they last: run key ("run:<when it ran>", "v<n>" for an earlier
	// conversation) -> versions, oldest first (OutputTldr's stored form). At
	// most MaxTldrRuns runs, the oldest dropped. Last in the file (after
	// commands), so ReadSummary never reads them.
	[JsonPropertyOrder(100)]
	public Dictionary<string, List<string[]>>? Tldrs { get; set; }

	private const int MaxTldrRuns = 50;

	// The worker's own versions (WorkerVersions): each the state of every
	// step and the version of each sub-worker. Version is the current one;
	// both null until a version is first made (then it was v1). After the
	// commands, so ReadSummary never reads them.
	[JsonPropertyOrder(90)]
	public int? Version { get; set; }

	[JsonPropertyOrder(91)]
	public List<WorkerVersion>? Versions { get; set; }

	// Sub-workers (file names) split off TODO items of other versions of its
	// AI conversations but not of the current ones: they're not shown (the
	// Workers list, the terminal's worker list) until that version is again.
	public static IReadOnlySet<string> OtherVersionSubs(WorkerFile file) {
		var current = file.Commands
			.SelectMany(command => command.Todos ?? [])
			.Select(todo => todo.SplitTo)
			.OfType<string>()
			.ToHashSet(StringComparer.OrdinalIgnoreCase);

		return file.Commands
			.SelectMany(command => command.PastThreads ?? [])
			.SelectMany(past => past.Todos ?? [])
			.Select(todo => todo.SplitTo)
			.OfType<string>()
			.Where(name => !current.Contains(name))
			.ToHashSet(StringComparer.OrdinalIgnoreCase);
	}

	// A run's TL;DR versions kept in the worker (empty when none, or unreadable).
	public static List<string[]> ReadTldrs(string path, string run) {
		try {
			return Load(path).Tldrs?.GetValueOrDefault(run) ?? [];
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return [];
		}
	}

	// Adds versions to a run's TL;DRs in the worker (read fresh, so edits saved meanwhile stay).
	public static void AddTldrs(string path, string run, IReadOnlyList<string[]> versions) {
		if (versions.Count == 0) {
			return;
		}

		UpdateState(path, file => {
			file.Tldrs ??= new Dictionary<string, List<string[]>>(StringComparer.Ordinal);

			if (!file.Tldrs.TryGetValue(run, out var kept)) {
				file.Tldrs[run] = kept = [];
			}

			kept.AddRange(versions);

			foreach (var old in file.Tldrs.Keys.Order(StringComparer.Ordinal).Take(Math.Max(0, file.Tldrs.Count - MaxTldrRuns)).ToList()) {
				file.Tldrs.Remove(old);
			}
		});
	}

	// A run of it is going (since when, in which GUI process): set when a run
	// starts, cleared when it ends. A Worker window reloaded meanwhile shows
	// it as running and waits. From another process (the GUI restarted or
	// crashed since), it's stale - RunIsGoing says no.
	public DateTimeOffset? RunningSince { get; set; }
	public int? RunningProcess { get; set; }

	[JsonIgnore]
	public bool RunIsGoing => RunningSince is not null && RunningProcess == Environment.ProcessId;

	[JsonIgnore]
	public bool IsPaused => ResumeAt is not null;

	[JsonIgnore]
	public bool Failed => !IsPaused && LastResult is { } code && code != 0 && code != WorkerRunner.StoppedExitCode && code != WorkerRunner.UsageStoppedExitCode;

	// Changes the run state in the file, read fresh so edits saved meanwhile
	// stay; tells the panels (ResultSaved). False if it couldn't.
	public static bool UpdateState(string path, Action<WorkerFile> change) {
		try {
			var file = Load(path);
			change(file);
			file.Save(path);
			ResultSaved?.Invoke(path);
			return true;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return false;
		}
	}

	// Reads just the permissions, fresh (so turning one off counts from the
	// next AI step); a file that can't be read counts as none.
	public static AiPermissions ReadPermissions(string path) {
		try {
			return Load(path).EffectivePermissions;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return AiPermissions.Default();
		}
	}

	// Reads just the flag; a file that can't be read counts as on.
	public static bool IsDisabled(string path) {
		try {
			return Load(path).Disabled;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return false;
		}
	}

	// One command's last result into the file, read fresh so edits saved
	// meanwhile stay. Skipped if that command has since moved or changed.
	// Then tells the panels (WorkerKeys.ResultSaved) through ResultSaved.
	public static void SaveResult(string path, int index, WorkerCommand ran) {
		try {
			var file = Load(path);

			// Where it should be; else the same command wherever it is now
			// (moved, or the index was off) - never a different one.
			var target = index >= 0 && index < file.Commands.Count && file.Commands[index].Render() == ran.Render()
				? file.Commands[index]
				: file.Commands.FirstOrDefault(command => command.Render() == ran.Render());

			if (target is null) {
				return;
			}

			target.LastOutput = ran.LastOutput;
			target.LastExitCode = ran.LastExitCode;
			target.LastRun = ran.LastRun;
			target.Questions = ran.Questions;
			target.Todos = ran.Todos;
			target.Downloads = ran.Downloads;
			target.Thread = ran.Thread;
			target.ThreadNumber = ran.ThreadNumber;
			target.ThreadStarted = ran.ThreadStarted;
			target.PastThreads = ran.PastThreads;
			target.PendingReply = ran.PendingReply;
			target.PendingAttachments = ran.PendingAttachments;
			target.Files = ran.Files;
			target.PlanGoal = ran.PlanGoal;
			file.Save(path);
			ResultSaved?.Invoke(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// The output is still shown; only keeping it failed.
		}
	}

	// A result was written to this file (path); the Worker window, if it's
	// showing that file, picks the new outputs up.
	public static event Action<string>? ResultSaved;

	// The eye: flips the flag in the file; returns the new state.
	public static bool SetDisabled(string path, bool disabled) {
		var file = Load(path);
		file.Disabled = disabled;
		file.Save(path);
		return disabled;
	}

	public static WorkerFile Load(string path) {
		var file = JsonSerializer.Deserialize<WorkerFile>(File.ReadAllText(path), Json) ?? new WorkerFile();
		file.Commands ??= [];

		foreach (var command in file.Commands) {
			command.Blocks ??= [];
		}

		return file;
	}

	// Name, on/off, parent and Summary only - read from the top of the file,
	// stopping at "commands" (Summary is written before it). A file saved
	// before summaries existed is read whole and worked out. Null when it
	// can't be read.
	public static (string Name, bool Disabled, string? Parent, WorkerSummary Summary)? ReadSummary(string path) {
		try {
			var bytes = File.ReadAllBytes(path);
			var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
			var (name, disabled, parent) = (Path.GetFileNameWithoutExtension(path), false, (string?)null);
			WorkerSummary? summary = null;

			if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) {
				return null;
			}

			while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName) {
				var property = reader.GetString() ?? "";
				reader.Read();

				if (property.Equals("commands", StringComparison.OrdinalIgnoreCase)) {
					break;
				}

				switch (property.ToLowerInvariant()) {
					case "name" when reader.TokenType == JsonTokenType.String:
						name = reader.GetString() is { Length: > 0 } given ? given : name;
						break;
					case "disabled":
						disabled = reader.TokenType == JsonTokenType.True;
						break;
					case "parent" when reader.TokenType == JsonTokenType.String:
						parent = reader.GetString();
						break;
					case "summary" when reader.TokenType == JsonTokenType.StartObject:
						summary = JsonSerializer.Deserialize<WorkerSummary>(ref reader, Json);
						break;
					default:
						reader.Skip();
						break;
				}
			}

			// Saved before summaries: work it out from the whole file.
			summary ??= WorkerSummary.Of(Load(path));
			return (name, disabled, parent, summary);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return null;
		}
	}

	// Write-then-rename, so a crash mid-save never leaves half a file.
	public void Save(string path) {
		Summary = WorkerSummary.Of(this);
		var temporary = path + ".tmp";
		File.WriteAllText(temporary, JsonSerializer.Serialize(this, Json));
		File.Move(temporary, path, overwrite: true);
	}

	// "New worker.wrk", "New worker 2.wrk", ... - the first free name in folder.
	public static string CreateIn(string folder) {
		for (var number = 1; ; number++) {
			var name = number == 1 ? "New worker" : $"New worker {number}";
			var path = Path.Combine(folder, name + Extension);

			if (!File.Exists(path)) {
				new WorkerFile { Name = name, Commands = [new WorkerCommand()] }.Save(path);
				return path;
			}
		}
	}

	// A new, empty sub-worker of parentPath ("<parent> - New worker.wrk",
	// "... 2" - the first free name), in its folder. Returns its path.
	public static string CreateSubWorker(string parentPath) {
		var folder = Path.GetDirectoryName(parentPath)!;
		var parentName = Path.GetFileNameWithoutExtension(parentPath);

		for (var number = 1; ; number++) {
			var name = $"{parentName} - New worker{(number == 1 ? "" : $" {number}")}";
			var path = Path.Combine(folder, name + Extension);

			if (!File.Exists(path)) {
				new WorkerFile { Name = name, Parent = Path.GetFileName(parentPath), Commands = [new WorkerCommand()] }.Save(path);
				return path;
			}
		}
	}

	// Split: a sub-worker for one TODO item of an AI step (command, in the
	// parent worker at parentPath). It gets the parent's variables, its
	// unsafe setting, and one AI step whose instruction is the TODO item and
	// whose Context is what the parent step knew. The item is marked
	// (SplitTo); the caller saves the parent. Returns the new file's path.
	public static string Split(string parentPath, WorkerFile parent, WorkerCommand command, TodoItem todo) {
		var folder = Path.GetDirectoryName(parentPath)!;
		var parentName = Path.GetFileNameWithoutExtension(parentPath);
		var invalid = Path.GetInvalidFileNameChars();
		var task = new string(todo.Text.Trim().Select(character => invalid.Contains(character) ? ' ' : character).ToArray());
		task = string.Join(' ', task.Split(' ', StringSplitOptions.RemoveEmptyEntries));
		task = task.Length <= 40 ? task : task[..40].TrimEnd() + "…";

		string path;

		for (var number = 1; ; number++) {
			var name = $"{parentName} - {task}{(number == 1 ? "" : $" {number}")}";
			path = Path.Combine(folder, name + Extension);

			if (!File.Exists(path)) {
				break;
			}
		}

		var step = new WorkerCommand {
			Blocks = [new CommandBlock { Kind = BlockKinds.Ai, Text = todo.Text.Trim() }],
			Context = SplitContext(parent, parentName, command, todo)
		};

		// The parent's variables come along (url=..., folders), so {name}
		// and the folders it works in are the same.
		var commands = parent.Commands
			.Where(other => other.IsVariable)
			.Select(other => new WorkerCommand { Blocks = other.Blocks.Select(block => new CommandBlock { Kind = block.Kind, Text = block.Text }).ToList() })
			.ToList();

		commands.Add(step);

		new WorkerFile {
			Name = Path.GetFileNameWithoutExtension(path),
			Parent = Path.GetFileName(parentPath),
			Unsafe = parent.Unsafe,
			Permissions = parent.Permissions?.Copy(),
			Commands = commands
		}.Save(path);

		todo.SplitTo = Path.GetFileName(path);
		return path;
	}

	// A sub-worker for one step of a plan the AI made for a goal (WorkerRunner.RunGoalAsync): named
	// "<parent> - <number> <step>", a child of the worker at parentPath, with the parent's variables
	// and permissions - except that it may not plan sub-workers of its own - and one AI step whose
	// instruction is the step and whose Goal is the whole task's. Its Context says where it sits in
	// the plan (PlanContext; the runner refreshes it before each run, with what the steps before it
	// did). Returns its path.
	public static string CreatePlanStep(string parentPath, WorkerFile parent, int number, string step, string goal, string context) {
		var folder = Path.GetDirectoryName(parentPath)!;
		var parentName = Path.GetFileNameWithoutExtension(parentPath);
		var invalid = Path.GetInvalidFileNameChars();
		var task = new string(step.Trim().Select(character => invalid.Contains(character) ? ' ' : character).ToArray());
		task = string.Join(' ', task.Split(' ', StringSplitOptions.RemoveEmptyEntries));
		task = task.Length <= 40 ? task : task[..40].TrimEnd() + "…";

		string path;

		for (var attempt = 1; ; attempt++) {
			var name = $"{parentName} - {number} {task}{(attempt == 1 ? "" : $" {attempt}")}";
			path = Path.Combine(folder, name + Extension);

			if (!File.Exists(path)) {
				break;
			}
		}

		var commands = parent.Commands
			.Where(other => other.IsVariable)
			.Select(other => new WorkerCommand { Blocks = other.Blocks.Select(block => new CommandBlock { Kind = block.Kind, Text = block.Text }).ToList() })
			.ToList();

		commands.Add(new WorkerCommand {
			Blocks = [new CommandBlock { Kind = BlockKinds.Ai, Text = step.Trim() }],
			Goal = goal,
			Context = context
		});

		var created = new WorkerFile {
			Name = Path.GetFileNameWithoutExtension(path),
			Parent = Path.GetFileName(parentPath),
			Commands = commands
		};

		var permissions = parent.EffectivePermissions;
		permissions.SubWorkers = false;
		created.SetPermissions(permissions);
		created.Save(path);
		return path;
	}

	private const int MaxPlanResult = 1500;
	private const int MaxPlanResults = 6000;

	// What a plan's sub-worker is told about where it sits: the whole task, the goal, the plan with
	// its own step marked and the ones before it ticked, and what the steps before it did (before).
	internal static string PlanContext(string instruction, string goal, IReadOnlyList<string> steps, int index, IReadOnlyList<(string Step, string? Result)> before, string? rerun = null) {
		var text = new StringBuilder("This task is one step of a plan made to reach a goal.")
			.AppendLine().AppendLine().AppendLine("The whole task:").AppendLine(instruction.Trim())
			.AppendLine().AppendLine("The goal - what success looks like:").AppendLine(goal.Trim())
			.AppendLine().AppendLine("The plan (→ is your step; the steps before it are done, the ones after it are other workers' jobs):");

		for (var number = 0; number < steps.Count; number++) {
			text.AppendLine($"{(number < index ? "[x]" : number == index ? "→" : "[ ]")} {number + 1}. {steps[number]}");
		}

		var results = before.Select((item, number) => (item.Step, item.Result, Number: number + 1)).Where(item => !string.IsNullOrWhiteSpace(item.Result)).ToList();

		if (results.Count > 0) {
			text.AppendLine().AppendLine("What the earlier steps did:");
			var used = 0;

			foreach (var (step, result, number) in results) {
				var shown = result!.Trim();
				shown = shown.Length <= MaxPlanResult ? shown : shown[..MaxPlanResult] + " …";

				if (used + shown.Length > MaxPlanResults) {
					text.AppendLine($"Step {number} ({step}): (left out - there is a lot above)");
					continue;
				}

				used += shown.Length;
				text.AppendLine($"Step {number} ({step}):").AppendLine(shown);
			}
		}

		// A step done again: the first pass ran while something was missing or wrong, and a check repaired it since.
		if (!string.IsNullOrWhiteSpace(rerun)) {
			text.AppendLine().AppendLine(RerunNote(rerun));
		}

		return text.AppendLine().Append("Do only your step. Check what's already there before you make or change anything.").ToString();
	}

	// What a step done a second time is told: a check repaired what it depends on since its first pass.
	internal static string RerunNote(string check) {
		return "This is your step done a second time. The first pass ran while something it depends on was missing or wrong; a check afterwards repaired that. What the check said:\n"
			+ check.Trim()
			+ "\nLook at what your step made the first time and change only what the repair makes necessary - leave what is right as it is.";
	}

	// The worker that checks a plan's result against its goal and repairs it (WorkerRunner.FinishPlanAsync) - or,
	// for a plain worker with an AI step that failed, what its steps made (WorkerRunner.RepairAsync):
	// "<parent> - check and repair", a child of the worker at parentPath like the plan's steps, with one AI
	// step - the instruction, the goal. It is made once and rewritten for every check (the instruction says
	// how the steps went this time), so the folder holds one of it and its versions are the checks. A
	// worker of that name that can't be rewritten is left alone and the check gets a new name.
	public static string CreatePlanCheck(string parentPath, WorkerFile parent, string instruction, string goal) {
		var folder = Path.GetDirectoryName(parentPath)!;
		var parentName = Path.GetFileNameWithoutExtension(parentPath);
		string path;

		for (var attempt = 1; ; attempt++) {
			path = Path.Combine(folder, $"{parentName} - check and repair{(attempt == 1 ? "" : $" {attempt}")}{Extension}");

			if (!File.Exists(path)) {
				break;
			}

			if (UpdateState(path, file => {
				if (file.Commands.LastOrDefault(step => step.IsAi) is { } step) {
					step.Blocks = [new CommandBlock { Kind = BlockKinds.Ai, Text = instruction.Trim() }];
					step.Goal = goal;
				}
			})) {
				return path;
			}
		}

		var commands = parent.Commands
			.Where(other => other.IsVariable)
			.Select(other => new WorkerCommand { Blocks = other.Blocks.Select(block => new CommandBlock { Kind = block.Kind, Text = block.Text }).ToList() })
			.ToList();

		commands.Add(new WorkerCommand {
			Blocks = [new CommandBlock { Kind = BlockKinds.Ai, Text = instruction.Trim() }],
			Goal = goal
		});

		var created = new WorkerFile {
			Name = Path.GetFileNameWithoutExtension(path),
			Parent = Path.GetFileName(parentPath),
			Commands = commands
		};

		var permissions = parent.EffectivePermissions;
		permissions.SubWorkers = false;
		created.SetPermissions(permissions);
		created.Save(path);
		return path;
	}
	// A worker was renamed: its sub-workers' Parent and its parent's TODO
	// links (SplitTo) follow, so the list and the links still work.
	public static void LinksRenamed(string oldPath, string newPath) {
		var (oldName, newName) = (Path.GetFileName(oldPath), Path.GetFileName(newPath));

		foreach (var other in Directory.EnumerateFiles(Path.GetDirectoryName(newPath)!, "*" + Extension)) {
			try {
				var file = Load(other);
				var changed = false;

				if (string.Equals(file.Parent, oldName, StringComparison.OrdinalIgnoreCase)) {
					file.Parent = newName;
					changed = true;
				}

				foreach (var todo in file.Commands.SelectMany(command => command.Todos ?? [])) {
					if (string.Equals(todo.SplitTo, oldName, StringComparison.OrdinalIgnoreCase)) {
						todo.SplitTo = newName;
						changed = true;
					}
				}

				if (changed) {
					file.Save(other);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				// One that can't be read keeps its old link.
			}
		}
	}

	private const int MaxSplitEntries = 12;
	private const int MaxSplitEntry = 6000;

	// What the parent step knew, for the sub-worker's AI: its instruction,
	// your answers, its conversation (the latest turns), and its TODO list
	// with this item marked.
	private static string SplitContext(WorkerFile parent, string parentName, WorkerCommand command, TodoItem todo) {
		static string Clip(string text) => text.Length <= MaxSplitEntry ? text : text[..MaxSplitEntry] + " …";

		var text = new StringBuilder()
			.AppendLine($"This task was split off from step {parent.Commands.IndexOf(command) + 1} of the worker \"{parentName}\". That step's instruction was:")
			.AppendLine(command.Render().Trim());

		if (command.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } answered) {
			text.AppendLine().AppendLine("It asked, and the user answered:");

			foreach (var question in answered) {
				text.AppendLine($"Q: {question.Text}").AppendLine(question.AnswerLine());
			}
		}

		if (command.Thread is { Count: > 0 } thread) {
			text.AppendLine().AppendLine($"Its conversation{(thread.Count > MaxSplitEntries ? " (the latest turns)" : "")}:");

			foreach (var entry in thread.TakeLast(MaxSplitEntries)) {
				text.AppendLine().AppendLine($"{(entry.Role == ThreadEntry.You ? "User" : "AI")}: {Clip(entry.Text.Trim())}");
			}
		} else if (!command.OutputCleared && command.LastOutput?.Trim() is { Length: > 0 } output) {
			text.AppendLine().AppendLine("Its last answer:").AppendLine(Clip(output));
		}

		if (command.Todos is { Count: > 0 } todos) {
			text.AppendLine().AppendLine("Its TODO list (→ is this task; the others are done or handled elsewhere):");

			foreach (var item in todos) {
				text.AppendLine($"{(ReferenceEquals(item, todo) ? "→" : item.Done ? "[x]" : "[ ]")} {item.Text}");
			}
		}

		text.AppendLine().Append("Do this one task. Check what's already there before you make or change anything.");
		return text.ToString();
	}
}

// What happens after a command, before the next one.
public static class WorkerNext {
	public const string Then = "then";   // run the next one regardless
	public const string And = "and";     // only if this one succeeded (exit code 0), like &&
	public const string Pipe = "pipe";   // this one's output is the next one's input, like |

	public static readonly string[] All = [Then, And, Pipe];

	public static string Label(string next) {
		return next switch {
			And => "then, if it worked",
			Pipe => "pipe output into the next |",
			_ => "then"
		};
	}
}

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

	// The blocks joined into one command line - or, for an AI, worker or
	// call step, into the instruction, names or call, as typed (nothing quoted).
	public string Render() {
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

	public static readonly string[] All = [Command, Flag, Value, Operator, Ai, Worker, Call, Folder];

	public static string Label(string kind) {
		return kind switch {
			Command => "Command",
			Flag => "Flag",
			Operator => "Operator",
			Ai => "AI",
			Worker => "Worker",
			Call => "Call",
			Folder => "Folder",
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

// Runs a worker's commands in order through the platform's shell (cmd on
// Windows, /bin/sh elsewhere), in the worker file's folder, so operators
// inside a command (|, >, &&) work as they do in a terminal. Between
// commands, WorkerCommand.Next decides: carry on, stop on failure, or
// hand this command's output to the next one as its input.
//
// An AI step (a command with an AI block) goes to ask instead, with the
// previous command's output as its input when that was piped. If the AI
// is refused or a limit stops it, the whole worker stops there, whatever
// Next says - the output says why.
//
// A worker step (a Worker block) runs other .wrk files from the same
// folder, one after another, each in full; * means all the others in list
// order (by name). workerPath is the worker being run, so * leaves it out
// and no worker can start itself again, directly or round a loop.
public sealed class WorkerRunner(
	string folder,
	Action<string, bool> line,
	Func<string, string?, CancellationToken, Task<AiAnswer>>? ask = null,
	string? workerPath = null) {
	private const int MaxNesting = 8;
	private const string NotRecognizedWindows = "is not recognized as an internal or external command";
	private const string NotFoundUnix = "command not found";

	// The exit code a command stopped with Stop command gets (as Ctrl+C would).
	public const int StoppedExitCode = 130;

	// --- watched from outside (the phone: Alexander.Gui.Panels.Phone) -------------------------------------------------

	// The whole runs going now - a worker's own, not the workers a Worker step runs inside it; a run of one step (▶, a
	// reply) counts too - by full path. The phone lists them, reads their output and stops them.
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, WorkerRunner> ActiveRuns = new(StringComparer.OrdinalIgnoreCase);

	public static IReadOnlyCollection<WorkerRunner> ActiveNow => ActiveRuns.Values.ToList();

	// A whole run ended: raised as RunAsync leaves, on whatever thread that is. A handler that throws is ignored.
	public static event Action<WorkerRunEnded>? RunEnded;

	// The worker this runner runs (null when it runs no worker file), when the run started, and the end of what it printed.
	public string? WorkerPath => workerPath;
	public DateTimeOffset? StartedAt { get; private set; }

	public string OutputTail(int max) {
		lock (captureGate) {
			return runLines.Length <= max ? runLines.ToString() : runLines.ToString(runLines.Length - max, max);
		}
	}

	// Off: this run's AI steps never go into the Claude app's window (a run from the phone, while a game is running).
	// Shared with the nested workers it runs.
	public bool AllowClaudeApp { get; init; } = true;

	private static string KindOf(int exitCode) => exitCode switch {
		0 => "done",
		NeedsAnswersExitCode => "needs-answers",
		UsageStoppedExitCode => "usage-stopped",
		StoppedExitCode => "stopped",
		_ => "failed"
	};

	// Paths of the workers running above this one (for loops); set for nested runs.
	private IReadOnlySet<string> chain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
	private volatile bool lastNotRecognized;

	// While running: this run (StopWorker), the current command (StopCommand),
	// and the worker step's run below, if one is going.
	private CancellationTokenSource? runSource;
	private CancellationTokenSource? stepSource;
	private WorkerRunner? nestedActive;

	// A top-level command started (index, true) or ended (index, false). Not
	// raised for the commands of workers run by a Worker step.
	public Action<int, bool>? CommandChanged { get; init; }

	// A worker (path) started running, is waiting on AI, or finished (null);
	// raised for nested workers too.
	public Action<string, string?>? WorkerState { get; init; }

	// A top-level command finished; its LastOutput/LastExitCode/LastRun are
	// set (and saved to the worker's file). Not raised for nested workers' commands.
	public Action<int>? CommandFinished { get; init; }

	// The run's variables (name=value commands), one set for the whole run:
	// nested workers share it, so what any of them sets every later step
	// sees - and every AI step gets them as context.
	public Dictionary<string, string> Variables { get; init; } = new(StringComparer.OrdinalIgnoreCase);

	// The project of this worker's AI steps (AiProject): the folder its Folder step names (UseProjectOf
	// before the run, the step itself when it's reached) - or why that can't be used. The workers it runs
	// start with the same one, and change only their own.
	public string? Project { get; private set; }
	public string? ProjectProblem { get; private set; }

	// The project the AI step running now works on: its own Folder part, else Project. Null: none.
	private string? stepProject;

	// Takes the project from the first Folder step of commands (it counts for the steps above it too,
	// like variables); no Folder step leaves it as it was. Variables are put into its text, so set them first.
	public void UseProjectOf(IEnumerable<WorkerCommand> commands) {
		if (commands.FirstOrDefault(command => command.IsFolder && command.FolderText is not null) is { } step) {
			UseProject(step.FolderText!);
		}
	}

	private string? UseProject(string text) {
		(Project, ProjectProblem) = AiProject.Resolve(WorkerVariables.Substitute(text, Variables), folder);
		return ProjectProblem;
	}

	// The project an AI step works on - its own Folder part, else the worker's - with its AI folder made.
	// Null when it has none; a problem is why it can't (the step doesn't run).
	private (string? Project, string? Problem) ProjectOf(WorkerCommand command) {
		var (found, problem) = command.FolderText is { } own
			? AiProject.Resolve(WorkerVariables.Substitute(own, Variables), folder)
			: (Project, ProjectProblem);

		return problem is null && found is not null ? (found, AiProject.Prepare(found)) : (null, problem);
	}

	// An AI step needs things from you: show its questions (the worker
	// waits), with what it said so far (context), and return true once
	// answered - false for "later", which leaves them on the command to
	// answer there. Shared with nested workers.
	public Func<WorkerQuestion, CancellationToken, Task<bool>>? AskUser { get; init; }

	// An AI step that stopped for answers you haven't given yet; the worker
	// carries on (it isn't a refusal), "then, if it worked" doesn't.
	public const int NeedsAnswersExitCode = 2;

	// A step that stopped because the Claude usage reached the cap in the permissions (Stop at
	// N%): not a failure, and the worker stops there - run it again once the usage is back down.
	public const int UsageStoppedExitCode = 3;

	// Whether the Claude usage says to stop at this percent: the reason in words, or null to go on.
	// The Worker window gives it (WorkerUsage: the Claude app's usage and the AI budget); a test
	// gives its own. Null = never stops. Shared with nested workers.
	public Func<int, CancellationToken, Task<string?>>? UsageStop { get; init; }

	// Rounds of "answer, ask again" within one run of an AI step.
	private const int MaxQuestionRounds = 3;

	// The most steps a plan for a goal may have (what the AI is asked for; any more are dropped).
	private const int MaxPlanSteps = 8;

	// A Call step: a named Core call (IPanelHost.CallAsync). Shared with nested workers.
	public Func<string, string?, CancellationToken, Task<string?>>? Call { get; init; }

	// What the command running now has printed (for its LastOutput); lines
	// come from process threads too.
	private StringBuilder? recorded;
	private readonly object captureGate = new();

	// Every line the runner shows goes through here: shown, and kept for
	// the running command's saved output.
	private void Emit(string text, bool isError) {
		lock (captureGate) {
			recorded?.AppendLine(text);
			runLines.AppendLine(text);

			if (runLines.Length > MaxRunLog) {
				runLines.Remove(0, runLines.Length - MaxRunLog);
			}
		}

		line(text, isError);
	}

	// Everything this run printed, for its entry in the worker's log.
	private readonly StringBuilder runLines = new();
	private const int MaxRunLog = 500_000;

	// What the log calls this run ("Run (START)"); the Worker window sets it.
	public string? RunTitle { get; init; }

	// The worker whose Worker step started this one, if any.
	private string? parentName;

	private void StartCapture() {
		lock (captureGate) {
			recorded = new StringBuilder();
		}
	}

	private string EndCapture() {
		lock (captureGate) {
			var text = recorded?.ToString() ?? "";
			recorded = null;
			return text;
		}
	}

	// Where the commands given to RunAsync start in the worker: a run of one
	// command (▶, a reply) passes just that one, which isn't the worker's
	// first. Results are saved at index + FirstIndex.
	public int FirstIndex { get; init; }

	// The command's output, saved on it and in the file it came from.
	private void Record(WorkerCommand command, int index, string output, int exitCode) {
		command.LastOutput = WorkerCommand.ClipOutput(output.TrimEnd());
		command.LastExitCode = exitCode;
		command.LastRun = DateTimeOffset.Now;
		index += FirstIndex;

		if (workerPath is not null) {
			WorkerFile.SaveResult(workerPath, index, command);

			// Kept for good in the worker's log (History), whatever's cleared.
			WorkerLog.Append(workerPath, new WorkerLogEntry {
				At = command.LastRun.Value,
				Type = WorkerLogEntry.CommandType,
				Index = index,
				Command = command.Render(),
				Exit = exitCode,
				Output = command.LastOutput ?? ""
			});
		}
	}

	// Stops just the command running now - the innermost one, inside nested
	// workers too - and the worker carries on as if it failed. UI thread.
	public bool StopCommand() {
		if (nestedActive is { } nested && nested.StopCommand()) {
			return true;
		}

		if (stepSource is { IsCancellationRequested: false } step) {
			step.Cancel();
			return true;
		}

		return false;
	}

	// Exit: stop here and remember the place. Every worker in the run saves
	// the command it was on (ResumeAt), so Resume carries on from there.
	public bool Exit() {
		if (runSource is not { IsCancellationRequested: false } run) {
			return false;
		}

		MarkExiting();
		run.Cancel();
		return true;
	}

	// The run ended with Exit (paused), not Stop all.
	public bool Exited => exiting;

	// Off for a run of one command (▶ on a card): it neither pauses nor
	// changes the worker's saved state.
	public bool TrackState { get; init; } = true;

	// A reply you sent (Send, Send & continue): runs even while the worker
	// is turned off with the eye - that's for unattended runs (Run all, the
	// schedule, Worker steps), not for answering it yourself.
	public bool IgnoreDisabled { get; init; }

	private volatile bool exiting;

	// The worker a Worker step is running now (its file name), kept after
	// it stops so a pause can say where to resume.
	private string? nestedTarget;

	private void MarkExiting() {
		exiting = true;
		nestedActive?.MarkExiting();
	}

	// Stops the worker at path wherever it runs in this run (turned off).
	public bool StopWorker(string path) {
		if (workerPath is not null && string.Equals(Path.GetFullPath(workerPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) {
			runSource?.Cancel();
			return true;
		}

		return nestedActive?.StopWorker(path) ?? false;
	}

	// Runs the commands; returns the last exit code. resume: carry on from
	// where Exit left this worker (its ResumeAt), with the variables then.
	// Throws OperationCanceledException when stopped or exited (Exited).
	public async Task<int> RunAsync(IReadOnlyList<WorkerCommand> commands, CancellationToken token, bool resume = false) {
		using var run = CancellationTokenSource.CreateLinkedTokenSource(token);
		runSource = run;
		Report(WorkerStates.Running);

		// A whole run of a worker (not one a Worker step runs inside another) is listed in ActiveRuns while it goes.
		var isTop = parentName is null && workerPath is not null;

		if (isTop) {
			StartedAt = DateTimeOffset.Now;
			ActiveRuns[Path.GetFullPath(workerPath!)] = this;
		}

		// When it started: kept with the run in the log (its time).
		var started = DateTimeOffset.Now;

		// Marked running in the file, so a Worker window loaded again while it
		// runs (a panels rebuild) - or any other - knows, and waits for it.
		if (workerPath is not null) {
			WorkerFile.UpdateState(workerPath, file => (file.RunningSince, file.RunningProcess) = (started, Environment.ProcessId));
		}

		var startAt = 0;
		string? resumeWorker = null;
		var tracked = TrackState && workerPath is not null;

		if (tracked) {
			if (resume) {
				try {
					var saved = WorkerFile.Load(workerPath!);
					startAt = Math.Clamp(saved.ResumeAt ?? 0, 0, Math.Max(0, commands.Count - 1));
					resumeWorker = saved.ResumeWorker;

					foreach (var (name, value) in saved.ResumeVariables ?? []) {
						Variables[name] = value;
					}
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
					// Can't read where it was: from the top.
				}

				if (startAt > 0 || resumeWorker is not null) {
					Emit($"(resuming at command {startAt + 1}{(resumeWorker is null ? "" : $", in {Path.GetFileNameWithoutExtension(resumeWorker)}")})", false);
				}
			}

			// Running now: no longer paused.
			WorkerFile.UpdateState(workerPath!, file => (file.ResumeAt, file.ResumeWorker, file.ResumeVariables) = (null, null, null));
		}

		var outcome = "stopped";
		var endKind = "stopped";
		int? endCode = null;

		try {
			var exitCode = await RunCommandsAsync(commands, run.Token, startAt, resumeWorker);
			outcome = $"finished, exit code {exitCode}";
			(endKind, endCode) = (KindOf(exitCode), exitCode);

			if (tracked) {
				WorkerFile.UpdateState(workerPath!, file => (file.LastResult, file.LastResultAt) = (exitCode, DateTimeOffset.Now));
			}

			return exitCode;
		}
		catch (OperationCanceledException exception) when (exiting) {
			outcome = exception is WorkerPausedException ? "paused - an AI step is waiting on your reply" : "paused (Exit)";
			endKind = exception is WorkerPausedException ? "needs-reply" : "paused";
			throw;
		}
		catch (OperationCanceledException) when (tracked) {
			// Stop all / turned off: not paused, and not an error either.
			WorkerFile.UpdateState(workerPath!, file => (file.LastResult, file.LastResultAt) = (StoppedExitCode, DateTimeOffset.Now));
			throw;
		}
		catch (Exception exception) when (exception is not OperationCanceledException) {
			outcome = $"couldn't run: {exception.Message}";
			endKind = "failed";
			throw;
		}
		finally {
			runSource = null;

			if (isTop) {
				ActiveRuns.TryRemove(new KeyValuePair<string, WorkerRunner>(Path.GetFullPath(workerPath!), this));

				try {
					RunEnded?.Invoke(new WorkerRunEnded(Path.GetFullPath(workerPath!), Path.GetFileNameWithoutExtension(workerPath!), endKind, endCode, DateTimeOffset.Now - started, TrackState, resume));
				}
				catch (Exception exception) when (exception is not OutOfMemoryException) {
					// A listener's own trouble is not the run's.
				}
			}

			Report(null);

			if (workerPath is not null) {
				WorkerFile.UpdateState(workerPath, file => (file.RunningSince, file.RunningProcess) = (null, null));
			}

			// The whole run, kept in the worker's log for good (History).
			if (workerPath is not null) {
				string text;

				lock (captureGate) {
					text = runLines.ToString();
				}

				var name = Path.GetFileNameWithoutExtension(workerPath);

				WorkerLog.Append(workerPath, new WorkerLogEntry {
					At = DateTimeOffset.Now,
					Started = started,
					Type = WorkerLogEntry.RunType,
					Title = $"{RunTitle ?? $"{(resume ? "Resume" : "Run")} {name}{(parentName is null ? "" : $" (from {parentName})")}"} - {outcome}",
					Parent = parentName,
					Output = text
				});
			}
		}
	}

	private void Report(string? state) {
		if (workerPath is not null) {
			WorkerState?.Invoke(Path.GetFullPath(workerPath), state);
		}
	}

	// again: the second pass after a repair - only the commands it names run (RepairAsync).
	private async Task<int> RunCommandsAsync(IReadOnlyList<WorkerCommand> commands, CancellationToken token, int startAt = 0, string? resumeWorker = null, RunAgain? again = null) {
		string? input = null;
		var exitCode = 0;

		// An AI step that goes wrong is noted and the commands after it still run; a check at the end repairs it
		// (RepairAsync). Only for a whole run of a worker of its own, and not in the second pass.
		var repairs = again is null && RepairsAiSteps();
		var problems = new List<(int Number, string Why)>();
		var how = new string?[commands.Count];
		var failedInARow = 0;
		var worst = 0;

		// A worker's variables are set before any of its commands run, so a
		// variable written below an AI step still reaches it.
		foreach (var (name, value) in commands.SelectMany(command => command.VariableBlocks)) {
			Variables[name] = value;
		}

		// The same for the project: a Folder step below an AI step still counts for it.
		UseProjectOf(commands);

		for (var index = startAt; index < commands.Count; index++) {
			var command = commands[index];

			// The second pass runs only the commands the check named.
			if (again is not null && !again.Only.Contains(index + 1)) {
				continue;
			}

			var text = command.Render();

			if (text.Length == 0) {
				continue;
			}

			if (command.IsVariable) {
				var set = string.Join(", ", command.VariableBlocks.Select(variable => $"{variable.Name} = {variable.Value}"));
				Emit($"[{index + 1}] Var> {set}", false);
				Record(command, index, set, 0);
				CommandFinished?.Invoke(index);
				how[index] = "done";
				continue;
			}

			// A Folder step: the project of the AI steps from here (the first one counted from the start).
			// A folder that isn't there stops the worker - its AI steps would be working on nothing.
			if (command.IsFolder) {
				Emit($"[{index + 1}] Folder> {text}", false);

				if (UseProject(command.FolderText ?? text) is { } problem) {
					Emit($"    can't use this folder as the project: {problem}", true);
					Record(command, index, problem, 1);
					CommandFinished?.Invoke(index);
					Emit("    stopped: the project folder can't be used", true);
					return 1;
				}

				var shown = $"project: {Project} - AI steps may read anything in it; what they make goes in {AiProject.OutputOf(Project!)}, whole new versions of files they change in {AiProject.CopiesOf(Project!)}; the files in it stay as they are";
				Emit($"    {shown}", false);
				Record(command, index, shown, 0);
				CommandFinished?.Invoke(index);
				how[index] = "done";
				continue;
			}

			// {name} in a terminal command is that variable's value.
			if (!command.IsAi && !command.IsWorker && !command.IsCall) {
				text = WorkerVariables.Substitute(text, Variables);
			}

			// Turned off mid-run (the eye): no more commands.
			if (!IgnoreDisabled && workerPath is not null && WorkerFile.IsDisabled(workerPath)) {
				Emit("    stopped: this worker was turned off", true);
				Unrepaired(problems);
				return 1;
			}

			var pipe = command.Next == WorkerNext.Pipe && index < commands.Count - 1;
			var aiStep = command.IsAi;
			var workerStep = command.IsWorker;
			var callStep = command.IsCall;

			// A step done again is checked against the usage cap first, as a plan's steps are.
			if (again is not null && aiStep && await UsageStopAsync(PermissionsFor(command), token) is { } capped) {
				Emit($"    stopped before command {index + 1} is done again: {capped} - run this worker again to carry on", true);
				return UsageStoppedExitCode;
			}

			var label = aiStep ? "AI" : workerStep ? "Worker" : callStep ? "Call" : "";
			Emit($"[{index + 1}] {label}{(again is null ? "" : " (again)")}> {text}{(input is not null ? "   (input piped from the previous command)" : "")}", false);

			var before = exitCode;
			ranPlan = false;
			string? output = null;
			using var step = CancellationTokenSource.CreateLinkedTokenSource(token);
			stepSource = step;
			CommandChanged?.Invoke(index, true);

			if (aiStep) {
				Report(WorkerStates.Ai);
			}

			// Everything shown from here to the end of this command is its output.
			StartCapture();
			var finished = false;
			nestedTarget = null;

			try {
				(exitCode, output) = aiStep ? await RunAiAsync(command, again is null ? text : $"{text}\n\n{WorkerFile.RerunNote(again.Note)}", input, capture: pipe, step.Token)
					: workerStep ? await RunWorkersAsync(text, input, step.Token, index == startAt ? resumeWorker : null)
					: callStep ? await RunCallAsync(WorkerVariables.Substitute(text, Variables), capture: pipe, step.Token)
					: await RunOneAsync(text, input, capture: pipe, step.Token);
				finished = true;
			}
			catch (OperationCanceledException) when (exiting && TrackState && workerPath is not null) {
				// Exit: this command runs again on Resume (it was cut short) -
				// inside the same worker, for a Worker step. The outermost
				// worker keeps the run's variables too.
				var at = index;
				var inside = workerStep ? nestedTarget : null;
				var variables = chain.Count == 0 ? new Dictionary<string, string>(Variables, StringComparer.OrdinalIgnoreCase) : null;
				WorkerFile.UpdateState(workerPath, file => (file.ResumeAt, file.ResumeWorker, file.ResumeVariables) = (at, inside, variables));
				Emit($"    paused at command {index + 1}{(inside is null ? "" : $" (in {Path.GetFileNameWithoutExtension(inside)})")} - Resume carries on from here", false);
				throw;
			}
			catch (OperationCanceledException) when (!token.IsCancellationRequested) {
				// Stop command: just this one. The rest go on as after a failure.
				// (After the pause above: an AI step waiting on you isn't stopped.)
				Emit("    stopped (Stop command) - going on with the next", true);
				(exitCode, output) = (StoppedExitCode, null);
				lastNotRecognized = false;
				finished = true;
			}
			finally {
				// Saved even when the whole run stops here (Stop all, turned off).
				var shown = EndCapture();
				var saved = output is null ? shown : $"{shown}{(shown.Length > 0 ? "\n" : "")}(piped to the next command:)\n{output}";

				if (finished) {
					Record(command, index, saved, exitCode);
				} else if (pausedForYou) {
					Record(command, index, saved + "\n(paused - waiting on your reply)", NeedsAnswersExitCode);
				} else {
					Record(command, index, saved + "\n(stopped)", StoppedExitCode);
				}
				CommandFinished?.Invoke(index);

				stepSource = null;
				CommandChanged?.Invoke(index, false);

				if (aiStep) {
					Report(WorkerStates.Running);
				}
			}

			// Plain words sent to the terminal: say what was probably meant.
			if (!aiStep && !workerStep && exitCode != 0 && lastNotRecognized && text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3) {
				Emit("    hint: this reads like a sentence, not a program. Set the block's type to AI to send it to your AI client, or to Worker to run other workers (* = all the others).", false);
			}

			if (again is null) {
				how[index] = HowItWent(exitCode);
			}

			if (aiStep && exitCode == 0) {
				failedInARow = 0;
			}

			input = pipe ? output : null;

			if (pipe && output is not null) {
				var count = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
				Emit($"    {count} Emit(s) piped to the next command", false);
			}

			if (exitCode != 0) {
				Emit($"    exit code {exitCode}", true);

				if (again is not null) {
					worst = exitCode;
				}

				// The Claude usage is at the cap (why is above): nothing more runs in this worker.
				if (exitCode == UsageStoppedExitCode) {
					Unrepaired(problems);
					return exitCode;
				}

				// An AI step that was refused: one you stopped, or one waiting on your answers, doesn't count.
				if (aiStep && exitCode is not (StoppedExitCode or NeedsAnswersExitCode)) {
					// Done again and still not finished: it stays as it is, and the rest of the second pass goes on.
					if (again is not null) {
						Emit($"    command {index + 1} didn't finish when done again (why is above) - it stays as it is", true);
						continue;
					}

					// A whole run of a worker of its own goes on past it - when the next command doesn't need it:
					// the check at the end repairs it, and what ran after it is done again if it depends on it.
					// Anything else (a command run on its own, a plan's sub-worker, a plan - which repairs itself -,
					// "then, if it worked", a pipe) stops here.
					if (!repairs || ranPlan || command.Next != WorkerNext.Then) {
						var needs = !repairs || ranPlan ? "" : command.Next == WorkerNext.And ? " - the next command only runs if this one worked" : command.Next == WorkerNext.Pipe ? " - the next command needs its output" : "";
						Emit($"    stopped: the AI step didn't complete (why is above){needs}", true);
						Unrepaired(problems);
						return exitCode;
					}

					var failed = exitCode;
					problems.Add((index + 1, WhyFailed(command.LastOutput, failed)));
					how[index] = $"DID NOT FINISH: {problems[^1].Why}";
					exitCode = before;
					failedInARow++;

					// Two in a row: the AI is probably not answering - more steps would only fail the same way.
					if (failedInARow >= MaxFailuresInARow) {
						Emit($"    stopped: {failedInARow} AI steps in a row didn't finish - the AI is probably not answering. Fix that, then run this worker again", true);
						Unrepaired(problems);
						return failed;
					}

					Emit($"    going on with the next commands; the check at the end repairs command {index + 1}", false);
					continue;
				}

				if (command.Next == WorkerNext.And) {
					Emit("    stopped: the next command only runs if this one worked", true);
					Unrepaired(problems);
					return exitCode;
				}
			}
		}

		if (again is not null) {
			return worst;
		}

		// All tried, and an AI step didn't finish: the check repairs it, and what depends on it is done again.
		if (problems.Count > 0) {
			return await RepairAsync(commands, how, problems, exitCode, token);
		}

		return exitCode;
	}

	// One worker step: runs each named worker (or * = all the others) in
	// full, in order. Keeps going when one fails, so one bad worker doesn't
	// stop the rest; the step's exit code is the last failure's (0 if none),
	// so "then, if it worked" after it still means "if they all worked".
	// resumeFrom: the worker (file name) this step was inside when it was
	// paused - the ones before it are done, and it resumes where it was.
	// only: the exact workers (paths) to run, instead of finding them by names (a plan's sub-workers).
	private async Task<(int ExitCode, string? Output)> RunWorkersAsync(string names, string? input, CancellationToken token, string? resumeFrom = null, IReadOnlyList<string>? only = null) {
		if (input is not null) {
			Emit("    (the piped input isn't passed on: workers start fresh)", false);
		}

		var self = workerPath is null ? null : Path.GetFullPath(workerPath);
		var above = new HashSet<string>(chain, StringComparer.OrdinalIgnoreCase);

		if (self is not null) {
			above.Add(self);
		}

		if (above.Count > MaxNesting) {
			Emit($"    stopped: workers are nested more than {MaxNesting} deep", true);
			return (1, null);
		}

		var (targets, missing) = only is not null ? (only.ToList(), new List<string>()) : Resolve(names, self);

		foreach (var name in missing) {
			Emit($"    no worker named \"{name}\" in {folder}", true);
		}

		if (targets.Count == 0) {
			Emit(missing.Count == 0 ? "    no other workers in this folder to run" : "    nothing to run", missing.Count > 0);
			return (missing.Count > 0 ? 1 : 0, null);
		}

		var result = missing.Count > 0 ? 1 : 0;

		// Resuming: skip to the worker it was inside (if it's still here).
		var skipUntil = resumeFrom is not null && targets.Any(target => string.Equals(Path.GetFileName(target), resumeFrom, StringComparison.OrdinalIgnoreCase))
			? resumeFrom
			: null;

		foreach (var target in targets) {
			token.ThrowIfCancellationRequested();
			var title = Path.GetFileNameWithoutExtension(target);
			var resumeThis = false;

			if (skipUntil is not null) {
				if (!string.Equals(Path.GetFileName(target), skipUntil, StringComparison.OrdinalIgnoreCase)) {
					Emit($"    skipped \"{title}\": done before the pause", false);
					continue;
				}

				skipUntil = null;
				resumeThis = true;
			}

			if (above.Contains(target)) {
				Emit($"    skipped \"{title}\": it's already running (it would loop)", true);
				result = 1;
				continue;
			}

			WorkerFile file;

			try {
				file = WorkerFile.Load(target);
			}
			catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) {
				Emit($"    couldn't read \"{title}\": {exception.Message}", true);
				result = 1;
				continue;
			}

			// Turned off with the eye: left out, which isn't a failure.
			if (file.Disabled) {
				Emit($"    skipped \"{title}\": turned off", false);
				continue;
			}

			Emit($"  === {title} ({file.Commands.Count} command{(file.Commands.Count == 1 ? "" : "s")}) ===", false);

			// Its lines indented under this step; its own AI steps and loop checks as here.
			var nested = new WorkerRunner(folder, (text, isError) => Emit("  " + text, isError), ask, target) {
				chain = above,
				parentName = workerPath is null ? "a worker" : Path.GetFileNameWithoutExtension(workerPath),
				WorkerState = WorkerState,
				Variables = Variables,
				AskUser = AskUser,
				Call = Call,
				UsageStop = UsageStop,
				AllowClaudeApp = AllowClaudeApp,

				// The project it starts with: this step's, else the worker's (its own Folder step changes only its own).
				Project = stepProject ?? Project,
				ProjectProblem = ProjectProblem
			};

			int exitCode;
			nestedActive = nested;
			nestedTarget = Path.GetFileName(target);

			try {
				exitCode = await nested.RunAsync(file.Commands, token, resume: resumeThis);
			}
			catch (WorkerPausedException) {
				// It paused for your reply: this worker pauses too, inside it,
				// so Resume (or your reply) carries on in there.
				exiting = true;
				pausedForYou = true;
				throw;
			}
			catch (OperationCanceledException) when (!token.IsCancellationRequested) {
				// Turned off while it ran (StopWorker): the others still run.
				exitCode = StoppedExitCode;
				Emit($"  === {title} stopped: turned off ===", true);
				result = exitCode;
				continue;
			}
			finally {
				nestedActive = null;
			}

			Emit($"  === {title} finished, exit code {exitCode} ===", exitCode != 0);

			if (exitCode != 0) {
				result = exitCode;
			}

			// The Claude usage is at the cap: none of the rest run either.
			if (exitCode == UsageStoppedExitCode) {
				break;
			}
		}

		return (result, null);
	}

	// Names to .wrk paths in this folder: by file name or by the name inside,
	// either way ignoring case; * (or "all") is every other one, by name.
	private (List<string> Found, List<string> Missing) Resolve(string names, string? self) {
		return ResolveIn(folder, names, self);
	}

	// The same for any folder (worker versions follow the workers a Worker step runs).
	public static (List<string> Found, List<string> Missing) ResolveIn(string folder, string names, string? self) {
		var all = Directory.Exists(folder)
			? Directory.EnumerateFiles(folder, "*" + WorkerFile.Extension).Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase).ToList()
			: [];

		var trimmed = names.Trim();

		if (trimmed is "*" || trimmed.Equals("all", StringComparison.OrdinalIgnoreCase)) {
			// Sub-workers (split off a TODO item) run on their own, not with *.
			return (all.Where(path => !string.Equals(path, self, StringComparison.OrdinalIgnoreCase) && ParentOf(path) is null).ToList(), []);
		}

		var found = new List<string>();
		var missing = new List<string>();

		foreach (var name in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
			var bare = name.EndsWith(WorkerFile.Extension, StringComparison.OrdinalIgnoreCase) ? name[..^WorkerFile.Extension.Length] : name;
			var match = all.FirstOrDefault(path => string.Equals(Path.GetFileNameWithoutExtension(path), bare, StringComparison.OrdinalIgnoreCase))
				?? all.FirstOrDefault(path => string.Equals(NameInside(path), bare, StringComparison.OrdinalIgnoreCase));

			if (match is null) {
				missing.Add(name);
			} else {
				found.Add(match);
			}
		}

		return (found, missing);
	}

	private static string? ParentOf(string path) {
		try {
			return WorkerFile.Load(path).Parent;
		}
		catch {
			return null;
		}
	}

	private static string? NameInside(string path) {
		try {
			return WorkerFile.Load(path).Name;
		}
		catch {
			return null;
		}
	}

	// The step as a conversation, like a chat: the first turn is the
	// instruction (what you typed, the run's variables, what it asked
	// before with your answers, how to ask for more); then its answers and
	// your replies, in order; last, your new reply. A reply to an attempt
	// that got no answer (refused, say) says so, since that attempt isn't
	// in the conversation. Roles: "user" and "assistant".
	// filesApart: attached files aren't written into the text (they go
	// along as files - the Claude app's window).
	internal List<(string Role, string Text)> ComposeTurns(string instruction, WorkerCommand command, bool filesApart = false) {
		// {url} in the instruction is the variable's value, as in terminal commands.
		var first = new StringBuilder(WorkerVariables.Substitute(instruction.Trim(), Variables));

		if (Variables.Count > 0) {
			first.Append("\n\nVariables set for this run (use them; don't ask for them):");

			foreach (var (name, value) in Variables) {
				first.Append($"\n- {name} = {value}");
			}
		}

		first.Append(GoalText(command));
		first.Append(SplitBackground(command));
		first.Append(ParentBackground(command));

		if (!filesApart) {
			first.Append(AttachedText(command.Attachments, "Files attached to this step"));
		}

		first.Append(FolderContext(instruction, command));

		if (command.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } answered) {
			first.Append("\n\nYou asked earlier, and the user answered:");

			foreach (var question in answered) {
				first.Append($"\nQ: {question.Text}\n{question.AnswerLine()}");
			}
		}

		first.Append(TodoContext(command));
		first.Append(EndingInstructions);

		var turns = new List<(string Role, string Text)> { ("user", first.ToString()) };

		foreach (var entry in (command.Thread ?? []).TakeLast(MaxThreadSent)) {
			var text = entry.Text.Trim();
			text = text.Length <= MaxThreadEntry ? text : text[..MaxThreadEntry] + " …";
			turns.Add((entry.Role == ThreadEntry.You ? "user" : "assistant", text));
		}

		if (!string.IsNullOrWhiteSpace(command.PendingReply)) {
			var reply = command.PendingReply.Trim() + (filesApart ? "" : AttachedText(command.PendingAttachments, "Files attached to this message"));

			// The last attempt failed: the reply's about that, so say what happened.
			if (command.LastExitCode is 1 && !command.OutputCleared && command.LastOutput?.Trim() is { Length: > 0 } failed) {
				failed = failed.Length <= 1000 ? failed : failed[..1000] + " …";
				reply = $"(My last message got no answer from you - Alexander reported: {failed.ReplaceLineEndings(" ")})\n\n{reply}";
			}

			turns.Add(("user", reply));
		} else if (turns[^1].Role == "assistant") {
			// Asked something, and got answers (in the first turn): carry on.
			turns.Add(("user", "I've answered your questions (see above). Please carry on."));
		}

		return turns;
	}

	// One AI step's request: the conversation as turns ("ai.step"), or -
	// on a Core from before that call - as one prompt.
	private async Task<AiAnswer> AskStepAsync(string instruction, WorkerCommand command, string? input, CancellationToken token) {
		// The Claude app's window is open (and the terminal's gear lets it be
		// used): the step goes in there, like typing it, not to the API.
		if (AllowClaudeApp && ClaudeApp.Ready) {
			if (stepProject is not null) {
				Emit("    note: that window has its own file access - the rules for the project are only asked for in the prompt there, not held", false);
			}

			return await AskClaudeAppAsync(instruction, command, input, token);
		}

		if (Call is not null && !stepCallMissing) {
			var payload = System.Text.Json.Nodes.JsonNode.Parse("{}")!.AsObject();
			var messages = new System.Text.Json.Nodes.JsonArray();

			foreach (var (role, text) in ComposeTurns(instruction, command)) {
				messages.Add(new System.Text.Json.Nodes.JsonObject { ["role"] = role, ["text"] = text });
			}

			payload["messages"] = messages;

			if (input is not null) {
				payload["input"] = input;
			}

			payload["folder"] = folder;

			// The folders its file tools may read (a Claude client reads files
			// itself; others just get the listings in the first turn).
			var roots = new System.Text.Json.Nodes.JsonArray();

			foreach (var root in StepFolders(instruction, command)) {
				roots.Add(root);
			}

			payload["roots"] = roots;

			// The step's own permissions (its card's menu), else the worker's
			// (header menu / Permissions panel), read fresh for each step.
			// "unsafe" too when all are on.
			if (command.Permissions is not null || workerPath is not null) {
				var permissions = command.Permissions?.Copy() ?? WorkerFile.ReadPermissions(workerPath!);

				// A project's files stay as they are: nothing outside AI folders may be changed,
				// whatever the permissions say.
				if (stepProject is not null) {
					permissions = AiProject.Clamp(permissions);
				}

				payload["permissions"] = permissions.ToJson();

				if (permissions.IsAll) {
					payload["unsafe"] = true;
				}
			}

			// The step's autocompact setting (its gear line): the older parts of the conversation are
			// shortened once it's this big. None = the model's whole window.
			if (command.Settings?.CompactJson() is { } compact) {
				payload["compact"] = compact;
			}

			try {
				var result = await Call("ai.step", payload.ToJsonString(), token);

				// The Claude app's usage (if it's open), for the usage window - not by a run that keeps off the window.
				if (AllowClaudeApp) {
					ClaudeApp.NoteUsage();
				}

				// What it looked at, before the answer: "read Assets\X.cs" ...
				if (System.Text.Json.Nodes.JsonNode.Parse(result ?? "{}") is System.Text.Json.Nodes.JsonObject parsed
					&& parsed["reads"] is System.Text.Json.Nodes.JsonArray reads && reads.Count > 0) {
					// Changes and commands run counted apart from what it looked at.
					var changes = reads.Count(read => ((string?)read ?? "").Split(' ')[0] is "created" or "wrote" or "copied" or "edited" or "replaced" or "moved" or "deleted");
					var ran = reads.Count(read => ((string?)read ?? "").StartsWith("ran ", StringComparison.Ordinal));
					// Autocompact's notes ("autocompact: shortened ...") aren't things it looked at.
					var compacted = reads.Count(read => ((string?)read ?? "").StartsWith("autocompact:", StringComparison.Ordinal));
					var looked = reads.Count - changes - ran - compacted;
					var parts = new List<string> { $"looked at {looked} thing{(looked == 1 ? "" : "s")}" };

					if (compacted > 0) {
						parts.Add("shortened the conversation");
					}

					if (changes > 0) {
						parts.Add($"made {changes} change{(changes == 1 ? "" : "s")}");
					}

					if (ran > 0) {
						parts.Add($"ran {ran} command{(ran == 1 ? "" : "s")}");
					}

					Emit($"    {string.Join(", ", parts)}{(changes > 0 ? " (/undo in the command window takes the changes back)" : "")}:", false);

					foreach (var read in reads) {
						Emit($"      {read}", false);
					}
				}

				// The files it made or changed go on the step's file log.
				if (System.Text.Json.Nodes.JsonNode.Parse(result ?? "{}") is System.Text.Json.Nodes.JsonObject withFiles
					&& withFiles["files"] is System.Text.Json.Nodes.JsonArray files && files.Count > 0) {
					command.Files ??= [];
					var now = DateTimeOffset.Now;

					foreach (var file in files.OfType<System.Text.Json.Nodes.JsonObject>()) {
						if ((string?)file["path"] is { Length: > 0 } filePath) {
							command.Files.Add(new FileLogEntry { Path = filePath, Action = (string?)file["action"] ?? "", At = now });
						}
					}

					if (command.Files.Count > WorkerCommand.MaxFileLog) {
						command.Files.RemoveRange(0, command.Files.Count - WorkerCommand.MaxFileLog);
					}
				}

				return JsonSerializer.Deserialize<AiAnswer>(result ?? "", StepJson)
					?? throw new InvalidOperationException("The AI step's answer was empty.");
			}
			catch (InvalidOperationException exception) when (exception.Message.Contains("no call named", StringComparison.OrdinalIgnoreCase)
				|| exception.Message.Contains("can't take named calls", StringComparison.OrdinalIgnoreCase)) {
				stepCallMissing = true;
			}
			catch (JsonException exception) {
				throw new InvalidOperationException($"The AI step's answer couldn't be read: {exception.Message}");
			}
		}

		return await ask!(ComposePrompt(instruction, command), input, token);
	}

	// One AI step through the Claude app's window (ClaudeApp): what's new is
	// pasted into the chat showing there - the whole first message on a
	// fresh run, after that only your reply or your answers, since that chat
	// has the rest - with the attached files as files. Claude's reply is read
	// back from the chat. No file tools of Alexander's, no API request.
	private async Task<AiAnswer> AskClaudeAppAsync(string instruction, WorkerCommand command, string? input, CancellationToken token) {
		var turns = ComposeTurns(instruction, command, filesApart: true);
		var fresh = turns.Count == 1;
		var text = new StringBuilder(turns[^1].Text);

		// Answers to its questions sit in the first message, which isn't sent again.
		if (!fresh && string.IsNullOrWhiteSpace(command.PendingReply)
			&& command.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } answered) {

			text.Clear().Append("My answers to your questions:");

			foreach (var question in answered) {
				text.Append($"\nQ: {question.Text}\n{question.AnswerLine()}");
			}

			text.Append("\n\nPlease carry on.");
		}

		if (fresh && !string.IsNullOrEmpty(input)) {
			text.Append("\n\nInput (the output of the command before this step):\n").Append(input);
		}

		var files = ((fresh ? command.Attachments : command.PendingAttachments) ?? [])
			.Where(File.Exists)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();

		if (files.Count > 0) {
			text.Append($"\n\nAttached: {string.Join(", ", files.Select(Path.GetFileName))}");
		}

		text.Append(ClaudeApp.BlockNote);

		Emit($"    sent to the Claude app's window ({(fresh ? "the whole step" : "your reply")}" +
			$"{(files.Count > 0 ? $", {files.Count} file{(files.Count == 1 ? "" : "s")}" : "")}) - waiting for Claude to finish there…", false);

		var sent = text.ToString();
		var earlier = ClaudeApp.LastReply;
		var reply = await ClaudeApp.SendAsync(sent, files, token);

		// An empty reply, our own message read back or the last reply again is not an answer: the step
		// did nothing, so it doesn't finish (a plan then repairs it after the others).
		if (ClaudeApp.WhyNotAnAnswer(sent, reply.Reply, earlier) is { } why) {
			throw new InvalidOperationException($"{why} The step did nothing, so it doesn't count as finished.");
		}

		if (reply.TimedOut) {
			Emit("    Claude was still going when the wait ran out: this is what its window showed by then.", true);
		}

		var answer = ClaudeApp.WithFences(reply.Reply);
		return new AiAnswer(answer, ClaudeApp.ProfileId, ClaudeApp.Model, sent.Length / 4, answer.Length / 4, true, 0m);
	}

	private static readonly JsonSerializerOptions StepJson = new(JsonSerializerDefaults.Web);

	// This Core has no "ai.step" (built before it): one prompt instead, for
	// the rest of this run (a reloaded Core may have it by the next).
	private bool stepCallMissing;

	// One AI step: exit code 0 with the answer, or 1 with why it stopped.
	// capture: keep the answer for the next command instead of showing it.
	// The instruction as sent: what you typed, then the run's variables,
	// then what it asked you before and your answers, then how to ask for
	// more (a ```questions block, which RunAiAsync takes out of the answer).
	internal string ComposePrompt(string instruction, WorkerCommand command) {
		var prompt = new StringBuilder(WorkerVariables.Substitute(instruction.Trim(), Variables));

		if (Variables.Count > 0) {
			prompt.Append("\n\nVariables set for this run (use them; don't ask for them):");

			foreach (var (name, value) in Variables) {
				prompt.Append($"\n- {name} = {value}");
			}
		}

		prompt.Append(GoalText(command));
		prompt.Append(SplitBackground(command));
		prompt.Append(ParentBackground(command));
		prompt.Append(AttachedText(command.Attachments, "Files attached to this step"));
		prompt.Append(FolderContext(instruction, command));

		if (command.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } answered) {
			prompt.Append("\n\nYou asked earlier, and the user answered:");

			foreach (var question in answered) {
				prompt.Append($"\nQ: {question.Text}\n{question.AnswerLine()}");
			}
		}

		// The step's whole conversation so far, oldest first.
		if (command.Thread is { Count: > 0 } thread) {
			prompt.Append("\n\nThis step's conversation so far:");

			foreach (var entry in thread.TakeLast(MaxThreadSent)) {
				var text = entry.Text.Trim();
				text = text.Length <= MaxThreadEntry ? text : text[..MaxThreadEntry] + " …";
				prompt.Append($"\n\n{(entry.Role == ThreadEntry.You ? "User" : "You (the AI)")}: {text}");
			}
		}

		prompt.Append(TodoContext(command));
		prompt.Append(EndingInstructions);

		// What the user just typed under the output goes last. With no
		// conversation to reply into (a step that finished, or stopped -
		// say, refused), what it gave last time comes first, so a question
		// about it ("why did it stop?") makes sense.
		if (!string.IsNullOrWhiteSpace(command.PendingReply)) {
			if (command.Thread is not { Count: > 0 } && !command.OutputCleared && command.LastOutput?.Trim() is { Length: > 0 } last) {
				last = last.Length <= MaxThreadEntry ? last : last[..MaxThreadEntry] + " …";
				prompt.Append($"\n\nWhat this step gave last time{(command.LastExitCode is { } code and not 0 ? $" (it didn't complete, exit code {code})" : "")}:\n{last}");
			}

			prompt.Append($"\n\nThe user replies: {command.PendingReply.Trim()}");
		}

		return prompt.ToString();
	}

	// Attached files (📎) in a message: a text file's contents (up to
	// MaxAttachedFile each, MaxAttachedTotal in all); anything else - big,
	// or not text - by its path, for the AI's file tools (its folder is open
	// to the step: StepFolders).
	private const int MaxAttachedFile = 200_000;
	private const int MaxAttachedTotal = 400_000;

	public static string AttachedText(IEnumerable<string>? paths, string heading) {
		var list = paths?.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

		if (list is not { Count: > 0 }) {
			return "";
		}

		var text = new StringBuilder($"\n\n{heading}:");
		var total = 0L;

		foreach (var path in list) {
			try {
				var info = new FileInfo(path);

				if (!info.Exists) {
					text.Append($"\n\n--- {path} (not found) ---");
					continue;
				}

				var isText = LooksLikeText(path);

				if (isText && info.Length <= MaxAttachedFile && total + info.Length <= MaxAttachedTotal) {
					var content = File.ReadAllText(path);
					total += content.Length;
					text.Append($"\n\n--- {path} ---\n{content.TrimEnd()}\n--- end of {Path.GetFileName(path)} ---");
				} else {
					text.Append($"\n\n--- {path} ({info.Length:N0} bytes{(isText ? "" : ", not text")}) - not included here: read it with your file tools if you need it ---");
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				text.Append($"\n\n--- {path} (couldn't be read: {exception.Message}) ---");
			}
		}

		return text.ToString();
	}

	// No NUL bytes in its first 8 KB: text.
	private static bool LooksLikeText(string path) {
		try {
			using var stream = File.OpenRead(path);
			var buffer = new byte[8192];
			var read = stream.Read(buffer, 0, buffer.Length);
			return Array.IndexOf(buffer, (byte)0, 0, read) < 0;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return false;
		}
	}

	// The step's end goal (the second box on its card), as the AI is told it: what success looks like.
	private static string GoalText(WorkerCommand command) {
		return string.IsNullOrWhiteSpace(command.Goal)
			? ""
			: $"\n\nThe goal for this task - what success looks like (work towards it, and say plainly what is still missing):\n{command.Goal.Trim()}";
	}

	// A step split off another worker: what that one knew, as background.
	private static string SplitBackground(WorkerCommand command) {
		return string.IsNullOrWhiteSpace(command.Context) ? "" : $"\n\nBackground:\n{command.Context.Trim()}";
	}

	// A sub-worker's AI step: the conversations of the workers above it - its
	// parent's AI steps, then the parent's parent's... - as background, in the
	// first message of every ask (the conversation is sent whole each time).
	// A step split off a TODO item already has that step's (Context): then
	// from the grandparent up. Capped, so a long history costs at most so much.
	private const int MaxParentLevels = 4;
	private const int MaxParentBackground = 40_000;
	private const int MaxParentEntries = 12;
	private const int MaxParentEntry = 4000;

	private string ParentBackground(WorkerCommand command) {
		if (workerPath is null) {
			return "";
		}

		static string Clip(string text, int most) => text.Length <= most ? text : text[..most] + " …";

		var text = new StringBuilder();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(workerPath) };
		var at = workerPath;
		var skip = !string.IsNullOrWhiteSpace(command.Context) ? 1 : 0;

		for (var level = 0; level < MaxParentLevels + skip; level++) {
			WorkerFile current;

			try {
				current = WorkerFile.Load(at);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				break;
			}

			if (current.Parent is not { } parentName || Path.GetDirectoryName(Path.GetFullPath(at)) is not { } here) {
				break;
			}

			var parentPath = Path.Combine(here, parentName);

			if (!File.Exists(parentPath) || !seen.Add(Path.GetFullPath(parentPath))) {
				break;
			}

			at = parentPath;

			if (level < skip) {
				continue;
			}

			WorkerFile parent;

			try {
				parent = WorkerFile.Load(parentPath);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				break;
			}

			var name = Path.GetFileNameWithoutExtension(parentPath);
			var steps = parent.Commands.Where(step => step.IsAi && (step.Thread is { Count: > 0 } || !step.OutputCleared && !string.IsNullOrWhiteSpace(step.LastOutput))).ToList();

			if (steps.Count == 0) {
				continue;
			}

			text.AppendLine().AppendLine($"{(level - skip == 0 ? "The worker this one is part of" : "Above that, the worker")} \"{name}\":");

			foreach (var step in steps) {
				text.AppendLine().AppendLine($"Its step {parent.Commands.IndexOf(step) + 1}: {Clip(step.Render().Trim(), MaxParentEntry)}");

				if (step.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } answered) {
					text.AppendLine("It asked, and the user answered:");

					foreach (var question in answered) {
						text.AppendLine($"Q: {question.Text}").AppendLine(question.AnswerLine());
					}
				}

				if (step.Thread is { Count: > 0 } thread) {
					text.AppendLine($"Its conversation{(thread.Count > MaxParentEntries ? " (the latest turns)" : "")}:");

					foreach (var entry in thread.TakeLast(MaxParentEntries)) {
						text.AppendLine($"{(entry.Role == ThreadEntry.You ? "User" : "AI")}: {Clip(entry.Text.Trim(), MaxParentEntry)}");
					}
				} else if (step.LastOutput?.Trim() is { Length: > 0 } output) {
					text.AppendLine("Its last answer:").AppendLine(Clip(output, MaxParentEntry));
				}

				if (step.Todos is { Count: > 0 } todos) {
					text.AppendLine("Its TODO list:");

					foreach (var item in todos) {
						text.AppendLine($"{(item.Done ? "[x]" : "[ ]")} {item.Text}");
					}
				}
			}
		}

		if (text.Length == 0) {
			return "";
		}

		var background = text.ToString().Trim();

		// The newest part matters most: a long history keeps its end.
		if (background.Length > MaxParentBackground) {
			background = "(earlier part left out) …\n" + background[^MaxParentBackground..];
		}

		return $"\n\nBackground - the workers this step's worker belongs to (what they were asked and said; use it as context, the task is the instruction above):\n{background}";
	}

	// What's in the folders the step is about - the worker's folder, and any
	// variable that names a folder (url=C:\Projects\Game) - as names and
	// sizes, since the AI can't open files. Breadth-first, a few levels,
	// skipping build output and caches (bin, obj, .git, Unity's Library...),
	// up to MaxListed entries a folder: enough to see how a project is laid
	// out without sending a whole drive (each entry costs a few tokens).
	internal string FolderContext(string instruction, WorkerCommand command) {
		var text = new StringBuilder();
		var folders = StepFolders(instruction, command);

		foreach (var root in folders) {
			// The project: what the step is about, and the rules for it (AiProject).
			if (stepProject is not null && SameFolder(root, stepProject)) {
				text.Append(AiProject.Guidance(stepProject));
				text.Append($"What's in {root} - names and sizes; use your file tools to look inside:");
				text.Append(ListFolder(root, MaxDepth));
				continue;
			}

			// The worker's own folder is where it lives, not what it's about: one level.
			var own = SameFolder(root, folder);
			text.Append($"\n\nWhat's in {root}{(own ? " (the worker's own folder)" : "")} - names and sizes; " +
				"use your file tools to look inside, if you have them, or ask the user for what you need:");
			text.Append(ListFolder(root, own ? 1 : MaxDepth));
		}

		return text.ToString();
	}

	// The folders an AI step is about - and the only ones its file tools may
	// read: the worker's own folder; any variable that's a folder
	// (url=C:\Projects\Game); and any folder path written in the instruction,
	// your answers to its questions or your replies.
	internal List<string> StepFolders(string instruction, WorkerCommand command) {
		var folders = new List<string> { folder };

		void Add(string candidate) {
			if (folders.Count < MaxFoldersListed && !folders.Any(known => SameFolder(known, candidate))) {
				folders.Add(candidate);
			}
		}

		// The project (a Folder part): next after the worker's own folder.
		if (stepProject is not null) {
			Add(stepProject);
		}

		foreach (var value in Variables.Values) {
			var candidate = value.Trim().Trim('"');

			if (candidate.Length > 2 && Path.IsPathRooted(candidate) && Directory.Exists(candidate)) {
				Add(candidate);
			}
		}

		// Attached files that aren't in the message (big, or not text): their
		// folders, so the step's file tools can read them.
		foreach (var attached in (command.Attachments ?? []).Concat(command.PendingAttachments ?? [])) {
			try {
				var info = new FileInfo(attached);

				if (info.Exists && (info.Length > MaxAttachedFile || !LooksLikeText(attached)) && info.DirectoryName is { } where) {
					Add(where);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
				// Not readable: left out.
			}
		}

		var written = new List<string> { WorkerVariables.Substitute(instruction, Variables) };
		written.AddRange(command.Questions?.Select(question => question.Answer ?? "") ?? []);
		written.AddRange(command.Thread?.Where(entry => entry.Role == ThreadEntry.You).Select(entry => entry.Text) ?? []);
		written.Add(command.PendingReply ?? "");
		written.Add(command.Context ?? "");

		foreach (var path in written.SelectMany(MentionedFolders)) {
			Add(path);
		}

		return folders;
	}

	private static bool SameFolder(string one, string other) {
		return string.Equals(Path.GetFullPath(one).TrimEnd('\\', '/'), Path.GetFullPath(other).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
	}

	// "C:\Projects\Game\Assets  The tool is in there" -> C:\Projects\Game\Assets:
	// from a drive letter, the longest stretch that's a real folder (or a
	// file's folder) - paths can hold spaces, and words can follow them.
	private static IEnumerable<string> MentionedFolders(string text) {
		foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text ?? "", @"[A-Za-z]:[\\/][^\r\n""<>|*?]*")) {
			var candidate = match.Value;

			while (candidate.Length > 3) {
				var trimmed = candidate.TrimEnd(' ', '.', ',', ';', ':', ')', '\'', '!', '?');

				// Directory/File.Exists don't throw: a bad path is just "no".
				if (Directory.Exists(trimmed)) {
					yield return trimmed;
					break;
				}

				if (File.Exists(trimmed) && Path.GetDirectoryName(trimmed) is { } parent) {
					yield return parent;
					break;
				}

				// One word shorter.
				var cut = trimmed.LastIndexOfAny([' ', '\t', ',', ';']);

				if (cut <= 3) {
					break;
				}

				candidate = trimmed[..cut];
			}
		}
	}

	private const int MaxListed = 200;
	private const int MaxFilesPerFolder = 20;
	private const int MaxDepth = 4;
	private const int MaxFoldersListed = 5;

	private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) {
		".git", ".vs", ".idea", "bin", "obj", "node_modules", "packages", "Library", "Temp", "Logs", "UserSettings", "Build", "Builds", "__pycache__"
	};

	private static string ListFolder(string root, int maxDepth) {
		var lines = new StringBuilder();
		var queue = new Queue<(string Path, int Depth)>([(root, 0)]);
		var listed = 0;
		var more = 0;

		while (queue.Count > 0) {
			var (current, depth) = queue.Dequeue();
			IEnumerable<FileSystemInfo> entries;

			try {
				entries = new DirectoryInfo(current).EnumerateFileSystemInfos()
					.Where(entry => !entry.Attributes.HasFlag(System.IO.FileAttributes.Hidden) && !entry.Attributes.HasFlag(System.IO.FileAttributes.System))
					.Where(entry => !entry.Name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))   // Unity's sidecar files
					.OrderBy(entry => entry is FileInfo)
					.ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
					.ToList();
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) {
				lines.Append($"\n  {Path.GetRelativePath(root, current)}\\ (can't be listed: {exception.Message})");
				continue;
			}

			// Every folder (the layout), but only the first few files of each:
			// a folder of 200 dialog lines mustn't crowd out the rest.
			var files = entries.OfType<FileInfo>().ToList();
			var shownFiles = files.Take(MaxFilesPerFolder).ToList();

			foreach (var entry in entries.Where(entry => entry is DirectoryInfo).Concat(shownFiles)) {
				if (listed >= MaxListed) {
					more++;
					continue;
				}

				var relative = Path.GetRelativePath(root, entry.FullName);

				if (entry is DirectoryInfo directory) {
					var skipped = SkippedFolders.Contains(directory.Name);
					lines.Append($"\n  {relative}\\{(skipped ? "  (not listed: build output or cache)" : "")}");

					if (!skipped && depth + 1 < maxDepth) {
						queue.Enqueue((directory.FullName, depth + 1));
					}
				} else if (entry is FileInfo file) {
					lines.Append($"\n  {relative}  ({file.Length:N0} bytes)");
				}

				listed++;
			}

			if (files.Count > shownFiles.Count && listed < MaxListed) {
				var kinds = files.Skip(shownFiles.Count)
					.GroupBy(file => file.Extension.Length > 0 ? file.Extension.ToLowerInvariant() : "(no extension)")
					.OrderByDescending(group => group.Count())
					.Select(group => $"{group.Count()} {group.Key}");

				lines.Append($"\n  {Path.GetRelativePath(root, current)}\\… {files.Count - shownFiles.Count} more files ({string.Join(", ", kinds)})");
			}
		}

		if (listed == 0) {
			lines.Append("\n  (empty)");
		}

		if (more > 0) {
			lines.Append($"\n  … and {more} more entries not listed");
		}

		return lines.ToString();
	}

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

	// The sub-workers of this step's plan that are still open: the TODO items split off for this goal
	// that aren't done and whose worker file is still there.
	private List<TodoItem> OpenPlan(WorkerCommand command, string goal) {
		if (!string.Equals(command.PlanGoal?.Trim(), goal, StringComparison.Ordinal) || command.Todos is not { Count: > 0 } todos || workerPath is null) {
			return [];
		}

		var here = Path.GetDirectoryName(Path.GetFullPath(workerPath))!;
		return todos.Where(todo => todo.SplitTo is { } name && !todo.Done && File.Exists(Path.Combine(here, name))).ToList();
	}

	// One plain request: the steps that reach the goal, in order (at most MaxPlanSteps).
	private async Task<List<string>> PlanStepsAsync(WorkerCommand command, string instruction, string goal, CancellationToken token) {
		var prompt = new StringBuilder(
			"You are planning for an automated worker. Break the task below into the ordered steps that reach the goal. " +
			"Each step goes to a separate AI worker that does only that step, one after another, and can read and write files in the folders named below and run commands. " +
			$"So every step must be concrete, small enough to finish in one go, and build on the steps before it. Leave out anything the task doesn't need. Use at most {MaxPlanSteps} steps.\n\nThe task:\n");

		prompt.Append(WorkerVariables.Substitute(instruction.Trim(), Variables));
		prompt.Append("\n\nThe goal - what success looks like:\n").Append(goal);

		if (Variables.Count > 0) {
			prompt.Append("\n\nVariables set for this run (use them; don't ask for them):");

			foreach (var (name, value) in Variables) {
				prompt.Append($"\n- {name} = {value}");
			}
		}

		prompt.Append(SplitBackground(command));
		prompt.Append(ParentBackground(command));
		prompt.Append(FolderContext(instruction, command));

		if (command.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } answered) {
			prompt.Append("\n\nThe user has answered:");

			foreach (var question in answered) {
				prompt.Append($"\nQ: {question.Text}\n{question.AnswerLine()}");
			}
		}

		prompt.Append("\n\nReply with only this - one step per line, in order - and nothing before or after it:\n```todo\nstep one\nstep two\n```");

		var reply = await AskPlainAsync(prompt.ToString(), blocks: true, token);
		return (TakeTodos(reply).Todos ?? []).Take(MaxPlanSteps).ToList();
	}

	// The plan's steps become sub-workers (children of this worker) and this step's TODO list; the
	// list is saved at once so the Workers list and the card show them while they run.
	private List<TodoItem> MakePlan(WorkerCommand command, string instruction, string goal, List<string> steps) {
		var parent = WorkerFile.Load(workerPath!);
		var todos = steps.Select(step => new TodoItem { Text = step }).ToList();
		Emit($"    planned {steps.Count} step{(steps.Count == 1 ? "" : "s")} - a sub-worker for each:", false);

		for (var number = 0; number < todos.Count; number++) {
			var made = WorkerFile.CreatePlanStep(workerPath!, parent, number + 1, todos[number].Text, goal, WorkerFile.PlanContext(instruction, goal, steps, number, []));
			todos[number].SplitTo = Path.GetFileName(made);
			Emit($"      {number + 1}. {todos[number].Text}  →  {Path.GetFileNameWithoutExtension(made)}", false);
		}

		command.Todos = todos;
		command.PlanGoal = goal;
		WorkerFile.SaveResult(workerPath!, -1, command);
		return todos;
	}

	// Runs the open sub-workers of the plan in order. Each is checked against the usage cap first;
	// it gets what the steps before it did (its Context); one that finishes is ticked in the TODO list.
	// A step that goes wrong (the AI stopped, or what came back wasn't an answer) doesn't stop the plan:
	// the steps after it still run, and when they are all tried FinishPlanAsync checks the result against
	// the goal, repairs what went wrong and does again what depends on it. What does stop the plan is what
	// needs you or a wait - answers, the usage cap, a Stop - and two steps failing in a row (the AI is
	// probably not answering); run this step again to carry on from the open ones.
	private async Task<(int ExitCode, string Summary)> RunPlanAsync(WorkerCommand command, string instruction, string goal, List<TodoItem> open, AiPermissions permissions, CancellationToken token) {
		var plan = command.Todos!.Where(todo => todo.SplitTo is not null).ToList();
		var steps = plan.Select(todo => todo.Text).ToList();
		var here = Path.GetDirectoryName(Path.GetFullPath(workerPath!))!;
		var summary = new StringBuilder();
		var problems = new List<(int Number, string Why)>();
		var failedInARow = 0;

		foreach (var todo in open) {
			token.ThrowIfCancellationRequested();
			var number = plan.IndexOf(todo) + 1;
			var path = Path.Combine(here, todo.SplitTo!);

			if (await UsageStopAsync(permissions, token) is { } why) {
				Emit($"    stopped before step {number}: {why} (the cap is {permissions.StopAtPercent}%) - the sub-workers left aren't run; run this step again to carry on", true);
				summary.AppendLine($"Stopped before step {number}: the Claude usage is at the cap.");
				return (UsageStoppedExitCode, summary.ToString());
			}

			PlanContextFor(path, instruction, goal, plan, number - 1, here);
			Emit($"  ▶ step {number} of {plan.Count}: {todo.Text}", false);

			var (exitCode, _) = await RunWorkersAsync("", null, token, only: [path]);

			if (exitCode == 0) {
				failedInARow = 0;
				todo.Done = true;
				WorkerFile.SaveResult(workerPath!, -1, command);
				summary.AppendLine($"Step {number} done: {todo.Text}");
				continue;
			}

			summary.AppendLine($"Step {number} didn't finish (exit code {exitCode}): {todo.Text}");

			if (exitCode == UsageStoppedExitCode) {
				return (exitCode, summary.ToString());
			}

			// Waiting on your answers, or stopped by you: the plan waits there, as it always did.
			if (exitCode is NeedsAnswersExitCode or StoppedExitCode) {
				Emit(exitCode == NeedsAnswersExitCode
					? $"    stopped: step {number} is waiting on your answers - answer in its worker ({Path.GetFileNameWithoutExtension(path)}), then run this step again to carry on"
					: $"    stopped: step {number} was stopped - run this step again to carry on from there", true);

				return (exitCode, summary.ToString());
			}

			// Gone wrong: noted, and the plan goes on - the check at the end repairs it, and what came
			// after it is done again if it depended on it.
			problems.Add((number, WhyStepFailed(path, exitCode)));
			failedInARow++;
			Emit($"    step {number} didn't finish (exit code {exitCode}): {problems[^1].Why}", true);

			if (failedInARow >= MaxFailuresInARow) {
				Emit($"    stopped: {failedInARow} steps in a row didn't finish - the AI is probably not answering. Fix that, then run this step again to carry on from the open ones", true);
				return (exitCode, summary.ToString());
			}

			Emit($"    going on with the next steps; the check at the end repairs step {number}", false);
		}

		return await FinishPlanAsync(command, instruction, goal, plan, problems, permissions, summary, token);
	}

	// Most steps of a plan that may fail one after another before it stops.
	private const int MaxFailuresInARow = 2;

	// Why a plan's step didn't finish, in a line or two: the "AI stopped" line of its last output, else its end.
	private static string WhyStepFailed(string path, int exitCode) {
		try {
			return WhyFailed(WorkerFile.Load(path).Commands.LastOrDefault(step => step.IsAi)?.LastOutput, exitCode);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Unknown: the exit code says it.
		}

		return $"exit code {exitCode}";
	}

	// Why an AI step didn't finish, from what it printed: its "AI stopped" line, else its last two lines.
	internal static string WhyFailed(string? output, int exitCode) {
		var lines = (output ?? "").ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
		var why = lines.LastOrDefault(line => line.StartsWith("AI stopped:", StringComparison.Ordinal))
			?? string.Join(" / ", lines.TakeLast(2));

		return why.Length == 0 ? $"exit code {exitCode}" : why.Length <= 300 ? why : why[..300] + "…";
	}

	// All the steps are tried: one more worker checks the result against the goal, repairs what is
	// missing or wrong - the steps that didn't finish first - and says which steps have to be done
	// again because of it (a "REDO: 3, 5" line); those run again, once. So a step that went wrong costs
	// a repair at the end instead of stopping the plan, and what depends on it is redone after it
	// exists. The steps it repaired are ticked. 0 when all went well, else the code of what didn't.
	private async Task<(int ExitCode, string Summary)> FinishPlanAsync(WorkerCommand command, string instruction, string goal, List<TodoItem> plan, List<(int Number, string Why)> problems, AiPermissions permissions, StringBuilder summary, CancellationToken token) {
		var here = Path.GetDirectoryName(Path.GetFullPath(workerPath!))!;

		if (await UsageStopAsync(permissions, token) is { } why) {
			Emit($"    stopped before the check: {why} (the cap is {permissions.StopAtPercent}%) - run this step again to check the result and repair it", true);
			summary.AppendLine("Stopped before the check: the Claude usage is at the cap.");
			return (UsageStoppedExitCode, summary.ToString());
		}

		string checkPath;

		try {
			checkPath = WorkerFile.CreatePlanCheck(workerPath!, WorkerFile.Load(workerPath!), PlanCheckInstruction(instruction, goal, plan, problems, here), goal);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			Emit($"    couldn't make the worker that checks the result: {exception.Message}", true);
			summary.AppendLine("The check couldn't be made.");
			return (problems.Count > 0 ? 1 : 0, summary.ToString());
		}

		Emit($"  ▶ check and repair: the result against the goal{(problems.Count == 0 ? "" : $" - {problems.Count} step{(problems.Count == 1 ? "" : "s")} to repair first")}", false);
		var (checkExit, _) = await RunWorkersAsync("", null, token, only: [checkPath]);

		if (checkExit != 0) {
			summary.AppendLine($"The check and repair didn't finish (exit code {checkExit}).");

			if (checkExit != UsageStoppedExitCode) {
				Emit(checkExit == NeedsAnswersExitCode
					? $"    stopped: the check is waiting on your answers - answer in its worker ({Path.GetFileNameWithoutExtension(checkPath)}), then run it again"
					: $"    stopped: the check didn't finish (exit code {checkExit}) - the steps that didn't finish stay open: run this step again to try them and the check again", true);
			}

			return (checkExit, summary.ToString());
		}

		string reply = "";

		try {
			reply = WorkerFile.Load(checkPath).Commands.LastOrDefault(step => step.IsAi)?.LastOutput ?? "";
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Its reply isn't known: the steps it was to redo are then worked out below.
		}

		// What the check did counts: the steps that hadn't finished were its job, and are ticked.
		foreach (var (number, _) in problems) {
			plan[number - 1].Done = true;
		}

		WorkerFile.SaveResult(workerPath!, -1, command);
		summary.AppendLine(problems.Count == 0
			? "Checked against the goal."
			: $"Checked against the goal; repaired step{(problems.Count == 1 ? "" : "s")} {string.Join(", ", problems.Select(problem => problem.Number))}.");

		var redo = TakeRedo(reply, plan.Count);

		if (redo is null) {
			// It didn't say: after a repaired step, everything that came after the first one is suspect.
			redo = problems.Count == 0
				? []
				: Enumerable.Range(problems.Min(problem => problem.Number) + 1, plan.Count - problems.Min(problem => problem.Number)).Where(number => problems.All(problem => problem.Number != number)).ToList();

			Emit($"    the check didn't say which steps to do again{(redo.Count == 0 ? "" : $" - doing the ones after step {problems.Min(problem => problem.Number)} again")}", false);
		}

		if (redo.Count == 0) {
			Emit("    nothing has to be done again - the plan is done", false);
			summary.AppendLine("Nothing had to be done again. The plan is done.");
			return (0, summary.ToString());
		}

		Emit($"    done again because of the repair: step{(redo.Count == 1 ? "" : "s")} {string.Join(", ", redo)}", false);
		summary.AppendLine($"Done again after the repair: step{(redo.Count == 1 ? "" : "s")} {string.Join(", ", redo)}.");

		var note = reply.Length <= MaxRedoNote ? reply : reply[..MaxRedoNote] + " …";
		var last = 0;

		foreach (var number in redo) {
			token.ThrowIfCancellationRequested();

			if (await UsageStopAsync(permissions, token) is { } stopped) {
				Emit($"    stopped before step {number} is done again: {stopped} (the cap is {permissions.StopAtPercent}%) - the steps left aren't run; run this step again to carry on", true);
				summary.AppendLine($"Stopped before step {number} was done again: the Claude usage is at the cap.");
				plan[number - 1].Done = false;
				WorkerFile.SaveResult(workerPath!, -1, command);
				return (UsageStoppedExitCode, summary.ToString());
			}

			var todo = plan[number - 1];
			var path = Path.Combine(here, todo.SplitTo ?? "");

			if (!File.Exists(path)) {
				Emit($"    step {number} can't be done again: its worker isn't in this folder any more", true);
				summary.AppendLine($"Step {number} couldn't be done again: its worker is gone.");
				last = 1;
				continue;
			}

			PlanContextFor(path, instruction, goal, plan, number - 1, here, note);
			Emit($"  ↻ step {number} again: {todo.Text}", false);
			var (code, _) = await RunWorkersAsync("", null, token, only: [path]);

			if (code == 0) {
				summary.AppendLine($"Step {number} done again.");
				continue;
			}

			// Not finished the second time: open again, so a run again carries on with it.
			todo.Done = false;
			WorkerFile.SaveResult(workerPath!, -1, command);
			summary.AppendLine($"Step {number} didn't finish when done again (exit code {code}).");
			last = code;

			if (code is UsageStoppedExitCode or NeedsAnswersExitCode or StoppedExitCode) {
				Emit(code == UsageStoppedExitCode
					? "    stopped: the Claude usage is at the cap - run this step again to carry on"
					: $"    stopped: step {number} {(code == NeedsAnswersExitCode ? "is waiting on your answers" : "was stopped")} - run this step again to carry on", true);

				return (code, summary.ToString());
			}

			Emit($"    step {number} didn't finish when done again (exit code {code}) - it stays open", true);
		}

		if (last == 0) {
			Emit($"    the plan is done: {plan.Count} sub-worker{(plan.Count == 1 ? "" : "s")} finished, checked against the goal", false);
			summary.AppendLine("The plan is done.");
		}

		return (last, summary.ToString());
	}

	// How much of the check's reply a step done again is shown.
	private const int MaxRedoNote = 2500;

	// The steps named on the "REDO: 3, 5" line of the check's reply: their numbers (1 to count, in order) -
	// empty for "REDO: none" - or null when the reply has no such line. The last such line counts.
	internal static List<int>? TakeRedo(string reply, int count) {
		var matches = System.Text.RegularExpressions.Regex.Matches(reply, @"^[ \t>*_`#-]*REDO[ \t]*:[ \t]*(?<list>.*)$",
			System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

		if (matches.Count == 0) {
			return null;
		}

		return System.Text.RegularExpressions.Regex.Matches(matches[^1].Groups["list"].Value, @"\d+")
			.Select(number => int.TryParse(number.Value, out var value) ? value : 0)
			.Where(value => value >= 1 && value <= count)
			.Distinct()
			.Order()
			.ToList();
	}

	// A step's saved output without the lines the runner wrote about itself ("sent to the Claude app's
	// window ...", the tokens and cost line): what is left is what the AI said, and the notes about it.
	private static string? WithoutRunnerLines(string? output) {
		if (output is null) {
			return null;
		}

		var kept = output.ReplaceLineEndings("\n").Split('\n').Where(line => {
			var shown = line.Trim();
			return !shown.StartsWith("sent to the Claude app's window", StringComparison.Ordinal)
				&& !(shown.Contains(" tokens in, ", StringComparison.Ordinal) && shown.Contains(" out", StringComparison.Ordinal));
		});

		return string.Join("\n", kept).Trim();
	}

	// What the check-and-repair worker is asked: the task and the goal, how each step went, what they
	// reported, and what to do - look at what is really there, repair it, and name the steps to redo.
	private static string PlanCheckInstruction(string instruction, string goal, IReadOnlyList<TodoItem> plan, IReadOnlyList<(int Number, string Why)> problems, string here) {
		var text = new StringBuilder("Check what the plan's steps made against the goal, and repair what is missing or wrong.\n\nThe whole task:\n")
			.AppendLine(instruction.Trim())
			.AppendLine().AppendLine("The goal - what success looks like:").AppendLine(goal.Trim())
			.AppendLine().AppendLine("The plan, and how each step went:");

		for (var number = 1; number <= plan.Count; number++) {
			var problem = problems.FirstOrDefault(item => item.Number == number);

			text.AppendLine($"{number}. {plan[number - 1].Text} - {(problem.Why is { } failed ? $"DID NOT FINISH: {failed}" : plan[number - 1].Done ? "finished" : "not run")}");
		}

		var used = 0;
		var reports = new StringBuilder();

		for (var number = 1; number <= plan.Count; number++) {
			if (plan[number - 1].SplitTo is not { } name || problems.Any(item => item.Number == number)) {
				continue;
			}

			string? report = null;

			try {
				report = WithoutRunnerLines(WorkerFile.Load(Path.Combine(here, name)).Commands.LastOrDefault(step => step.IsAi)?.LastOutput);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				// Not known: the step is checked by looking.
			}

			if (string.IsNullOrWhiteSpace(report)) {
				continue;
			}

			report = report.Length <= 700 ? report : report[..700] + " …";

			if (used + report.Length > 4500) {
				break;
			}

			used += report.Length;
			reports.AppendLine($"Step {number}:").AppendLine(report);
		}

		if (reports.Length > 0) {
			text.AppendLine().AppendLine("What the steps that finished said they did (their own words - check them, don't trust them):").Append(reports);
		}

		return text.AppendLine().AppendLine("What to do:")
			.AppendLine("1. Look at what is really there now - the files, the folders, the results. For each step, check that what it was meant to make exists and is right, and that all of it fits the goal.")
			.AppendLine("2. Repair what is missing or wrong yourself, now. That includes the work of any step that did not finish: do it. Make only what the plan and the goal ask for, and leave what is right as it is.")
			.AppendLine("3. Only ask the user what you cannot settle by looking.")
			.Append("4. Finish with a short wrap-up of what you checked and what you repaired. Then, on a line of its own just above any blocks, write REDO: and the numbers of the steps (from the plan above) whose work has to be done again because it was made before what you repaired existed, or because it is wrong - for example REDO: 3, 5. Name a step only if it really depends on what you repaired. If no step needs it, write REDO: none.")
			.ToString();
	}

	// Before a sub-worker runs: what the plan's earlier steps did, in its Context. rerun: what the check
	// said, when the step is being done again after a repair.
	private static void PlanContextFor(string path, string instruction, string goal, IReadOnlyList<TodoItem> plan, int index, string here, string? rerun = null) {
		var before = new List<(string Step, string? Result)>();

		for (var number = 0; number < index; number++) {
			string? result = null;

			try {
				if (plan[number].SplitTo is { } name && File.Exists(Path.Combine(here, name))) {
					result = WorkerFile.Load(Path.Combine(here, name)).Commands.LastOrDefault(step => step.IsAi)?.LastOutput;
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				// Its result isn't known: the plan still says it was done.
			}

			before.Add((plan[number].Text, result));
		}

		var context = WorkerFile.PlanContext(instruction, goal, plan.Select(todo => todo.Text).ToList(), index, before, rerun);
		WorkerFile.UpdateState(path, file => {
			if (file.Commands.LastOrDefault(step => step.IsAi) is { } step) {
				step.Context = context;
			}
		});
	}
	// --- an AI step of a worker that goes wrong ---------------------------------------------------------
	// The same idea as in a plan (RunPlanAsync, FinishPlanAsync), for a worker run on its own: an AI step that
	// didn't finish is noted and the commands after it still run; at the end a worker of its own looks at what
	// is really there, does what that step should have done, and names the AI steps to do again (a REDO: line),
	// which then run once more. Not for a command run on its own (▶, a reply), a plan's sub-workers or the
	// check itself: those stop at the failure as they always did, and what ran them is told.

	// A second pass over some of the commands (their numbers, from 1), and what the check said.
	private sealed record RunAgain(IReadOnlySet<int> Only, string Note);

	private bool RepairsAiSteps() {
		return TrackState && workerPath is not null && ask is not null && ParentOf(workerPath) is null;
	}

	// The AI step that ran last was a plan (a goal, and sub-workers allowed): it checks and repairs its own
	// steps (FinishPlanAsync), and stopped by its own rules when it stopped - the worker doesn't go on past it.
	private bool ranPlan;

	private static string LabelOf(WorkerCommand command) {
		return command.IsVariable ? "Var" : command.IsFolder ? "Folder" : command.IsAi ? "AI" : command.IsWorker ? "Worker" : command.IsCall ? "Call" : "Command";
	}

	private static string HowItWent(int exitCode) {
		return exitCode switch {
			0 => "finished",
			StoppedExitCode => "stopped",
			NeedsAnswersExitCode => "waiting on your answers",
			UsageStoppedExitCode => "stopped (Claude usage at the cap)",
			_ => $"failed (exit code {exitCode})"
		};
	}

	private static string Shorten(string text, int most) {
		return text.Length <= most ? text : text[..most] + " …";
	}

	private const int MaxStepInstruction = 3000;

	// The steps left open when the worker stops before its check: said, so they aren't forgotten.
	private void Unrepaired(IReadOnlyList<(int Number, string Why)> problems) {
		if (problems.Count > 0) {
			Emit($"    not repaired: command{(problems.Count == 1 ? "" : "s")} {string.Join(", ", problems.Select(problem => problem.Number))} didn't finish - run this worker again to try {(problems.Count == 1 ? "it" : "them")} and the check again", true);
		}
	}

	// What the worker's check is asked: which AI steps didn't finish (and what each was asked), how every
	// command went, what the AI steps that finished said they did, and what to do - look at what is really
	// there, repair it, and name the AI steps to do again.
	internal static string WorkerCheckInstruction(string workerName, IReadOnlyList<WorkerCommand> commands, IReadOnlyList<string?> how, IReadOnlyList<(int Number, string Why)> problems) {
		var text = new StringBuilder()
			.AppendLine($"Check what the AI steps of the worker \"{workerName}\" made, and repair what is missing or wrong.")
			.AppendLine()
			.AppendLine("The worker ran its commands in order. An AI step that did not finish doesn't stop it, so the commands after it ran anyway - without what that step should have made.")
			.AppendLine()
			.AppendLine(problems.Count == 1 ? "This AI step did not finish:" : "These AI steps did not finish:");

		foreach (var (number, why) in problems) {
			var command = commands[number - 1];
			text.AppendLine().AppendLine($"Step {number} - {why}").AppendLine("What it was asked:").AppendLine(Shorten(command.Render().Trim(), MaxStepInstruction));

			if (!string.IsNullOrWhiteSpace(command.Goal)) {
				text.AppendLine("The goal it was given:").AppendLine(command.Goal.Trim());
			}
		}

		text.AppendLine().AppendLine("All the commands, and how each went:");

		for (var number = 1; number <= commands.Count; number++) {
			var command = commands[number - 1];
			text.AppendLine($"{number}. {LabelOf(command)}> {Shorten(command.Render().Trim().ReplaceLineEndings(" "), 160)} - {how[number - 1] ?? "not run"}");
		}

		var used = 0;
		var reports = new StringBuilder();

		for (var number = 1; number <= commands.Count; number++) {
			if (!commands[number - 1].IsAi || how[number - 1] != "finished" || WithoutRunnerLines(commands[number - 1].LastOutput) is not { Length: > 0 } report) {
				continue;
			}

			report = Shorten(report, 700);

			if (used + report.Length > 4500) {
				break;
			}

			used += report.Length;
			reports.AppendLine($"Step {number}:").AppendLine(report);
		}

		if (reports.Length > 0) {
			text.AppendLine().AppendLine("What the AI steps that finished said they did (their own words - check them, don't trust them):").Append(reports);
		}

		return text.AppendLine().AppendLine("What to do:")
			.AppendLine("1. Look at what is really there now - the files, the folders, the results. Check that what each AI step was meant to make exists and is right.")
			.AppendLine("2. Repair what is missing or wrong yourself, now. That includes the work of every step that did not finish: do it. Make only what those steps asked for, and leave what is right as it is.")
			.AppendLine("3. Only ask the user what you cannot settle by looking.")
			.Append("4. Finish with a short wrap-up of what you checked and what you repaired. Then, on a line of its own just above any blocks, write REDO: and the numbers of the AI steps (from the list above) that have to be done again because they ran before what you repaired existed, or because what they made is wrong - for example REDO: 4, 6. Only AI steps can be done again; the other commands are not run again. Name a step only if it really depends on what you repaired. If none needs it, write REDO: none.")
			.ToString();
	}

	// All the commands are tried and an AI step didn't finish: a worker of its own ("<this worker> - check and
	// repair", made once and rewritten for every check) looks at what is really there, does what the steps that
	// didn't finish should have, and names the AI steps to do again; those run once more with what it said. The
	// steps it repaired are marked done. 0 when it all worked, else the code of what didn't.
	private async Task<int> RepairAsync(IReadOnlyList<WorkerCommand> commands, string?[] how, List<(int Number, string Why)> problems, int lastCode, CancellationToken token) {
		var first = commands[problems[0].Number - 1];
		var permissions = PermissionsFor(first);

		if (await UsageStopAsync(permissions, token) is { } why) {
			Emit($"    stopped before the check: {why} (the cap is {permissions.StopAtPercent}%) - run this worker again to check the result and repair it", true);
			Unrepaired(problems);
			return UsageStoppedExitCode;
		}

		var workerName = Path.GetFileNameWithoutExtension(workerPath!);
		var goals = string.Join(" ", problems.Select(problem => commands[problem.Number - 1].Goal).Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item!.Trim()));
		string checkPath;

		try {
			checkPath = WorkerFile.CreatePlanCheck(workerPath!, WorkerFile.Load(workerPath!),
				WorkerCheckInstruction(workerName, commands, how, problems),
				goals.Length > 0 ? goals : $"What each AI step of \"{workerName}\" was asked to make exists and is right, and what the steps made fits together.");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			Emit($"    couldn't make the worker that checks the result: {exception.Message}", true);
			Unrepaired(problems);
			return 1;
		}

		var checkName = Path.GetFileNameWithoutExtension(checkPath);
		Emit($"  ▶ check and repair: what the AI steps made - {problems.Count} step{(problems.Count == 1 ? "" : "s")} to repair first ({string.Join(", ", problems.Select(problem => problem.Number))})", false);
		int checkExit;

		// It looks where the step that failed did: that step's own project (a Folder part), else the worker's.
		if (first.FolderText is not null) {
			stepProject = ProjectOf(first).Project;
		}

		try {
			(checkExit, _) = await RunWorkersAsync("", null, token, only: [checkPath]);
		}
		catch (WorkerPausedException) {
			// It has questions for you: they wait in its own worker, and this one doesn't pause with it.
			exiting = false;
			pausedForYou = false;
			Emit($"    stopped: the check is waiting on your reply - answer in its worker ({checkName}); the AI steps that may have to be done again aren't run until you run this worker again", true);
			Unrepaired(problems);
			return NeedsAnswersExitCode;
		}
		finally {
			stepProject = null;
		}

		if (checkExit != 0) {
			if (checkExit != UsageStoppedExitCode) {
				Emit(checkExit == NeedsAnswersExitCode
					? $"    stopped: the check is waiting on your answers - answer in its worker ({checkName}), then run this worker again"
					: $"    stopped: the check didn't finish (exit code {checkExit}) - the AI steps that didn't finish stay as they are: run this worker again to try them and the check again", true);
			}

			Unrepaired(problems);
			return checkExit;
		}

		var reply = "";

		try {
			reply = WorkerFile.Load(checkPath).Commands.LastOrDefault(step => step.IsAi)?.LastOutput ?? "";
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Its reply isn't known: the steps to do again are then worked out below.
		}

		// What the check did counts: the steps that didn't finish were its job, and show as done.
		foreach (var (number, _) in problems) {
			var command = commands[number - 1];
			Record(command, number - 1, $"{command.LastOutput}\n(repaired afterwards by the worker \"{checkName}\")", 0);
			CommandFinished?.Invoke(number - 1);
			how[number - 1] = "repaired by the check";
		}

		var redo = TakeRedo(reply, commands.Count);

		if (redo is null) {
			// It didn't say: after a repaired step, the AI steps that ran after the first one are suspect.
			var from = problems.Min(problem => problem.Number);
			redo = Enumerable.Range(from + 1, commands.Count - from).Where(number => commands[number - 1].IsAi && how[number - 1] == "finished").ToList();
			Emit($"    the check didn't say which steps to do again{(redo.Count == 0 ? "" : $" - doing the AI steps after command {from} again")}", false);
		}

		// Only an AI step that ran this time, and wasn't given a pipe's output, can be done again.
		var notAgain = redo.Where(number => !commands[number - 1].IsAi || how[number - 1] is null || number > 1 && commands[number - 2].Next == WorkerNext.Pipe).ToList();
		redo = redo.Except(notAgain).ToList();

		if (notAgain.Count > 0) {
			Emit($"    not done again: command{(notAgain.Count == 1 ? "" : "s")} {string.Join(", ", notAgain)} - only AI steps that ran, and that weren't given a pipe's output, are done again; run {(notAgain.Count == 1 ? "it" : "them")} yourself if it depends on the repair", false);
		}

		if (redo.Count == 0) {
			Emit("    nothing has to be done again - the worker is done", false);
			return lastCode;
		}

		Emit($"    done again because of the repair: command{(redo.Count == 1 ? "" : "s")} {string.Join(", ", redo)}", false);
		var again = await RunCommandsAsync(commands, token, again: new RunAgain(redo.ToHashSet(), string.IsNullOrWhiteSpace(reply) ? "(it gave no wrap-up)" : Shorten(reply.Trim(), MaxRedoNote)));

		if (again == 0) {
			Emit($"    the worker is done: {redo.Count} AI step{(redo.Count == 1 ? "" : "s")} done again after the repair", false);
		}

		return again == 0 ? lastCode : again;
	}

	// One command line. capture: keep stdout for the next command instead
	// of showing it (errors are shown either way).
	public async Task<(int ExitCode, string? Output)> RunOneAsync(string text, string? input, bool capture, CancellationToken token) {
		var start = new ProcessStartInfo {
			UseShellExecute = false,
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true,
			WorkingDirectory = folder
		};

		if (OperatingSystem.IsWindows()) {
			// /s: everything after /c is the command line, outer quotes stripped.
			start.FileName = "cmd.exe";
			start.Arguments = $"/d /s /c \"{text}\"";
		} else {
			start.FileName = "/bin/sh";
			start.ArgumentList.Add("-c");
			start.ArgumentList.Add(text);
		}

		var captured = new StringBuilder();
		using var process = new Process { StartInfo = start, EnableRaisingEvents = true };

		process.OutputDataReceived += (_, e) => {
			if (e.Data is null) {
				return;
			}

			if (capture) {
				lock (captured) {
					captured.AppendLine(e.Data);
				}
			} else {
				Emit(e.Data, false);
			}
		};

		lastNotRecognized = false;

		process.ErrorDataReceived += (_, e) => {
			if (e.Data is not null) {
				if (e.Data.Contains(NotRecognizedWindows, StringComparison.OrdinalIgnoreCase) || e.Data.Contains(NotFoundUnix, StringComparison.OrdinalIgnoreCase)) {
					lastNotRecognized = true;
				}

				Emit(e.Data, true);
			}
		};

		process.Start();
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();

		using var stop = token.Register(() => {
			try {
				process.Kill(entireProcessTree: true);
			}
			catch (InvalidOperationException) {
				// Already finished.
			}
		});

		try {
			if (input is not null) {
				await process.StandardInput.WriteAsync(input);
			}

			process.StandardInput.Close();
		}
		catch (IOException) {
			// The command didn't read its input (and has exited) - fine.
		}

		await process.WaitForExitAsync(CancellationToken.None);
		token.ThrowIfCancellationRequested();

		lock (captured) {
			return (process.ExitCode, capture ? captured.ToString() : null);
		}
	}
}
