using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.Gui.Panels.Workers;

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
public sealed partial class WorkerRunner(
	string folder,
	Action<string, bool> line,
	Func<string, string?, CancellationToken, Task<AiAnswer>>? ask = null,
	string? workerPath = null) {
	// --- watched from outside (the phone: Alexander.Gui.Panels.Phone) -------------------------------------------------

	// The whole runs going now - a worker's own, not the workers a Worker step runs inside it; a run of one step (▶, a
	// reply) counts too - by full path. The phone lists them, reads their output and stops them.
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, WorkerRunner> ActiveRuns = new(StringComparer.OrdinalIgnoreCase);

	// Off: this run's AI steps never go into the Claude app's window (a run from the phone, while a game is running).
	// Shared with the nested workers it runs.
	public bool AllowClaudeApp { get; init; } = true;

	// Paths of the workers running above this one (for loops); set for nested runs.
	private IReadOnlySet<string> chain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	// The run's variables (name=value commands), one set for the whole run:
	// nested workers share it, so what any of them sets every later step
	// sees - and every AI step gets them as context.
	public Dictionary<string, string> Variables { get; init; } = new(StringComparer.OrdinalIgnoreCase);

	// The answers question steps got in this run, by question (ignoring case): one set for the whole run, shared with
	// nested workers, like Variables. AI steps are told the ones they didn't ask themselves (QuestionStepsText).
	public Dictionary<string, AiQuestion> RunAnswers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

	// The questions AI steps asked in this run, and which step asked each: the Worker window turns them into question
	// steps of the worker when the run is over (WorkerFile.AddQuestionSteps). Only this runner's own steps - a nested
	// worker is another file. The answers are the AI steps' own AiQuestion objects, so they are the latest ones.
	public List<(WorkerCommand Step, AiQuestion Question)> AskedByAi { get; } = [];

	// The steps of the run going now (what RunCommandsAsync was given): an answer to a question step is also written
	// into the matching question an AI step of the same run asked earlier, so it isn't told two answers.
	private IReadOnlyList<WorkerCommand> runSteps = [];

	private readonly object captureGate = new();

	// Everything this run printed, for its entry in the worker's log.
	private readonly StringBuilder runLines = new();

	// Off for a run of one command (▶ on a card): it neither pauses nor
	// changes the worker's saved state.
	public bool TrackState { get; init; } = true;

	private static readonly JsonSerializerOptions StepJson = new(JsonSerializerDefaults.Web);

	private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) {
		".git", ".vs", ".idea", "bin", "obj", "node_modules", "packages", "Library", "Temp", "Logs", "UserSettings", "Build", "Builds", "__pycache__"
	};

	private const int MaxNesting = 8;
	private const string NotRecognizedWindows = "is not recognized as an internal or external command";
	private const string NotFoundUnix = "command not found";

	// The exit code a command stopped with Stop command gets (as Ctrl+C would).
	public const int StoppedExitCode = 130;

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

	private static string KindOf(int exitCode) => exitCode switch {
		0 => "done",
		NeedsAnswersExitCode => "needs-answers",
		UsageStoppedExitCode => "usage-stopped",
		StoppedExitCode => "stopped",
		_ => "failed"
	};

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

	// A question step (a Question part) asks you: the step, its question (variables put in) and your last answer
	// to it (what the box starts with, null when there is none). Shared with nested workers. Null: nobody to ask
	// (the phone's runs) - the step then uses its last answer, or stops with NeedsAnswersExitCode.
	public Func<WorkerCommand, string, string?, CancellationToken, Task<QuestionReply>>? AskQuestion { get; init; }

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
		runSteps = commands;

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
			var questionStep = command.IsQuestion;

			// A step done again is checked against the usage cap first, as a plan's steps are.
			if (again is not null && aiStep && await UsageStopAsync(PermissionsFor(command), token) is { } capped) {
				Emit($"    stopped before command {index + 1} is done again: {capped} - run this worker again to carry on", true);
				return UsageStoppedExitCode;
			}

			var label = aiStep ? "AI" : workerStep ? "Worker" : callStep ? "Call" : questionStep ? "Question" : "";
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
					: questionStep ? await RunQuestionAsync(command, text, capture: pipe, step.Token)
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
			if (!aiStep && !workerStep && !questionStep && exitCode != 0 && lastNotRecognized && text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3) {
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
				AskQuestion = AskQuestion,
				RunAnswers = RunAnswers,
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
}
