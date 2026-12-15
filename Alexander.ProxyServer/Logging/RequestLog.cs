using System.Text.Json;

namespace Alexander.ProxyServer;

// One line of the request log. Deliberately small: what was asked (the route, never the query string or a body), how it went,
// and who (the key's id and a shortened address) - nothing that could hold a secret or a prompt.
public sealed record LogEntry(DateTimeOffset At, string Id, string Method, string Route, int Status, int Ms, string Key, string Ip, long BytesIn, long BytesOut, string? Note);

// The last LogKeep lines in memory (GET /v1/logs, admin key), and each line also on the console as one JSON object - which is
// where a cloud host's log service (IBM Cloud Logs, Azure Log Stream / Monitor, CloudWatch) reads it.
public sealed class RequestLog(RelayOptions options) {
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

	private readonly object gate = new();
	private readonly Queue<LogEntry> kept = new();
	private long total;

	public long Total => Volatile.Read(ref total);

	public void Add(LogEntry entry) {
		lock (gate) {
			kept.Enqueue(entry);

			while (kept.Count > Math.Max(10, options.LogKeep)) {
				kept.Dequeue();
			}

			total++;
		}

		if (options.LogToConsole) {
			Console.Out.WriteLine(JsonSerializer.Serialize(entry, Json));
		}
	}

	// A line the relay itself has to say (starting, no keys, a limit reached), in the same shape.
	public void Event(string note, string? route = null) =>
		Add(new LogEntry(DateTimeOffset.UtcNow, "-", "-", route ?? "-", 0, 0, "-", "-", 0, 0, note));

	// The newest `count` lines, oldest first; only those after `after` when given.
	public IReadOnlyList<LogEntry> Tail(int count, DateTimeOffset? after = null) {
		lock (gate) {
			var lines = kept.Where(entry => after is null || entry.At > after).ToList();
			return lines.Count <= count ? lines : lines[^count..];
		}
	}

	// 1.2.3.4 -> 1.2.x.x, 2001:db8:1:2::3 -> 2001:db8:1::  - enough to tell traffic apart, not to find a person.
	public static string Mask(string? address) {
		if (string.IsNullOrEmpty(address)) {
			return "-";
		}

		if (address.Contains(':')) {
			var parts = address.Split(':');
			return string.Join(':', parts.Take(3)) + "::";
		}

		var octets = address.Split('.');
		return octets.Length == 4 ? $"{octets[0]}.{octets[1]}.x.x" : "-";
	}
}
