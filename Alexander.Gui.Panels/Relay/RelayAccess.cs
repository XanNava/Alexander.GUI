using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Relay;

// Access requests, the PC's half (the page's half is Alexander.UI.Mobile\web\access.js, the relay's is Alexander.ProxyServer\Storage\Access.cs).
//   * a person with no link opens the access page and asks (a name and a note). Their browser made a key pair; the relay holds the request and the
//     PUBLIC key; this PC fetches the waiting ones (RelayAgentAccess.cs) and keeps them here (access.json beside friends.json, not in the repo);
//   * the owner approves in the Users panel: the PC makes the user the ordinary way (FriendStore.Create), seals the link to the requester's public key
//     (ECDH P-256 + HKDF-SHA256 + AES-256-GCM, see AccessCrypto) and hands only the ciphertext to the relay. The requester's page opens it with the
//     private key that never left their browser. The relay therefore never sees a key or a signing secret, and a stranger who reads the ciphertext
//     can do nothing with it;
//   * the safety code (six digits from the public key) is shown here and on the requester's page: if they differ, the key was swapped on the way and
//     the owner should not approve;
//   * the name and the note are free text from a stranger: cleaned, shown as plain text (TextBlock.Text) only, never put in a path or a command, never
//     given to an AI or a worker.
internal static class AccessCrypto {
	public const string Info = "alexander-access-v1";
	private const int NonceSize = 12;
	private const int TagSize = 16;

	// An uncompressed P-256 point (0x04, X, Y: 65 bytes) as base64url (87 characters), or null.
	public static byte[]? PublicKey(string? text) {
		if (text is not { Length: 87 }) {
			return null;
		}

		try {
			var raw = Base64Url.DecodeFromChars(text);
			return raw.Length == 65 && raw[0] == 4 ? raw : null;
		}
		catch (FormatException) {
			return null;
		}
	}

	// "123 456": six digits from SHA-256 of the public key. The requester's page computes the same from the key it made.
	public static string SafetyCode(string? publicKey) {
		if (PublicKey(publicKey) is not { } raw) {
			return "";
		}

		var number = BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(raw)) % 1_000_000;
		var text = number.ToString("D6", CultureInfo.InvariantCulture);
		return text[..3] + " " + text[3..];
	}

	// The link code, sealed to the requester: {"epk": a one-time public key, "n": nonce, "ct": ciphertext + tag}, each base64url. The key is
	// HKDF-SHA256(ECDH secret, salt = the request id, info = Info); the request id is also the extra data AES-GCM checks, so an answer made for one
	// request doesn't open for another. Null when the public key isn't a point on the curve.
	public static string? Seal(string recipientPublicKey, string requestId, string plaintext) {
		if (PublicKey(recipientPublicKey) is not { } raw) {
			return null;
		}

		try {
			using var theirs = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = raw[1..33], Y = raw[33..65] } });
			using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
			var secret = ephemeral.DeriveRawSecretAgreement(theirs.PublicKey);
			var id = Encoding.UTF8.GetBytes(requestId);
			var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, id, Encoding.UTF8.GetBytes(Info));
			var nonce = RandomNumberGenerator.GetBytes(NonceSize);
			var data = Encoding.UTF8.GetBytes(plaintext);
			var sealedData = new byte[data.Length + TagSize];

			using (var aes = new AesGcm(key, TagSize)) {
				aes.Encrypt(nonce, data, sealedData.AsSpan(0, data.Length), sealedData.AsSpan(data.Length, TagSize), id);
			}

			CryptographicOperations.ZeroMemory(key);
			CryptographicOperations.ZeroMemory(secret);
			var q = ephemeral.ExportParameters(false).Q;
			var epk = new byte[65];
			epk[0] = 4;
			q.X!.CopyTo(epk, 1);
			q.Y!.CopyTo(epk, 33);

			return new JsonObject { ["epk"] = Base64Url.EncodeToString(epk), ["n"] = Base64Url.EncodeToString(nonce), ["ct"] = Base64Url.EncodeToString(sealedData) }.ToJsonString();
		}
		catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException or ArgumentException) {
			// A point that isn't on the curve: Windows says PlatformNotSupportedException, other systems CryptographicException. The relay doesn't check
			// the curve (it can't be trusted to anyway), so this is where a made-up key stops.
			return null;
		}
	}

	// The other direction: what a requester's page does (the tests use it to check that only the right key opens an answer). Null when it doesn't open.
	public static string? Open(ECDiffieHellman recipient, string requestId, string bundle) {
		try {
			if (JsonNode.Parse(bundle) is not JsonObject json || PublicKey(FriendRules.Str(json, "epk")) is not { } raw
				|| FriendRules.Str(json, "n") is not { } nonceText || FriendRules.Str(json, "ct") is not { } cipherText) {
				return null;
			}

			var nonce = Base64Url.DecodeFromChars(nonceText);
			var cipher = Base64Url.DecodeFromChars(cipherText);

			if (nonce.Length != NonceSize || cipher.Length < TagSize) {
				return null;
			}

			using var theirs = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = raw[1..33], Y = raw[33..65] } });
			var secret = recipient.DeriveRawSecretAgreement(theirs.PublicKey);
			var id = Encoding.UTF8.GetBytes(requestId);
			var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, id, Encoding.UTF8.GetBytes(Info));
			var plain = new byte[cipher.Length - TagSize];

			using var aes = new AesGcm(key, TagSize);
			aes.Decrypt(nonce, cipher.AsSpan(0, plain.Length), cipher.AsSpan(plain.Length, TagSize), plain, id);
			return Encoding.UTF8.GetString(plain);
		}
		catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException or FormatException or JsonException or ArgumentException) {
			return null;
		}
	}
}

