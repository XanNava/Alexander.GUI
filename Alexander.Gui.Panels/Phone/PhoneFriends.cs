using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Alexander.Gui.Panels.Projects;
using Alexander.Gui.Panels.Relay;
using Alexander.Gui.Panels.Workers;

namespace Alexander.Gui.Panels.Phone;

// Friends, the phone API's half (the tokens themselves, the signatures and the relay are Relay\RelayFriends.cs and RelayAgentFriends.cs):
//
//   for the owner's phone     GET /v1/friends                  who the friends are and which workers are shared with each
//                             POST /v1/shares                  share (or stop sharing) these workers with these friends
//   for the PC's own agent    GET /v1/friends/{id}/share       what ONE friend is shown: the workers shared with them, as the page needs them
//   for a friend's commands   POST /v1/friends/{id}/answers   answer a shared worker's questions
//                             POST /v1/friends/{id}/continue  let it carry on (one AI step again, with the answers)
//
// What a friend can ever see or do is decided here, in one place:
//   * only workers that were shared with THEM, by an id made just for them (FriendRules.ShareId) - the real id holds the path of the worker's file.
//     "Shared with them" is the owner's ticks in the Relay panel (FriendRecord.Shares) plus what the lists reach (SharedWorkersAsync): a worker that
//     lists them (WorkerFile.Users) and its sub-workers, and the workers of a project that lists them (Projects\ShareGraph.cs);
//   * of a worker: its name, state, last result, the end of the last output, a TL;DR if one was already made (never a new one: that costs an AI
//     request), and the questions its AI steps are waiting on. Not its commands, its prompts, its folder, its project, its other runs;
//   * answering and carrying on only when the owner switched that on for this friend, only on workers with nothing risky about them (a worker that
//     may change files outside its folders, or runs every other worker, never starts from a friend's command: it needs the owner to type its name),
//     and through the same routes and checks every other caller uses (the usage cap, one phone run at a time, a command window being open). The
//     worker is never told who sent the answers.
// What comes back to a friend is rebuilt here from the answer (Scrub): never the worker's real id, never the PC's own reasons.
internal sealed class PhoneFriends(PhoneContext context) {
	private const int MaxOutput = 3000;
	private const int Budget = 150_000;

