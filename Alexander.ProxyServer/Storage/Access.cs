using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.ProxyServer;

// Access requests: a person with no link asks the owner for one, on a page everybody can open. This is the relay's half; the owner decides on the PC.
//
//   1. the owner switches the form on (the PC says so with the friends' key list); while it is off the relay answers "closed" and stores nothing;
//   2. the visitor's page makes an ECDH key pair in the browser (the private key never leaves it) and posts {name, note, public key, device, poll secret
//      (only its hash is kept)}: the request waits here, at most 7 days;
//   3. the PC fetches the waiting ones and shows them; the owner approves: the PC makes the friend as it always does, ENCRYPTS the link to the visitor's
//      public key (ECDH + HKDF + AES-GCM) and puts only the ciphertext here; or denies (and may block that device for a while);
//   4. the visitor's page polls with its poll secret, takes the ciphertext, decrypts it with its private key and saves the link like any other.
//
// What this class never holds: a friend's key or signing secret in the clear (only ciphertext it can't open), a poll secret (only a hash), an address (only
// a hash of it, for counting). The name and the note are free text from a stranger: cleaned here, shown only as plain text, never given to anything.
// It runs over an IRelayTable (a shared one on AWS, a local one otherwise), so every instance sees the same requests.
public sealed record AccessRequest(string Id, string Name, string Note, string PublicKey, DateTimeOffset At);

// pending | approved | declined | unknown, and for approved the ciphertext bundle {"epk","n","ct"}.
public sealed record AccessPoll(string State, string? Bundle);

public sealed record AccessAsk(AccessRequest? Request, string? Error, int Status);

public interface IAccessBook {
	// Is the form on (the owner's switch, as the PC last said). Cheap.
	bool Open { get; }

	Task SetOpenAsync(bool open);

	// A shared store: reads what other instances were told (at most every few seconds). Never throws.
	Task SyncAsync(DateTimeOffset now);

	Task<AccessAsk> RequestAsync(string clientKey, string device, string name, string note, string publicKey, string pollSecret, DateTimeOffset now);

	Task<AccessPoll> PollAsync(string id, string pollSecret, DateTimeOffset now);

	// The visitor has what they came for (or gave up): the request goes.
	Task<bool> ForgetAsync(string id, string pollSecret);

	// For the PC: the requests still waiting for a decision (oldest first).
	Task<IReadOnlyList<AccessRequest>> PendingAsync(DateTimeOffset now);

	// The PC decides. False when the request isn't waiting any more.
	Task<bool> ApproveAsync(string id, string bundle, DateTimeOffset now);

	Task<bool> DenyAsync(string id, bool block, DateTimeOffset now);
}

public static partial class AccessRules {
	public const int MaxBody = 1024;
	public const int MaxBundle = 2600;
	public const int MaxName = 40;
	public const int MaxNote = 300;
	public const int MaxPending = 50;
	public const int PerClientPerHour = 5;
	public static readonly TimeSpan Keep = TimeSpan.FromDays(7);
	public static readonly TimeSpan ResultKeep = TimeSpan.FromHours(24);
	public static readonly TimeSpan BlockFor = TimeSpan.FromDays(7);

	[GeneratedRegex("^[a-f0-9]{16}$", RegexOptions.CultureInvariant)]
	private static partial Regex IdShape();

	[GeneratedRegex("^[a-z0-9]{16,40}$", RegexOptions.CultureInvariant)]
	private static partial Regex DeviceShape();

