using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

using Alexander.Gui.Panels.Workers;

namespace Alexander.Gui.Panels.Phone;

// What a phone-started run may and may not do (phone\run.json, edited on the PC; every field optional):
//   usageCapPercent  a run isn't started once the Claude usage or the AI budget is at this share (default 80)
//   claudeApp        "whenIdle" (default): AI steps may go into the Claude app's window unless a game is running;
//                    "off": never (they use the API, which costs); "on": as the PC's own runs do
//   games            process names (no .exe) that count as "a game is running"
internal sealed class PhoneRunSettings {
	public int UsageCapPercent { get; init; } = 80;
	public string ClaudeApp { get; init; } = "whenIdle";
	public List<string> Games { get; init; } = ["nightreign", "eldenring"];

	public static PhoneRunSettings Load(string folder) {
		try {
			var file = Path.Combine(folder, "run.json");

			if (!File.Exists(file) || JsonNode.Parse(File.ReadAllText(file)) is not JsonObject saved) {
				return new PhoneRunSettings();
			}

			var defaults = new PhoneRunSettings();
			var mode = PhoneJson.Str(saved, "claudeApp")?.ToLowerInvariant();

			return new PhoneRunSettings {
				UsageCapPercent = Math.Clamp(PhoneJson.Int(saved, "usageCapPercent") ?? defaults.UsageCapPercent, 1, 100),
				ClaudeApp = mode is "off" or "on" or "whenidle" ? (mode == "whenidle" ? "whenIdle" : mode) : defaults.ClaudeApp,
				Games = saved["games"] is JsonArray games ? games.OfType<JsonValue>().Select(game => game.TryGetValue<string>(out var name) ? name : "").Where(name => name.Length > 0).ToList() : defaults.Games
			};
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return new PhoneRunSettings();
		}
	}

	public bool GameRunning() {
		foreach (var name in Games) {
			try {
				var found = Process.GetProcessesByName(name);
				var any = found.Length > 0;

				foreach (var process in found) {
					process.Dispose();
				}

				if (any) {
					return true;
				}
			}
			catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
				// Can't tell: not counted.
			}
		}

		return false;
	}
}

// Starting, stopping and answering from the phone. The safety rules live here, in one place:
//   * a run starts only when the worker isn't running anywhere (the PC's Worker window included) and no other phone-started
//     run is going - one at a time
//   * the usage cap (phone\run.json, 80% by default) is checked first - the Claude app's own usage and the AI budget
//   * a worker that may change files outside its AI folders, or runs every other worker, only starts when the request
//     names it ("confirm": its name) - the phone shows the reasons and asks you to type it
//   * the Claude app's window is used by a phone-started run's AI steps only as run.json says (not while a game runs)
//   * nothing is asked of you on the PC: a question the AI asks is left on the step (the run ends "waiting on your
//     answers") and answered from the phone, or later at the PC
internal sealed class PhoneRuns(PhoneContext context) {
	private sealed record Ended(string Id, string Name, string Kind, int? Exit, DateTimeOffset At, string Tail);

	private readonly object gate = new();
	private readonly HashSet<string> mine = new(StringComparer.OrdinalIgnoreCase);
	private readonly List<Ended> recent = [];
	private bool starting;

	// Whether a worker is running now - from the PC's Worker window or a phone run (WorkerRunner's registry), or marked so in its file.
	public bool IsRunning(string path) {
		var full = Path.GetFullPath(path);

		if (WorkerRunner.ActiveNow.Any(runner => runner.WorkerPath is { } running && string.Equals(Path.GetFullPath(running), full, StringComparison.OrdinalIgnoreCase))) {
			return true;
		}

		return context.Projects.Load(path)?.RunIsGoing == true;
	}

	// A phone-started run of this worker is going (PhoneNotify asks, to say "finished" for those).
	public bool IsMine(string path) {
		lock (gate) {
			return mine.Contains(Path.GetFullPath(path));
		}
	}

