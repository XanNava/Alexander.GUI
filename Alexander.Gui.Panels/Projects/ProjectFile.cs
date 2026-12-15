using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Projects;

// A project file (.apj): a database (the same JSON file as an .adb, "format": "alexander-database", "kind": "project") with three tables the
// Projects panel works on - and that the Database panel can open as they are:
//   Users     who the project is for: `user` is the id of one of the Users panel's users (a relay token's id - never the token), `name` what they
//             were called when they were added (so the list still reads when that token is gone)
//   Workers   the workers the project uses: `path` is the .wrk file (relative to the project's folder when it is inside it, else the full path),
//             `share` = shown to the project's users (on by default; only an explicit false turns it off)
//   Tasks     what there is to do: title, status (todo / doing / blocked / done), who (a Users row), which worker (a Workers row), due, notes
// Writing goes through the Core's db.* calls (the Shells share the file and lock it); reading here is direct and needs no Shell, so the sharing
// code in the phone / friends layer can look at every project without one. Nothing in this file is secret: a user is an id, a worker a path.
internal sealed record ProjectUser(long Id, string User, string Name, string? Added);

internal sealed record ProjectWorker(long Id, string Path, string Name, bool Share, string? Added);

internal sealed record ProjectTask(long Id, string Title, string Status, long? Assignee, string? Due, long? Worker, string Notes);

internal sealed class ProjectData {
	public string File { get; init; } = "";
	public string Name { get; init; } = "";
	public DateTime Modified { get; init; }
	public List<ProjectUser> Users { get; } = [];
	public List<ProjectWorker> Workers { get; } = [];
	public List<ProjectTask> Tasks { get; } = [];

	public string Folder => System.IO.Path.GetDirectoryName(File) ?? "";

	public string Title => Name.Length > 0 ? Name : System.IO.Path.GetFileNameWithoutExtension(File);

	// The project's workers as full paths, in the order listed (only the ones whose `share` is not off when sharingOnly).
	public List<string> WorkerPaths(bool sharingOnly) => [.. Workers
		.Where(worker => !sharingOnly || worker.Share)
		.Select(worker => ProjectFile.ResolvePath(Folder, worker.Path))
		.Where(path => path.Length > 0)];
}

internal static class ProjectFile {
	public const string Extension = ".apj";
	public const string Kind = "project";
	public const string Format = "alexander-database";

	public const string UsersTable = "Users";
	public const string WorkersTable = "Workers";
	public const string TasksTable = "Tasks";
	public const string Group = "Project";

	public static readonly string[] Statuses = ["todo", "doing", "blocked", "done"];

	private const long MaxBytes = 8L * 1024 * 1024;

	public static bool IsProjectPath(string? path) => path is not null && path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

