using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels.Database;

// The application's own state, kept as databases the Database panel can show (and the Folders panel lists):
//
//   Alexander.adb                    the root: Keys (every table of this database, with its group - and every
//                                    panel database), Panels (one row per panel there is: where it sits, whether it
//                                    is open, which database holds it) and Settings (the settings and state files).
//   panels\<kind>-<id>.adb           one database per panel instance, made when the panel opens and kept when it
//                                    closes or moves (its row in Panels says open / closed, tab group and position).
//                                    Its groups: Output (OutputLines), Commands, UI (UiElements), State (the panel's
//                                    fields), Settings - and more when the panel has them (Session for a command window).
//   workers\<name>-<hash>.adb        one database per worker (.wrk file), listed in the Workers table of Alexander.adb: its
//                                    versions, steps and what the steps returned in each version (AlexanderStateDb.Workers.cs).
//
// Every database of these has a Keys table: one row for each of its tables (name, group, what it holds) and, in
// the Alexander database, for each panel database. Every other table points at its own row there (the `key`
// column), so Keys is the root of the relation fan: groups don't have to reference one another, they meet at Keys.
//
// Where it comes from: the GUI can't be asked about its panels through the panel interface, but it can describe
// itself - the state snapshot (a file named state-request is written, app-state.json comes back, see ARCHITECTURE
// section 8). This reads that, works out the tables and hands each database to the Core's db.load, which writes the
// whole file at once (and nothing at all when it is the same as before). It runs when a special database is opened
// or refreshed, not on a timer: the snapshot is the GUI looking at everything it holds.
internal static partial class AlexanderStateDb {
	public const string KeysTable = "Keys";
	public const string KeysGroup = "Keys";
	public const string MetaTable = "Meta";
	public const string PanelsTable = "Panels";
	public const string AlexanderKind = "alexander";
	public const string PanelKind = "panel";

	// Not rebuilt again within this time unless asked (the refresh button, the Rebuild menu).
	private static readonly TimeSpan MinGap = TimeSpan.FromSeconds(20);

	// A panel that has been closed this long loses its row and its database (they are made from the app's state: nothing of the user's).
	private static readonly TimeSpan KeepClosed = TimeSpan.FromDays(14);

	private const int MaxLines = 1500;
	private const int MaxRows = 500;

	private static readonly SemaphoreSlim Gate = new(1, 1);
	private static DateTime lastSync = DateTime.MinValue;

	private static string AppData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander");

	public static string DatabasesFolder => Path.Combine(AppData, "databases");
	public static string AlexanderFile => Path.Combine(DatabasesFolder, "Alexander.adb");
	public static string PanelsFolder => Path.Combine(DatabasesFolder, "panels");

	public static bool IsAlexander(string path) => SameFile(path, AlexanderFile);

	public static bool IsPanelDatabase(string path) {
		return path.EndsWith(DbSummary.Extension, StringComparison.OrdinalIgnoreCase)
			&& Path.GetDirectoryName(Path.GetFullPath(path)) is { } directory
			&& SameFile(directory, PanelsFolder);
	}

	public static bool IsSpecial(string path) => IsAlexander(path) || IsPanelDatabase(path) || IsWorkerDatabase(path);

	private static bool SameFile(string a, string b) {
		return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
	}

	// --- syncing ---------------------------------------------------------------------------------------

	public sealed record SyncResult(int Panels, int Databases, int Changed, bool Skipped) {
		public string Summary => Skipped
			? "The Alexander databases were rebuilt a moment ago."
			: $"Alexander databases rebuilt from the app's state: {Panels} panels, {Databases} databases, {Changed} changed.";
	}

