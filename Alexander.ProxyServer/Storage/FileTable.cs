using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.ProxyServer;

// The relay's table on this PC's disk, for a relay run at home (Relay__Store=file, Relay__DataDir=<folder>): the same rows the DynamoDB table would hold,
// kept in memory and written to one JSON file a moment after they change, so the people the relay knows (their key hashes, names, visits, what they wrote,
// who asked for access) and its usage counts survive a restart. Nothing goes to a cloud.
//
// Only the lasting partitions are written: the guest book (g), access requests (a, ai), usage (u) and the relay's own notes (m). The command queue and the
// state channels (c, q, n, s, d) are short-lived by design (a command lives 5 minutes, the PC pushes state again every few seconds), so they stay in
// memory and the file stays small and rarely written.
//
// Like the DynamoDB table, it holds hashes and public data only (a key's hash, a poll secret's hash, a public key, a name): never a key, never a link.
// The file is written whole to a temporary file and swapped in, with the one before kept as .bak; a damaged file is set aside (never read from again, never
// deleted) and the relay starts with an empty table rather than failing, because the PC gives back the list of its friends each time it connects.
public sealed class FileTable : IRelayTable, IDisposable {
	private static readonly string[] Lasting = ["g", "a", "ai", "u", "m"];
	private static readonly TimeSpan Delay = TimeSpan.FromSeconds(2);

	private readonly LocalTable inner = new();
	private readonly string path;
	private readonly Action<string>? log;
	private readonly object saveGate = new();
	private readonly Timer timer;
	private int dirty;
	private bool disposed;

	public FileTable(string path, Action<string>? log = null) {
		this.path = path;
		this.log = log;
		timer = new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
		Load();
	}

	// How many rows were read from the file when it started (for the start-up line).
	public int Loaded { get; private set; }

	public Task<Row?> GetAsync(string pk, string sk, bool consistent = false, CancellationToken token = default) => inner.GetAsync(pk, sk, consistent, token);

	public Task<IReadOnlyList<Row>> QueryAsync(string pk, bool consistent = true, CancellationToken token = default) => inner.QueryAsync(pk, consistent, token);

	public async Task PutAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0) {
		await inner.PutAsync(pk, sk, values, ttlSeconds).ConfigureAwait(false);
		Changed(pk);
	}

	public async Task<bool> PutIfAbsentAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0) {
		var made = await inner.PutIfAbsentAsync(pk, sk, values, ttlSeconds).ConfigureAwait(false);

		if (made) {
			Changed(pk);
		}

		return made;
	}

	public async Task<Row?> UpdateAsync(string pk, string sk, IReadOnlyDictionary<string, object> set, Condition? when = null, long ttlSeconds = 0) {
		var row = await inner.UpdateAsync(pk, sk, set, when, ttlSeconds).ConfigureAwait(false);

		if (row is not null) {
			Changed(pk);
		}

		return row;
	}

	public async Task<Row> AddAsync(string pk, string sk, IReadOnlyDictionary<string, double> add, long ttlSeconds = 0) {
		var row = await inner.AddAsync(pk, sk, add, ttlSeconds).ConfigureAwait(false);
		Changed(pk);
		return row;
	}

	public async Task DeleteAsync(string pk, string sk) {
		await inner.DeleteAsync(pk, sk).ConfigureAwait(false);
		Changed(pk);
	}

	// Writes what is waiting now (the relay calls this when it stops, so the last two seconds are not lost).
	public void Flush() => Save();

	public void Dispose() {
		lock (saveGate) {
			if (disposed) {
				return;
			}

			disposed = true;
		}

		timer.Dispose();
		Save(force: true);
	}

	private void Changed(string pk) {
		if (Array.IndexOf(Lasting, pk) < 0) {
			return;
		}

		Interlocked.Exchange(ref dirty, 1);

		if (!disposed) {
			timer.Change(Delay, Timeout.InfiniteTimeSpan);
		}
	}

	private void Save(bool force = false) {
		lock (saveGate) {
			if (Interlocked.Exchange(ref dirty, 0) == 0 && !force) {
				return;
			}

			try {
				var rows = new JsonArray();
				var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

				foreach (var pk in Lasting) {
					foreach (var row in inner.QueryAsync(pk).GetAwaiter().GetResult()) {
						if (row.D("ttl") is > 0 and var until && until < now) {
							continue;
						}

						var item = new JsonObject();

						foreach (var (name, value) in row) {
							item[name] = value switch {
								string text => JsonValue.Create(text),
								double number => JsonValue.Create(number),
								long whole => JsonValue.Create((double)whole),
								int small => JsonValue.Create((double)small),
								_ => null
							};
						}

						rows.Add(item);
					}
				}

				var json = new JsonObject { ["v"] = 1, ["rows"] = rows }.ToJsonString();
				Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
				var temporary = path + ".tmp";
				File.WriteAllText(temporary, json);

				if (File.Exists(path)) {
					File.Replace(temporary, path, path + ".bak");
				}
				else {
					File.Move(temporary, path);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// Written again with the next change; the relay itself carries on from memory.
				Interlocked.Exchange(ref dirty, 1);
				log?.Invoke($"the table file could not be written ({exception.GetType().Name}); will try again");
			}
		}
	}

	private void Load() {
		foreach (var file in new[] { path, path + ".bak" }) {
			if (!File.Exists(file)) {
				continue;
			}

			try {
				var count = Read(file);
				Loaded = count;

				if (file != path) {
					log?.Invoke("the table file was damaged: started from the copy before it (.bak)");
					Interlocked.Exchange(ref dirty, 1);
					timer.Change(Delay, Timeout.InfiniteTimeSpan);
				}

				return;
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) {
				SetAside(file);
			}
		}
	}

	// Reads one file into the table; throws when it is not a table file (nothing is kept from a file that fails halfway).
	private int Read(string file) {
		var root = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new JsonException("not a table file");
		var rows = root["rows"] as JsonArray ?? throw new JsonException("no rows");
		var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		var parsed = new List<(string Pk, string Sk, Dictionary<string, object> Values, long Ttl)>();

		foreach (var item in rows.OfType<JsonObject>()) {
			var values = new Dictionary<string, object>(StringComparer.Ordinal);

			foreach (var (name, node) in item) {
				if (node is JsonValue value) {
					if (value.TryGetValue<string>(out var text)) {
						values[name] = text;
					}
					else if (value.TryGetValue<double>(out var number)) {
						values[name] = number;
					}
				}
			}

			if (!values.TryGetValue("pk", out var pk) || pk is not string pkText || Array.IndexOf(Lasting, pkText) < 0 || !values.TryGetValue("sk", out var sk) || sk is not string skText) {
				continue;
			}

			var ttl = values.TryGetValue("ttl", out var until) && until is double seconds ? (long)seconds : 0;

			if (ttl > 0 && ttl < now) {
				continue;
			}

			values.Remove("pk");
			values.Remove("sk");
			values.Remove("ttl");
			parsed.Add((pkText, skText, values, ttl));
		}

		foreach (var (pk, sk, values, ttl) in parsed) {
			inner.PutAsync(pk, sk, values, ttl).GetAwaiter().GetResult();
		}

		return parsed.Count;
	}

	// A file that can't be read is moved next to itself under a new name (kept for a look, never read again) so the next save doesn't overwrite it.
	private void SetAside(string file) {
		try {
			var target = file + ".damaged-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
			File.Move(file, target, overwrite: true);
			log?.Invoke($"the table file could not be read: set aside as {Path.GetFileName(target)}");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			log?.Invoke("the table file could not be read and could not be set aside");
		}
	}
}