	// "todo" for anything it doesn't know (a task typed in the Database panel).
	public static string NormalizeStatus(string? status) =>
		Statuses.FirstOrDefault(known => known.Equals(status?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Statuses[0];

	public static string Today() => DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

	// The db.load payload of a new, empty project: the three tables, no rows. Tasks point at Users (who) and Workers (which worker).
	public static JsonObject NewPayload(string file, string name) => new() {
		["file"] = file,
		["name"] = name,
		["kind"] = Kind,
		["tables"] = new JsonArray(
			Table(UsersTable, "name", [Column("user", "text", required: true, unique: true), Column("name", "text"), Column("added", "date")]),
			Table(WorkersTable, "name", [Column("path", "text", required: true, unique: true), Column("name", "text"), Column("share", "boolean"), Column("added", "date")]),
			Table(TasksTable, "title", [
				Column("title", "text", required: true),
				Column("status", "text"),
				Column("assignee", "integer", references: UsersTable),
				Column("worker", "integer", references: WorkersTable),
				Column("due", "date"),
				Column("notes", "text")]))
	};

	private static JsonObject Table(string name, string display, JsonObject[] columns) => new() {
		["name"] = name,
		["group"] = Group,
		["display"] = display,
		["columns"] = new JsonArray([.. columns.Select(column => (JsonNode)column)]),
		["rows"] = new JsonArray()
	};

	private static JsonObject Column(string name, string type, bool required = false, bool unique = false, string? references = null) {
		var column = new JsonObject { ["name"] = name, ["type"] = type };

		if (required) {
			column["required"] = true;
		}

		if (unique) {
			column["unique"] = true;
		}

		if (references is not null) {
			column["references"] = references;
		}

		return column;
	}

	// --- where a worker is ---------------------------------------------------------------------------------------

	// What goes in the Workers table for a worker: the path from the project's folder (with /) when it is inside it, else the full path.
	public static string StorePath(string projectFolder, string workerPath) {
		var folder = System.IO.Path.GetFullPath(projectFolder).TrimEnd('\\', '/');
		var full = System.IO.Path.GetFullPath(workerPath);

		return full.StartsWith(folder + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
			? System.IO.Path.GetRelativePath(folder, full).Replace('\\', '/')
			: full;
	}

	// The full path a stored one means; "" when it is empty or can't be one.
	public static string ResolvePath(string projectFolder, string stored) {
		var text = stored.Trim();

		if (text.Length == 0) {
			return "";
		}

		try {
			return System.IO.Path.IsPathRooted(text)
				? System.IO.Path.GetFullPath(text)
				: System.IO.Path.GetFullPath(System.IO.Path.Combine(projectFolder, text.Replace('/', System.IO.Path.DirectorySeparatorChar)));
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			return "";
		}
	}

	// --- reading -----------------------------------------------------------------------------------------------------

	// The project in a file; null when it is missing, too big or not an Alexander database. A table that is missing (the file was made by hand)
	// is an empty one, so the panel still opens it.
	public static ProjectData? Read(string path) {
		try {
			var info = new FileInfo(path);

			if (!info.Exists || info.Length > MaxBytes) {
				return null;
			}

			using var document = JsonDocument.Parse(System.IO.File.ReadAllBytes(path), new JsonDocumentOptions { AllowTrailingCommas = true });
			var root = document.RootElement;

			if (root.ValueKind != JsonValueKind.Object || Text(root, "format") != Format) {
				return null;
			}

			var project = new ProjectData { File = System.IO.Path.GetFullPath(path), Name = Text(root, "name") ?? "", Modified = info.LastWriteTimeUtc };

			if (!root.TryGetProperty("tables", out var tables) || tables.ValueKind != JsonValueKind.Array) {
				return project;
			}

			foreach (var table in tables.EnumerateArray()) {
				if (Text(table, "name") is not { } name || !table.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) {
					continue;
				}

				foreach (var row in rows.EnumerateArray()) {
					if (Whole(row, "id") is not { } id) {
						continue;
					}

					if (name.Equals(UsersTable, StringComparison.OrdinalIgnoreCase)) {
						if (Text(row, "user") is { Length: > 0 } user) {
							project.Users.Add(new ProjectUser(id, user, Text(row, "name") ?? "", Text(row, "added")));
						}
					}
					else if (name.Equals(WorkersTable, StringComparison.OrdinalIgnoreCase)) {
						if (Text(row, "path") is { Length: > 0 } workerPath) {
							var share = row.TryGetProperty("share", out var flag) && flag.ValueKind == JsonValueKind.False ? false : true;
							project.Workers.Add(new ProjectWorker(id, workerPath, Text(row, "name") ?? "", share, Text(row, "added")));
						}
					}
					else if (name.Equals(TasksTable, StringComparison.OrdinalIgnoreCase)) {
						project.Tasks.Add(new ProjectTask(id, Text(row, "title") ?? "", NormalizeStatus(Text(row, "status")), Whole(row, "assignee"), Text(row, "due"), Whole(row, "worker"), Text(row, "notes") ?? ""));
					}
				}
			}

			return project;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) {
			return null;
		}
	}

	private static string? Text(JsonElement element, string name) =>
		element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	private static long? Whole(JsonElement element, string name) =>
		element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}

// The Projects panel's saved state (Host.SaveState("projects")): the project files it has been told about, so the sharing code can find one that sits in
// a folder nobody else knows (the phone's projects are only the Folders filters and the folders a Workers list has an order for), and which is open.
public sealed class ProjectsState {
	public const string Key = "projects";

	public List<string> Files { get; set; } = [];
	public string? Current { get; set; }
	public string Tab { get; set; } = "tasks";
	public bool HideDone { get; set; }
}
