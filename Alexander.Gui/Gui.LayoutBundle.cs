using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.Gui;

// The layout bundle: ONE file that carries how this app looks and is set up, so it can move to another computer or
// from Alexander to BetterOS (and back). File > Export layout writes it, File > Import layout reads it.
//
//   Gui/state.json         the windows, tab groups and panels (the dock layout)
//   Gui/settings.json      the GUI settings            (without shellPath / effectiveShellPath: those name this computer's build)
//   Gui/theme.json         the theme, kept as text so its comments stay
//   view-settings.json     every panel's own settings
//
// Only these four names are ever read or written, whatever a file claims: a bundle cannot reach any other path.
// Not in it: databases, workers, notes, usage, keys and secrets (BetterOS copies the old Alexander folder by itself the
// first time it starts; this is for the layout and settings on top of that).
//
// Importing does not touch the live files: the running app would overwrite them again when it closes. Import writes the
// new ones to Gui\layout-import and the NEXT START moves them in (ApplyPending, called first thing in Program.Main),
// after copying the ones they replace to Gui\layout-backups\<date and time>. Paths into the exporting app's data folder are
// pointed at this one's (Rewrite), including the state database's name (BetterOS.adb is Alexander.adb here).
//
// Plain logic over folders it is given, so a console harness can run it without the GUI.
internal static class LayoutBundle {
	public const string Format = "layout-bundle";
	public const int Version = 1;
	public const string StagingFolder = "layout-import";
	public const string BackupFolder = "layout-backups";
	public const int BackupsKept = 10;
	private const string ReadyMarker = "ready";
	private const long MaxBytes = 16L * 1024 * 1024;

	// The key is the path under the app's data folder (%AppData%\<App>), with slashes.
	public static readonly string[] Keys = ["Gui/state.json", "Gui/settings.json", "Gui/theme.json", "view-settings.json"];

	private const string ThemeKey = "Gui/theme.json";
	private const string SettingsKey = "Gui/settings.json";
	private static readonly string[] MachineSettings = ["shellPath", "effectiveShellPath"];

