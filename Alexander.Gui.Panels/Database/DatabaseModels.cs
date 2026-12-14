using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Database;

// What the panel keeps between runs (and across hot reloads): which database is open, which
// tab, the table, each database's relation fan, recent searches, the chart's settings.
internal sealed class DatabaseState {
	public string? File { get; set; }

	// The tab that was open before the tabs became a dock (Dock below): shown once when there is no Dock yet.
	public string? Tab { get; set; }
	public string? Table { get; set; }

	// How the tabs are grouped (the MiniDock's layout): which tabs sit together, in what order, which is open,
	// how the groups are split and sized.
	public string? Dock { get; set; }

	// The Table view's toggle. True (Selected): a bubble clicked on the Visualizer becomes the table the view shows (the
	// Table box follows). False (Active): the view stays on the Table box's table and the bubble is only marked.
	public bool FollowSelected { get; set; } = true;

	// The database opened last in each folder (a folder can hold several .adb files).
	public Dictionary<string, string> FolderChoices { get; set; } = [];

	public double Unit { get; set; } = 130;
	public List<string> Searches { get; set; } = [];
	public Dictionary<string, List<FanNode>> Fans { get; set; } = [];

	// The visualizer's sub graphs, by database: the bubbles that were opened (or, for the ones that start open, closed)
	// with their +/- - their ids flip from how they start - and the version each worker's graph shows (by the
	// worker database's file).
	public Dictionary<string, List<string>> Flipped { get; set; } = [];
	public Dictionary<string, long> Versions { get; set; } = [];
	public ChartState Chart { get; set; } = new();

	// How wide the columns were dragged to: by table, then by field (the TableView's Widths).
	public Dictionary<string, Dictionary<string, double>> ColumnWidths { get; set; } = [];
}

internal sealed class ChartState {
	public string Kind { get; set; } = "Bar";
	public string? By { get; set; }
	public string Aggregate { get; set; } = "Count";
	public string? Value { get; set; }
	public int Top { get; set; } = 12;
}

// The database as the db.info call describes it.
internal sealed class ColumnInfo {
	public string Name { get; init; } = "";
	public string Type { get; init; } = "text";
	public bool Required { get; init; }
	public bool Unique { get; init; }
	public string? References { get; init; }

	public bool IsNumber => Type is "integer" or "number";
}

internal sealed class TableInfo {
	public string Name { get; init; } = "";
	public int Rows { get; set; }
	public string? Display { get; init; }
	public string? Label { get; init; }

	// The concept or service this table belongs to (null: not grouped).
	public string? Group { get; init; }
	public List<ColumnInfo> Columns { get; init; } = [];

	// Every way this table's rows match another table's: a reference column (either way round) or a key link.
	public List<MatchRuleInfo> Rules { get; init; } = [];

	public ColumnInfo? Column(string name) => Columns.FirstOrDefault(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

	// "id" or a column: the fields a key can be put on.
	public List<string> Fields => ["id", .. Columns.Select(column => column.Name)];
}

internal sealed record RelationInfo(string From, string Column, string To, int Links, int Dangling);

// This table's Field equals Other's OtherField: the rows that have the same value there match. Kind: reference | key.
internal sealed record MatchRuleInfo(string Field, string Other, string OtherField, string Kind) {
	public bool IsKey => Kind == "key";
	public bool Same(string field, string other, string otherField) =>
		Field.Equals(field, StringComparison.OrdinalIgnoreCase) && Other.Equals(other, StringComparison.OrdinalIgnoreCase) && OtherField.Equals(otherField, StringComparison.OrdinalIgnoreCase);
}

// Two fields matched by hand (a "key" on each).
internal sealed record KeyLinkInfo(string Table, string Field, string Target, string TargetField);

// A table shown under one row: its rows that match the row, through Field = Other.OtherField.
internal sealed record AttachInfo(string Field, string Other, string OtherField, string Kind, int Count);

internal sealed record DatabaseFile(string Name, string Path);

internal sealed class DatabaseInfo {
	public string File { get; init; } = "";
	public string Folder { get; init; } = "";
	public bool Exists { get; init; }
	public string Name { get; init; } = "";

	// "alexander" / "panel": made from the application's state (rebuilt, so edits aren't kept); null: an ordinary database.
	public string? Kind { get; init; }
	public List<TableInfo> Tables { get; init; } = [];
	public List<RelationInfo> Relations { get; init; } = [];
	public List<KeyLinkInfo> Keys { get; init; } = [];
	public List<DatabaseFile> Files { get; init; } = [];

