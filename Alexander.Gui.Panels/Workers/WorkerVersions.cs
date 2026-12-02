using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.Gui.Panels.Workers;

// One version of a worker: the state of every step then, and which version
// each of its sub-workers was on. The steps themselves (their blocks) are
// shared by every version - a version is where each step had got to.
public sealed class WorkerVersion {
	public int Number { get; set; }
	public DateTimeOffset Created { get; set; }

	// How it began: "new", "fork of v2", or null (the first, made from what was there).
	public string? From { get; set; }

	public List<StepState> Steps { get; set; } = [];

	// Sub-worker (its file name, same folder) -> its version in this one.
	public Dictionary<string, int>? Subs { get; set; }
}

// Where one step had got to: an AI step's conversation (its number in the
// step's own versions - Thread / PastThreads hold the turns; null: a fresh
// one, not started), and what the card shows.
public sealed class StepState {
	// The step it belongs to (its text then), to find it again if steps moved.
	public string Text { get; set; } = "";

	public int? Thread { get; set; }
	public string? LastOutput { get; set; }
	public int? LastExitCode { get; set; }
	public DateTimeOffset? LastRun { get; set; }
	public DateTimeOffset? ClearedAt { get; set; }
	public List<AiQuestion>? Questions { get; set; }
	public List<TodoItem>? Todos { get; set; }
	public string? PendingReply { get; set; }
}

// A worker's versions - the worker window's version drop-down, New and Fork,
// and the terminal's version cell. Each goes through its sub-workers (the
// workers whose Parent is it), so the whole tree moves together:
//   Switch - the current state is kept under its version, then every step
//            goes back to where it was in that one (an AI step to that
//            conversation), and each sub-worker to its linked version;
//   New    - a fresh version: every AI step starts a new conversation, every
//            step's output is put out of sight (never deleted), and each
//            sub-worker gets a new version too;
//   Fork   - a copy of the current state as a new version: each AI step's
//            conversation copied to a new one of its own, each sub-worker forked.
// Nothing is ever lost: a step's conversations all stay in its PastThreads.
public static class WorkerVersions {
	private static readonly JsonSerializerOptions Json = new() {
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	};

	// The versions, oldest first; a worker that never had one shows as its v1.
	public static IReadOnlyList<WorkerVersion> List(WorkerFile file) {
		return file.Versions is { Count: > 0 } versions
			? versions.OrderBy(version => version.Number).ToList()
			: [new WorkerVersion { Number = 1, Created = file.Commands.Min(command => command.LastRun) ?? DateTimeOffset.Now }];
	}

	public static int Current(WorkerFile file) {
		return file.Version ?? 1;
	}

	// Back to version number (and the workers under it to theirs). False if it has no such version.
	public static bool Switch(string path, int number) {
		return Switch(path, number, NewVisited());
	}

	// A fresh version of the worker and the workers under it; its number.
	public static int New(string path) {
		return New(path, NewVisited());
	}

	// A copy of the current state as a new version (the workers under it forked too); its number.
	public static int Fork(string path) {
		return Fork(path, NewVisited());
	}