	// Why a worker needs its name typed before it runs: what it may do beyond the ordinary.
	public static List<string> Risks(WorkerFile file) {
		var risks = new List<string>();
		var permissions = file.EffectivePermissions;

		if (permissions.IsAll) {
			risks.Add("Unsafe: its AI steps may change, move and delete files that already exist");
		}
		else if (permissions.AnyExternal) {
			risks.Add("its AI steps may change files outside their own folders (" + permissions.Names() + ")");
		}

		if (file.Commands.Any(command => command.Permissions is { AnyExternal: true } own && !own.IsAll && !permissions.AnyExternal)) {
			risks.Add("one of its steps may change files outside its own folders");
		}

		if (file.Commands.Any(command => command.IsWorker && (command.Render().Trim() is "*" || command.Render().Trim().Equals("all", StringComparison.OrdinalIgnoreCase)))) {
			risks.Add("it runs every other worker in its folder");
		}

		return risks;
	}

	// --- start -----------------------------------------------------------------------

	// mode: "run" (from the top, or on from where it paused), "resume", "continue" (one step again with your answers).
	public async Task<(int, string)> StartAsync(string id, string mode, JsonObject? body, string who, CancellationToken token) {
		if (body is null) {
			return (400, PhoneJson.Error("that wasn't understood"));
		}

		if (await context.Projects.ResolveAsync(id, token).ConfigureAwait(false) is not { } worker) {
			return (404, PhoneJson.Error("no such worker"));
		}

		if (mode is not ("run" or "resume" or "continue")) {
			return (400, PhoneJson.Error("mode is run, resume or continue"));
		}

		var name = Path.GetFileNameWithoutExtension(worker.Path);
		var folder = Path.GetDirectoryName(worker.Path)!;
		var reply = mode == "continue";

		lock (gate) {
			if (starting || mine.Count > 0) {
				return (409, PhoneJson.Error("another run started from the phone is still going - wait for it or stop it"));
			}

			starting = true;
		}

		try {
			WorkerFile file;

			try {
				file = WorkerFile.Load(worker.Path);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				return (409, PhoneJson.Error("that worker can't be read right now"));
			}

			if (file.Disabled && !reply) {
				return (409, PhoneJson.Error("it's turned off (the eye): turn it on first"));
			}

			if (IsRunning(worker.Path)) {
				return (409, PhoneJson.Error("it's already running"));
			}

			// What to run: the whole worker (from the top, or resumed), or one step with the reply.
			var commands = file.Commands.ToList();
			var firstIndex = 0;
			var resume = mode == "resume" || mode == "run" && file.IsPaused;
			var title = $"{(resume ? "Resume" : "Run")} {name} (phone)";

			if (mode == "resume" && !file.IsPaused) {
				return (409, PhoneJson.Error("it isn't paused"));
			}

			if (reply) {
				var index = PhoneJson.Int(body, "command") ?? -1;

				if (index < 0 || index >= file.Commands.Count || !file.Commands[index].IsAi) {
					return (400, PhoneJson.Error("command is the number of an AI step"));
				}

				var step = file.Commands[index];
				var answeredAny = step.Questions?.Any(question => question.IsAnswered) == true;

				if (string.IsNullOrWhiteSpace(step.PendingReply) && !answeredAny) {
					return (400, PhoneJson.Error("answer a question or type a reply first"));
				}

				// Only answers: say so, so the AI reads them as the reply (as the Worker window does).
				if (string.IsNullOrWhiteSpace(step.PendingReply)) {
					WorkerFile.UpdateState(worker.Path, saved => {
						if (index < saved.Commands.Count) {
							saved.Commands[index].PendingReply = "I've answered your questions.";
						}
					});
				}

				file = WorkerFile.Load(worker.Path);
				commands = file.Commands.ToList();

				if (file.IsPaused && file.ResumeAt == index) {
					resume = true;
					title = $"Resume {name} with your reply (phone)";
				}
				else {
					commands = [file.Commands[index]];
					firstIndex = index;
					resume = false;
					title = $"Reply: {name}, command {index + 1} (phone)";
				}
			}

			// Beyond the ordinary: the request has to name the worker.
			var risks = Risks(file);

			if (risks.Count > 0 && !string.Equals(PhoneJson.Str(body, "confirm")?.Trim(), name, StringComparison.OrdinalIgnoreCase)) {
				return PhoneJson.Reply(428, new JsonObject {
					["error"] = "type the worker's name to run it",
					["confirm"] = name,
					["reasons"] = new JsonArray(risks.Select(risk => (JsonNode)JsonValue.Create(risk)!).ToArray())
				});
			}

			// The Claude app's window and the usage cap.
			var settings = PhoneRunSettings.Load(context.Folder);
			var window = settings.ClaudeApp == "on" || settings.ClaudeApp == "whenIdle" && !settings.GameRunning();

			if (file.Commands.Any(command => command.IsAi || command.IsWorker) && !await ShellReadyAsync(token).ConfigureAwait(false)) {
				return (409, PhoneJson.Error("open a command window on the PC first: AI steps go through its Shell"));
			}

			if (file.Commands.Any(command => command.IsAi || command.IsWorker)
				&& await WorkerUsage.WhyStopAsync(settings.UsageCapPercent, context.Call, token, refreshApp: window).ConfigureAwait(false) is { } why) {

				return PhoneJson.Reply(409, new JsonObject { ["error"] = "stopped by the usage cap: " + why, ["audit"] = $"refused (usage cap) {name}" });
			}

			var runner = new WorkerRunner(
				folder,
				(_, _) => { },
				(prompt, input, ask) => context.AskAsync(prompt, input, folder, ask),
				workerPath: worker.Path) {
				TrackState = firstIndex == 0 && commands.Count == file.Commands.Count,
				FirstIndex = firstIndex,
				IgnoreDisabled = reply,
				RunTitle = title,
				AllowClaudeApp = window,

				// Nothing is asked at the PC: a question the AI asks stays on its step, for the phone (or the PC) to answer later.
				AskUser = (_, _) => Task.FromResult(false),
				Call = (callName, payload, cancel) => context.Call(callName, payload, cancel),
				UsageStop = (percent, cancel) => WorkerUsage.WhyStopAsync(percent, context.Call, cancel, refreshApp: window)
			};

			foreach (var (variable, value) in file.Commands.SelectMany(command => command.VariableBlocks)) {
				runner.Variables[variable] = value;
			}

			runner.UseProjectOf(file.Commands);

			var key = Path.GetFullPath(worker.Path);

			lock (gate) {
				mine.Add(key);
			}

			_ = Task.Run(() => RunAsync(runner, commands, resume, worker, name, title, folder, who));

			return PhoneJson.Reply(202, new JsonObject { ["run"] = worker.Id, ["state"] = "running", ["audit"] = $"{(reply ? "continue" : resume ? "resume" : "run")} {name}" });
		}
		finally {
			lock (gate) {
				starting = false;
			}
		}
	}

