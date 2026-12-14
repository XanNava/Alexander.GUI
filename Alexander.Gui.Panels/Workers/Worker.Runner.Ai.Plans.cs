using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.Gui.Panels.Workers;

public sealed partial class WorkerRunner
{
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

		prompt.Append(QuestionStepsText(command));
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
		return command.IsVariable ? "Var" : command.IsFolder ? "Folder" : command.IsAi ? "AI" : command.IsWorker ? "Worker" : command.IsCall ? "Call" : command.IsQuestion ? "Question" : "Command";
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
