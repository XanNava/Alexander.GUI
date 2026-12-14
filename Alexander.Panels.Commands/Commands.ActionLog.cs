using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.Panels.Commands;

/// <include file="Docs/Commands.xml" path="docs/member[@name='PanelActionRecord']/*" />
public sealed record PanelActionRecord(
	DateTimeOffset At,
	string Panel,
	string Command,
	string Line,
	CommandKind Kind,
	CommandOrigin Origin,
	ActionOutcome Outcome,
	string? Message,
	long Milliseconds,
	string? Version,
	int ProcessId);

/// <include file="Docs/Commands.xml" path="docs/member[@name='IPanelActionLog']/*" />
public interface IPanelActionLog {
	void Write(PanelActionRecord record);
}

internal static class ActionJson {
	public static JsonSerializerOptions Options { get; } = new() {
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
	};
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='NullActionLog']/*" />
public sealed class NullActionLog : IPanelActionLog {
	public static NullActionLog Instance { get; } = new();

	public void Write(PanelActionRecord record) { }
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='MemoryActionLog']/*" />
public sealed class MemoryActionLog : IPanelActionLog {
	private readonly List<PanelActionRecord> records = [];
	private readonly object gate = new();

	public event Action<PanelActionRecord>? Written;

	public IReadOnlyList<PanelActionRecord> Records {
		get {
			lock (gate) {
				return records.ToArray();
			}
		}
	}

	public void Write(PanelActionRecord record) {
		lock (gate) {
			records.Add(record);
		}

		Written?.Invoke(record);
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='CompositeActionLog']/*" />
public sealed class CompositeActionLog(params IPanelActionLog[] logs) : IPanelActionLog {
	public void Write(PanelActionRecord record) {
		foreach (var log in logs) {
			try {
				log.Write(record);
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
			}
		}
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='FilePanelActionLog']/*" />
public sealed class FilePanelActionLog(string folder, long maxBytes = FilePanelActionLog.DefaultMaxBytes) : IPanelActionLog {
	public const long DefaultMaxBytes = 4 * 1024 * 1024;
	public const string LogFolderVariable = "ALEXANDER_PANEL_LOGS";

	public static string DefaultFolder {
		get {
			var overridden = Environment.GetEnvironmentVariable(LogFolderVariable);

			return !string.IsNullOrWhiteSpace(overridden)
				? overridden
				: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "panels", "logs");
		}
	}

	public string Folder { get; } = folder;

	public string? LastError { get; private set; }

	public static string PathFor(string folder, string panel) {
		return Path.Combine(folder, Sanitize(panel) + ".jsonl");
	}

	public string PathFor(string panel) {
		return PathFor(Folder, panel);
	}

	public void Write(PanelActionRecord record) {
		var path = PathFor(record.Panel);
		var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, ActionJson.Options) + "\n");

		try {
			Directory.CreateDirectory(Folder);
			using var mutex = new Mutex(false, MutexName(path));
			var owned = false;

			try {
				owned = mutex.WaitOne(TimeSpan.FromSeconds(5));
			}
			catch (AbandonedMutexException) {
				owned = true;
			}

			try {
				Rotate(path);
				using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
				stream.Write(bytes);
			}
			finally {
				if (owned) {
					mutex.ReleaseMutex();
				}
			}

			LastError = null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ApplicationException) {
			LastError = exception.Message;
		}
	}

	public static IReadOnlyList<PanelActionRecord> Read(string folder, string panel, int last = 500) {
		var path = PathFor(folder, panel);
		var found = new List<PanelActionRecord>();

		foreach (var file in new[] { Path.ChangeExtension(path, ".1.jsonl"), path }) {
			if (!File.Exists(file)) {
				continue;
			}

			using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var reader = new StreamReader(stream, Encoding.UTF8);

			while (reader.ReadLine() is { } line) {
				if (line.Length == 0) {
					continue;
				}

				try {
					if (JsonSerializer.Deserialize<PanelActionRecord>(line, ActionJson.Options) is { } record) {
						found.Add(record);
					}
				}
				catch (JsonException) {
				}
			}
		}

		return found.Count > last ? found.GetRange(found.Count - last, last) : found;
	}

	private void Rotate(string path) {
		var info = new FileInfo(path);

		if (info.Exists && info.Length > maxBytes) {
			File.Move(path, Path.ChangeExtension(path, ".1.jsonl"), overwrite: true);
		}
	}

	private static string Sanitize(string panel) {
		var cleaned = new string(panel.Select(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '_' ? character : '_').ToArray());
		return cleaned.Length == 0 ? "panel" : cleaned;
	}

	private static string MutexName(string path) {
		var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
		return "Alexander.PanelLog." + Convert.ToHexString(hash)[..16];
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='ActionLines']/*" />
public static class ActionLines {
	public static string Format(PanelActionRecord record) {
		var outcome = record.Outcome switch {
			ActionOutcome.Ok => "ok",
			ActionOutcome.Failed => "failed",
			ActionOutcome.Rejected => "rejected",
			_ => "not delivered"
		};

		var detail = record.Message is { Length: > 0 } message && record.Outcome != ActionOutcome.Ok ? $": {message}" : "";
		var where = record.Origin == CommandOrigin.Gui ? "" : $" [{record.Origin.ToString().ToLowerInvariant()}]";
		var kind = record.Kind == CommandKind.Gui ? " [panel only]" : "";
		return $"{record.At.ToLocalTime():HH:mm:ss}  {record.Panel} {record.Line}  -> {outcome}{detail}  ({record.Milliseconds} ms){where}{kind}";
	}
}