	[GeneratedRegex("^[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant)]
	private static partial Regex SecretShape();

	[GeneratedRegex("^[A-Za-z0-9_-]{87}$", RegexOptions.CultureInvariant)]
	private static partial Regex PublicKeyShape();

	[GeneratedRegex("^[A-Za-z0-9_-]{16}$", RegexOptions.CultureInvariant)]
	private static partial Regex NonceShape();

	[GeneratedRegex("^[A-Za-z0-9_-]{16,2000}$", RegexOptions.CultureInvariant)]
	private static partial Regex CipherShape();

	public static bool ValidId(string? id) => id is not null && IdShape().IsMatch(id);

	public static bool ValidDevice(string? id) => id is not null && DeviceShape().IsMatch(id);

	public static bool ValidSecret(string? secret) => secret is not null && SecretShape().IsMatch(secret);

	// An uncompressed P-256 point (0x04 + x + y = 65 bytes), base64url.
	public static bool ValidPublicKey(string? key) {
		if (key is null || !PublicKeyShape().IsMatch(key)) {
			return false;
		}

		var bytes = FromBase64Url(key);
		return bytes is { Length: 65 } && bytes[0] == 4;
	}

	// What the PC puts out for the visitor: {"epk": ephemeral public key, "n": 12-byte nonce, "ct": ciphertext + tag}, nothing else. Returned re-made
	// from its three fields (so nothing else rides along), or null.
	public static string? CleanBundle(string? json) {
		if (json is null || json.Length > MaxBundle) {
			return null;
		}

		try {
			using var document = JsonDocument.Parse(json);

			if (document.RootElement.ValueKind != JsonValueKind.Object) {
				return null;
			}

			string? Field(string name) => document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
			var (epk, nonce, cipher) = (Field("epk"), Field("n"), Field("ct"));

			if (!ValidPublicKey(epk) || nonce is null || !NonceShape().IsMatch(nonce) || cipher is null || !CipherShape().IsMatch(cipher)) {
				return null;
			}

			return JsonSerializer.Serialize(new { epk, n = nonce, ct = cipher });
		}
		catch (JsonException) {
			return null;
		}
	}

	// Only a hash of the poll secret is kept (and of an address, to count requests by): what is stored can't be used to take anybody's place.
	public static string Hash(string purpose, string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("alx-access-" + purpose + ":" + value))).ToLowerInvariant();

	public static string ClientKey(string address) => Hash("client", address)[..24];

	public static byte[]? FromBase64Url(string text) {
		try {
			var padded = text.Replace('-', '+').Replace('_', '/');
			padded += new string('=', (4 - padded.Length % 4) % 4);
			return Convert.FromBase64String(padded);
		}
		catch (FormatException) {
			return null;
		}
	}
}

public sealed class AccessBook : IAccessBook {
	private const string Pk = "a";
	private const string Counters = "ai";

	private readonly IRelayTable table;
	private readonly TimeSpan pull;
	private volatile bool open;
	private long pulledTicks;

	public AccessBook(IRelayTable table, TimeSpan? pullEvery = null) {
		this.table = table;
		pull = pullEvery ?? TimeSpan.FromSeconds(3);
	}

	public bool Open => open;

	public async Task SetOpenAsync(bool value) {
		await table.UpdateAsync(Pk, "cfg", new Dictionary<string, object> { ["o"] = value ? 1.0 : 0.0 }).ConfigureAwait(false);
		open = value;
	}