	private static readonly Regex Escapes = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B.", RegexOptions.Compiled | RegexOptions.CultureInvariant);
	private static readonly Regex Controls = new(@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

	private const int MaxProjectsShown = 8;
	private const int MaxTasksShown = 60;

	// Project files, found for the share lists (Projects\ProjectIndex.cs).
	private readonly ProjectIndex projectIndex = new(context);

	// Every worker the phone layer knows, as the share graph wants them; looked at again after a few seconds (every friend's tick asks).
	private readonly object nodesGate = new();
	private (DateTime At, List<ShareNode> Nodes, Dictionary<string, PhoneWorker> ByPath)? nodes;

	private FriendStore Store => context.RelayLink.Friends;

	// --- the owner's phone -------------------------------------------------------------------------------------------

	public (int, string) ListJson() {
		var now = DateTimeOffset.UtcNow;
		var array = new JsonArray();

		foreach (var friend in Store.List()) {
			array.Add(new JsonObject {
				["id"] = friend.Id,
				["label"] = friend.Label,
				["name"] = friend.Display.Length > 0 ? friend.Display : friend.Label,
				["active"] = friend.Active(now),
				["expires"] = PhoneJson.Time(friend.Expires),
				["lastSeen"] = PhoneJson.Time(friend.LastSeen),
				["visits"] = friend.Visits,
				["canPrompt"] = friend.CanPrompt,
				["shares"] = new JsonArray(friend.Shares.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray())
			});
		}

		return PhoneJson.Reply(200, new JsonObject { ["friends"] = array, ["max"] = FriendStore.MaxFriends });
	}

	public async Task<(int, string)> ShareAsync(JsonObject? body, CancellationToken token) {
		if (body is null) {
			return (400, PhoneJson.Error("that wasn't understood"));
		}

		var friendIds = Strings(body["friends"]);
		var workerIds = Strings(body["workers"]);
		var on = PhoneJson.Bool(body, "on") ?? true;

		if (friendIds.Count == 0 || workerIds.Count == 0 || friendIds.Count > FriendStore.MaxFriends || workerIds.Count > 100) {
			return (400, PhoneJson.Error("friends and workers: at least one of each"));
		}

		var ids = new List<string>();

		foreach (var id in workerIds) {
			// Sharing: only real workers. Stopping: whatever was given (a worker that was deleted can still be taken off).
			if (!on) {
				ids.Add(id);
			}
			else if (await context.Projects.ResolveAsync(id, token).ConfigureAwait(false) is { } worker) {
				ids.Add(worker.Id);
			}
		}

		if (ids.Count == 0) {
			return (404, PhoneJson.Error("none of those workers exists"));
		}

		var changed = Store.Share(friendIds, ids, on);
		return PhoneJson.Reply(200, new JsonObject { ["changed"] = changed, ["audit"] = $"{(on ? "shared" : "unshared")} {ids.Count} worker(s) with {friendIds.Count} friend(s)" });
	}

	private static List<string> Strings(JsonNode? node) =>
		node is JsonArray array ? [.. array.OfType<JsonValue>().Select(value => value.TryGetValue<string>(out var text) ? text : "").Where(text => text.Length is > 0 and <= 400).Take(200)] : [];

	// --- what one friend is shown ----------------------------------------------------------------------------------

	public async Task<(int, string)> ShareJsonAsync(string friendId, CancellationToken token) {
		if (Store.Get(friendId) is not { } friend || !friend.Active(DateTimeOffset.UtcNow)) {
			return (404, PhoneJson.Error("no such friend"));
		}

		var workers = new JsonArray();
		var left = Budget;
		var shared = await SharedWorkersAsync(friend, token).ConfigureAwait(false);

		foreach (var worker in shared) {
			// A worker that can't be read right now (its drive is away, it was moved) is left out, not forgotten: it is back when it is.
			if (context.Projects.Load(worker.Path) is not { } file) {
				continue;
			}

			var item = ShareItem(friend, worker, file, withOutput: left > 0);
			left -= item.ToJsonString().Length;
			workers.Add(item);
		}

		var reply = new JsonObject {
			["v"] = 1,
			["now"] = PhoneJson.Time(DateTimeOffset.UtcNow),
			["friend"] = new JsonObject { ["name"] = friend.Name },
			["canPrompt"] = friend.CanPrompt,
			["workers"] = workers
		};

		// The projects that list them (a page that doesn't know the field ignores it).
		if (await ProjectsForAsync(friend, shared, token).ConfigureAwait(false) is { Count: > 0 } projects) {
			reply["projects"] = projects;
		}

		return PhoneJson.Reply(200, reply);
	}

	// --- who is shown what: the owner's ticks plus the lists ---------------------------------------------------------

	// The workers shown to one friend, each once (by file): first the ones the owner ticked for them in the Relay panel (an id that can't be found
	// right now is left out, not forgotten), then the ones the lists reach - a worker that lists them, its sub-workers, the workers of a project that
	// lists them. Removing a user from a list takes the worker away at the next look; nothing is stored for the lists here.
	private async Task<List<PhoneWorker>> SharedWorkersAsync(FriendRecord friend, CancellationToken token) {
		var shared = new List<PhoneWorker>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var workerId in friend.Shares) {
			if (await context.Projects.ResolveAsync(workerId, token).ConfigureAwait(false) is { } worker && seen.Add(worker.Path)) {
				shared.Add(worker);
			}
		}

		var (graphNodes, byPath) = await NodesAsync(token).ConfigureAwait(false);

		var projects = (await projectIndex.ListAsync(token).ConfigureAwait(false))
			.Select(project => new ShareProject(project.Title, [.. project.Users.Select(user => user.User)], project.WorkerPaths(sharingOnly: true)))
			.ToList();

		foreach (var hit in ShareGraph.For(friend.Id, graphNodes, projects)) {
			if (byPath.TryGetValue(hit.Key, out var worker) && seen.Add(worker.Path)) {
				shared.Add(worker);
			}
		}

		return shared;
	}

