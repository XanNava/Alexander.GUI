using System.Text.Json;

namespace Alexander.Gui;

// When Alexander has been open: one session per GUI run (its start, and the
// last time it was seen - kept up to date every minute while it runs), in
// %AppData%\Alexander\usage.json { "sessions": [ { "start", "end" } ] }.
// The User panel works out usage time from it - the time open while not in
// sleep mode (sleep.json). The newest MaxSessions are kept.
internal static class UsageLog {
	private const int MaxSessions = 5000;
	private static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(1);
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

	private sealed class Session {
		public DateTimeOffset Start { get; set; }
		public DateTimeOffset End { get; set; }
	}

	private sealed class UsageFile {
		public List<Session> Sessions { get; set; } = [];
	}

	private static readonly DateTimeOffset Started = DateTimeOffset.Now;
	private static DateTimeOffset savedAt = DateTimeOffset.MinValue;

	public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "usage.json");

	// From MainWindow's timer: this run's session reaches now (written at most once a minute; final: now).
	public static void Beat(bool final = false) {
		var now = DateTimeOffset.Now;

		if (!final && now - savedAt < SaveEvery) {
			return;
		}

		savedAt = now;

		try {
			var file = File.Exists(FilePath) ? JsonSerializer.Deserialize<UsageFile>(File.ReadAllText(FilePath), Json) ?? new UsageFile() : new UsageFile();
			var mine = file.Sessions.FirstOrDefault(session => session.Start == Started);

			if (mine is null) {
				file.Sessions.Add(mine = new Session { Start = Started });
			}

			mine.End = now > Started ? now : Started;

			if (file.Sessions.Count > MaxSessions) {
				file.Sessions.RemoveRange(0, file.Sessions.Count - MaxSessions);
			}

			Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
			var temporary = FilePath + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(file, Json));
			File.Move(temporary, FilePath, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Next minute, then.
		}
	}
}