	// Rebuilds Alexander.adb and the panel databases from the GUI's state. Throws InvalidOperationException (with a
	// message to show) when there's no ready Shell to write through or the GUI doesn't answer.
	public static async Task<SyncResult> SyncAsync(IPanelHost host, bool force, CancellationToken cancellationToken = default) {
		if (!force && DateTime.UtcNow - lastSync < MinGap) {
			return new SyncResult(0, 0, 0, Skipped: true);
		}

		await Gate.WaitAsync(cancellationToken);

		try {
			if (!force && DateTime.UtcNow - lastSync < MinGap) {
				return new SyncResult(0, 0, 0, Skipped: true);
			}

			if (!host.CommandWindows.Any(window => window.IsReady)) {
				throw new InvalidOperationException("The databases are written by a command window's Shell, and none is ready yet.");
			}

			var snapshot = await ReadSnapshotAsync(cancellationToken);
			var plan = await Task.Run(() => Build(snapshot), cancellationToken);
			var changed = 0;

			foreach (var database in plan.Databases) {
				var reply = await host.CallAsync("db.load", database.ToPayload().ToJsonString(), cancellationToken);

				if (JsonNode.Parse(reply ?? "{}") is JsonObject { } answer && answer["changed"] is JsonValue flag && flag.TryGetValue<bool>(out var did) && did) {
					changed++;
				}
			}

			foreach (var stale in plan.Delete) {
				try {
					File.Delete(stale);
					File.Delete(stale + ".bak");
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
					// Left for the next time.
				}
			}

			lastSync = DateTime.UtcNow;
			return new SyncResult(plan.Panels, plan.Databases.Count, changed, Skipped: false);
		}
		finally {
			Gate.Release();
		}
	}

	// Asks the GUI to write its snapshot (state-request -> app-state.json) and reads the new one.
	private static async Task<JsonNode> ReadSnapshotAsync(CancellationToken cancellationToken) {
		var folder = Path.Combine(AppData, "Gui");
		var snapshot = Path.Combine(folder, "app-state.json");
		var before = File.Exists(snapshot) ? File.GetLastWriteTimeUtc(snapshot) : DateTime.MinValue;

		Directory.CreateDirectory(folder);
		await File.WriteAllTextAsync(Path.Combine(folder, "state-request"), "Alexander databases", cancellationToken);

		var deadline = DateTime.UtcNow.AddSeconds(25);

		while (DateTime.UtcNow < deadline) {
			await Task.Delay(150, cancellationToken);

			if (File.Exists(snapshot) && File.GetLastWriteTimeUtc(snapshot) > before) {
				try {
					var text = await File.ReadAllTextAsync(snapshot, cancellationToken);
					return await Task.Run(() => ParseSnapshot(text), cancellationToken);
				}
				catch (IOException) {
					// Still being written: the next turn.
				}
			}
		}

		throw new InvalidOperationException("The GUI didn't answer its state request (app-state.json) in time.");
	}

