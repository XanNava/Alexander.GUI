using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.ProxyServer;

// What a key may do.
//   agent    the PC: push state, take commands, give results, say where to go next, keep the revoked list
//   read     the phone: look at the state and at a command's answer
//   command  the phone: queue a command (the PC checks its signature before it does anything)
//   admin    the PC again: the request log, the list of keys
//   guest    a friend of the owner's (keys the PC registers at run time, see Storage\Guests.cs): its OWN state channel ("share-<id>"), its own name,
//            and signed commands under /v1/guest/ only - nothing else. Never combined with another scope.
public static class Scopes {
	public const string Agent = "agent";
	public const string Read = "read";
	public const string Command = "command";
	public const string Admin = "admin";
	public const string Guest = "guest";

	public static readonly string[] All = [Agent, Read, Command, Admin, Guest];

	// A key that is a friend's and nothing more.
	public static bool IsGuestOnly(this Principal who) => who.Has(Guest) && !who.Has(Agent) && !who.Has(Read) && !who.Has(Command) && !who.Has(Admin);
}

// A key as the relay knows it: never the key itself, only its SHA-256.
public sealed record KeyRecord(string Id, string Label, string[] Scopes, string Hash, DateTimeOffset? Expires);

// Who is calling, once the key checked out.
public sealed record Principal(string Id, string Label, string[] Scopes) {
	public bool Has(string scope) => Scopes.Contains(scope);
}

// Keys look like  alxr_<id>_<secret>  (id: 4-12 lower-case letters and digits, secret: 43 base64url characters = 256 random bits).
// The id finds the record; the hash of the whole key is compared in constant time. 256 random bits can't be guessed, so a
// plain SHA-256 is enough (no slow hash needed) - what's worth protecting is the key's secrecy in transit and on the phone.
public sealed class ApiKeys {
	private static readonly Regex Shape = new(@"^alxr_([a-z0-9]{4,12})_([A-Za-z0-9_-]{32,64})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
	private static readonly byte[] Nothing = SHA256.HashData("no such key"u8);

	private readonly Dictionary<string, KeyRecord> byId = new(StringComparer.Ordinal);
	private volatile Dictionary<string, KeyRecord> guests = new(StringComparer.Ordinal);
	private volatile ConcurrentDictionary<string, byte> revoked = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, DateTimeOffset> lastUsed = new(StringComparer.Ordinal);

	public ApiKeys(string keysJson, out string problem) {
		problem = "";

		if (string.IsNullOrWhiteSpace(keysJson)) {
			problem = "no keys are configured (Relay__KeysJson is empty): every request will be refused";
			return;
		}

		try {
			// The list as JSON, or the same JSON as base64: a cloud CLI on Windows mangles the quotes of a JSON value, base64 goes through unharmed.
			keysJson = keysJson.TrimStart();

			if (!keysJson.StartsWith('[')) {
				var plain = keysJson.Trim().Replace('-', '+').Replace('_', '/');
				keysJson = Encoding.UTF8.GetString(Convert.FromBase64String(plain.PadRight(plain.Length + (4 - plain.Length % 4) % 4, '=')));
			}

			var records = JsonSerializer.Deserialize<List<KeyRecord>>(keysJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];

			foreach (var record in records) {
				if (record.Id is not { Length: >= 4 and <= 12 } || record.Hash is not { Length: >= 40 } || record.Scopes is not { Length: > 0 } || record.Scopes.Any(scope => !Scopes.All.Contains(scope))) {
					problem = "a key in Relay__KeysJson is malformed and was skipped";
					continue;
				}

				byId[record.Id] = record;
			}
		}
		catch (Exception exception) when (exception is JsonException or FormatException) {
			problem = "Relay__KeysJson is neither JSON nor base64 of JSON: every request will be refused";
		}
	}

	public int Count => byId.Count;

	public static string Hash(string key) => Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

	public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

	// The key in an "Authorization: Bearer ..." header. null = refused, with why (for the log; the caller says only "unauthorized").
	public Principal? Check(string? header, DateTimeOffset now, out string why) {
		why = "no key";

		if (header is null || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) {
			return null;
		}

		var key = header[7..].Trim();
		var match = Shape.Match(key);

		if (!match.Success) {
			why = "bad key shape";
			return null;
		}

		// The relay's own keys first; a friend's key never shadows one of them (SetGuests skips an id that is taken).
		var record = byId.GetValueOrDefault(match.Groups[1].Value) ?? guests.GetValueOrDefault(match.Groups[1].Value);

		// Compare something either way, so an unknown id takes as long as a wrong secret.
		var wanted = record is null ? Nothing : TryDecode(record.Hash);
		var given = SHA256.HashData(Encoding.UTF8.GetBytes(key));

		if (!CryptographicOperations.FixedTimeEquals(wanted, given) || record is null) {
			why = "unknown key";
			return null;
		}

		if (revoked.ContainsKey(record.Id)) {
			why = "revoked key";
			return null;
		}

		if (record.Expires is { } expires && expires <= now) {
			why = "expired key";
			return null;
		}

		lastUsed[record.Id] = now;
		return new Principal(record.Id, record.Label, record.Scopes);
	}

	// The PC says which keys are revoked, every time it connects: a relay that restarts forgets what it was told, the PC doesn't.
	public void SetRevoked(IEnumerable<string> ids) {
		// Built aside and swapped in: a request that checks a key meanwhile sees the old list or the new one, never an empty one.
		var next = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

		foreach (var id in ids) {
			if (id.Length is >= 4 and <= 12) {
				next[id] = 0;
			}
		}

		revoked = next;
	}

	// The friends' keys the PC registered (replacing the list before): each is a key with the one scope `guest`, the hash and the expiry the PC gave.
	public void SetGuests(IEnumerable<GuestKey> list) {
		var next = new Dictionary<string, KeyRecord>(StringComparer.Ordinal);

		foreach (var key in list) {
			if (!byId.ContainsKey(key.Id)) {
				next[key.Id] = new KeyRecord(key.Id, key.Label, [Scopes.Guest], key.Hash, key.Expires);
			}
		}

		// Swapped in whole: a request that checks a key meanwhile sees the old list or the new one, never half of one.
		guests = next;
	}

	public IEnumerable<object> List() =>
		byId.Values.Concat(guests.Values).OrderBy(record => record.Id, StringComparer.Ordinal).Select(record => new {
			id = record.Id,
			label = record.Label,
			scopes = record.Scopes,
			expires = record.Expires,
			revoked = revoked.ContainsKey(record.Id),
			lastUsed = lastUsed.TryGetValue(record.Id, out var at) ? at : (DateTimeOffset?)null
		});

	private static byte[] TryDecode(string hash) {
		try {
			var padded = hash.Replace('-', '+').Replace('_', '/');
			padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
			return Convert.FromBase64String(padded);
		}
		catch (FormatException) {
			return Nothing;
		}
	}
}
