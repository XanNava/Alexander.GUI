using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.Gui.Panels.Workers;

// One entry of a worker's log: a command's result, or a whole run's output.
public sealed class WorkerLogEntry {
	public const string CommandType = "command";
	public const string RunType = "run";

	public DateTimeOffset At { get; set; }

	// A run entry: when it started (At is when it ended). Null in runs logged
	// before it was kept.
	public DateTimeOffset? Started { get; set; }

	public string Type { get; set; } = CommandType;
	public string Worker { get; set; } = "";

	// A command entry: which one (its place and text then) and its exit code.
	public int? Index { get; set; }
	public string? Command { get; set; }
	public int? Exit { get; set; }

	// A run entry: "Run (START)", "Resume …" and how it ended.
	public string? Title { get; set; }

	// A run started by another worker's Worker step: that worker. Its
	// output is in the outer run too, so the folder-wide log skips these.
	public string? Parent { get; set; }

	public string Output { get; set; } = "";

	// As History shows it: a heading, then the output.
	public string Describe() {
		var when = At.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");

		return Type == RunType
			? $"=== {when}  {Title} ==={Environment.NewLine}{Output.TrimEnd()}"
			: $"--- {when}  {Worker} [{Index + 1}] {Command}  (exit {Exit}) ---{Environment.NewLine}{Output.TrimEnd()}";
	}
}

// Every worker keeps a log for its whole lifetime: each command's result
// and each run's output, appended and never removed - Clear only hides
// what's older than the time you cleared (History shows it all). One JSON
// line per entry, in <folder>\.alexander\logs\<worker>.log, beside the
// folder's other Alexander data (.alexander\services).
public static class WorkerLog {
	private static readonly object Gate = new();

	private static readonly JsonSerializerOptions Json = new() {
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	};

	public static string FolderOf(string folder) {
		return Path.Combine(folder, ".alexander", "logs");
	}

	public static string PathOf(string workerPath) {
		return Path.Combine(FolderOf(Path.GetDirectoryName(workerPath)!), Path.GetFileNameWithoutExtension(workerPath) + ".log");
	}