	// The dump can name a property twice in one object (a map keyed by type name); JsonNode.Parse takes that text but throws
	// when the object is first used. So it is read as a document and made into nodes here, the last of two equal names counting.
	private static JsonNode ParseSnapshot(string text) {
		using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 256, AllowTrailingCommas = true });
		return ToNode(document.RootElement) ?? throw new InvalidOperationException("The GUI's state snapshot is empty.");
	}

	private static JsonNode? ToNode(JsonElement element) {
		switch (element.ValueKind) {
			case JsonValueKind.Object:
				var obj = new JsonObject();

				foreach (var property in element.EnumerateObject()) {
					obj[property.Name] = ToNode(property.Value);
				}

				return obj;

			case JsonValueKind.Array:
				var array = new JsonArray();

				foreach (var item in element.EnumerateArray()) {
					array.Add(ToNode(item));
				}

				return array;

			case JsonValueKind.String:
				return JsonValue.Create(element.GetString());

			case JsonValueKind.True:
				return JsonValue.Create(true);

			case JsonValueKind.False:
				return JsonValue.Create(false);

			case JsonValueKind.Number:
				return JsonNode.Parse(element.GetRawText());

			default:
				return null;
		}
	}

	// --- what the snapshot holds -----------------------------------------------------------------------------

	private sealed class PanelFacts {
		public string ContentId = "";
		public string Type = "";
		public string Kind = "";
		public string Title = "";
		public string? Folder;
		public int Group;
		public int Position;
		public bool Selected;
		public JsonObject Node = null!;
		public JsonObject? State;
		public string File = "";
	}

	private sealed record Previous(string ContentId, string Kind, string Title, string Type, string? Folder, long Group, long Position, bool Selected, string? Seen, string File);

	private sealed class BuildPlan {
		public List<Plan> Databases { get; } = [];
		public List<string> Delete { get; } = [];
		public int Panels { get; set; }
	}

	private static BuildPlan Build(JsonNode snapshot) {
		var app = snapshot["app"] as JsonObject ?? throw new InvalidOperationException("The GUI's state snapshot has no application in it.");
		var titles = new Dictionary<string, string>(StringComparer.Ordinal);
		var found = new List<PanelFacts>();
		var counter = new int[1];

		Walk(snapshot, app["dock"], 0, 0, false, found, new Dictionary<string, PanelFacts>(StringComparer.Ordinal), titles, counter);

		var states = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

		if (Deref(snapshot, Member(app["State"], "Panels")) is JsonArray panelStates) {
			foreach (var node in panelStates) {
				if (Deref(snapshot, node) is JsonObject state && Str(state["ContentId"]) is { Length: > 0 } id) {
					states[id] = state;
				}
			}
		}

		foreach (var panel in found) {
			states.TryGetValue(panel.ContentId, out panel.State);
			panel.Kind = KindOf(panel);
			panel.Title = titles.GetValueOrDefault(panel.ContentId) ?? Str(panel.State?["Title"]) ?? panel.Kind;
			panel.Folder = FolderOf(snapshot, panel);
			panel.File = Path.Combine(PanelsFolder, $"{Slug(panel.Kind)}-{ShortId(panel.ContentId)}{DbSummary.Extension}");
		}

		var plan = new BuildPlan { Panels = found.Count };
		var panelData = Deref(snapshot, Member(app["State"], "PanelData")) as JsonObject;
		var viewSettings = ReadJson(Path.Combine(AppData, "view-settings.json"));

		foreach (var panel in found) {
			plan.Databases.Add(BuildPanel(snapshot, panel, panelData, viewSettings));
		}

		plan.Databases.Add(BuildAlexander(found, panelData, plan));
		return plan;
	}

	// Finds the panels in the dock: every object with a ContentId. Which tab group it is in, and its place there, comes
	// from the TabGroup that holds it. The first full description of a panel wins (later ones are $ref links).
	private static void Walk(JsonNode root, JsonNode? node, int group, int position, bool selected, List<PanelFacts> found, Dictionary<string, PanelFacts> seen, Dictionary<string, string> titles, int[] groups) {
		switch (node) {
			case JsonObject obj:
				if (obj.Count == 1 && obj.ContainsKey("$ref")) {
					return;
				}

				if (Str(obj["ContentId"]) is { Length: > 0 } id && Str(obj["$type"]) is { } type) {
					if (seen.TryGetValue(id, out var existing)) {
						if (existing.Group == 0 && group > 0) {
							existing.Group = group;
							existing.Position = position;
							existing.Selected = selected;
						}

						return;
					}

					var facts = new PanelFacts { ContentId = id, Type = type, Group = group, Position = position, Selected = selected, Node = obj };
					seen[id] = facts;
					found.Add(facts);
					return;
				}

				var isGroup = Str(obj["$type"]) == "TabGroup";
				var here = isGroup ? ++groups[0] : group;
				var picked = isGroup ? Deref(root, obj["Selected"]) : null;

				foreach (var (key, child) in obj) {
					if (key == "titles" && child is JsonObject titleMap) {
						foreach (var (title, summary) in titleMap) {
							if (Str(Member(summary, "text")) is { } text) {
								titles[title] = text;
							}
						}
					}

					if (isGroup && key == "Items" && child is JsonArray items) {
						for (var index = 0; index < items.Count; index++) {
							var item = Deref(root, items[index]) ?? items[index];
							Walk(root, item, here, index, ReferenceEquals(item, picked), found, seen, titles, groups);
						}

						continue;
					}

					Walk(root, child, here, position, selected, found, seen, titles, groups);
				}

				break;

			case JsonArray array:
				foreach (var child in array) {
					Walk(root, child, group, position, selected, found, seen, titles, groups);
				}

				break;
		}
	}

	// "$.app.dock.lastDocumentGroup.Items[0].view" -> the node. Names in brackets are dictionary keys.
	private static JsonNode? Resolve(JsonNode root, string path) {
		if (!path.StartsWith('$')) {
			return null;
		}

		JsonNode? current = root;
		var at = 1;

		while (at < path.Length && current is not null) {
			if (path[at] == '.') {
				var end = path.IndexOfAny(['.', '['], at + 1);
				end = end < 0 ? path.Length : end;
				current = (current as JsonObject)?[path[(at + 1)..end]];
				at = end;
			}
			else if (path[at] == '[') {
				var end = path.IndexOf(']', at);

				if (end < 0) {
					return null;
				}

				var key = path[(at + 1)..end];
				current = int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
					? ((current as JsonArray) is { } array && index < array.Count ? array[index] : null)
					: (current as JsonObject)?[key];
				at = end + 1;
			}
			else {
				return null;
			}
		}

		return current;
	}

	// Follows {"$ref": "$.path"} links (a few hops).
	private static JsonNode? Deref(JsonNode root, JsonNode? node) {
		for (var hops = 0; hops < 8 && node is JsonObject { Count: 1 } link && Str(link["$ref"]) is { } path; hops++) {
			node = Resolve(root, path);
		}

		return node;
	}

	// A property of a node when it is an object (the snapshot is whatever the GUI holds: a name may stand on a list or a value).
	private static JsonNode? Member(JsonNode? node, string name) {
		return (node as JsonObject)?[name];
	}

	private static string? Str(JsonNode? node) {
		return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
	}

	private static string KindOf(PanelFacts panel) {
		if (Str(panel.State?["ViewId"]) is { Length: > 0 } view) {
			return view;
		}

		var parts = panel.ContentId.Split(':');

		return parts[0] switch {
			"panel" when parts.Length > 2 => parts[1],
			"explorer" => "folders",
			var other => other
		};
	}

	private static string ShortId(string contentId) {
		var last = contentId.Split(':')[^1];
		return last.Length > 8 ? last[..8] : last;
	}

	private static string Slug(string text) {
		var slug = Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
		return slug.Length == 0 ? "panel" : slug;
	}

	private static string? FolderOf(JsonNode root, PanelFacts panel) {
		var session = Deref(root, panel.Node["Session"]) as JsonObject;

		if (Str(Member(Deref(root, session?["State"]), "Folder")) is { Length: > 0 } live) {
			return live;
		}

		return Str(panel.State?["Folder"]) is { Length: > 0 } saved && saved != "None" ? saved : null;
	}

	// --- the databases ------------------------------------------------------------------------------------------

	private sealed record Column(string Name, string Type = "text", string? References = null);

	private sealed class Table(string name, string group, string about, params Column[] columns) {
		public string Name { get; } = name;
		public string Group { get; } = group;
		public string About { get; } = about;
		public string? Display { get; init; }
		public List<Column> Columns { get; } = [.. columns];
		public List<object?[]> Rows { get; } = [];

		public void Add(params object?[] values) => Rows.Add(values);
	}

	// One database to write: its tables, plus the rows of its Keys table that aren't tables of its own.
	private sealed class Plan(string file, string title, string kind) {
		public string File { get; } = file;
		public string Title { get; } = title;
		public string Kind { get; } = kind;
		public List<Table> Tables { get; } = [];
		public List<(string Table, string Group, string Kind, string Db, string About)> ExtraKeys { get; } = [];

		public Table Add(Table table) {
			Tables.Add(table);
			return table;
		}

		// db.load's payload. Keys first (it is the root: nothing it holds points anywhere), every other table with a
		// `key` column that points at its own row in Keys - row n of Keys is table n, as it is written.
		public JsonObject ToPayload() {
			var keys = new Table(KeysTable, KeysGroup, "Every table of this database with its group - the root", new Column("table"), new Column("group"), new Column("kind"), new Column("db"), new Column("about")) { Display = "table" };
			var all = new List<Table> { keys };
			all.AddRange(Tables);
			all.Add(MetaFor(File, all, keys.Display ?? "table"));

			foreach (var table in all) {
				keys.Add(table.Name, table.Group, "table", Title, table.About);
			}

			foreach (var (table, group, kind, db, about) in ExtraKeys) {
				keys.Add(table, group, kind, db, about);
			}

			var tables = new JsonArray();

			for (var index = 0; index < all.Count; index++) {
				var table = all[index];
				var columns = new JsonArray();

				foreach (var column in table.Columns) {
					columns.Add(ColumnJson(column));
				}

				if (index > 0) {
					columns.Add(ColumnJson(new Column("key", "integer", KeysTable)));
				}

				var rows = new JsonArray();

				foreach (var row in table.Rows) {
					var values = new JsonObject();

					for (var at = 0; at < table.Columns.Count && at < row.Length; at++) {
						if (ToNode(row[at]) is { } node) {
							values[table.Columns[at].Name] = node;
						}
					}

					// A row of Meta hangs from the Keys row of the table it is about; every other table's rows from its own.
					if (index > 0) {
						values["key"] = table.Name == MetaTable && row.Length > 0 && row[0] is string about ? all.FindIndex(other => other.Name.Equals(about, StringComparison.OrdinalIgnoreCase)) + 1 : index + 1;
					}

					rows.Add(values);
				}

				var entry = new JsonObject { ["name"] = table.Name, ["group"] = table.Group, ["columns"] = columns, ["rows"] = rows };

				if (table.Display is { Length: > 0 }) {
					entry["display"] = table.Display;
				}

				tables.Add(entry);
			}

			return new JsonObject { ["file"] = File, ["name"] = Title, ["kind"] = Kind, ["tables"] = tables };
		}

		private static JsonObject ColumnJson(Column column) {
			var json = new JsonObject { ["name"] = column.Name, ["type"] = column.Type };

			if (column.References is not null) {
				json["references"] = column.References;
			}

			return json;
		}

		private static JsonNode? ToNode(object? value) {
			return value switch {
				null => null,
				string text => JsonValue.Create(text),
				bool flag => JsonValue.Create(flag),
				int whole => JsonValue.Create((long)whole),
				long whole => JsonValue.Create(whole),
				double number => JsonValue.Create(number),
				DateTime date => JsonValue.Create(date.ToString("o", CultureInfo.InvariantCulture)),
				_ => JsonValue.Create(value.ToString() ?? "")
			};
		}
	}

	private static string Cut(string? text, int length) {
		text ??= "";
		return text.Length <= length ? text : text[..length] + "…";
	}

	// Output and commands are copied as they were shown; a key that was ever typed or printed isn't copied on.
	private static readonly Regex KeyLike = new(@"(--api-key(?:[= ]+)\S+|\bsk-[A-Za-z0-9_\-]{16,}|\bBearer\s+[A-Za-z0-9._\-]{16,}|\balx_[A-Za-z0-9_\-]{12,})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

	private static string Scrub(string? text, int length) => KeyLike.Replace(Cut(text, length), "(hidden)");

	// --- one panel's database ---------------------------------------------------------------------------------

	private static Plan BuildPanel(JsonNode root, PanelFacts panel, JsonObject? panelData, JsonObject? viewSettings) {
		var plan = new Plan(panel.File, $"Panel: {panel.Title}", PanelKind);

		var output = plan.Add(new Table("OutputLines", "Output", "The lines the panel has shown (a command window's output, or a panel's output log)",
			new Column("seq", "integer"), new Column("at", "date"), new Column("kind"), new Column("text")) { Display = "text" });

		var commands = plan.Add(new Table("Commands", "Commands", "The commands run in the panel (typed or echoed) and its history",
			new Column("seq", "integer"), new Column("at", "date"), new Column("text"), new Column("source")) { Display = "text" });

		var ui = plan.Add(new Table("UiElements", "UI", "The controls the panel holds, by the name its code gives them",
			new Column("name"), new Column("control"), new Column("size"), new Column("visibility"), new Column("text"), new Column("children")) { Display = "name" });

		var state = plan.Add(new Table("State", "State", "The panel's current values: the fields of its logic",
			new Column("name"), new Column("type"), new Column("value")) { Display = "name" });

		var settings = plan.Add(new Table("Settings", "Settings", "The panel's settings and what it saved",
			new Column("scope"), new Column("setting"), new Column("value")) { Display = "setting" });

		var logic = panel.Type switch {
			"HotPanel" => Deref(root, panel.Node["logic"]) as JsonObject,
			"CommandPanel" => Deref(root, (Deref(root, panel.Node["view"]) as JsonObject)?["logic"]) as JsonObject,
			_ => null
		};

		var commandSeq = 0;

		// A command window's output list; any other panel's output log (the pane under the panel).
		if (Deref(root, logic?["allLines"]) is JsonArray lines) {
			var seq = 0;

			foreach (var line in lines.TakeLast(MaxLines)) {
				if (Deref(root, line) is not JsonObject row) {
					continue;
				}

				var source = Deref(root, row["Source"]) as JsonObject;
				var kind = Str(source?["Kind"]) ?? "Line";
				var text = Str(source?["Text"]) ?? Str(row["shownText"]) ?? "";
				var at = Str(source?["At"]);

				output.Add(++seq, at, kind, Scrub(text, 2000));

				if (kind == "Echo") {
					commands.Add(++commandSeq, at, Scrub(text, 500), "echo");
				}
			}
		}
		else if (Str(Pick(root, logic, "host", "output", "pane", "Log")?["text"]) is { Length: > 0 } log) {
			var seq = 0;

			foreach (var line in log.Split('\n').TakeLast(MaxLines)) {
				output.Add(++seq, null, "Log", Scrub(line.TrimEnd('\r'), 2000));
			}
		}

		if (Deref(root, panel.State?["History"]) is JsonArray history) {
			foreach (var item in history) {
				if (Str(Deref(root, item)) is { Length: > 0 } typed) {
					commands.Add(++commandSeq, null, Scrub(typed, 500), "history");
				}
			}
		}

		// The controls (UI) and the other fields (State) of the logic, and a few of the panel's own.
		var uiRows = 0;
		var stateRows = 0;

		void Fields(JsonObject? owner, string prefix, bool scalarsOnly) {
			if (owner is null) {
				return;
			}

			foreach (var (name, raw) in owner) {
				if (name.StartsWith('$')) {
					continue;
				}

				var value = Deref(root, raw);

				if (value is JsonObject control && control["$control"] is not null) {
					if (uiRows++ < MaxRows) {
						ui.Add(prefix + name, Str(control["$control"]), Str(control["size"]), Str(control["visibility"]), Cut(Str(control["text"]) ?? Str(control["content"]) ?? Str(control["header"]), 200), Str(control["children"]));
					}

					continue;
				}

				if (scalarsOnly && value is JsonObject or JsonArray) {
					continue;
				}

				if (stateRows++ < MaxRows) {
					state.Add(prefix + name, TypeName(value), Hide(name) ? "(hidden)" : Describe(value));
				}
			}
		}

		Fields(logic, "", scalarsOnly: false);
		Fields(panel.Node, "panel.", scalarsOnly: true);

		// A command window also has its Shell session.
		if (Deref(root, panel.Node["Session"]) is JsonObject session) {
			var sessionTable = plan.Add(new Table("Session", "Session", "The Shell session behind the window", new Column("name"), new Column("value")) { Display = "name" });

			foreach (var (name, raw) in session) {
				if (!name.StartsWith('$') && Deref(root, raw) is { } value) {
					sessionTable.Add(name, Hide(name) ? "(hidden)" : Describe(value));
				}
			}

			if (Deref(root, session["State"]) is JsonObject sessionState) {
				foreach (var (name, raw) in sessionState) {
					if (!name.StartsWith('$') && Deref(root, raw) is { } value) {
						sessionTable.Add("State." + name, Hide(name) ? "(hidden)" : Describe(value));
					}
				}
			}
		}

		// Settings: the gear's (view-settings.json) and what the panel saved (state.json PanelData).
		var rows = new List<(string Scope, string Key, string Value)>();

		if (viewSettings is not null) {
			var logicType = Str(logic?["$type"]);

			foreach (var (scope, content) in viewSettings) {
				if ((logicType is not null && scope == "panel:" + logicType) || scope == "output:" + panel.Kind) {
					if (content is not null) {
						FlattenNode(content, scope, "", rows);
					}
				}
			}
		}

		if (panelData is not null) {
			foreach (var (key, content) in panelData) {
				if ((key == panel.Kind || key.StartsWith(panel.Kind + ".", StringComparison.Ordinal)) && Str(content) is { Length: > 0 } json) {
					FlattenJson(json, "state:" + key, rows);
				}
			}
		}

		foreach (var (scope, key, value) in rows.Take(MaxRows)) {
			settings.Add(scope, key, value);
		}

		return plan;
	}

	private static JsonObject? Pick(JsonNode root, JsonObject? start, params string[] path) {
		JsonNode? current = start;

		foreach (var step in path) {
			current = Deref(root, (current as JsonObject)?[step]);
		}

		return current as JsonObject;
	}

	private static string TypeName(JsonNode? value) {
		return value switch {
			null => "none",
			JsonArray => "list",
			JsonObject => "object",
			_ => "value"
		};
	}

	private static string Describe(JsonNode? value) {
		switch (value) {
			case null:
				return "none";

			case JsonArray array:
				return $"[{array.Count} items]";

			case JsonObject obj:
				var type = Str(obj["$type"]) ?? Str(obj["$control"]);
				return type is null ? $"{{{obj.Count}}}" : $"({type})";

			default:
				return Cut(value.ToString(), 300);
		}
	}

	private static readonly Regex SecretName = new("(api[-_ ]?key|token|secret|password|credential|authorization|cookie)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

	private static bool Hide(string name) => SecretName.IsMatch(name);

	// --- settings and state, flattened to key / value rows -------------------------------------------------

	private static void FlattenJson(string json, string scope, List<(string Scope, string Key, string Value)> rows) {
		try {
			if (JsonNode.Parse(json) is { } node) {
				FlattenNode(node, scope, "", rows);
			}
		}
		catch (JsonException) {
			rows.Add((scope, "", Cut(json, 400)));
		}
	}

	private static void FlattenNode(JsonNode node, string scope, string path, List<(string Scope, string Key, string Value)> rows) {
		if (rows.Count >= 4 * MaxRows) {
			return;
		}

		switch (node) {
			case JsonObject obj:
				foreach (var (name, child) in obj) {
					if (child is not null) {
						FlattenNode(child, scope, path.Length == 0 ? name : path + "." + name, rows);
					}
				}

				break;

			case JsonArray array:
				if (array.All(item => item is null or JsonValue)) {
					rows.Add((scope, path, Cut(string.Join(", ", array.Select(item => item?.ToString() ?? "")), 400)));
				}
				else {
					for (var index = 0; index < array.Count && index < 100; index++) {
						if (array[index] is { } item) {
							FlattenNode(item, scope, $"{path}[{index}]", rows);
						}
					}
				}

				break;

			default:
				var last = path.Split('.')[^1];
				rows.Add((scope, path, Hide(last) ? "(hidden)" : Cut(node.ToString(), 400)));
				break;
		}
	}

	private static JsonObject? ReadJson(string path) {
		try {
			return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return null;
		}
	}

	// --- the Alexander database ---------------------------------------------------------------------------------

	// The files that are the application's saved state. Never the ones with secrets in them (clients.json holds the
	// encrypted API keys; the link and phone folders hold key hashes) and not the big caches or logs.
	private static readonly string[] StateFiles = [
		"Gui\\settings.json", "Gui\\theme.json", "view-settings.json", "state\\state.json", "ai-prices.json", "ai-spend.json",
		"usage.json", "claude-app-usage.json", "sleep.json", "nightreign-events.json"
	];

	private static Plan BuildAlexander(List<PanelFacts> open, JsonObject? panelData, BuildPlan buildPlan) {
		var plan = new Plan(AlexanderFile, "Alexander", AlexanderKind);
		var now = DateTime.UtcNow;

		var panels = plan.Add(new Table(PanelsTable, "Panels", "Every panel there is: where it sits, open or closed, and the database that holds it",
			new Column("panel"), new Column("kind"), new Column("title"), new Column("type"), new Column("folder"),
			new Column("tab_group", "integer"), new Column("position", "integer"), new Column("selected", "boolean"),
			new Column("open", "boolean"), new Column("seen", "date"), new Column("db")) { Display = "title" });

		var settings = plan.Add(new Table("Settings", "Settings", "The application's settings and saved state, one row per value",
			new Column("scope"), new Column("setting"), new Column("value")) { Display = "setting" });

		var openIds = open.Select(panel => panel.ContentId).ToHashSet(StringComparer.Ordinal);

		foreach (var panel in open.OrderBy(panel => panel.Group).ThenBy(panel => panel.Position)) {
			// "Seen" is the day, so a rebuild of the same state is the same file (nothing is written).
			panels.Add(panel.ContentId, panel.Kind, panel.Title, panel.Type, panel.Folder, panel.Group, panel.Position, panel.Selected, true, DateTime.Today, panel.File);
			plan.ExtraKeys.Add(($"Panel: {panel.Title}", "Panels", "database", panel.File, $"The database of the {panel.Kind} panel"));
		}

		// Panels that were open before and aren't now: kept as closed rows (their database stays), until KeepClosed passes.
		foreach (var before in ReadPreviousPanels().Where(before => !openIds.Contains(before.ContentId))) {
			var seen = DateTime.TryParse(before.Seen, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when) ? when : now;

			if (now - seen > KeepClosed) {
				if (before.File.Length > 0 && IsPanelDatabase(before.File)) {
					buildPlan.Delete.Add(before.File);
				}

				continue;
			}

			panels.Add(before.ContentId, before.Kind, before.Title, before.Type, before.Folder, before.Group, before.Position, false, false, seen, before.File);
			plan.ExtraKeys.Add(($"Panel: {before.Title}", "Panels", "database", before.File, $"The database of the {before.Kind} panel (closed)"));
		}

		var rows = new List<(string Scope, string Key, string Value)>();

		foreach (var relative in StateFiles) {
			if (ReadJson(Path.Combine(AppData, relative)) is { } file) {
				FlattenNode(file, relative.Replace('\\', '/'), "", rows);
			}
		}

		if (panelData is not null) {
			foreach (var (key, content) in panelData) {
				if (Str(content) is { Length: > 0 } json) {
					FlattenJson(json, "state:" + key, rows);
				}
			}
		}

		AddWorkers(plan, open, panelData, buildPlan);

		foreach (var (scope, key, value) in rows) {
			settings.Add(scope, key, value);
		}

		return plan;
	}

	// The Panels table of the Alexander database as it is on disk now.
	private static List<Previous> ReadPreviousPanels() {
		var result = new List<Previous>();

		try {
			if (!File.Exists(AlexanderFile)) {
				return result;
			}

			using var document = JsonDocument.Parse(File.ReadAllBytes(AlexanderFile));

			if (!document.RootElement.TryGetProperty("tables", out var tables) || tables.ValueKind != JsonValueKind.Array) {
				return result;
			}

			foreach (var table in tables.EnumerateArray()) {
				if (!table.TryGetProperty("name", out var name) || name.GetString() != PanelsTable || !table.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) {
					continue;
				}

				foreach (var row in rows.EnumerateArray()) {
					string? Text(string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
					long Whole(string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;

					if (Text("panel") is { Length: > 0 } id) {
						result.Add(new Previous(id, Text("kind") ?? "", Text("title") ?? "", Text("type") ?? "", Text("folder"), Whole("tab_group"), Whole("position"),
							row.TryGetProperty("selected", out var selected) && selected.ValueKind == JsonValueKind.True, Text("seen"), Text("db") ?? ""));
					}
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// An unreadable old file: nothing is carried over from it.
		}

		return result;
	}

	// The Meta table: how the Visualizer draws the database (DatabasePanel.KeyMeta.cs). One row for each key - the `key`
	// column every table has, pointing at its own row in Keys - saying what it is called on its line (the name of the Keys
	// column that names the rows: "table"), and what the user set before: their rows are carried over from the file as it
	// is on disk (the rest of a state database is rebuilt, so edits to it aren't kept; the names and colours are).
	private static Table MetaFor(string file, List<Table> all, string keyName) {
		var meta = new Table(MetaTable, KeysGroup, "How the Visualizer draws this database: a name and a colour for each key (a column that points at another table) and a colour for each table - set by right-clicking them there",
			new Column("table"), new Column("column"), new Column("title"), new Column("color")) { Display = "table" };

		var tables = all.Append(meta).ToList();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var (table, column, title, color) in ReadPreviousMeta(file)) {
			var about = tables.FirstOrDefault(known => known.Name.Equals(table, StringComparison.OrdinalIgnoreCase));

			// A table or column that is gone takes its row with it.
			if (about is null || (column.Length > 0 && column != "key" && !about.Columns.Any(known => known.Name.Equals(column, StringComparison.OrdinalIgnoreCase)))) {
				continue;
			}

			if (seen.Add($"{about.Name}|{column}")) {
				meta.Add(about.Name, column, title, color.Length == 0 ? null : color);
			}
		}

		foreach (var table in tables.Skip(1)) {
			if (seen.Add($"{table.Name}|key")) {
				meta.Add(table.Name, "key", keyName, null);
			}
		}

		return meta;
	}

	private static List<(string Table, string Column, string Title, string Color)> ReadPreviousMeta(string path) {
		var result = new List<(string Table, string Column, string Title, string Color)>();

		try {
			if (!File.Exists(path)) {
				return result;
			}

			using var document = JsonDocument.Parse(File.ReadAllBytes(path));

			if (!document.RootElement.TryGetProperty("tables", out var tables) || tables.ValueKind != JsonValueKind.Array) {
				return result;
			}

			foreach (var table in tables.EnumerateArray()) {
				if (!table.TryGetProperty("name", out var name) || name.GetString() != MetaTable || !table.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) {
					continue;
				}

				foreach (var row in rows.EnumerateArray()) {
					string Text(string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

					if (Text("table").Length > 0) {
						result.Add((Text("table"), Text("column"), Text("title"), Text("color")));
					}
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// An unreadable old file: nothing is carried over from it.
		}

		return result;
	}
}
