using System.Text.Json;

namespace Alexander.Gui.Panels;

// Sleep mode (the ☾ at the top right of the main window): while it's on,
// working time isn't counted. The GUI keeps every sleep in
// %AppData%\Alexander\sleep.json - { "periods": [ { "start", "end" } ] },
// "end" null while sleeping - and posts SharedKey (bool) when it changes.
// Read here, again only when the file changes.
internal static class SleepLog {
	public const string SharedKey = "gui.sleep";

	private sealed class Period {
		public DateTimeOffset Start { get; set; }
		public DateTimeOffset? End { get; set; }
	}

	private sealed class SleepFile {
		public List<Period> Periods { get; set; } = [];
	}

	private static readonly object Gate = new();
	private static List<(DateTimeOffset Start, DateTimeOffset? End)> periods = [];
	private static DateTime readAt = DateTime.MinValue;

	public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "sleep.json");

	// Changes whenever the sleeps do (for caches of times worked out from them).
	public static long Version {
		get {
			lock (Gate) {
				Load();
				return readAt.Ticks + (Sleeping ? DateTime.Now.Ticks / TimeSpan.TicksPerMinute : 0);
			}
		}
	}

	public static bool Sleeping {
		get {
			lock (Gate) {
				Load();
				return periods.Count > 0 && periods[^1].End is null;
			}
		}
	}

	// Every sleep, oldest first (End null while sleeping).
	public static List<(DateTimeOffset Start, DateTimeOffset? End)> Periods() {
		lock (Gate) {
			Load();
			return periods.ToList();
		}
	}

	// For tests: sleeps to use instead of the file (null: the file again).
	public static void UseForTests(List<(DateTimeOffset Start, DateTimeOffset? End)>? sleeps) {
		lock (Gate) {
			testing = sleeps is not null;
			periods = sleeps ?? [];
			readAt = DateTime.MinValue;
		}
	}

	private static bool testing;

	// How much of from..to was awake (not in a sleep).
	public static TimeSpan Awake(DateTimeOffset from, DateTimeOffset to) {
		if (to <= from) {
			return TimeSpan.Zero;
		}

		var span = to - from;

		lock (Gate) {
			Load();

			foreach (var (start, end) in periods) {
				var stop = end ?? DateTimeOffset.Now;
				var overlap = (stop < to ? stop : to) - (start > from ? start : from);

				if (overlap > TimeSpan.Zero) {
					span -= overlap;
				}
			}
		}

		return span > TimeSpan.Zero ? span : TimeSpan.Zero;
	}

	private static void Load() {
		if (testing) {
			return;
		}

		try {
			if (!File.Exists(FilePath)) {
				periods = [];
				return;
			}

			var written = File.GetLastWriteTimeUtc(FilePath);

			if (written == readAt) {
				return;
			}

			var file = JsonSerializer.Deserialize<SleepFile>(File.ReadAllText(FilePath), new JsonSerializerOptions(JsonSerializerDefaults.Web));
			periods = file?.Periods.Select(period => (period.Start, period.End)).OrderBy(period => period.Start).ToList() ?? [];
			readAt = written;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// What was read before stands.
		}
	}
}
