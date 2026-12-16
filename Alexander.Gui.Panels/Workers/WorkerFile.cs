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

	// The users this worker is shown to on the web app: the ids of the Users panel's users (a relay token's id - never the token). Everyone
	// listed sees it and its sub-workers (Parent, any depth); a project that lists the worker shares it with its own users as well. Written
	// only when there are some (null = none), before the commands, so files stay as they were and ReadSummary still stops at "commands".
	public List<string>? Users { get; set; }

	public void SetUsers(IEnumerable<string> ids) {
		var kept = ids.Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(50).ToList();
		Users = kept.Count == 0 ? null : kept;
	}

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

	// The questions an AI step asked, as steps of this worker: a Question step for each (with its answer, when it has
	// one, as what the box starts with), above the step that asked - so the next run asks them first and the AI step is
	// told the answers. Not when the worker already has a question step with that text. A step that pipes into the AI
	// step stays joined to it (the new steps go below the AI step instead; above the worker's first step when it pipes
	// on as well). A paused run's place (ResumeAt) moves with the steps. Returns how many were added.
	public int AddQuestionSteps(WorkerCommand asker, IEnumerable<AiQuestion> questions) {
		var at = Commands.IndexOf(asker);

		if (at < 0) {
			return 0;
		}

		var added = new List<WorkerCommand>();

		foreach (var question in questions) {
			var text = question.Text.Trim();

			if (text.Length == 0 || Commands.Concat(added).Any(step => step.IsQuestion && string.Equals(step.QuestionText, text, StringComparison.OrdinalIgnoreCase))) {
				continue;
			}

			added.Add(new WorkerCommand {
				Blocks = [new CommandBlock { Kind = BlockKinds.Question, Text = text }],
				Questions = question.IsAnswered ? [new AiQuestion { Text = text, Answer = question.Answer!.Trim() }] : null
			});
		}

		if (added.Count == 0) {
			return 0;
		}

		var place = at == 0 || Commands[at - 1].Next != WorkerNext.Pipe ? at
			: asker.Next != WorkerNext.Pipe ? at + 1
			: 0;

		Commands.InsertRange(place, added);

		if (ResumeAt is { } resume && resume >= place) {
			ResumeAt = resume + added.Count;
		}

		return added.Count;
	}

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
		try {
			RenameLinks(oldPath, newPath);
		}
		finally {
			// What else points at the file by its path (a project's Workers) follows it too.
			Renamed?.Invoke(oldPath, newPath);
		}
	}

	// A worker file was renamed (old path, new path), on the UI thread.
	public static event Action<string, string>? Renamed;

	private static void RenameLinks(string oldPath, string newPath) {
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
