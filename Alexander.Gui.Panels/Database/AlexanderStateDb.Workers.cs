using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Database;

// The workers (.wrk files) in the Alexander database, each with a database of its own - like the panels:
//
//   Alexander.adb, table Workers     one row per worker: its file, folder, project, parent, version, counts, last run, and `db`
//                                    - the path of its own database (also a row of Keys, group Workers)
//   workers\<name>-<hash>.adb        one database per worker (kind "worker"), Keys at the root, then
//       group Worker                   Versions (every version of the worker: which is current, how it began, its sub-workers)
//                                      Steps    (its commands, in order - shared by every version)
//       group Returns                  Outputs  (version -> Versions, step -> Steps: when the step ran, its exit code, what it printed)
//                                      Todos, Questions, Downloads (version, step: what an AI step said was left to do, asked,
//                                      wants downloaded - and your answers) and Files (step: the files its AI made or changed)
//
// A worker's versions (WorkerVersions): the CURRENT one is where the steps are now - what each command holds; every other
// version is a snapshot under `versions` (the state of each step then, matched to the steps by their text). So a version of
// the worker is a set of rows in Outputs / Todos / Questions with that version's `version` - and the visualizer shows one
// version at a time.
//
// Which workers: the .wrk files a few folders down in the folders the app works in - the Folders panel's filters, the folders a
// Workers list order is saved for, and the folders the panels are in. Read straight from the files (the snapshot doesn't
// hold them), read-only; a file that can't be read is left out. Text is cut and scrubbed of anything key-shaped, like the panels'.
internal static partial class AlexanderStateDb {
	public const string WorkersGroup = "Workers";
	public const string WorkersTable = "Workers";
	public const string WorkerKind = "worker";

	public static string WorkersFolder => Path.Combine(DatabasesFolder, "workers");

	public static bool IsWorkerDatabase(string path) {
		return path.EndsWith(DbSummary.Extension, StringComparison.OrdinalIgnoreCase)
			&& Path.GetDirectoryName(Path.GetFullPath(path)) is { } directory
			&& SameFile(directory, WorkersFolder);
	}

	private const int MaxWorkerDepth = 3;
	private const int MaxWorkerFolders = 300;
	private const int MaxWorkerFiles = 500;

	// What one worker's database holds at most.
	private const int MaxVersions = 60;
	private const int MaxStepRows = 400;
	private const int MaxOutputRows = 2000;
	private const int MaxDetailRows = 1500;