	public async Task SyncAsync(DateTimeOffset now) {
		var last = Interlocked.Read(ref pulledTicks);

		if (last != 0 && now.UtcTicks - last < pull.Ticks) {
			return;
		}

		Interlocked.Exchange(ref pulledTicks, now.UtcTicks);

		try {
			if (await table.GetAsync(Pk, "cfg").ConfigureAwait(false) is { } row) {
				open = row.D("o") > 0;
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException) {
			// The last known answer stands.
		}
	}

	public async Task<AccessAsk> RequestAsync(string clientKey, string device, string name, string note, string publicKey, string pollSecret, DateTimeOffset now) {
		if (!open) {
			return new AccessAsk(null, "closed", 403);
		}

		var cleanName = GuestRules.CleanText(name, AccessRules.MaxName);
		var cleanNote = GuestRules.CleanRequest(note, AccessRules.MaxNote) ?? "";

		if (!AccessRules.ValidDevice(device) || !AccessRules.ValidPublicKey(publicKey) || !AccessRules.ValidSecret(pollSecret) || string.IsNullOrWhiteSpace(cleanName)) {
			return new AccessAsk(null, "give your name", 400);
		}

		if (await table.GetAsync(Counters, "b:" + device, consistent: true).ConfigureAwait(false) is { } blocked && blocked.L("u") > now.ToUnixTimeMilliseconds()) {
			return new AccessAsk(null, "not now: try again later", 429);
		}

		var rows = await table.QueryAsync(Pk).ConfigureAwait(false);
		var waiting = rows.Where(row => row.Sk.StartsWith("r:", StringComparison.Ordinal) && Live(row, now) && row.S("st") == "p").ToList();

		if (waiting.Any(row => row.S("dv") == device)) {
			return new AccessAsk(null, "you already asked: wait for the owner", 409);
		}

		if (waiting.Count >= AccessRules.MaxPending) {
			return new AccessAsk(null, "too many people are waiting: try again later", 503);
		}

		var counter = await table.GetAsync(Counters, "i:" + clientKey, consistent: true).ConfigureAwait(false);
		DateTimeOffset? start = counter is not null && counter.L("w") > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(counter.L("w")) : null;

		if (GuestRules.CountUse(start, (int)(counter?.L("c") ?? 0), now, AccessRules.PerClientPerHour, TimeSpan.FromHours(1)) is not { } next) {
			return new AccessAsk(null, "too many requests lately: try again in a while", 429);
		}

		await table.UpdateAsync(Counters, "i:" + clientKey, new Dictionary<string, object> { ["w"] = (double)next.Start.ToUnixTimeMilliseconds(), ["c"] = (double)next.Count }, null, (now + TimeSpan.FromHours(2)).ToUnixTimeSeconds()).ConfigureAwait(false);

		var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

		await table.PutAsync(Pk, "r:" + id, new Dictionary<string, object> {
			["n"] = cleanName, ["t"] = cleanNote, ["k"] = publicKey, ["ph"] = AccessRules.Hash("poll", pollSecret), ["dv"] = device,
			["at"] = (double)now.ToUnixTimeMilliseconds(), ["st"] = "p"
		}, (now + AccessRules.Keep).ToUnixTimeSeconds()).ConfigureAwait(false);

		return new AccessAsk(new AccessRequest(id, cleanName, cleanNote, publicKey, now), null, 201);
	}

	public async Task<AccessPoll> PollAsync(string id, string pollSecret, DateTimeOffset now) {
		if (await Mine(id, pollSecret, now).ConfigureAwait(false) is not { } row) {
			return new AccessPoll("unknown", null);
		}

		switch (row.S("st")) {
			case "a":
				return new AccessPoll("approved", row.S("b"));

			case "d":
				// Told once: then it is gone.
				await table.DeleteAsync(Pk, "r:" + id).ConfigureAwait(false);
				return new AccessPoll("declined", null);

			default:
				return new AccessPoll("pending", null);
		}
	}

	public async Task<bool> ForgetAsync(string id, string pollSecret) {
		if (await Mine(id, pollSecret, DateTimeOffset.UtcNow).ConfigureAwait(false) is null) {
			return false;
		}

		await table.DeleteAsync(Pk, "r:" + id).ConfigureAwait(false);
		return true;
	}

	public async Task<IReadOnlyList<AccessRequest>> PendingAsync(DateTimeOffset now) {
		var list = new List<AccessRequest>();

		foreach (var row in await table.QueryAsync(Pk).ConfigureAwait(false)) {
			if (row.Sk.StartsWith("r:", StringComparison.Ordinal) && AccessRules.ValidId(row.Sk[2..]) && row.S("st") == "p" && Live(row, now)) {
				list.Add(new AccessRequest(row.Sk[2..], row.S("n"), row.S("t"), row.S("k"), DateTimeOffset.FromUnixTimeMilliseconds(row.L("at"))));
			}
		}

		return [.. list.OrderBy(request => request.At)];
	}

	public async Task<bool> ApproveAsync(string id, string bundle, DateTimeOffset now) {
		if (!AccessRules.ValidId(id) || AccessRules.CleanBundle(bundle) is not { } clean || await Waiting(id, now).ConfigureAwait(false) is null) {
			return false;
		}

		return await table.UpdateAsync(Pk, "r:" + id, new Dictionary<string, object> { ["st"] = "a", ["b"] = clean, ["da"] = (double)now.ToUnixTimeMilliseconds() }, Condition.Is("st", "p"), (now + AccessRules.ResultKeep).ToUnixTimeSeconds()).ConfigureAwait(false) is not null;
	}

	public async Task<bool> DenyAsync(string id, bool block, DateTimeOffset now) {
		if (!AccessRules.ValidId(id) || await Waiting(id, now).ConfigureAwait(false) is not { } row) {
			return false;
		}

		var done = await table.UpdateAsync(Pk, "r:" + id, new Dictionary<string, object> { ["st"] = "d", ["da"] = (double)now.ToUnixTimeMilliseconds() }, Condition.Is("st", "p"), (now + AccessRules.ResultKeep).ToUnixTimeSeconds()).ConfigureAwait(false) is not null;

		if (done && block && AccessRules.ValidDevice(row.S("dv"))) {
			await table.PutAsync(Counters, "b:" + row.S("dv"), new Dictionary<string, object> { ["u"] = (double)(now + AccessRules.BlockFor).ToUnixTimeMilliseconds() }, (now + AccessRules.BlockFor).ToUnixTimeSeconds()).ConfigureAwait(false);
		}

		return done;
	}

	private async Task<Row?> Waiting(string id, DateTimeOffset now) =>
		await table.GetAsync(Pk, "r:" + id, consistent: true).ConfigureAwait(false) is { } row && row.S("st") == "p" && Live(row, now) ? row : null;

	// The request, if this poll secret is the one it was made with (compared without leaking where they differ) and it hasn't run out.
	private async Task<Row?> Mine(string id, string pollSecret, DateTimeOffset now) {
		if (!AccessRules.ValidId(id) || !AccessRules.ValidSecret(pollSecret)) {
			return null;
		}

		var row = await table.GetAsync(Pk, "r:" + id, consistent: true).ConfigureAwait(false);

		if (row is null || !Live(row, now)) {
			return null;
		}

		var given = Encoding.ASCII.GetBytes(AccessRules.Hash("poll", pollSecret));
		var kept = Encoding.ASCII.GetBytes(row.S("ph"));
		return given.Length == kept.Length && CryptographicOperations.FixedTimeEquals(given, kept) ? row : null;
	}

	// A pending request lives 7 days from when it was made, a decided one 24 hours from the decision (a table may keep a row a while after its time).
	private static bool Live(Row row, DateTimeOffset now) {
		var made = DateTimeOffset.FromUnixTimeMilliseconds(row.L("at"));

		if (row.S("st") == "p") {
			return now - made <= AccessRules.Keep;
		}

		return now - DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(row.L("da"), 1)) <= AccessRules.ResultKeep;
	}
}

// One process, its own memory: the table behind the access book when the relay isn't on a shared store.
public sealed class LocalTable : IRelayTable {
	private readonly object gate = new();
	private readonly Dictionary<(string, string), Row> rows = [];