	// AI steps can only go through a command window's Shell: without one the run would fail at its first AI step.
	private async Task<bool> ShellReadyAsync(CancellationToken token) {
		try {
			await context.Call("ai.budget", null, token).ConfigureAwait(false);
			return true;
		}
		catch (Exception exception) when (exception is InvalidOperationException or TimeoutException) {
			return false;
		}
	}

	private async Task RunAsync(WorkerRunner runner, List<WorkerCommand> commands, bool resume, PhoneWorker worker, string name, string title, string folder, string who) {
		using var source = new CancellationTokenSource();
		var started = DateTimeOffset.Now;
		var kind = "stopped";
		int? exit = null;

		try {
			exit = await runner.RunAsync(commands, source.Token, resume).ConfigureAwait(false);
			kind = exit switch { 0 => "done", WorkerRunner.NeedsAnswersExitCode => "needs-answers", WorkerRunner.UsageStoppedExitCode => "usage-stopped", WorkerRunner.StoppedExitCode => "stopped", _ => "failed" };
		}
		catch (WorkerPausedException) {
			kind = "needs-reply";
		}
		catch (OperationCanceledException) {
			kind = runner.Exited ? "paused" : "stopped";
		}
		catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException) {
			kind = "failed";
		}
		finally {
			var tail = runner.OutputTail(8000);

			lock (gate) {
				mine.Remove(Path.GetFullPath(worker.Path));
				recent.Insert(0, new Ended(worker.Id, name, kind, exit, DateTimeOffset.Now, tail));

				if (recent.Count > 10) {
					recent.RemoveRange(10, recent.Count - 10);
				}
			}
		}

