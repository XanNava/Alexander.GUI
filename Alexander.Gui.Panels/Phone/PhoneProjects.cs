using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Alexander.Gui.Panels.Workers;

namespace Alexander.Gui.Panels.Phone;

internal sealed record PhoneProject(string Id, string Name, string Folder);

internal sealed record PhoneWorker(PhoneProject Project, string Id, string Path, string Relative);

// Projects and workers as the phone sees them. A project is a folder you work in: the Folders panel's filters, plus
// any folder a Workers list order has been saved for. Its workers are the .wrk files in it, a few levels down.
//
// Ids: a project's is 12 hex characters of a hash of its path; a worker's is that, a dot, and its path inside the
// project (base64url) - so an id can only ever name a .wrk file inside a folder this list knows, and the phone never
// sends (nor is shown) a path. What the phone may not see: paths outside the project, the worker's log, any file
// that isn't a .wrk.
internal sealed class PhoneProjects(PhoneContext context) {
	private const int MaxDepth = 3;
	private const int MaxFolders = 300;
	private const int MaxWorkers = 400;
	private const int MaxCommands = 60;
	private const int MaxOutput = 6000;

	private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);
	private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "bin", "obj", ".vs", ".idea", ".alexander" };

	private static readonly Regex IdShape = new("^[0-9a-f]{12}\\.[A-Za-z0-9_-]{1,600}$", RegexOptions.CultureInvariant);

	private readonly object gate = new();
	private List<PhoneProject> projects = [];
	private DateTime projectsAt = DateTime.MinValue;
	private string? orderJson;
	private readonly Dictionary<string, (DateTime At, List<PhoneWorker> Workers)> scans = new(StringComparer.Ordinal);
	private readonly Dictionary<string, (DateTime Written, long Length, WorkerFile File)> loaded = new(StringComparer.OrdinalIgnoreCase);

	// --- the projects ----------------------------------------------------------------

	public async Task<IReadOnlyList<PhoneProject>> ListAsync(CancellationToken token) {
		lock (gate) {
			if (DateTime.UtcNow - projectsAt < Fresh) {
				return projects;
			}
		}

		var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		void Add(string? raw) {
			if (string.IsNullOrWhiteSpace(raw)) {
				return;
			}

			try {
				var full = Path.GetFullPath(raw.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

				// A drive root is no project (scanning it would walk the disk).
				if (full.Length > 3 && Directory.Exists(full)) {
					found.TryAdd(full, full);
				}
			}
			catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException) {
				// Not a folder.
			}
		}

		var folders = await context.ReadStateAsync("folders", token).ConfigureAwait(false);
		var order = await context.ReadStateAsync("workers.order", token).ConfigureAwait(false);

		foreach (var path in Strings(folders, "filters", "path")) {
			Add(path);
		}

		foreach (var path in Keys(order, "folders")) {
			Add(RealCase(path));
		}

		var list = found.Values
			.Select(folder => new PhoneProject(IdOf(folder), System.IO.Path.GetFileName(folder), folder))
			.OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
			.ToList();

		lock (gate) {
			projects = list;
			orderJson = order;
			projectsAt = DateTime.UtcNow;
			scans.Clear();
		}

		return list;
	}

	// The saved order has its folders lower-cased: back to the name the disk has, so a project reads as it is on the PC.
	private static string RealCase(string path) {
		try {
			var parent = System.IO.Path.GetDirectoryName(path);
			var leaf = System.IO.Path.GetFileName(path);

			return parent is null || leaf.Length == 0
				? path
				: Directory.EnumerateDirectories(parent, leaf).FirstOrDefault() ?? path;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
			return path;
		}
	}

	private static string IdOf(string folder) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToLowerInvariant())))[..12].ToLowerInvariant();

	private static IEnumerable<string> Strings(string? json, string arrayName, string field) {
		if (json is null) {
			yield break;
		}

		using var document = ParseOrNull(json);

		if (document is null || PhoneJson.Prop(document.RootElement, arrayName) is not { ValueKind: JsonValueKind.Array } array) {
			yield break;
		}

		foreach (var item in array.EnumerateArray()) {
			var value = item.ValueKind == JsonValueKind.String ? item.GetString() : PhoneJson.Prop(item, field) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

			if (value is not null) {
				yield return value;
			}
		}
	}

	private static IEnumerable<string> Keys(string? json, string objectName) {
		if (json is null) {
			yield break;
		}

		using var document = ParseOrNull(json);

		if (document is null || PhoneJson.Prop(document.RootElement, objectName) is not { ValueKind: JsonValueKind.Object } obj) {
			yield break;
		}

		foreach (var property in obj.EnumerateObject()) {
			yield return property.Name;
		}
	}

	private static JsonDocument? ParseOrNull(string json) {
		try {
			return JsonDocument.Parse(json);
		}
		catch (JsonException) {
			return null;
		}
	}

	// --- the workers -----------------------------------------------------------------

	public async Task<List<PhoneWorker>> WorkersOfAsync(PhoneProject project, CancellationToken token) {
		await ListAsync(token).ConfigureAwait(false);
		string? order;

		lock (gate) {
			if (scans.TryGetValue(project.Id, out var cached) && DateTime.UtcNow - cached.At < Fresh) {
				return cached.Workers;
			}

			order = orderJson;
		}

		var found = new List<PhoneWorker>();
		var budget = MaxFolders;
		Walk(project.Folder, 0);

		void Walk(string dir, int depth) {
			if (budget-- <= 0) {
				return;
			}

			try {
				foreach (var file in Directory.EnumerateFiles(dir, "*" + WorkerFile.Extension).Where(path => path.EndsWith(WorkerFile.Extension, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase)) {
					if (found.Count >= MaxWorkers) {
						return;
					}

					var relative = System.IO.Path.GetRelativePath(project.Folder, file).Replace('\\', '/');
					found.Add(new PhoneWorker(project, project.Id + "." + Base64Url(Encoding.UTF8.GetBytes(relative)), file, relative));
				}

				if (depth >= MaxDepth) {
					return;
				}

				foreach (var sub in Directory.EnumerateDirectories(dir).Order(StringComparer.OrdinalIgnoreCase)) {
					// Not into build output, repositories or links (a junction could lead anywhere).
					if (Skipped.Contains(System.IO.Path.GetFileName(sub)) || (File.GetAttributes(sub) & System.IO.FileAttributes.ReparsePoint) != 0) {
						continue;
					}

					Walk(sub, depth + 1);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// A folder that can't be read has no workers here.
			}
		}

		// The Workers list's own order inside each folder (saved state "workers.order"), the rest by name.
		var places = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

		if (order is not null && ParseOrNull(order) is { } document) {
			using (document) {
				if (PhoneJson.Prop(document.RootElement, "folders") is { ValueKind: JsonValueKind.Object } folders) {
					foreach (var property in folders.EnumerateObject()) {
						var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

						if (property.Value.ValueKind == JsonValueKind.Array) {
							foreach (var name in property.Value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)) {
								names.TryAdd(name.GetString()!, names.Count);
							}
						}

						places[property.Name.TrimEnd('\\', '/')] = names;
					}
				}
			}
		}

		int Place(PhoneWorker worker) {
			var dir = System.IO.Path.GetDirectoryName(worker.Path) ?? "";

			return places.TryGetValue(dir.TrimEnd('\\', '/'), out var names) && names.TryGetValue(System.IO.Path.GetFileName(worker.Path), out var place) ? place : int.MaxValue;
		}

		var sorted = found
			.OrderBy(worker => System.IO.Path.GetDirectoryName(worker.Relative.Replace('/', '\\')) ?? "", StringComparer.OrdinalIgnoreCase)
			.ThenBy(Place)
			.ThenBy(worker => worker.Relative, StringComparer.OrdinalIgnoreCase)
			.ToList();

		lock (gate) {
			scans[project.Id] = (DateTime.UtcNow, sorted);
		}

		return sorted;
	}

	// A worker's id to the worker - only a .wrk file inside a project this list knows.
	public async Task<PhoneWorker?> ResolveAsync(string id, CancellationToken token) {
		if (!IdShape.IsMatch(id)) {
			return null;
		}

		if ((await ListAsync(token).ConfigureAwait(false)).FirstOrDefault(project => project.Id == id[..12]) is not { } project) {
			return null;
		}

		try {
			var relative = Encoding.UTF8.GetString(FromBase64Url(id[13..]));
			var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(project.Folder, relative.Replace('/', '\\')));

			return full.StartsWith(project.Folder + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
				&& full.EndsWith(WorkerFile.Extension, StringComparison.OrdinalIgnoreCase)
				&& File.Exists(full)
					? new PhoneWorker(project, id, full, relative)
					: null;
		}
		catch (Exception exception) when (exception is FormatException or ArgumentException or NotSupportedException or PathTooLongException) {
			return null;
		}
	}

	// A running worker's path back to its id (for the runs list); null when no project holds it.
	public async Task<PhoneWorker?> FindByPathAsync(string path, CancellationToken token) {
		var full = System.IO.Path.GetFullPath(path);

		foreach (var project in await ListAsync(token).ConfigureAwait(false)) {
			if (full.StartsWith(project.Folder + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
				var relative = System.IO.Path.GetRelativePath(project.Folder, full).Replace('\\', '/');
				return new PhoneWorker(project, project.Id + "." + Base64Url(Encoding.UTF8.GetBytes(relative)), full, relative);
			}
		}

		return null;
	}

	private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

	private static byte[] FromBase64Url(string text) {
		var padded = text.Replace('-', '+').Replace('_', '/');
		return Convert.FromBase64String(padded + new string('=', (4 - padded.Length % 4) % 4));
	}

	// The file as it is on disk now; read again only when it changed (the Workers list's own saves are what changes it).
	public WorkerFile? Load(string path) {
		try {
			var info = new FileInfo(path);

			lock (gate) {
				if (loaded.TryGetValue(path, out var kept) && kept.Written == info.LastWriteTimeUtc && kept.Length == info.Length) {
					return kept.File;
				}
			}

			var file = WorkerFile.Load(path);

			lock (gate) {
				loaded[path] = (info.LastWriteTimeUtc, info.Length, file);

				if (loaded.Count > MaxWorkers * 2) {
					loaded.Clear();
				}
			}

			return file;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return null;
		}
	}

	// --- JSON ------------------------------------------------------------------------

	public async Task<(int, string)> ListJsonAsync(CancellationToken token) {
		var array = new JsonArray();

		foreach (var project in await ListAsync(token).ConfigureAwait(false)) {
			var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["workers"] = 0, ["running"] = 0, ["waiting"] = 0, ["failed"] = 0 };

			foreach (var worker in await WorkersOfAsync(project, token).ConfigureAwait(false)) {
				counts["workers"]++;

				if (Load(worker.Path) is { } file) {
					switch (StateOf(file, context.Runs.IsRunning(worker.Path))) {
						case "running": counts["running"]++; break;
						case "waiting" or "paused": counts["waiting"]++; break;
						case "failed": counts["failed"]++; break;
					}
				}
			}

			array.Add(new JsonObject {
				["id"] = project.Id,
				["name"] = project.Name,
				["workers"] = counts["workers"],
				["running"] = counts["running"],
				["waiting"] = counts["waiting"],
				["failed"] = counts["failed"]
			});
		}

		return PhoneJson.Reply(200, new JsonObject { ["projects"] = array });
	}

	// The home-screen widget's whole answer (Alexander.UI.Mobile\widget): totals over every project, and the names of up to three workers that
	// are running / waiting for the user. Nothing in it moves with the clock, so the relay agent pushes it only when something really changed.
	public async Task<(int, string)> WidgetJsonAsync(CancellationToken token) {
		int projects = 0, workers = 0, running = 0, waiting = 0, failed = 0;
		var runningNames = new List<string>();
		var waitingNames = new List<string>();

		foreach (var project in await ListAsync(token).ConfigureAwait(false)) {
			projects++;

			foreach (var worker in await WorkersOfAsync(project, token).ConfigureAwait(false)) {
				workers++;

				if (Load(worker.Path) is not { } file) {
					continue;
				}

				var name = System.IO.Path.GetFileNameWithoutExtension(worker.Path);

				switch (StateOf(file, context.Runs.IsRunning(worker.Path))) {
					case "running": running++; runningNames.Add(name); break;
					case "waiting" or "paused": waiting++; waitingNames.Add(name); break;
					case "failed": failed++; break;
				}
			}
		}

		JsonArray Few(List<string> names) {
			var array = new JsonArray();

			foreach (var name in names.Order(StringComparer.OrdinalIgnoreCase).Take(3)) {
				array.Add(PhoneJson.Clip(name, 40));
			}

			return array;
		}

		return PhoneJson.Reply(200, new JsonObject {
			["projects"] = projects,
			["workers"] = workers,
			["running"] = running,
			["waiting"] = waiting,
			["failed"] = failed,
			["runningNames"] = Few(runningNames),
			["waitingNames"] = Few(waitingNames)
		});
	}

	public async Task<(int, string)> WorkersJsonAsync(string projectId, CancellationToken token) {
		if ((await ListAsync(token).ConfigureAwait(false)).FirstOrDefault(project => project.Id == projectId) is not { } found) {
			return (404, PhoneJson.Error("no such project"));
		}

		var workers = await WorkersOfAsync(found, token).ConfigureAwait(false);
		var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var files = new Dictionary<string, WorkerFile>(StringComparer.OrdinalIgnoreCase);

		foreach (var worker in workers) {
			if (Load(worker.Path) is { } file) {
				files[worker.Path] = file;

				// Sub-workers of an AI step's other conversation versions aren't shown until that version is current again.
				foreach (var name in WorkerFile.OtherVersionSubs(file)) {
					hidden.Add(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(worker.Path)!, name));
				}
			}
		}

		var array = new JsonArray();

		foreach (var worker in workers.Where(worker => files.ContainsKey(worker.Path) && !hidden.Contains(worker.Path))) {
			array.Add(Item(worker, files[worker.Path]));
		}

		return PhoneJson.Reply(200, new JsonObject { ["project"] = new JsonObject { ["id"] = found.Id, ["name"] = found.Name }, ["workers"] = array });
	}

	private JsonObject Item(PhoneWorker worker, WorkerFile file) {
		var running = context.Runs.IsRunning(worker.Path);
		var summary = WorkerSummary.Of(file);
		var folder = System.IO.Path.GetDirectoryName(worker.Relative.Replace('/', '\\'))?.Replace('\\', '/') ?? "";

		return new JsonObject {
			["id"] = worker.Id,
			["name"] = NameOf(worker, file),
			["folder"] = folder,
			["parent"] = file.Parent is { Length: > 0 } parent ? System.IO.Path.GetFileNameWithoutExtension(parent) : null,
			["state"] = StateOf(file, running),
			["disabled"] = file.Disabled,
			["running"] = running,
			["lastRun"] = PhoneJson.Time(summary.LastRun),
			["lastResult"] = file.LastResult,
			["errors"] = summary.Errors,
			["todos"] = summary.Todos,
			["questions"] = summary.Questions,
			["risky"] = PhoneRuns.Risks(file).Count > 0
		};
	}

	internal static string NameOf(PhoneWorker worker, WorkerFile file) => System.IO.Path.GetFileNameWithoutExtension(worker.Path);

	internal static string StateOf(WorkerFile file, bool running) {
		if (running) {
			return "running";
		}

		if (file.Disabled) {
			return "off";
		}

		if (file.IsPaused) {
			return "paused";
		}

		return WorkerSummary.Of(file).Questions > 0 ? "waiting"
			: file.Failed ? "failed"
			: file.LastResult is null ? "idle"
			: "ok";
	}

	public async Task<(int, string)> DetailJsonAsync(string id, CancellationToken token) {
		if (await ResolveAsync(id, token).ConfigureAwait(false) is not { } worker || Load(worker.Path) is not { } file) {
			return (404, PhoneJson.Error("no such worker"));
		}

		var running = context.Runs.IsRunning(worker.Path);
		var item = Item(worker, file);
		var commands = new JsonArray();

		for (var index = 0; index < file.Commands.Count && index < MaxCommands; index++) {
			var command = file.Commands[index];
			var kind = command.IsAi ? "ai" : command.IsWorker ? "worker" : command.IsCall ? "call" : command.IsFolder ? "folder" : command.IsVariable ? "variable" : "command";

			var questions = new JsonArray();

			for (var number = 0; number < (command.Questions?.Count ?? 0); number++) {
				var question = command.Questions![number];

				questions.Add(new JsonObject {
					["i"] = number,
					["text"] = PhoneJson.Clip(question.Text, 1000),
					["answer"] = question.IsAnswered ? PhoneJson.Clip(question.Answer, 1000) : null,
					["guessed"] = question.Guessed
				});
			}

			var todos = new JsonArray();

			foreach (var todo in command.Todos ?? []) {
				todos.Add(new JsonObject { ["text"] = PhoneJson.Clip(todo.Text, 300), ["done"] = todo.Done });
			}

			commands.Add(new JsonObject {
				["index"] = index,
				["kind"] = kind,
				["text"] = PhoneJson.Clip(command.Render(), 1500),
				["next"] = command.Next,
				["exit"] = command.LastExitCode,
				["ran"] = PhoneJson.Time(command.LastRun),
				["output"] = command.OutputCleared || command.LastOutput is null ? "" : PhoneJson.Clip(command.LastOutput, MaxOutput),
				["questions"] = questions,
				["todos"] = todos,
				["pendingReply"] = command.PendingReply is { Length: > 0 } reply ? PhoneJson.Clip(reply, 1000) : null
			});
		}

		item["permissions"] = file.EffectivePermissions.Names();
		item["risks"] = new JsonArray(PhoneRuns.Risks(file).Select(risk => (JsonNode)JsonValue.Create(risk)!).ToArray());
		item["paused"] = file.IsPaused;
		item["resumeAt"] = file.ResumeAt;
		item["truncated"] = file.Commands.Count > MaxCommands;
		item["commands"] = commands;
		item["project"] = new JsonObject { ["id"] = worker.Project.Id, ["name"] = worker.Project.Name };

		if (running) {
			item["runningSince"] = PhoneJson.Time(file.RunningSince);
		}

		return PhoneJson.Reply(200, item);
	}
}