// One person's request, as the PC keeps it.
internal sealed class AccessRecord {
	// The relay's id for it (16 hex characters).
	public string Id { get; set; } = "";

	// Which relay it is waiting at (the target's name).
	public string Relay { get; set; } = "";

	// What they typed (plain text from a stranger).
	public string Name { get; set; } = "";
	public string Note { get; set; } = "";

	// Their PUBLIC key (base64url). The private half never left their browser.
	public string Key { get; set; } = "";
	public DateTimeOffset At { get; set; }
	public DateTimeOffset Received { get; set; }

	// waiting | sending (approved, the sealed link is waiting to be handed to the relay) | approved | denied | blocked | expired
	public string Status { get; set; } = "waiting";

	// The user made for them when approved (the id of the token, never the token).
	public string FriendId { get; set; } = "";

	// The sealed link, while Status is "sending": ciphertext only, useless without the requester's private key.
	public string Bundle { get; set; } = "";
	public bool Read { get; set; }
	public DateTimeOffset? Decided { get; set; }

	public string Code => AccessCrypto.SafetyCode(Key);

	public bool Open => Status is "waiting" or "sending";

	public AccessRecord Copy() => (AccessRecord)MemberwiseClone();
}

internal sealed class AccessFile {
	public List<AccessRecord> Requests { get; set; } = [];
}

internal sealed class AccessStore {
	public const int MaxKept = 200;

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

	private readonly string path;
	private readonly object gate = new();
	private List<AccessRecord> items = [];
	private long stamp = 1;
	private int unannounced;