	// Never throws: a log that can't be written mustn't stop a run.
	public static void Append(string workerPath, WorkerLogEntry entry) {
		try {
			var file = PathOf(workerPath);
			entry.Worker = entry.Worker.Length > 0 ? entry.Worker : Path.GetFileNameWithoutExtension(workerPath);

			lock (Gate) {
				Directory.CreateDirectory(Path.GetDirectoryName(file)!);
				File.AppendAllText(file, JsonSerializer.Serialize(entry, Json) + "\n", new UTF8Encoding(false));
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// The output is still on screen.
		}
	}

	// What a worker's runs cost and how long was spent on them, from its log's
	// run entries:
	//   Cost - their usage lines added up (a run's output holds its steps',
	//          and a sub-worker's run from it);
	//   Time - WorkTime: each run's own time plus half of the gap on each
	//          side (gaps over cap are breaks). A run logged before start
	//          times were kept has only the gaps;
	//   Direct* - only runs started by themselves (not from another worker's
	//          Worker step, which that worker's runs already hold) - for totals.
	// Null when it has no log. Read again only when the log changes.
	public sealed record WorkerStats(decimal Cost, TimeSpan Time, decimal DirectCost, TimeSpan DirectTime);

	private static readonly Dictionary<string, (long Length, DateTime Written, TimeSpan? Cap, long Sleep, WorkerStats Stats)> Stats = new(StringComparer.OrdinalIgnoreCase);

	public static WorkerStats? StatsOf(string workerPath, TimeSpan? cap) {
		try {
			var file = new FileInfo(PathOf(workerPath));

			if (!file.Exists) {
				return null;
			}

			var sleep = SleepLog.Version;

			lock (Stats) {
				if (Stats.TryGetValue(file.FullName, out var known) && known.Length == file.Length && known.Written == file.LastWriteTimeUtc && known.Cap == cap && known.Sleep == sleep) {
					return known.Stats;
				}
			}

			var runs = ReadFile(file.FullName, null).Where(entry => entry.Type == WorkerLogEntry.RunType).OrderBy(entry => entry.At).ToList();
			var direct = runs.Where(entry => entry.Parent is null).ToList();

			var stats = new WorkerStats(
				runs.Sum(entry => AiCost.Sum(entry.Output)),
				WorkTime.Total(Spans(runs), cap),
				direct.Sum(entry => AiCost.Sum(entry.Output)),
				WorkTime.Total(Spans(direct), cap));

			lock (Stats) {
				Stats[file.FullName] = (file.Length, file.LastWriteTimeUtc, cap, sleep, stats);
			}

			return stats;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
			return null;
		}
	}

	// Each run as start and end. One logged without its start counts as
	// ending where it started: its own time is then in the gap before it
	// (half of which it gets, if under the cap).
	private static List<(DateTimeOffset Start, DateTimeOffset End)> Spans(List<WorkerLogEntry> runs) {
		return runs.Select(entry => (entry.Started ?? entry.At, entry.At)).ToList();
	}

	// When the worker's latest run ended (its log's newest run entry), or
	// null. Read again only when the log changes.
	private static readonly Dictionary<string, (long Length, DateTime Written, DateTimeOffset? Ended)> RunEnds = new(StringComparer.OrdinalIgnoreCase);

	public static DateTimeOffset? LastRunEnded(string workerPath) {
		try {
			var file = new FileInfo(PathOf(workerPath));

			if (!file.Exists) {
				return null;
			}

			lock (RunEnds) {
				if (RunEnds.TryGetValue(file.FullName, out var known) && known.Length == file.Length && known.Written == file.LastWriteTimeUtc) {
					return known.Ended;
				}
			}

			var ended = ReadFile(file.FullName, null).Where(entry => entry.Type == WorkerLogEntry.RunType).Select(entry => (DateTimeOffset?)entry.At).DefaultIfEmpty(null).Max();

			lock (RunEnds) {
				RunEnds[file.FullName] = (file.Length, file.LastWriteTimeUtc, ended);
			}

			return ended;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
			return null;
		}
	}

	// A worker's entries, oldest first; since: only those after it (a Clear).
	public static List<WorkerLogEntry> Read(string workerPath, DateTimeOffset? since = null) {
		return ReadFile(PathOf(workerPath), since);
	}

	// Every worker's entries in a folder, merged by time.
	public static List<WorkerLogEntry> ReadFolder(string folder, DateTimeOffset? since = null) {
		var logs = FolderOf(folder);

		return Directory.Exists(logs)
			? Directory.EnumerateFiles(logs, "*.log").SelectMany(file => ReadFile(file, since)).OrderBy(entry => entry.At).ToList()
			: [];
	}

	// The worker was renamed: its log follows.
	public static void Rename(string oldWorkerPath, string newWorkerPath) {
		try {
			var from = PathOf(oldWorkerPath);
			var to = PathOf(newWorkerPath);

			lock (Gate) {
				if (File.Exists(from) && !File.Exists(to)) {
					File.Move(from, to);
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// The old log stays under the old name.
		}
	}

	// When the Workers list's log was last cleared, for this folder.
	public static DateTimeOffset? ListClearedAt(string folder) {
		try {
			var file = Path.Combine(FolderOf(folder), "_list-cleared");
			return File.Exists(file) && DateTimeOffset.TryParse(File.ReadAllText(file).Trim(), out var at) ? at : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return null;
		}
	}

	public static void ClearList(string folder, DateTimeOffset at) {
		try {
			Directory.CreateDirectory(FolderOf(folder));
			File.WriteAllText(Path.Combine(FolderOf(folder), "_list-cleared"), at.ToString("o"));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Cleared for now; it shows again after a restart.
		}
	}

	private static List<WorkerLogEntry> ReadFile(string file, DateTimeOffset? since) {
		var entries = new List<WorkerLogEntry>();

		try {
			if (!File.Exists(file)) {
				return entries;
			}

			string[] lines;

			lock (Gate) {
				lines = File.ReadAllLines(file);
			}

			foreach (var line in lines) {
				if (line.Length == 0) {
					continue;
				}

				try {
					if (JsonSerializer.Deserialize<WorkerLogEntry>(line, Json) is { } entry && (since is null || entry.At > since)) {
						entries.Add(entry);
					}
				}
				catch (JsonException) {
					// A torn line (a crash mid-write): skip it, keep the rest.
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Unreadable now: nothing to show.
		}

		return entries;
	}
}