	// The workers under a worker - what its versions take along: its
	// sub-workers (Parent is it) and the workers its Worker steps run (by
	// name, or every other one for *). Each is visited once per change, so
	// workers that run each other (two with *) don't go round and round.
	public static List<string> Children(string path) {
		var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
		var children = SubPaths(path);

		try {
			foreach (var command in WorkerFile.Load(path).Commands.Where(command => command.IsWorker)) {
				children.AddRange(WorkerRunner.ResolveIn(folder, command.Render(), Path.GetFullPath(path)).Found);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Unreadable: just its sub-workers.
		}

		return children
			.Select(Path.GetFullPath)
			.Where(child => !string.Equals(child, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	private static HashSet<string> NewVisited() {
		return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
	}

	private static bool Switch(string path, int number, HashSet<string> visited) {
		if (!visited.Add(Path.GetFullPath(path))) {
			return true;
		}

		var done = false;
		WorkerVersion? target = null;

		WorkerFile.UpdateState(path, file => {
			if (number == Current(file) || file.Versions?.FirstOrDefault(version => version.Number == number) is not { } found) {
				done = number == Current(file);
				return;
			}

			Keep(path, file);
			Apply(file, found);
			file.Version = number;
			target = found;
			done = true;
		});

		foreach (var (sub, version) in target?.Subs ?? []) {
			if (SubPath(path, sub) is { } subPath) {
				Switch(subPath, version, visited);
			}
		}

		return done;
	}

	private static int New(string path, HashSet<string> visited) {
		if (!visited.Add(Path.GetFullPath(path))) {
			return 0;
		}

		// Where it is now kept first (linked to the versions the workers under
		// it are on now); then they get new ones; then its new version links to those.
		WorkerFile.UpdateState(path, file => Keep(path, file));

		foreach (var child in Children(path)) {
			New(child, visited);
		}

		var number = 0;

		WorkerFile.UpdateState(path, file => {

			foreach (var command in file.Commands) {
				if (command.IsAi) {
					command.StartNewThread();
				} else {
					command.ClearedAt = DateTimeOffset.Now;
				}

				command.PendingReply = null;
			}

			number = Next(file);
			file.Version = number;
			AddVersion(path, file, number, "new");
		});

		return number;
	}

	private static int Fork(string path, HashSet<string> visited) {
		if (!visited.Add(Path.GetFullPath(path))) {
			return 0;
		}

		WorkerFile.UpdateState(path, file => Keep(path, file));

		foreach (var child in Children(path)) {
			Fork(child, visited);
		}

		var number = 0;

		WorkerFile.UpdateState(path, file => {
			var from = Current(file);

			foreach (var command in file.Commands.Where(command => command.IsAi && command.Thread is { Count: > 0 })) {
				var entries = Copy(command.Thread!);
				var (questions, todos) = (Copy(command.Questions), Copy(command.Todos));

				// The original stays as it is under its number; the copy goes on as a new one.
				command.ArchiveThread(fresh: false);
				command.Thread = entries;
				command.ThreadNumber = command.NextThreadNumber();
				command.ThreadStarted = DateTimeOffset.Now;
				(command.Questions, command.Todos) = (questions, todos);
			}

			number = Next(file);
			file.Version = number;
			AddVersion(path, file, number, $"fork of v{from}");
		});

		return number;
	}

	// --- inside -------------------------------------------------------------------------

	// The current state kept under the current version (made v1 the first time).
	private static void Keep(string path, WorkerFile file) {
		file.Versions ??= [];
		var number = file.Version ??= 1;
		var state = Capture(path, file, number);
		var at = file.Versions.FindIndex(version => version.Number == number);

		if (at >= 0) {
			(state.Created, state.From) = (file.Versions[at].Created, file.Versions[at].From);
			file.Versions[at] = state;
		} else {
			state.Created = file.Commands.Min(command => command.LastRun) ?? DateTimeOffset.Now;
			file.Versions.Add(state);
		}
	}

	private static void AddVersion(string path, WorkerFile file, int number, string from) {
		var version = Capture(path, file, number);
		version.Created = DateTimeOffset.Now;
		version.From = from;
		file.Versions!.RemoveAll(existing => existing.Number == number);
		file.Versions.Add(version);
	}

	private static WorkerVersion Capture(string path, WorkerFile file, int number) {
		var subs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

		foreach (var subPath in Children(path)) {
			try {
				subs[Path.GetFileName(subPath)] = Current(WorkerFile.Load(subPath));
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				// Unreadable now: not linked in this version.
			}
		}

		return new WorkerVersion {
			Number = number,
			Steps = file.Commands.Select(command => new StepState {
				Text = command.Render(),
				Thread = command.IsAi ? command.ThreadNumber : null,
				LastOutput = command.LastOutput,
				LastExitCode = command.LastExitCode,
				LastRun = command.LastRun,
				ClearedAt = command.ClearedAt,
				Questions = Copy(command.Questions),
				Todos = Copy(command.Todos),
				PendingReply = command.PendingReply
			}).ToList(),
			Subs = subs.Count > 0 ? subs : null
		};
	}

	// Every step back to its state in that version (found by place and
	// text, else by text; a step that's new since keeps its state).
	private static void Apply(WorkerFile file, WorkerVersion version) {
		var used = new HashSet<StepState>(ReferenceEqualityComparer.Instance);

		for (var index = 0; index < file.Commands.Count; index++) {
			var command = file.Commands[index];
			var text = command.Render();
			var state = index < version.Steps.Count && version.Steps[index].Text == text && !used.Contains(version.Steps[index])
				? version.Steps[index]
				: version.Steps.FirstOrDefault(step => step.Text == text && !used.Contains(step));

			if (state is null) {
				continue;
			}

			used.Add(state);

			if (command.IsAi && state.Thread != command.ThreadNumber) {
				if (state.Thread is { } thread) {
					command.SwitchToVersion(thread);
				} else {
					command.ArchiveThread(fresh: true);
				}
			}

			command.LastOutput = state.LastOutput;
			command.LastExitCode = state.LastExitCode;
			command.LastRun = state.LastRun;
			command.ClearedAt = state.ClearedAt;
			command.Questions = Copy(state.Questions);
			command.Todos = Copy(state.Todos);
			command.PendingReply = state.PendingReply;
		}
	}

	private static int Next(WorkerFile file) {
		return Math.Max(Current(file), file.Versions?.Select(version => version.Number).DefaultIfEmpty(0).Max() ?? 0) + 1;
	}

	// The workers under it, with their own (each once): what a version change reaches.
	public static List<string> Tree(string path) {
		var visited = NewVisited();
		var order = new List<string>();

		void Walk(string at) {
			if (visited.Add(Path.GetFullPath(at))) {
				order.Add(Path.GetFullPath(at));

				foreach (var child in Children(at)) {
					Walk(child);
				}
			}
		}

		Walk(path);
		return order;
	}

	// Its sub-workers: the .wrk files in its folder whose Parent is its file name.
	public static List<string> SubPaths(string path) {
		var folder = Path.GetDirectoryName(Path.GetFullPath(path));
		var name = Path.GetFileName(path);

		if (folder is null || !Directory.Exists(folder)) {
			return [];
		}

		return Directory.EnumerateFiles(folder, "*" + WorkerFile.Extension)
			.Where(other => !string.Equals(Path.GetFullPath(other), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
			.Where(other => string.Equals(WorkerFile.ReadSummary(other)?.Parent, name, StringComparison.OrdinalIgnoreCase))
			.ToList();
	}

	private static string? SubPath(string path, string sub) {
		var folder = Path.GetDirectoryName(Path.GetFullPath(path));
		var full = folder is null ? null : Path.Combine(folder, sub);
		return full is not null && File.Exists(full) ? full : null;
	}

	// A deep copy (questions and TODOs are shared between versions otherwise).
	private static T? Copy<T>(T? value) where T : class {
		return value is null ? null : JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Json), Json);
	}
}