	public AccessStore(string folder) {
		path = Path.Combine(folder, "access.json");

		try {
			if (File.Exists(path) && JsonSerializer.Deserialize<AccessFile>(File.ReadAllText(path), Json) is { } file) {
				items = [.. file.Requests.Where(item => AccessIds.Valid(item.Id) && AccessCrypto.PublicKey(item.Key) is not null).Take(MaxKept)];
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			items = [];
		}
	}

	public long Stamp {
		get {
			lock (gate) {
				return stamp;
			}
		}
	}

	// How many are waiting for the owner's decision.
	public int Waiting {
		get {
			lock (gate) {
				return items.Count(item => item.Status == "waiting");
			}
		}
	}

	// Waiting and not looked at yet (what the tab's envelope counts).
	public int Unread {
		get {
			lock (gate) {
				return items.Count(item => item.Status == "waiting" && !item.Read);
			}
		}
	}

	// Newest first.
	public List<AccessRecord> List() {
		lock (gate) {
			return [.. items.OrderByDescending(item => item.At).Select(item => item.Copy())];
		}
	}

	public AccessRecord? Get(string id) {
		lock (gate) {
			return items.FirstOrDefault(item => item.Id == id)?.Copy();
		}
	}

	// Takes in what a relay says is waiting (the ones this PC doesn't have yet are new); one this PC still counts as waiting at that relay and the
	// relay no longer lists has run out or was withdrawn by the person. Returns how many were new.
	public int Merge(string relay, IReadOnlyList<AccessRecord> fetched, DateTimeOffset now) {
		lock (gate) {
			var added = 0;
			var changed = false;

			foreach (var item in fetched) {
				if (items.Any(known => known.Id == item.Id)) {
					continue;
				}

				item.Relay = relay;
				item.Received = now;
				item.Status = "waiting";
				items.Add(item);
				added++;
			}

			foreach (var gone in items.Where(item => item.Status == "waiting" && item.Relay == relay && fetched.All(other => other.Id != item.Id))) {
				gone.Status = "expired";
				gone.Decided = now;
				changed = true;
			}

			if (added > 0 || changed) {
				unannounced += added;
				Trim();
				stamp++;
				Save();
			}

			return added;
		}
	}

	// How many new waiting requests there have been since the last time this was asked: for a toast, once.
	public int TakeNew() {
		lock (gate) {
			var count = unannounced;
			unannounced = 0;
			return count;
		}
	}

	public bool Mark(string id, string status, string friendId = "", string bundle = "") => Change(id, item => {
		item.Status = status;
		item.Read = true;

		if (friendId.Length > 0) {
			item.FriendId = friendId;
		}

		item.Bundle = bundle;

		if (status is not ("waiting" or "sending")) {
			item.Decided = DateTimeOffset.UtcNow;
		}
	});

	public bool SetRead(string id) => Change(id, item => item.Read = true, onlyIfChanged: item => !item.Read);

	public bool Delete(string id) {
		lock (gate) {
			if (items.RemoveAll(item => item.Id == id && !item.Open) == 0) {
				return false;
			}

			stamp++;
			Save();
			return true;
		}
	}

	// Everything decided (approved, denied, blocked, expired): the list of what happened is tidied, nothing waiting is touched.
	public int DeleteDecided() {
		lock (gate) {
			var removed = items.RemoveAll(item => !item.Open);

			if (removed > 0) {
				stamp++;
				Save();
			}

			return removed;
		}
	}

	private bool Change(string id, Action<AccessRecord> change, Func<AccessRecord, bool>? onlyIfChanged = null) {
		lock (gate) {
			if (items.FirstOrDefault(item => item.Id == id) is not { } item || onlyIfChanged is not null && !onlyIfChanged(item)) {
				return false;
			}

			change(item);
			stamp++;
			Save();
			return true;
		}
	}

	// Too many: the oldest decided ones go first; one that is still open only when nothing else is left.
	private void Trim() {
		while (items.Count > MaxKept) {
			var drop = items.Where(item => !item.Open).OrderBy(item => item.At).FirstOrDefault() ?? items.OrderBy(item => item.At).First();
			items.Remove(drop);
		}
	}

	private void Save() {
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			var temporary = path + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(new AccessFile { Requests = items }, Json));
			File.Move(temporary, path, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Kept in memory; the next change tries again.
		}
	}
}

internal static class AccessIds {
	public static bool Valid(string? id) => id is { Length: 16 } && id.All(letter => letter is >= '0' and <= '9' or >= 'a' and <= 'f');
}
