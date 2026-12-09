using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.ProxyServer;

// Friends: people the owner gave a token to, so they can look at the workers the owner shared with them (and, if the owner allows it, answer
// a worker's questions). A friend's key is NOT in Relay__KeysJson: the PC registers the list at run time (PUT /v1/agent/guests), so a new token
// needs no deploy. What the relay holds per friend is the key's hash, a label, and what the friend told it about themselves (a name) - never a
// key, never what was shared (the PC puts that on the friend's own channel, "share-<id>").

// A friend's key as the PC registered it: only the hash.
public sealed record GuestKey(string Id, string Label, string Hash, DateTimeOffset? Expires);

// What a friend told the relay (a name, free text from a stranger: a label, never a credential) and when they were here.
public sealed record GuestProfile(string Id, string Name, DateTimeOffset? FirstSeen, DateTimeOffset? LastSeen, long Visits);

public interface IGuestBook {
	// The PC's list of friend keys, replacing the one before. A shared store has it written before it is trusted here. Profiles of keys that are gone are dropped.
	Task SetKeysAsync(IReadOnlyList<GuestKey> keys);

	IReadOnlyList<GuestKey> Keys { get; }

	// Goes up whenever the list changes (here or on another instance).
	long KeysStamp { get; }

	// A shared store: reads what the other instances set (at most every few seconds). Never throws.
	Task SyncAsync(DateTimeOffset now);

	// The friend says their name. Error text when it can't be taken (empty, or too many changes lately); otherwise the cleaned name.
	Task<(string? Name, string? Error)> SetNameAsync(string id, string name, DateTimeOffset now);

	// This friend was here (a shared store writes it at most every few seconds per friend).
	Task SeenAsync(string id, DateTimeOffset now);

	Task<GuestProfile?> ProfileAsync(string id);

	Task<IReadOnlyList<GuestProfile>> ProfilesAsync();
}

public static partial class GuestRules {
	public const int MaxKeys = 50;
	public const int MaxNameLength = 24;
	public const int NameChangesPerHour = 5;
	public static readonly TimeSpan NameWindow = TimeSpan.FromHours(1);

	[GeneratedRegex("^[a-z0-9]{4,12}$", RegexOptions.CultureInvariant)]
	private static partial Regex IdShape();

	[GeneratedRegex("^[A-Za-z0-9_-]{40,64}$", RegexOptions.CultureInvariant)]
	private static partial Regex HashShape();

	public static bool ValidId(string id) => IdShape().IsMatch(id);

	// The key records the PC sent, as far as they are usable (the rest are dropped, not trusted).
	public static List<GuestKey> Clean(IEnumerable<GuestKey> keys, Func<string, bool> taken) {
		var list = new List<GuestKey>();

		foreach (var key in keys) {
			if (list.Count >= MaxKeys) {
				break;
			}

			if (!ValidId(key.Id) || !HashShape().IsMatch(key.Hash) || taken(key.Id) || list.Any(item => item.Id == key.Id)) {
				continue;
			}

			list.Add(key with { Label = CleanText(key.Label, 60) ?? "friend" });
		}

		return list;
	}

	// The name as it will be kept: control and format characters (line breaks, bidi overrides, zero-width marks) dropped, runs of spaces made
	// one, cut at MaxNameLength characters (never in the middle of one). null when nothing is left. Pages and panels still show it as plain
	// text: this makes it tidy, the escaping is what makes it safe.
	public static string? CleanName(string? raw) => CleanText(raw, MaxNameLength);

	public static string? CleanText(string? raw, int max) {
		if (string.IsNullOrWhiteSpace(raw)) {
			return null;
		}

		var builder = new StringBuilder();
		var space = false;

		foreach (var rune in raw.EnumerateRunes()) {
			// Tabs, line breaks and the like are spaces (so two words on two lines stay two words); the other control and format characters
			// (a bell, zero-width marks, bidi overrides) are dropped, as are unassigned and private-use ones.
			if (Rune.IsWhiteSpace(rune)) {
				space = builder.Length > 0;
				continue;
			}

			if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse) {
				continue;
			}

			if (space) {
				builder.Append(' ');
				space = false;
			}

			builder.Append(rune.ToString());
		}

		var text = builder.ToString();

		if (text.Length == 0) {
			return null;
		}

		// By text element, so an emoji or an accent isn't cut in two.
		var elements = StringInfo.GetTextElementEnumerator(text);
		var kept = new StringBuilder();
		var count = 0;

		while (elements.MoveNext() && count < max) {
			kept.Append((string)elements.Current);
			count++;
		}

		return kept.ToString().Trim();
	}

	// One change counts against an hour's allowance of NameChangesPerHour. Returns the new (windowStart, changes) or null when it is over.
	public static (DateTimeOffset Start, int Changes)? CountChange(DateTimeOffset? start, int changes, DateTimeOffset now) {
		if (start is not { } began || now - began >= NameWindow) {
			return (now, 1);
		}

		return changes >= NameChangesPerHour ? null : (began, changes + 1);
	}
}