	public TableInfo? Table(string? name) => name is null ? null : Tables.FirstOrDefault(table => table.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

	public static DatabaseInfo From(JsonObject json) {
		var info = new DatabaseInfo {
			File = (string?)json["file"] ?? "",
			Folder = (string?)json["folder"] ?? "",
			Exists = (bool?)json["exists"] ?? false,
			Name = (string?)json["name"] ?? "",
			Kind = json["kind"] is JsonValue { } kind && kind.TryGetValue<string>(out var kindName) && kindName.Length > 0 ? kindName : null
		};

		foreach (var node in json["tables"] as JsonArray ?? []) {
			if (node is not JsonObject table) {
				continue;
			}

			var parsed = new TableInfo {
				Name = (string?)table["name"] ?? "",
				Rows = (int?)table["rows"] ?? 0,
				Display = (string?)table["display"],
				Label = (string?)table["label"],
				Group = table["group"] is JsonValue { } group && group.TryGetValue<string>(out var groupName) && groupName.Length > 0 ? groupName : null
			};

			foreach (var columnNode in table["columns"] as JsonArray ?? []) {
				if (columnNode is JsonObject column) {
					parsed.Columns.Add(new ColumnInfo {
						Name = (string?)column["name"] ?? "",
						Type = (string?)column["type"] ?? "text",
						Required = (bool?)column["required"] ?? false,
						Unique = (bool?)column["unique"] ?? false,
						References = (string?)column["references"]
					});
				}
			}

			foreach (var ruleNode in table["rules"] as JsonArray ?? []) {
				if (ruleNode is JsonObject rule) {
					parsed.Rules.Add(new MatchRuleInfo((string?)rule["field"] ?? "", (string?)rule["other"] ?? "", (string?)rule["otherField"] ?? "", (string?)rule["kind"] ?? "key"));
				}
			}

			info.Tables.Add(parsed);
		}

		foreach (var node in json["keys"] as JsonArray ?? []) {
			if (node is JsonObject key) {
				info.Keys.Add(new KeyLinkInfo((string?)key["table"] ?? "", (string?)key["field"] ?? "", (string?)key["target"] ?? "", (string?)key["targetField"] ?? ""));
			}
		}

		foreach (var node in json["relations"] as JsonArray ?? []) {
			if (node is JsonObject relation) {
				info.Relations.Add(new RelationInfo(
					(string?)relation["from"] ?? "",
					(string?)relation["column"] ?? "",
					(string?)relation["to"] ?? "",
					(int?)relation["links"] ?? 0,
					(int?)relation["dangling"] ?? 0));
			}
		}

		foreach (var node in json["files"] as JsonArray ?? []) {
			if (node is JsonObject file) {
				info.Files.Add(new DatabaseFile((string?)file["name"] ?? "", (string?)file["path"] ?? ""));
			}
		}

		return info;
	}
}

// What db.matches gives: the rows of another table that match one row.
internal sealed class MatchResult {
	public string Table { get; init; } = "";
	public string Field { get; init; } = "";
	public string OtherField { get; init; } = "";
	public int Total { get; init; }

	// A row made under the row gets Value in OtherField - not possible when that is the id.
	public bool CanAdd { get; init; }
	public JsonNode? Value { get; init; }
	public List<RowData> Rows { get; init; } = [];

	public static MatchResult From(JsonObject json) {
		var labels = json["labels"] as JsonObject;

		return new MatchResult {
			Table = (string?)json["table"] ?? "",
			Field = (string?)json["field"] ?? "",
			OtherField = (string?)json["otherField"] ?? "",
			Total = (int?)json["total"] ?? 0,
			CanAdd = (bool?)json["canAdd"] ?? false,
			Value = json["value"]?.DeepClone(),
			Rows = [.. (json["rows"] as JsonArray ?? []).OfType<JsonObject>().Select(row => RowData.From(row, labels))]
		};
	}
}

// One row as the db.rows call gives it: its id and its values as text-ready objects.
internal sealed class RowData {
	public long Id { get; init; }
	public Dictionary<string, JsonNode?> Values { get; init; } = new(StringComparer.OrdinalIgnoreCase);

	// {column: {id: name}} - what the reference columns point at.
	public JsonObject Labels { get; init; } = [];

	// The tables attached to this row (db.rows says; empty for a row from anywhere else).
	public List<AttachInfo> Attached { get; set; } = [];

	// What db.rows says is attached to a row: {rowId: [{field, other, otherField, kind, count}]}.
	public static List<AttachInfo> AttachedFrom(JsonObject? map, long id) {
		var list = new List<AttachInfo>();

		foreach (var node in map?[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonArray ?? []) {
			if (node is JsonObject attach) {
				list.Add(new AttachInfo((string?)attach["field"] ?? "", (string?)attach["other"] ?? "", (string?)attach["otherField"] ?? "", (string?)attach["kind"] ?? "key", (int?)attach["count"] ?? 0));
			}
		}

		return list;
	}

	public static RowData From(JsonObject row, JsonObject? labels) {
		var data = new RowData { Id = (long?)row["id"] ?? 0, Labels = labels ?? [] };

		foreach (var (key, value) in row["values"] as JsonObject ?? []) {
			data.Values[key] = value?.DeepClone();
		}

		return data;
	}

	public JsonNode? Get(string column) => Values.GetValueOrDefault(column);

	// A value as plain text ("" for none).
	public string Text(string column) => Display(Get(column));

	// The name of the row a reference column points at, if the labels have it.
	public string? LabelOf(string column) {
		var id = Text(column);
		return id.Length > 0 && Labels[column] is JsonObject map && (string?)map[id] is { } label ? label : null;
	}

	public static string Display(JsonNode? node) {
		if (node is not JsonValue value) {
			return "";
		}

		return value.GetValueKind() switch {
			System.Text.Json.JsonValueKind.True => "true",
			System.Text.Json.JsonValueKind.False => "false",
			System.Text.Json.JsonValueKind.String => value.GetValue<string>(),
			System.Text.Json.JsonValueKind.Null => "",
			_ => value.ToJsonString()
		};
	}
}