		// The run's output as its own group in the active command window's terminal, as the Worker window does for its runs.
		var full = runner.OutputTail(200_000);

		if (full.Trim().Length > 0) {
			var heading = $"{TerminalGroups.WorkerPrefix}{title} · {kind} · {DateTimeOffset.Now - started:h\\:mm\\:ss}";
			var payload = new JsonObject { ["heading"] = heading, ["text"] = full.TrimEnd(), ["folder"] = folder };

			try {
				await context.Call("terminal.group", payload.ToJsonString(), CancellationToken.None).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException or TimeoutException) {
				// No command window, or a Core without terminal.group: the run's log has it.
			}
		}
	}

	// --- the runs --------------------------------------------------------------------

	public async Task<(int, string)> ListJsonAsync(CancellationToken token) {
		var runs = new JsonArray();

		foreach (var runner in WorkerRunner.ActiveNow) {
			if (runner.WorkerPath is not { } path || await context.Projects.FindByPathAsync(path, token).ConfigureAwait(false) is not { } worker) {
				continue;
			}

			runs.Add(new JsonObject {
				["id"] = worker.Id,
				["name"] = Path.GetFileNameWithoutExtension(path),
				["state"] = "running",
				["since"] = PhoneJson.Time(runner.StartedAt),
				["phone"] = IsMine(path)
			});
		}

		var done = new JsonArray();

		lock (gate) {
			foreach (var ended in recent) {
				done.Add(new JsonObject { ["id"] = ended.Id, ["name"] = ended.Name, ["state"] = ended.Kind, ["exit"] = ended.Exit, ["ended"] = PhoneJson.Time(ended.At) });
			}
		}

		return PhoneJson.Reply(200, new JsonObject { ["running"] = runs, ["recent"] = done });
	}

	public async Task<(int, string)> StateJsonAsync(string id, CancellationToken token) {
		if (await context.Projects.ResolveAsync(id, token).ConfigureAwait(false) is not { } worker) {
			return (404, PhoneJson.Error("no such worker"));
		}

		var full = Path.GetFullPath(worker.Path);

		if (WorkerRunner.ActiveNow.FirstOrDefault(runner => runner.WorkerPath is { } path && string.Equals(Path.GetFullPath(path), full, StringComparison.OrdinalIgnoreCase)) is { } active) {
			return PhoneJson.Reply(200, new JsonObject { ["state"] = "running", ["since"] = PhoneJson.Time(active.StartedAt), ["phone"] = IsMine(full), ["tail"] = active.OutputTail(8000) });
		}

		lock (gate) {
			if (recent.FirstOrDefault(ended => ended.Id == id) is { } ended) {
				return PhoneJson.Reply(200, new JsonObject { ["state"] = ended.Kind, ["exit"] = ended.Exit, ["ended"] = PhoneJson.Time(ended.At), ["tail"] = ended.Tail });
			}
		}

		return (404, PhoneJson.Error("it isn't running"));
	}

	public async Task<(int, string)> StopAsync(string id, CancellationToken token) {
		if (await context.Projects.ResolveAsync(id, token).ConfigureAwait(false) is not { } worker) {
			return (404, PhoneJson.Error("no such worker"));
		}

		var full = Path.GetFullPath(worker.Path);
		var name = Path.GetFileNameWithoutExtension(worker.Path);

		// The runner's own Stop - a PC run's as much as a phone run's: it is the same as pressing Stop there.
		if (WorkerRunner.ActiveNow.FirstOrDefault(runner => runner.WorkerPath is { } path && string.Equals(Path.GetFullPath(path), full, StringComparison.OrdinalIgnoreCase)) is { } active && active.StopWorker(full)) {
			return PhoneJson.Reply(200, new JsonObject { ["stopping"] = true, ["audit"] = $"stop {name}" });
		}

		return (404, PhoneJson.Error("it isn't running"));
	}

	// --- answers and the eye ---------------------------------------------------------

	public async Task<(int, string)> AnswerAsync(string id, JsonObject? body, CancellationToken token) {
		if (body is null || await context.Projects.ResolveAsync(id, token).ConfigureAwait(false) is not { } worker) {
			return body is null ? (400, PhoneJson.Error("that wasn't understood")) : (404, PhoneJson.Error("no such worker"));
		}

		if (IsRunning(worker.Path)) {
			return (409, PhoneJson.Error("it's running: answer when it stops"));
		}

		var index = PhoneJson.Int(body, "command") ?? -1;
		var reply = PhoneJson.Str(body, "reply");
		var given = new List<(int Number, string Answer)>();

		if (body["answers"] is JsonArray answers) {
			foreach (var item in answers.OfType<JsonObject>().Take(50)) {
				if (PhoneJson.Int(item, "i") is { } number && PhoneJson.Str(item, "answer") is { } answer) {
					given.Add((number, answer.Trim()));
				}
			}
		}

		if (given.Any(item => item.Answer.Length > 4000) || reply?.Length > 8000) {
			return (413, PhoneJson.Error("too long"));
		}

		var saved = 0;
		var bad = false;

		var ok = WorkerFile.UpdateState(worker.Path, file => {
			if (index < 0 || index >= file.Commands.Count || !file.Commands[index].IsAi) {
				bad = true;
				return;
			}

			var command = file.Commands[index];

			foreach (var (number, _) in given) {
				if (command.Questions is null || number < 0 || number >= command.Questions.Count) {
					bad = true;
					return;
				}
			}

			foreach (var (number, answer) in given) {
				command.Questions![number].Answer = answer.Length == 0 ? null : answer;
				command.Questions[number].Guessed = false;
				saved++;
			}

			if (reply is not null) {
				command.PendingReply = reply.Trim().Length == 0 ? null : reply.Trim();
			}
		});

		return !ok ? (409, PhoneJson.Error("it couldn't be saved")) : bad ? (400, PhoneJson.Error("no such step or question")) : PhoneJson.Reply(200, new JsonObject { ["saved"] = saved, ["audit"] = $"answered {Path.GetFileNameWithoutExtension(worker.Path)}" });
	}

	// The one change the phone makes to a worker itself, for now: the eye.
	public async Task<(int, string)> EditAsync(string id, JsonObject? body, CancellationToken token) {
		if (body is null || await context.Projects.ResolveAsync(id, token).ConfigureAwait(false) is not { } worker) {
			return body is null ? (400, PhoneJson.Error("that wasn't understood")) : (404, PhoneJson.Error("no such worker"));
		}

		if (body.Any(property => property.Key != "disabled") || PhoneJson.Bool(body, "disabled") is not { } disabled) {
			return (400, PhoneJson.Error("only turning it on or off (disabled) can be changed from the phone"));
		}

		if (IsRunning(worker.Path)) {
			return (409, PhoneJson.Error("it's running: stop it first"));
		}

		try {
			WorkerFile.SetDisabled(worker.Path, disabled);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return (409, PhoneJson.Error("it couldn't be saved"));
		}

		return PhoneJson.Reply(200, new JsonObject { ["disabled"] = disabled, ["audit"] = $"{(disabled ? "turned off" : "turned on")} {Path.GetFileNameWithoutExtension(worker.Path)}" });
	}

	// --- usage -----------------------------------------------------------------------

	public async Task<(int, string)> UsageJsonAsync(CancellationToken token) {
		var settings = PhoneRunSettings.Load(context.Folder);
		var result = new JsonObject {
			["capPercent"] = settings.UsageCapPercent,
			["claudeApp"] = settings.ClaudeApp,
			["gameRunning"] = settings.GameRunning()
		};

		try {
			if (await context.Call("ai.budget", null, token).ConfigureAwait(false) is { Length: > 0 } json && JsonNode.Parse(json) is JsonObject budget) {
				result["budget"] = budget;
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or JsonException) {
			result["note"] = "no command window is open on the PC, so the AI budget can't be read";
		}

		if (WorkerUsage.ReadApp() is { } reading) {
			result["app"] = new JsonObject { ["text"] = reading.Text, ["percent"] = reading.Percent, ["ageMinutes"] = (int)reading.Age.TotalMinutes };
		}

		return PhoneJson.Reply(200, result);
	}
}