	public Task<Row?> GetAsync(string pk, string sk, bool consistent = false, CancellationToken token = default) {
		lock (gate) {
			return Task.FromResult(rows.TryGetValue((pk, sk), out var row) ? new Row(row) : null);
		}
	}

	public Task<IReadOnlyList<Row>> QueryAsync(string pk, bool consistent = true, CancellationToken token = default) {
		lock (gate) {
			return Task.FromResult<IReadOnlyList<Row>>([.. rows.Where(pair => pair.Key.Item1 == pk).OrderBy(pair => pair.Key.Item2, StringComparer.Ordinal).Select(pair => new Row(pair.Value))]);
		}
	}

	public Task PutAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0) {
		lock (gate) {
			rows[(pk, sk)] = Make(pk, sk, values, ttlSeconds);
			Prune();
		}

		return Task.CompletedTask;
	}

	public Task<bool> PutIfAbsentAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0) {
		lock (gate) {
			if (rows.ContainsKey((pk, sk))) {
				return Task.FromResult(false);
			}

			rows[(pk, sk)] = Make(pk, sk, values, ttlSeconds);
			return Task.FromResult(true);
		}
	}

	public Task<Row?> UpdateAsync(string pk, string sk, IReadOnlyDictionary<string, object> set, Condition? when = null, long ttlSeconds = 0) {
		lock (gate) {
			rows.TryGetValue((pk, sk), out var row);

			if (when is { } condition) {
				var has = row is not null && row.TryGetValue(condition.Field, out _);

				if (condition.Value is null ? has : !has || !Same(row![condition.Field], condition.Value)) {
					return Task.FromResult<Row?>(null);
				}
			}

			row ??= rows[(pk, sk)] = new Row { ["pk"] = pk, ["sk"] = sk };

			foreach (var (name, value) in set) {
				row[name] = value;
			}

			if (ttlSeconds > 0) {
				row["ttl"] = (double)ttlSeconds;
			}

			return Task.FromResult<Row?>(new Row(row));
		}
	}

	public Task<Row> AddAsync(string pk, string sk, IReadOnlyDictionary<string, double> add, long ttlSeconds = 0) {
		lock (gate) {
			if (!rows.TryGetValue((pk, sk), out var row)) {
				row = rows[(pk, sk)] = new Row { ["pk"] = pk, ["sk"] = sk };
			}

			foreach (var (name, value) in add) {
				row[name] = row.D(name) + value;
			}

			if (ttlSeconds > 0) {
				row["ttl"] = (double)ttlSeconds;
			}

			return Task.FromResult(new Row(row));
		}
	}

	public Task DeleteAsync(string pk, string sk) {
		lock (gate) {
			rows.Remove((pk, sk));
		}

		return Task.CompletedTask;
	}

	// Rows past their time are dropped now and then (a database does it by itself), so a long-running relay doesn't collect them.
	private void Prune() {
		var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

		foreach (var key in rows.Where(pair => pair.Value.D("ttl") is > 0 and var until && until < now).Select(pair => pair.Key).ToList()) {
			rows.Remove(key);
		}
	}

	private static Row Make(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds) {
		var row = new Row { ["pk"] = pk, ["sk"] = sk };

		foreach (var (name, value) in values) {
			row[name] = value;
		}

		if (ttlSeconds > 0) {
			row["ttl"] = (double)ttlSeconds;
		}

		return row;
	}

	private static bool Same(object a, object b) =>
		a is string x && b is string y ? x == y : a is not string && b is not string && Convert.ToDouble(a, CultureInfo.InvariantCulture) == Convert.ToDouble(b, CultureInfo.InvariantCulture);
}
