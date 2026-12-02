using System.Text.Json;

namespace Alexander.Gui;

// Sleep mode (the ☾ button at the top right of the main window): while it's
// on, working time isn't counted - not commands, not worker runs, not the
// gaps between them. Every sleep is kept in %AppData%\Alexander\sleep.json
// ({ "periods": [ { "start", "end" } ] }, "end" null while sleeping), which
// the panels' WorkTime reads (Panels\Shared\SleepLog); turning it on or off
// posts SharedKey (bool) so they count again at once.
internal static class SleepMode {
	public const string SharedKey = "gui.sleep";

	private sealed class Period {
		public DateTimeOffset Start { get; set; }
		public DateTimeOffset? End { get; set; }

		// Started by itself after the idle time (GuiSettings.AutoSleepMinutes), not by the ☾ button:
		// only this kind is ended by the user's next input.
		public bool Auto { get; set; }
	}

	private sealed class SleepFile {
		public List<Period> Periods { get; set; } = [];
	}

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

	public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "sleep.json");

	public static bool IsSleeping => Read().Periods.LastOrDefault() is { End: null };

	// The sleep now on began by itself (idle), so input ends it.
	public static bool IsAutoSleeping => Read().Periods.LastOrDefault() is { End: null, Auto: true };

	// Starts or ends a sleep; false if it couldn't be kept. An automatic sleep (auto) may start
	// back at the last input (from): never before the last sleep ended.
	public static bool Set(bool sleeping, bool auto = false, DateTimeOffset? from = null) {
		var file = Read();
		var open = file.Periods.LastOrDefault() is { End: null } last ? last : null;

		if (sleeping && open is null) {
			var start = DateTimeOffset.Now;

			if (from is { } earlier && earlier < start) {
				var previousEnd = file.Periods.LastOrDefault()?.End;
				start = previousEnd is { } ended && ended > earlier ? ended : earlier;
			}

			file.Periods.Add(new Period { Start = start, Auto = auto });
		} else if (!sleeping && open is not null) {
			open.End = DateTimeOffset.Now;
		} else {
			return true;
		}

		try {
			Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
			var temporary = FilePath + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(file, Json));
			File.Move(temporary, FilePath, overwrite: true);
			return true;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Diagnostics.Report("Keeping sleep mode", exception, quiet: true);
			return false;
		}
	}

	private static SleepFile Read() {
		try {
			return File.Exists(FilePath) ? JsonSerializer.Deserialize<SleepFile>(File.ReadAllText(FilePath), Json) ?? new SleepFile() : new SleepFile();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return new SleepFile();
		}
	}
}