// Memory version (one process): IBM, Azure, a container.
public sealed class GuestBook : IGuestBook {
	private sealed class Entry {
		public string Name = "";
		public DateTimeOffset? First, Last, WindowStart;
		public long Visits;
		public int Changes;
	}

	private readonly object gate = new();
	private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
	private readonly Func<string, bool> taken;
	private GuestKey[] keys = [];
	private long stamp;

	// `taken`: an id that already belongs to a key in the relay's own list (a friend can't take its place).
	public GuestBook(Func<string, bool>? taken = null) {
		this.taken = taken ?? (_ => false);
	}

	public IReadOnlyList<GuestKey> Keys => Volatile.Read(ref keys);

	public long KeysStamp => Volatile.Read(ref stamp);

	public Task SetKeysAsync(IReadOnlyList<GuestKey> list) {
		var clean = GuestRules.Clean(list, taken);

		lock (gate) {
			Volatile.Write(ref keys, [.. clean]);

			foreach (var gone in entries.Keys.Where(id => clean.All(key => key.Id != id)).ToList()) {
				entries.Remove(gone);
			}
		}

		Interlocked.Increment(ref stamp);
		return Task.CompletedTask;
	}

	public Task SyncAsync(DateTimeOffset now) => Task.CompletedTask;

	public Task<(string? Name, string? Error)> SetNameAsync(string id, string name, DateTimeOffset now) {
		var clean = GuestRules.CleanName(name);

		if (clean is null) {
			return Task.FromResult<(string?, string?)>((null, "give a name"));
		}

		lock (gate) {
			if (Keys.All(key => key.Id != id)) {
				return Task.FromResult<(string?, string?)>((null, "unknown key"));
			}

			var entry = Get(id);

			if (entry.Name == clean) {
				return Task.FromResult<(string?, string?)>((clean, null));
			}

			if (GuestRules.CountChange(entry.WindowStart, entry.Changes, now) is not { } next) {
				return Task.FromResult<(string?, string?)>((null, "too many name changes: try again in a while"));
			}

			(entry.WindowStart, entry.Changes) = (next.Start, next.Changes);
			entry.Name = clean;
			return Task.FromResult<(string?, string?)>((clean, null));
		}
	}

	public Task SeenAsync(string id, DateTimeOffset now) {
		lock (gate) {
			if (Keys.Any(key => key.Id == id)) {
				var entry = Get(id);
				entry.First ??= now;
				entry.Last = now;
				entry.Visits++;
			}
		}

		return Task.CompletedTask;
	}

	public Task<GuestProfile?> ProfileAsync(string id) {
		lock (gate) {
			return Task.FromResult(Keys.Any(key => key.Id == id) ? Profile(id) : null);
		}
	}

	public Task<IReadOnlyList<GuestProfile>> ProfilesAsync() {
		lock (gate) {
			return Task.FromResult<IReadOnlyList<GuestProfile>>(Keys.Select(key => Profile(key.Id)).ToList());
		}
	}

	private Entry Get(string id) {
		if (!entries.TryGetValue(id, out var entry)) {
			entries[id] = entry = new Entry();
		}

		return entry;
	}

	private GuestProfile Profile(string id) {
		var entry = Get(id);
		return new GuestProfile(id, entry.Name, entry.First, entry.Last, entry.Visits);
	}
}

// The same over a shared table (every Lambda instance sees one list and one set of profiles). Rows, partition "g": "keys" (attribute k: the
// list as JSON) and "p:<id>" per friend (nm name, fs/ls first and last seen in ms, vs visits, nw/nc the name-change window).
public sealed class SharedGuestBook : IGuestBook {
	private const string Pk = "g";
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

	private readonly IRelayTable table;
	private readonly Func<string, bool> taken;
	private readonly TimeSpan pull;
	private readonly TimeSpan write;
	private readonly SemaphoreSlim gate = new(1, 1);
	private readonly Dictionary<string, long> wrote = new(StringComparer.Ordinal);
	private GuestKey[] keys = [];
	private string keysJson = "";
	private long stamp;
	private long pulledTicks;

	public SharedGuestBook(IRelayTable table, Func<string, bool>? taken = null, TimeSpan? pullEvery = null, TimeSpan? writeEvery = null) {
		this.table = table;
		this.taken = taken ?? (_ => false);
		pull = pullEvery ?? TimeSpan.FromSeconds(3);
		write = writeEvery ?? TimeSpan.FromSeconds(10);
	}

	public IReadOnlyList<GuestKey> Keys => Volatile.Read(ref keys);

	public long KeysStamp => Volatile.Read(ref stamp);