	private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };
	private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

	internal sealed record Exported(string Text, IReadOnlyList<string> Included, IReadOnlyList<string> Skipped);

	internal sealed record Bundle(
		string App,
		string? ExportedAt,
		string DataFolder,
		string StateDb,
		IReadOnlyDictionary<string, string> Files,
		IReadOnlyList<string> Ignored);

	public static string PathOf(string folder, string key) {
		return Path.Combine(folder, key.Replace('/', Path.DirectorySeparatorChar));
	}

	public static string StagingOf(string dataFolder) {
		return Path.Combine(dataFolder, "Gui", StagingFolder);
	}

	public static string BackupsOf(string dataFolder) {
		return Path.Combine(dataFolder, "Gui", BackupFolder);
	}

	// --- export -------------------------------------------------------------

	public static Exported Export(string dataFolder, string app, string stateDb, DateTimeOffset now) {
		var files = new JsonObject();
		var included = new List<string>();
		var skipped = new List<string>();

		foreach (var key in Keys) {
			var path = PathOf(dataFolder, key);

			if (!File.Exists(path)) {
				continue;
			}

			string text;

			try {
				text = File.ReadAllText(path);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				skipped.Add($"{key} (could not be read)");
				continue;
			}

			JsonNode? node;

			try {
				node = JsonNode.Parse(text, documentOptions: Lenient);
			}
			catch (JsonException) {
				skipped.Add($"{key} (damaged)");
				continue;
			}

			if (node is not JsonObject body) {
				skipped.Add($"{key} (not a JSON object)");
				continue;
			}

			if (key == ThemeKey) {
				// Edited by hand and full of comments: carried as the text it is.
				files[key] = text;
			}
			else {
				if (key == SettingsKey) {
					foreach (var name in body.Select(property => property.Key).Where(name => MachineSettings.Contains(name, StringComparer.OrdinalIgnoreCase)).ToList()) {
						body.Remove(name);
					}
				}

				files[key] = body;
			}

			included.Add(key);
		}

		var root = new JsonObject {
			["format"] = Format,
			["version"] = Version,
			["app"] = app,
			["exportedAt"] = now.ToString("O"),
			["dataFolder"] = dataFolder,
			["stateDb"] = stateDb,
			["files"] = files
		};

		return new Exported(root.ToJsonString(Pretty), included, skipped);
	}

	// --- import: read, then stage -------------------------------------------

	// A bundle read and checked, or the reason it cannot be used (worded for the person who picked the file).
	public static (Bundle? Bundle, string? Error) Read(string path) {
		try {
			var info = new FileInfo(path);

			if (!info.Exists) {
				return (null, "That file does not exist.");
			}

			if (info.Length > MaxBytes) {
				return (null, "That file is too big to be a layout (over 16 MB).");
			}

			using var document = JsonDocument.Parse(File.ReadAllText(path), Lenient);
			var top = document.RootElement;

			if (top.ValueKind != JsonValueKind.Object || Text(top, "format") != Format) {
				return (null, "That is not a layout file. Pick one made with File > Export layout.");
			}

			if (!top.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number) || number < 1) {
				return (null, "That layout file has no version number, so it cannot be read safely.");
			}

			if (number > Version) {
				return (null, "That layout file was made by a newer version of the app. Update this one first.");
			}

			if (!top.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object) {
				return (null, "That layout file holds nothing.");
			}

			var found = new Dictionary<string, string>();
			var ignored = new List<string>();

			foreach (var property in files.EnumerateObject()) {
				var key = property.Name.Replace('\\', '/');

				if (!Keys.Contains(key)) {
					ignored.Add(property.Name);
					continue;
				}

				var text = property.Value.ValueKind == JsonValueKind.String
					? property.Value.GetString() ?? ""
					: JsonSerializer.Serialize(property.Value, Pretty);

				if (!IsObject(text)) {
					return (null, $"{key} in that file is damaged, so nothing was imported.");
				}

				found[key] = text;
			}

			return found.Count == 0
				? (null, "That file holds none of the parts a layout is made of.")
				: (new Bundle(Text(top, "app") ?? "an unknown app", Text(top, "exportedAt"), Text(top, "dataFolder") ?? "", Text(top, "stateDb") ?? "", found, ignored), null);
		}
		catch (JsonException) {
			return (null, "That file is not valid JSON.");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return (null, $"That file could not be read: {exception.Message}");
		}
	}

	// Writes the bundle's files, with this computer's paths, to the staging folder. The "ready" file goes last: a staging
	// folder without it (a crash half way) is never applied.
	public static void Stage(string dataFolder, Bundle bundle, string stateDb) {
		var staging = StagingOf(dataFolder);

		if (Directory.Exists(staging)) {
			Directory.Delete(staging, recursive: true);
		}

		Directory.CreateDirectory(staging);

		foreach (var (key, text) in bundle.Files) {
			var target = PathOf(staging, key);
			Directory.CreateDirectory(Path.GetDirectoryName(target)!);
			File.WriteAllText(target, Rewrite(text, bundle.DataFolder, bundle.StateDb, dataFolder, stateDb));
		}

		File.WriteAllText(Path.Combine(staging, ReadyMarker), $"{bundle.App} {bundle.ExportedAt}");
	}

	// Points the exporting app's data folder (and its state database) at this one's. The text is JSON, so the paths are
	// matched as JSON writes them (backslashes doubled, non-ASCII escaped), with the encoder that wrote the bundle.
	internal static string Rewrite(string text, string fromFolder, string fromStateDb, string toFolder, string toStateDb) {
		fromFolder = fromFolder.TrimEnd('\\', '/');
		toFolder = toFolder.TrimEnd('\\', '/');

		if (fromFolder.Length == 0 || string.Equals(fromFolder, toFolder, StringComparison.OrdinalIgnoreCase)) {
			return text;
		}

		if (fromStateDb.Length > 0 && toStateDb.Length > 0 && !string.Equals(fromStateDb, toStateDb, StringComparison.OrdinalIgnoreCase)) {
			var separator = fromFolder.Contains('\\') ? '\\' : '/';

			text = text.Replace(
				Encoded($"{fromFolder}{separator}databases{separator}{fromStateDb}"),
				Encoded(Path.Combine(toFolder, "databases", toStateDb)),
				StringComparison.OrdinalIgnoreCase);
		}

		return text.Replace(Encoded(fromFolder), Encoded(toFolder), StringComparison.OrdinalIgnoreCase);
	}

	// --- the next start -----------------------------------------------------

	// Moves what an import staged into place, keeping what it replaces. Applied = files put in place; Failed = files that
	// could not be (still staged, tried again next start).
	public static (int Applied, int Failed) ApplyPending(string dataFolder) {
		var staging = StagingOf(dataFolder);

		if (!File.Exists(Path.Combine(staging, ReadyMarker))) {
			return (0, 0);
		}

		var backup = Path.Combine(BackupsOf(dataFolder), DateTime.Now.ToString("yyyyMMdd-HHmmss"));
		var applied = 0;
		var failed = 0;

		foreach (var key in Keys) {
			var staged = PathOf(staging, key);

			if (!File.Exists(staged)) {
				continue;
			}

			var target = PathOf(dataFolder, key);

			try {
				if (File.Exists(target)) {
					var copy = PathOf(backup, key);
					Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
					File.Copy(target, copy, overwrite: true);
				}

				Directory.CreateDirectory(Path.GetDirectoryName(target)!);
				File.Move(staged, target, overwrite: true);
				applied++;
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				failed++;
			}
		}

		if (failed == 0) {
			TryDelete(staging);
			PruneBackups(dataFolder);
		}

		return (applied, failed);
	}

	// Keeps the newest few backups (their folder names are the date and time, so name order is age order).
	private static void PruneBackups(string dataFolder) {
		try {
			if (!Directory.Exists(BackupsOf(dataFolder))) {
				return;
			}

			var old = Directory.GetDirectories(BackupsOf(dataFolder))
				.OrderByDescending(folder => Path.GetFileName(folder), StringComparer.Ordinal)
				.Skip(BackupsKept)
				.ToList();

			foreach (var folder in old) {
				TryDelete(folder);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Old backups that stay are harmless.
		}
	}

	private static void TryDelete(string folder) {
		try {
			Directory.Delete(folder, recursive: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Left for next time.
		}
	}

	// --- small helpers ------------------------------------------------------

	private static string Encoded(string value) {
		return JsonEncodedText.Encode(value).ToString();
	}

	private static string? Text(JsonElement element, string name) {
		return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
	}

	private static bool IsObject(string text) {
		try {
			using var document = JsonDocument.Parse(text, Lenient);
			return document.RootElement.ValueKind == JsonValueKind.Object;
		}
		catch (JsonException) {
			return false;
		}
	}
}
