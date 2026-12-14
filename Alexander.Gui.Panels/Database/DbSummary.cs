using System.Text.Json;

namespace Alexander.Gui.Panels.Database;

// What a database file is made of - its tables (with their group), columns, references, key links and
// settings - read straight from the .adb (JSON), without a Shell and without the rows: the Folders panel
// shows a database as an expandable item with these as its sub items. Rows are only counted.
internal sealed record DbColumnSummary(string Name, string Type, bool Required, bool Unique, string? References);

internal sealed record DbTableSummary(string Name, string? Group, string? Display, int Rows, List<DbColumnSummary> Columns);

internal sealed record DbLinkSummary(string Table, string Field, string Target, string TargetField);

// A panel database the Alexander database knows about (a row of its Panels table).
internal sealed record DbPanelLink(string Title, string Kind, string File, bool Open);

// A worker database the Alexander database knows about (a row of its Workers table): the worker, its .wrk file, the
// database that holds it, whether it is turned off, and its current version and how many versions it has.
internal sealed record DbWorkerLink(string Name, string Worker, string File, bool Disabled, long Version, long Versions);

internal sealed record DbSummary(
	string File,
	string Name,
	string? Kind,
	DateTime Created,
	DateTime Modified,
	long Bytes,
	List<DbTableSummary> Tables,
	List<DbLinkSummary> KeyLinks,
	int Attachments,
	List<DbPanelLink> PanelDatabases,
	List<DbWorkerLink> WorkerDatabases) {

	public const string Extension = ".adb";

	// A project file (Projects\ProjectFile.cs) is a database of its own kind: the same JSON, listed in the Folders tree beside the .adb files.
	public const string ProjectExtension = ".apj";

	public static readonly string[] Extensions = [Extension, ProjectExtension];

	public int TotalRows => Tables.Sum(table => table.Rows);

	// The tables' groups in the order they first appear, the Keys group (the root) first.
	public List<string> Groups => [.. Tables
		.Select(table => table.Group ?? "")
		.Distinct(StringComparer.OrdinalIgnoreCase)
		.OrderBy(group => group.Equals(AlexanderStateDb.KeysGroup, StringComparison.OrdinalIgnoreCase) ? 0 : 1)];

	// Every reference column: "Orders.customer -> Customers".
	public IEnumerable<(string From, string Column, string To)> References => Tables
		.SelectMany(table => table.Columns.Where(column => column.References is not null).Select(column => (table.Name, column.Name, column.References!)));

	// Null when the file is missing or isn't a database.
	public static DbSummary? Read(string path) {
		try {
			var info = new FileInfo(path);

			if (!info.Exists) {
				return null;
			}

			using var document = JsonDocument.Parse(System.IO.File.ReadAllBytes(path), new JsonDocumentOptions { AllowTrailingCommas = true });
			var root = document.RootElement;

			if (root.ValueKind != JsonValueKind.Object || Text(root, "format") != "alexander-database") {
				return null;
			}

			var tables = new List<DbTableSummary>();
			var panels = new List<DbPanelLink>();
			var workerLinks = new List<DbWorkerLink>();

			if (root.TryGetProperty("tables", out var tableArray) && tableArray.ValueKind == JsonValueKind.Array) {
				foreach (var table in tableArray.EnumerateArray()) {
					var columns = new List<DbColumnSummary>();

					if (table.TryGetProperty("columns", out var columnArray) && columnArray.ValueKind == JsonValueKind.Array) {
						foreach (var column in columnArray.EnumerateArray()) {
							columns.Add(new DbColumnSummary(
								Text(column, "name") ?? "?",
								Text(column, "type") ?? "text",
								Flag(column, "required"),
								Flag(column, "unique"),
								Text(column, "references")));
						}
					}

					var rows = table.TryGetProperty("rows", out var rowArray) && rowArray.ValueKind == JsonValueKind.Array ? rowArray.GetArrayLength() : 0;
					var name = Text(table, "name") ?? "?";
					tables.Add(new DbTableSummary(name, Text(table, "group"), Text(table, "display"), rows, columns));

					// Its Workers table says where each worker's own database is.
					if (name.Equals(AlexanderStateDb.WorkersTable, StringComparison.OrdinalIgnoreCase) && rowArray.ValueKind == JsonValueKind.Array) {
						foreach (var row in rowArray.EnumerateArray()) {
							if (Text(row, "db") is { Length: > 0 } workerFile) {
								workerLinks.Add(new DbWorkerLink(Text(row, "name") ?? "", Text(row, "file") ?? "", workerFile, Flag(row, "disabled"), Whole(row, "version"), Whole(row, "versions")));
							}
						}
					}

					// The Alexander database's Panels table says where each panel's own database is.
					if (name.Equals(AlexanderStateDb.PanelsTable, StringComparison.OrdinalIgnoreCase) && rowArray.ValueKind == JsonValueKind.Array) {
						foreach (var row in rowArray.EnumerateArray()) {
							if (Text(row, "db") is { Length: > 0 } file) {
								panels.Add(new DbPanelLink(Text(row, "title") ?? "", Text(row, "kind") ?? "", file, Flag(row, "open")));
							}
						}
					}
				}
			}

			var links = new List<DbLinkSummary>();

			if (root.TryGetProperty("keyLinks", out var linkArray) && linkArray.ValueKind == JsonValueKind.Array) {
				foreach (var link in linkArray.EnumerateArray()) {
					links.Add(new DbLinkSummary(Text(link, "table") ?? "?", Text(link, "field") ?? "?", Text(link, "target") ?? "?", Text(link, "targetField") ?? "?"));
				}
			}

			var attachments = root.TryGetProperty("attachments", out var attachmentArray) && attachmentArray.ValueKind == JsonValueKind.Array ? attachmentArray.GetArrayLength() : 0;

			return new DbSummary(
				path,
				Text(root, "name") ?? Path.GetFileNameWithoutExtension(path),
				Text(root, "kind"),
				Date(root, "created"),
				Date(root, "modified"),
				info.Length,
				tables,
				links,
				attachments,
				panels,
					workerLinks);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return null;
		}
	}

	private static string? Text(JsonElement element, string name) {
		return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
	}

	private static long Whole(JsonElement element, string name) {
		return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;
	}

	private static bool Flag(JsonElement element, string name) {
		return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
	}

	private static DateTime Date(JsonElement element, string name) {
		return DateTime.TryParse(Text(element, name), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var date) ? date : default;
	}
}