	public async Task SetKeysAsync(IReadOnlyList<GuestKey> list) {
		var clean = GuestRules.Clean(list, taken);
		var text = JsonSerializer.Serialize(clean, Json);

		// Written before it is trusted here: a list that didn't reach the store would only be true on this instance.
		await table.UpdateAsync(Pk, "keys", new Dictionary<string, object> { ["k"] = text }).ConfigureAwait(false);

		foreach (var row in await table.QueryAsync(Pk).ConfigureAwait(false)) {
			if (row.Sk.StartsWith("p:", StringComparison.Ordinal) && clean.All(key => "p:" + key.Id != row.Sk)) {
				await table.DeleteAsync(Pk, row.Sk).ConfigureAwait(false);
			}
		}

		Volatile.Write(ref keys, [.. clean]);
		keysJson = text;
		Interlocked.Increment(ref stamp);
	}

	public async Task SyncAsync(DateTimeOffset now) {
		if (now.UtcTicks - Volatile.Read(ref pulledTicks) < pull.Ticks || !await gate.WaitAsync(0).ConfigureAwait(false)) {
			return;
		}

		try {
			var row = await table.GetAsync(Pk, "keys").ConfigureAwait(false);
			var text = row?.S("k") ?? "";

			if (text.Length > 0 && text != keysJson) {
				try {
					Volatile.Write(ref keys, [.. GuestRules.Clean(JsonSerializer.Deserialize<GuestKey[]>(text, Json) ?? [], taken)]);
					keysJson = text;
					Interlocked.Increment(ref stamp);
				}
				catch (JsonException) {
					// A row this version can't read: keep what we have.
				}
			}
		}
		catch (Exception) {
			// The store can't be reached just now: carry on with the last list.
		}
		finally {
			Volatile.Write(ref pulledTicks, now.UtcTicks);
			gate.Release();
		}
	}

	public async Task<(string? Name, string? Error)> SetNameAsync(string id, string name, DateTimeOffset now) {
		var clean = GuestRules.CleanName(name);

		if (clean is null) {
			return (null, "give a name");
		}

		if (Keys.All(key => key.Id != id)) {
			return (null, "unknown key");
		}

		var row = await table.GetAsync(Pk, "p:" + id, consistent: true).ConfigureAwait(false);

		if (row?.S("nm") == clean) {
			return (clean, null);
		}

		DateTimeOffset? start = row is not null && row.L("nw") > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(row.L("nw")) : null;

		if (GuestRules.CountChange(start, (int)(row?.L("nc") ?? 0), now) is not { } next) {
			return (null, "too many name changes: try again in a while");
		}

		await table.UpdateAsync(Pk, "p:" + id, new Dictionary<string, object> { ["nm"] = clean, ["nw"] = (double)next.Start.ToUnixTimeMilliseconds(), ["nc"] = (double)next.Changes }).ConfigureAwait(false);
		return (clean, null);
	}

	public async Task SeenAsync(string id, DateTimeOffset now) {
		if (Keys.All(key => key.Id != id)) {
			return;
		}

		lock (wrote) {
			if (wrote.TryGetValue(id, out var last) && now.UtcTicks - last < write.Ticks) {
				return;
			}

			wrote[id] = now.UtcTicks;
		}

		try {
			var ms = (double)now.ToUnixTimeMilliseconds();
			await table.UpdateAsync(Pk, "p:" + id, new Dictionary<string, object> { ["ls"] = ms }).ConfigureAwait(false);
			await table.UpdateAsync(Pk, "p:" + id, new Dictionary<string, object> { ["fs"] = ms }, Condition.Absent("fs")).ConfigureAwait(false);
			await table.AddAsync(Pk, "p:" + id, new Dictionary<string, double> { ["vs"] = 1 }).ConfigureAwait(false);
		}
		catch (Exception) {
			// Only a convenience for the owner's list.
		}
	}

	public async Task<GuestProfile?> ProfileAsync(string id) =>
		Keys.Any(key => key.Id == id) ? Profile(id, await table.GetAsync(Pk, "p:" + id, consistent: true).ConfigureAwait(false)) : null;

	public async Task<IReadOnlyList<GuestProfile>> ProfilesAsync() {
		var rows = (await table.QueryAsync(Pk).ConfigureAwait(false)).Where(row => row.Sk.StartsWith("p:", StringComparison.Ordinal)).ToDictionary(row => row.Sk[2..], StringComparer.Ordinal);
		return Keys.Select(key => Profile(key.Id, rows.GetValueOrDefault(key.Id))).ToList();
	}

	private static GuestProfile Profile(string id, Row? row) => new(
		id,
		row?.S("nm") ?? "",
		row is not null && row.L("fs") > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(row.L("fs")) : null,
		row is not null && row.L("ls") > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(row.L("ls")) : null,
		row?.L("vs") ?? 0);
}