	// Every worker the phone layer knows: its file, its parent and the users it lists. A sub-worker that belongs to another version of its parent's
	// conversation is not shown in the lists, so it is not shared either. A worker in two of the phone's folders (one inside the other) counts once.
	private async Task<(List<ShareNode> Nodes, Dictionary<string, PhoneWorker> ByPath)> NodesAsync(CancellationToken token) {
		lock (nodesGate) {
			if (nodes is { } kept && DateTime.UtcNow - kept.At < TimeSpan.FromSeconds(5)) {
				return (kept.Nodes, kept.ByPath);
			}
		}

		var byPath = new Dictionary<string, PhoneWorker>(StringComparer.OrdinalIgnoreCase);
		var files = new Dictionary<string, WorkerFile>(StringComparer.OrdinalIgnoreCase);
		var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var project in await context.Projects.ListAsync(token).ConfigureAwait(false)) {
			foreach (var worker in await context.Projects.WorkersOfAsync(project, token).ConfigureAwait(false)) {
				if (byPath.ContainsKey(worker.Path) || context.Projects.Load(worker.Path) is not { } file) {
					continue;
				}

				byPath[worker.Path] = worker;
				files[worker.Path] = file;

				foreach (var name in WorkerFile.OtherVersionSubs(file)) {
					hidden.Add(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(worker.Path)!, name));
				}
			}
		}

		var list = new List<ShareNode>();

		foreach (var (path, file) in files.Where(pair => !hidden.Contains(pair.Key))) {
			var parent = file.Parent is { Length: > 0 } name ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, name) : null;
			list.Add(new ShareNode(path, parent, file.Users ?? []));
		}

		lock (nodesGate) {
			nodes = (DateTime.UtcNow, list, byPath);
		}

		return (list, byPath);
	}

	// The worker a share id names, among what is shown to this friend (their ticks and the lists).
	private async Task<PhoneWorker?> FindSharedAsync(FriendRecord friend, string? shareId, CancellationToken token) {
		if (string.IsNullOrEmpty(shareId)) {
			return null;
		}

		foreach (var worker in await SharedWorkersAsync(friend, token).ConfigureAwait(false)) {
			if (string.Equals(FriendRules.ShareId(friend.Id, worker.Id), shareId, StringComparison.Ordinal)) {
				return worker;
			}
		}

		return null;
	}

	// The projects that list this friend, as their page needs them: the name, the tasks (title, status, due, and whether the task is theirs - never
	// who else it is for, never the notes) and which of the shown workers belong to it. At most a few projects and tasks: the open ones first.
	private async Task<JsonArray> ProjectsForAsync(FriendRecord friend, List<PhoneWorker> shared, CancellationToken token) {
		var array = new JsonArray();
		var order = new[] { "doing", "blocked", "todo", "done" };
		var byPath = shared.ToDictionary(worker => worker.Path, worker => worker, StringComparer.OrdinalIgnoreCase);

		foreach (var project in (await projectIndex.ListAsync(token).ConfigureAwait(false)).Where(project => project.Users.Any(user => user.User == friend.Id)).Take(MaxProjectsShown)) {
			var mine = project.Users.Where(user => user.User == friend.Id).Select(user => user.Id).ToHashSet();
			var tasks = new JsonArray();

			foreach (var task in project.Tasks.OrderBy(task => Array.IndexOf(order, task.Status)).Take(MaxTasksShown)) {
				tasks.Add(new JsonObject {
					["title"] = Tidy(task.Title, 200),
					["status"] = task.Status,
					["due"] = task.Due is { Length: > 0 } due ? Tidy(due, 10) : null,
					["mine"] = task.Assignee is { } who && mine.Contains(who)
				});
			}

			var workers = new JsonArray();

			foreach (var path in project.WorkerPaths(sharingOnly: true)) {
				if (byPath.TryGetValue(path, out var worker)) {
					workers.Add(FriendRules.ShareId(friend.Id, worker.Id));
				}
			}

			array.Add(new JsonObject {
				["id"] = FriendRules.ShareId(friend.Id, "project|" + project.File.ToLowerInvariant()),
				["name"] = Tidy(project.Title, 80),
				["open"] = project.Tasks.Count(task => task.Status != "done"),
				["done"] = project.Tasks.Count(task => task.Status == "done"),
				["tasks"] = tasks,
				["workers"] = workers
			});
		}

		return array;
	}

	private JsonObject ShareItem(FriendRecord friend, PhoneWorker worker, WorkerFile file, bool withOutput) {
		var running = context.Runs.IsRunning(worker.Path);
		var summary = WorkerSummary.Of(file);
		var risky = PhoneRuns.Risks(file).Count > 0;

		// The last output there is: the end of the last step that left some.
		string? output = null;
		DateTimeOffset? ran = null;
		int? exit = null;

		for (var index = file.Commands.Count - 1; index >= 0; index--) {
			var command = file.Commands[index];

			if (!command.OutputCleared && command.LastOutput is { Length: > 0 } text && text.Trim().Length > 0) {
				output = text;
				ran = command.LastRun;
				exit = command.LastExitCode;
				break;
			}
		}

		// The questions the AI steps are waiting on; and the step an answer would go to (the first with an open question, else the last AI step).
		var questions = new JsonArray();
		var step = -1;
		var lastAi = -1;

		for (var index = 0; index < file.Commands.Count && index < 200; index++) {
			var command = file.Commands[index];

			if (!command.IsAi) {
				continue;
			}

			lastAi = index;

			for (var number = 0; number < (command.Questions?.Count ?? 0) && questions.Count < 20; number++) {
				var question = command.Questions![number];

				if (step < 0 && !question.IsAnswered) {
					step = index;
				}

				questions.Add(new JsonObject {
					["c"] = index,
					["i"] = number,
					["text"] = Tidy(question.Text, 1000),
					["answer"] = question.IsAnswered ? Tidy(question.Answer, 1000) : null,
					["guessed"] = question.Guessed
				});
			}
		}

		if (step < 0) {
			step = lastAi;
		}

		var promptable = friend.CanPrompt && !risky && !file.Disabled && step >= 0;

		return new JsonObject {
			["id"] = FriendRules.ShareId(friend.Id, worker.Id),
			["name"] = Tidy(PhoneProjects.NameOf(worker, file), 120),
			["state"] = PhoneProjects.StateOf(file, running),
			["lastRun"] = PhoneJson.Time(summary.LastRun),
			["lastResult"] = file.LastResult,
			["errors"] = summary.Errors,
			["ran"] = PhoneJson.Time(ran),
			["exit"] = exit,
			["output"] = withOutput && output is not null ? Tidy(output, MaxOutput, fromEnd: true) : "",
			["tldr"] = TldrOf(file),
			["questions"] = questions,
			["canPrompt"] = promptable,
			["step"] = promptable ? step : null,
			["locked"] = friend.CanPrompt && risky
		};
	}

	// The newest TL;DR the owner already has for one of the worker's runs (never made here: that would be an AI request, and money).
	// Stored form (OutputTldr.Serialize): [made, line, points..., "ERR:" + error..., "COST:" + cost].
	private static JsonObject? TldrOf(WorkerFile file) {
		if (file.Tldrs is not { Count: > 0 } all) {
			return null;
		}

		var newest = all.Where(pair => pair.Key.StartsWith("run:", StringComparison.Ordinal) && pair.Value.Count > 0).OrderBy(pair => pair.Key, StringComparer.Ordinal).LastOrDefault();

		if (newest.Value is not { Count: > 0 } versions || versions[^1] is not { Length: >= 2 } version) {
			return null;
		}

		var points = new JsonArray();

		foreach (var text in version.Skip(2)) {
			if (!text.StartsWith("ERR:", StringComparison.Ordinal) && !text.StartsWith("COST:", StringComparison.Ordinal) && points.Count < 8) {
				points.Add(Tidy(text, 300));
			}
		}

		return new JsonObject { ["line"] = Tidy(version[1], 300), ["points"] = points, ["made"] = version[0] };
	}

	// Text for a friend's page: terminal escapes and control characters out, cut to `max` (the end of it for output).
	private static string Tidy(string? text, int max, bool fromEnd = false) {
		var clean = Controls.Replace(Escapes.Replace(text ?? "", ""), "").Replace("\r\n", "\n", StringComparison.Ordinal);
		return clean.Length <= max ? clean : fromEnd ? clean[^max..] : clean[..max];
	}

	// --- what a friend may do -------------------------------------------------------------------------------------

	public async Task<(int, string)> AnswerAsync(string friendId, JsonObject? body, CancellationToken token) {
		var (error, worker) = await OpenAsync(friendId, body, token).ConfigureAwait(false);

		if (error is { } refused) {
			return refused;
		}

		var (real, problem) = FriendRules.AnswerBody(body);

		return real is null
			? (400, PhoneJson.Error(problem ?? "that wasn't understood"))
			: Scrub(await context.Runs.AnswerAsync(worker!.Id, real, token).ConfigureAwait(false));
	}

	public async Task<(int, string)> ContinueAsync(string friendId, JsonObject? body, CancellationToken token) {
		var (error, worker) = await OpenAsync(friendId, body, token).ConfigureAwait(false);

		if (error is { } refused) {
			return refused;
		}

		var (real, problem) = FriendRules.ContinueBody(body);

		return real is null
			? (400, PhoneJson.Error(problem ?? "that wasn't understood"))
			: Scrub(await context.Runs.StartAsync(worker!.Id, "continue", real, "friend", token).ConfigureAwait(false));
	}

	// The friend, the worker they named (only among what was shared with them) and whether this may be done to it at all.
	private async Task<((int, string)? Error, PhoneWorker? Worker)> OpenAsync(string friendId, JsonObject? body, CancellationToken token) {
		if (Store.Get(friendId) is not { } friend || !friend.Active(DateTimeOffset.UtcNow)) {
			return ((404, PhoneJson.Error("no such friend")), null);
		}

		if (!friend.CanPrompt) {
			return ((403, PhoneJson.Error("you can look at this, not answer it")), null);
		}

		if (body is null || await FindSharedAsync(friend, FriendRules.Str(body, "worker"), token).ConfigureAwait(false) is not { } worker || context.Projects.Load(worker.Path) is not { } file) {
			return ((404, PhoneJson.Error("that worker isn't shared with you")), null);
		}

		if (file.Disabled) {
			return ((409, PhoneJson.Error("it's turned off")), null);
		}

		// Beyond the ordinary (it may change files outside its folders, it runs every other worker): the owner types its name to start it, and a friend can't.
		if (PhoneRuns.Risks(file).Count > 0) {
			return ((403, PhoneJson.Error("this worker needs its owner's OK to run")), null);
		}

		return (null, worker);
	}

	// What goes back to a friend: only the outcome, never the worker's real id, the audit line or the PC's own reasons (a usage figure, a window).
	private static (int, string) Scrub((int Status, string Json) result) {
		var node = PhoneJson.Body(result.Json);
		var reply = new JsonObject();

		if (result.Status is >= 200 and < 300) {
			if (node?["saved"] is JsonValue saved && saved.TryGetValue<int>(out var count)) {
				reply["saved"] = count;
			}

			if (PhoneJson.Str(node, "state") is { Length: > 0 } state) {
				reply["state"] = state;
			}

			return (result.Status, reply.ToJsonString());
		}

		if (result.Status is 400 or 404 or 413 && PhoneJson.Str(node, "error") is { Length: > 0 } error) {
			reply["error"] = Tidy(error, 200);
			return (result.Status, reply.ToJsonString());
		}

		reply["error"] = result.Status == 409 ? "not right now (it's busy, or waiting for the owner)" : "that didn't work";
		return (result.Status is 409 or 429 ? result.Status : 500, reply.ToJsonString());
	}
}
