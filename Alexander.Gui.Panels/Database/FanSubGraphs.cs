using System.Text.Json;

namespace Alexander.Gui.Panels.Database;

// The sub graphs of the relation fan: a table whose rows each have a database of their own (the Alexander database's
// Panels and Workers tables) fans one small bubble for each of those databases, and a worker's bubble opens out into
// what the worker returned - one bubble for each step that returned something, and under a step one for each todo,
// question, download and file. Nothing here draws: it only says what the bubbles are (SubNode) and reads a worker's
// database for them (WorkerGraph); DatabasePanel.SubGraphs.cs draws them.
internal enum SubKind { Panel, Worker, Step, Todo, Question, Download, File, More }

// One sub bubble. Id is its own name in the fan (never a table's), Parent the bubble it hangs from. File is the
// database it stands for (panels, workers). Versions (oldest first) and Version are a worker's, when it is open.
internal sealed record SubNode(string Id, string Parent, SubKind Kind, string Title, string? Line, string Tip, string? File) {
	public bool Dim { get; init; }
	public bool Danger { get; init; }
	public bool CanExpand { get; init; }
	public bool Expanded { get; init; }
	public IReadOnlyList<long> Versions { get; init; } = [];
	public long Version { get; init; }
}

internal sealed record WorkerGraphVersion(long Row, long Number, bool Current);

internal sealed record WorkerGraphItem(SubKind Kind, string Text, bool Done);

// What one step returned in one version: its place and kind, whether and how it ran, and what it listed.
internal sealed record WorkerGraphStep(long Row, long Position, string Kind, string Text, bool HasRun, long? Exit, string? Output, List<WorkerGraphItem> Items) {
	public bool Failed => Exit is { } code && code != 0;
}

// A worker's own database (AlexanderStateDb.Workers) read for the fan: its versions, and for each version the steps that
// returned something. Rows are {id, column: value}; the references (version, step) are row ids.
internal sealed class WorkerGraph {
	private sealed record Step(long Row, long Position, string Kind, string Text);

	private sealed class Result {
		public bool HasRun;
		public long? Exit;
		public string? Output;
		public List<WorkerGraphItem> Items { get; } = [];
	}

	private readonly List<Step> steps = [];
	private readonly Dictionary<(long Version, long Step), Result> returns = [];

	public List<WorkerGraphVersion> Versions { get; } = [];

	public long CurrentNumber => Versions.FirstOrDefault(version => version.Current)?.Number ?? Versions.LastOrDefault()?.Number ?? 0;

	// The steps that returned something in a version (by its number), in the steps' order. Files and downloads belong to the current version.
	public List<WorkerGraphStep> StepsOf(long number) {
		var version = Versions.FirstOrDefault(known => known.Number == number);
		var found = new List<WorkerGraphStep>();

		if (version is null) {
			return found;
		}

		foreach (var step in steps.OrderBy(step => step.Position).ThenBy(step => step.Row)) {
			if (returns.TryGetValue((version.Row, step.Row), out var returned) && (returned.HasRun || returned.Output is not null || returned.Items.Count > 0)) {
				found.Add(new WorkerGraphStep(step.Row, step.Position, step.Kind, step.Text, returned.HasRun, returned.Exit, returned.Output, returned.Items));
			}
		}

		return found;
	}

	// Null when the file can't be read or isn't a database with the worker's tables.
	public static WorkerGraph? Read(string path) {
		try {
			using var document = JsonDocument.Parse(System.IO.File.ReadAllBytes(path), new JsonDocumentOptions { AllowTrailingCommas = true });
			var root = document.RootElement;

			if (root.ValueKind != JsonValueKind.Object || Text(root, "format") != "alexander-database" || !root.TryGetProperty("tables", out var tables) || tables.ValueKind != JsonValueKind.Array) {
				return null;
			}

			var graph = new WorkerGraph();

			foreach (var row in Rows(tables, "Versions")) {
				graph.Versions.Add(new WorkerGraphVersion(Whole(row, "id") ?? 0, Whole(row, "number") ?? 0, Flag(row, "current")));
			}

			foreach (var row in Rows(tables, "Steps")) {
				graph.steps.Add(new Step(Whole(row, "id") ?? 0, Whole(row, "position") ?? 0, Text(row, "kind") ?? "", Text(row, "text") ?? ""));
			}

			if (graph.Versions.Count == 0) {
				return null;
			}

			foreach (var row in Rows(tables, "Outputs")) {
				var returned = graph.At(row);
				returned.HasRun = true;
				returned.Exit = Whole(row, "exit");
				returned.Output = Text(row, "output") is { Length: > 0 } output ? output : null;
			}

			foreach (var row in Rows(tables, "Todos")) {
				graph.At(row).Items.Add(new WorkerGraphItem(SubKind.Todo, Text(row, "text") ?? "", Flag(row, "done")));
			}

			foreach (var row in Rows(tables, "Questions")) {
				graph.At(row).Items.Add(new WorkerGraphItem(SubKind.Question, Text(row, "text") ?? "", Flag(row, "answered")));
			}

			var current = graph.Versions.FirstOrDefault(version => version.Current) ?? graph.Versions[^1];

			foreach (var row in Rows(tables, "Downloads")) {
				graph.At(row).Items.Add(new WorkerGraphItem(SubKind.Download, Text(row, "name") ?? Text(row, "url") ?? "", Flag(row, "done")));
			}

			// Files aren't kept for each version: they hang from the current one.
			foreach (var row in Rows(tables, "Files")) {
				if (Whole(row, "step") is { } step) {
					graph.At(current.Row, step).Items.Add(new WorkerGraphItem(SubKind.File, Text(row, "path") ?? "", false));
				}
			}

			return graph;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return null;
		}
	}

	private Result At(JsonElement row) => At(Whole(row, "version") ?? 0, Whole(row, "step") ?? 0);

	private Result At(long version, long step) {
		if (!returns.TryGetValue((version, step), out var returned)) {
			returns[(version, step)] = returned = new Result();
		}

		return returned;
	}

	private static IEnumerable<JsonElement> Rows(JsonElement tables, string name) {
		foreach (var table in tables.EnumerateArray()) {
			if (Text(table, "name") == name && table.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array) {
				return rows.EnumerateArray();
			}
		}

		return [];
	}

	private static string? Text(JsonElement element, string name) {
		return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
	}

	private static long? Whole(JsonElement element, string name) {
		return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
	}

	private static bool Flag(JsonElement element, string name) {
		return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
	}
}