	private static readonly HashSet<string> WorkerSkipped = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "bin", "obj", ".vs", ".idea", ".alexander" };

	private static void AddWorkers(Plan plan, List<PanelFacts> open, JsonObject? panelData, BuildPlan buildPlan) {
		var workers = plan.Add(new Table(WorkersTable, WorkersGroup, "Every worker (.wrk file) in the folders the app works in: where it is, its version, how its last run went, and the database that holds it",
			new Column("name"), new Column("file"), new Column("folder"), new Column("project"), new Column("parent"), new Column("disabled", "boolean"),
			new Column("version", "integer"), new Column("versions", "integer"), new Column("steps", "integer"), new Column("errors", "integer"), new Column("todos", "integer"), new Column("questions", "integer"),
			new Column("last_run", "date"), new Column("last_result", "integer"), new Column("repeat_minutes", "integer"), new Column("permissions"), new Column("db")) { Display = "name" });

		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var (project, path) in FindWorkerFiles(WorkerRoots(panelData, open))) {
			if (workers.Rows.Count >= MaxWorkerFiles) {
				break;
			}

			if (seen.Add(path) && ReadWorker(path, project) is { } worker) {
				workers.Add(worker.Row);
				plan.ExtraKeys.Add(($"Worker: {worker.Name}", WorkersGroup, "database", worker.Database.File, $"The database of the worker {worker.Name}: its versions, steps and what they returned"));
				buildPlan.Databases.Add(worker.Database);
				kept.Add(Path.GetFullPath(worker.Database.File));
			}
		}

		// The database of a worker that isn't there any more.
		try {
			if (Directory.Exists(WorkersFolder)) {
				foreach (var existing in Directory.EnumerateFiles(WorkersFolder, "*" + DbSummary.Extension)) {
					if (IsWorkerDatabase(existing) && !kept.Contains(Path.GetFullPath(existing))) {
						buildPlan.Delete.Add(existing);
					}
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Left for the next time.
		}
	}

	// --- where to look ---------------------------------------------------------------------------

	private static List<string> WorkerRoots(JsonObject? panelData, List<PanelFacts> open) {
		var roots = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		void Add(string? raw) {
			if (string.IsNullOrWhiteSpace(raw)) {
				return;
			}

			try {
				var full = Path.GetFullPath(raw.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

				// A drive root is no project: looking in it would walk the disk.
				if (full.Length > 3 && Directory.Exists(full) && RealCase(full) is var real && seen.Add(real)) {
					roots.Add(real);
				}
			}
			catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException) {
				// Not a folder.
			}
		}

		if (StateJson(panelData, "folders") is { } folders && Find(folders, "filters") is JsonArray filters) {
			foreach (var filter in filters) {
				Add(Str(Find(filter, "path")) ?? Str(filter));
			}
		}

		// The Workers list's saved order is per folder, its keys saved lower-cased.
		if (StateJson(panelData, "workers.order") is { } order && Find(order, "folders") is JsonObject orderFolders) {
			foreach (var (folder, _) in orderFolders) {
				Add(folder);
			}
		}

		foreach (var panel in open) {
			Add(panel.Folder);
		}

		return roots;
	}

	// A panel's state is kept as JSON text, by panel.
	private static JsonNode? StateJson(JsonObject? panelData, string key) {
		try {
			return Str(Find(panelData, key)) is { Length: > 0 } json ? JsonNode.Parse(json) : null;
		}
		catch (JsonException) {
			return null;
		}
	}

	// A property by name, whatever its case.
	private static JsonNode? Find(JsonNode? node, string name) {
		if (node is JsonObject obj) {
			foreach (var (key, value) in obj) {
				if (key.Equals(name, StringComparison.OrdinalIgnoreCase)) {
					return value;
				}
			}
		}

		return null;
	}

	// The path as the disk spells it (a saved order has its folders lower-cased).
	private static string RealCase(string path) {
		try {
			var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			var root = Path.GetPathRoot(full) ?? "";
			var current = root.Length > 1 && root[1] == ':' ? char.ToUpperInvariant(root[0]) + root[1..] : root;

			foreach (var segment in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)) {
				var match = Directory.EnumerateDirectories(current, segment).FirstOrDefault(found => string.Equals(Path.GetFileName(found), segment, StringComparison.OrdinalIgnoreCase));
				current = match is null ? Path.Combine(current, segment) : Path.Combine(current, Path.GetFileName(match));
			}

			return current;
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException) {
			return path;
		}
	}

	// The .wrk files in a project and a few folders down, by folder then name.
	private static List<(string Project, string Path)> FindWorkerFiles(List<string> roots) {
		var found = new List<(string Project, string Path)>();

		foreach (var root in roots) {
			var budget = MaxWorkerFolders;
			var here = new List<(string Project, string Path)>();
			Walk(root, 0);
			found.AddRange(here.OrderBy(file => Path.GetDirectoryName(file.Path), StringComparer.OrdinalIgnoreCase).ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase));

			void Walk(string folder, int depth) {
				if (budget-- <= 0 || here.Count >= MaxWorkerFiles) {
					return;
				}

				try {
					foreach (var file in Directory.EnumerateFiles(folder, "*.wrk").Where(file => file.EndsWith(".wrk", StringComparison.OrdinalIgnoreCase))) {
						here.Add((root, file));
					}

					if (depth >= MaxWorkerDepth) {
						return;
					}

					foreach (var sub in Directory.EnumerateDirectories(folder).Order(StringComparer.OrdinalIgnoreCase)) {
						// Not into build output, repositories or links (a junction could lead anywhere).
						if (WorkerSkipped.Contains(Path.GetFileName(sub)) || (File.GetAttributes(sub) & System.IO.FileAttributes.ReparsePoint) != 0) {
							continue;
						}

						Walk(sub, depth + 1);
					}
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
					// A folder that can't be read has no workers here.
				}
			}
		}

		return found;
	}

	// --- one worker ------------------------------------------------------------------------------

	private sealed record WorkerFacts(string Name, object?[] Row, Plan Database);

	// Where a worker's own database is: its name and a hash of its path (two workers can share a name).
	private static string WorkerDbFile(string path, string name) {
		var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToLowerInvariant())))[..8].ToLowerInvariant();
		var slug = Slug(name);
		return Path.Combine(WorkersFolder, $"{(slug.Length > 40 ? slug[..40] : slug)}-{hash}{DbSummary.Extension}");
	}

	// Null for a file that can't be read or isn't a worker.
	private static WorkerFacts? ReadWorker(string path, string project) {
		try {
			using var document = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 128 });
			var top = document.RootElement;

			if (top.ValueKind != JsonValueKind.Object) {
				return null;
			}

			var summary = Prop(top, "summary");
			var commands = Items(Prop(top, "commands"));
			var name = Text(top, "name") is { Length: > 0 } given ? given : Path.GetFileNameWithoutExtension(path);
			var database = new Plan(WorkerDbFile(path, name), $"Worker: {name}", WorkerKind);

			var versions = database.Add(new Table("Versions", "Worker", "The worker's versions, oldest first: which one is current and how each began",
				new Column("label"), new Column("number", "integer"), new Column("created", "date"), new Column("origin"), new Column("current", "boolean"), new Column("subs")) { Display = "label" });

			var steps = database.Add(new Table("Steps", "Worker", "The worker's commands, in order (every version has the same steps)",
				new Column("position", "integer"), new Column("kind"), new Column("text"), new Column("next"), new Column("goal")) { Display = "text" });

			var outputs = database.Add(new Table("Outputs", "Returns", "What each step returned in each version: when it ran, its exit code and what it printed",
				new Column("version", "integer", "Versions"), new Column("step", "integer", "Steps"), new Column("ran", "date"), new Column("exit", "integer"), new Column("thread", "integer"), new Column("output")) { Display = "output" });

			var todos = database.Add(new Table("Todos", "Returns", "What an AI step said was left to do, in each version, ticked or not",
				new Column("version", "integer", "Versions"), new Column("step", "integer", "Steps"), new Column("text"), new Column("done", "boolean"), new Column("split_to")) { Display = "text" });

			var questions = database.Add(new Table("Questions", "Returns", "What an AI step asked, in each version, and the answer given",
				new Column("version", "integer", "Versions"), new Column("step", "integer", "Steps"), new Column("text"), new Column("answer"), new Column("answered", "boolean")) { Display = "text" });

			var downloads = database.Add(new Table("Downloads", "Returns", "What an AI step said you have to download (the current version's)",
				new Column("version", "integer", "Versions"), new Column("step", "integer", "Steps"), new Column("name"), new Column("url"), new Column("done", "boolean")) { Display = "name" });

			var files = database.Add(new Table("Files", "Returns", "The files an AI step made or changed",
				new Column("step", "integer", "Steps"), new Column("path"), new Column("action"), new Column("at", "date")) { Display = "path" });

			// The steps: shared by every version. `lines` is each as the worker renders it - what a version's snapshot calls it.
			var lines = new List<string>();
			var stepIds = new List<long>();

			foreach (var command in commands.Take(MaxStepRows)) {
				var blocks = Items(Prop(command, "blocks")).Select(block => (Kind: Text(block, "kind") ?? "value", Text: Text(block, "text") ?? "")).ToList();
				var (kind, line) = DescribeStep(blocks);
				lines.Add(line);

				steps.Add(
					steps.Rows.Count + 1,
					kind,
					Scrub(line, 2000),
					Text(command, "next"),
					Text(command, "goal") is { Length: > 0 } goal ? Scrub(goal, 1000) : null);

				stepIds.Add(steps.Rows.Count);
			}

			// The versions: the ones kept in the file, and the current one (the file's `version`, or v1) - whose state is the steps' own.
			var current = Whole(top, "version") ?? 1;
			var kept = new List<(long Number, JsonElement Version)>();

			foreach (var version in Items(Prop(top, "versions"))) {
				if (Whole(version, "number") is { } number && kept.All(known => known.Number != number)) {
					kept.Add((number, version));
				}
			}

			if (kept.All(known => known.Number != current)) {
				kept.Add((current, default));
			}

			var first = commands.Select(command => Instant(Text(command, "lastRun"))).Where(date => date is not null).Order().FirstOrDefault();
			var created = first ?? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);

			foreach (var (number, version) in kept.OrderBy(known => known.Number).TakeLast(MaxVersions)) {
				var live = number == current;
				var subs = Prop(version, "subs") is { ValueKind: JsonValueKind.Object } map ? string.Join(", ", map.EnumerateObject().Select(sub => $"{sub.Name}=v{(sub.Value.ValueKind == JsonValueKind.Number ? sub.Value.GetRawText() : "?")}")) : null;

				versions.Add(
					$"v{number}",
					number,
					IsoDate(Text(version, "created")) ?? (live ? IsoDate(created.ToString("o", CultureInfo.InvariantCulture)) : null),
					Text(version, "from"),
					live,
					string.IsNullOrEmpty(subs) ? null : Cut(subs, 500));

				var versionId = (long)versions.Rows.Count;

				if (live) {
					for (var index = 0; index < stepIds.Count; index++) {
						AddReturn(versionId, stepIds[index], commands[index], live: true, outputs, todos, questions, downloads, files);
					}
				}
				else {
					var snapshots = Items(Prop(version, "steps"));
					var used = new bool[lines.Count];

					for (var at = 0; at < snapshots.Count; at++) {
						if (Match(at, Text(snapshots[at], "text") ?? "", snapshots.Count, lines, used) is { } index) {
							used[index] = true;
							AddReturn(versionId, stepIds[index], snapshots[at], live: false, outputs, todos, questions, downloads, files);
						}
					}
				}
			}

			var lastRun = IsoDate(Text(summary, "lastRun")) ?? IsoDate(commands.Select(command => Instant(Text(command, "lastRun"))).Where(date => date is not null).Order().LastOrDefault()?.ToString("o", CultureInfo.InvariantCulture));

			var permissions = Flag(top, "unsafe") ? "all allowed"
				: Prop(top, "permissions") is { ValueKind: JsonValueKind.Object } ? "custom"
				: "default";

			return new WorkerFacts(name, [
				name,
				path,
				Path.GetDirectoryName(path),
				project,
				Text(top, "parent"),
				Flag(top, "disabled"),
				Whole(top, "version") ?? Whole(summary, "version"),
				versions.Rows.Count,
				commands.Count,
				Whole(summary, "errors"),
				Whole(summary, "todos"),
				Whole(summary, "questions"),
				lastRun,
				Whole(top, "lastResult"),
				Whole(top, "repeatMinutes"),
				permissions,
				database.File
			], database);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) {
			// A file that can't be read, or isn't a worker, is left out.
			return null;
		}
	}

	// A snapshot's step in the current steps: the one at its own place when it reads the same, else the first
	// unclaimed one that reads the same, else - when the steps are as many as then - the one at its place.
	private static int? Match(int at, string text, int snapshotCount, List<string> lines, bool[] used) {
		if (at < lines.Count && !used[at] && lines[at] == text) {
			return at;
		}

		for (var index = 0; index < lines.Count; index++) {
			if (!used[index] && lines[index] == text) {
				return index;
			}
		}

		return snapshotCount == lines.Count && at < lines.Count && !used[at] ? at : null;
	}

	// One step's return in one version: what it printed, and the todos, questions, downloads and files of an AI step.
	private static void AddReturn(long version, long step, JsonElement state, bool live, Table outputs, Table todos, Table questions, Table downloads, Table files) {
		var output = Text(state, "lastOutput");
		var exit = Whole(state, "lastExitCode");
		var ran = IsoDate(Text(state, "lastRun"));
		var thread = live ? Whole(state, "threadNumber") : Whole(state, "thread");

		if ((!string.IsNullOrEmpty(output) || exit is not null || ran is not null || thread is not null) && outputs.Rows.Count < MaxOutputRows) {
			outputs.Add(version, step, ran, exit, thread, string.IsNullOrEmpty(output) ? null : Scrub(output, 1500));
		}

		foreach (var todo in Items(Prop(state, "todos"))) {
			if (todos.Rows.Count < MaxDetailRows) {
				todos.Add(version, step, Scrub(Text(todo, "text"), 500), Flag(todo, "done"), Text(todo, "splitTo"));
			}
		}

		foreach (var question in Items(Prop(state, "questions"))) {
			if (questions.Rows.Count < MaxDetailRows) {
				var answer = Text(question, "answer");
				questions.Add(version, step, Scrub(Text(question, "text"), 500), string.IsNullOrWhiteSpace(answer) ? null : Scrub(answer, 500), !string.IsNullOrWhiteSpace(answer));
			}
		}

		if (!live) {
			return;
		}

		foreach (var download in Items(Prop(state, "downloads"))) {
			if (downloads.Rows.Count < MaxDetailRows) {
				downloads.Add(version, step, Scrub(Text(download, "name"), 300), Scrub(Text(download, "url"), 500), Flag(download, "done"));
			}
		}

		foreach (var entry in Items(Prop(state, "files"))) {
			if (files.Rows.Count < MaxDetailRows) {
				files.Add(step, Scrub(Text(entry, "path"), 500), Text(entry, "action"), IsoDate(Text(entry, "at")));
			}
		}
	}

	// What a command is, and its line as the worker renders it (WorkerCommand.Render): an AI step's instruction, the
	// workers a Worker step runs, a Call's name - the texts joined as typed; a terminal command's blocks joined with
	// a value that has spaces quoted; a variable's name=value.
	private static (string Kind, string Line) DescribeStep(List<(string Kind, string Text)> blocks) {
		static bool Is(IEnumerable<(string Kind, string Text)> parts, string kind) => parts.Any(part => part.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase));

		var onlyFolder = blocks.Count > 0 && blocks.All(block => block.Kind.Equals("folder", StringComparison.OrdinalIgnoreCase));
		var shown = onlyFolder ? blocks : [.. blocks.Where(block => !block.Kind.Equals("folder", StringComparison.OrdinalIgnoreCase))];
		var ai = Is(blocks, "ai");
		var worker = !ai && Is(blocks, "worker");
		var call = !ai && !worker && Is(blocks, "call");

		static string Quoted((string Kind, string Text) block) {
			var text = block.Text.Trim();
			return block.Kind.Equals("value", StringComparison.OrdinalIgnoreCase) && text.Contains(' ') && !(text.StartsWith('"') && text.EndsWith('"'))
				? $"\"{text.Replace("\"", "\\\"")}\""
				: text;
		}

		var line = ai || worker || call
			? string.Join(' ', shown.Select(block => block.Text.Trim()).Where(part => part.Length > 0))
			: string.Join(' ', shown.Select(Quoted).Where(part => part.Length > 0));

		var kind = onlyFolder ? "Folder"
			: ai ? "AI"
			: worker ? "Worker"
			: call ? "Call"
			: blocks.Count > 0 && blocks.All(block => block.Kind.Equals("value", StringComparison.OrdinalIgnoreCase) && block.Text.Contains('=')) ? "Variable"
			: "Command";

		return (kind, line);
	}

	private static List<JsonElement> Items(JsonElement element) {
		return element.ValueKind == JsonValueKind.Array ? [.. element.EnumerateArray()] : [];
	}

	private static JsonElement Prop(JsonElement element, string name) {
		if (element.ValueKind != JsonValueKind.Object) {
			return default;
		}

		if (element.TryGetProperty(name, out var exact)) {
			return exact;
		}

		foreach (var property in element.EnumerateObject()) {
			if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) {
				return property.Value;
			}
		}

		return default;
	}

	private static string? Text(JsonElement element, string name) {
		return Prop(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
	}

	private static bool Flag(JsonElement element, string name) {
		return Prop(element, name).ValueKind == JsonValueKind.True;
	}

	private static long? Whole(JsonElement element, string name) {
		return Prop(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;
	}

	private static DateTimeOffset? Instant(string? text) {
		return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date) ? date : null;
	}

	// A date as ISO text the database reads - null when it isn't one (the whole load would be refused for it).
	private static string? IsoDate(string? text) {
		return Instant(text) is { } date ? date.ToString("o", CultureInfo.InvariantCulture) : null;
	}
}
