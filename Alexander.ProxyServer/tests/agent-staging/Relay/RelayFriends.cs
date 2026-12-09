using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Relay;

// Friends: people the owner gave a token to, so they can look at the workers the owner shared with them on a page of their own (and, if the owner
// allows it for that friend, answer a worker's questions and let it carry on). What a friend's token is, and is not:
//   * a NEW kind of key at the relay (scope "guest"): it reads ONE channel, "share-<id>", that this PC fills with the workers shared with that friend;
//     it can queue only the two commands below. Everything else at the relay (the phone's commands, the PC's work queue, the log, the key list, the
//     other lists and friends) is refused for it - the relay's own tests check that;
//   * signed with its OWN secret (never the phone's): a friend's command is proved here (RelayCommandGuard in friend mode - signature, time, nonce,
//     route /v1/guest/answers or /v1/guest/continue, rate limits) and then goes through PhoneFriends, which looks at what was shared with THAT friend;
//   * only the hash of the key is kept here and sent to the relay; the key and the signing secret are shown once, in the link the owner copies;
//   * a name the friend gives is a label for the owner's list - free text from a stranger: cleaned here too, escaped wherever it is shown, never trusted.
// Kept in friends.json in the relay folder (never in the repo: the signing secrets in it are DPAPI-protected, as the phone's are).

internal sealed class FriendRecord {
	// The key id (the part of "alxr_<id>_<secret>" that is not secret).
	public string Id { get; set; } = "";

	// What the owner calls this token (who it was for): set when it is made.
	public string Label { get; set; } = "";

	// A name the owner gives the friend; shown before the one the friend gave.
	public string Nickname { get; set; } = "";
	public DateTimeOffset Created { get; set; }
	public DateTimeOffset? Expires { get; set; }

	// SHA-256 of the key, base64url: the only thing of the key this PC or a relay keeps.
	public string KeyHash { get; set; } = "";

	// The friend's signing secret, DPAPI-protected (base64).
	public string Sign { get; set; } = "";

	// May answer the questions of the workers shared with them and let the worker carry on. Off until the owner turns it on.
	public bool CanPrompt { get; set; }

	// Ids of the shared workers (the phone API's ids: project, then the path inside it).
	public List<string> Shares { get; set; } = [];

	// What the friend said their name is (cleaned), and when and how often the token was used (as the relay tells).
	public string Name { get; set; } = "";
	public DateTimeOffset? FirstSeen { get; set; }
	public DateTimeOffset? LastSeen { get; set; }
	public long Visits { get; set; }

	public string Display => Nickname.Length > 0 ? Nickname : Name.Length > 0 ? Name : "";

	public bool Active(DateTimeOffset now) => Expires is not { } until || until > now;

	public FriendRecord Copy() {
		var copy = (FriendRecord)MemberwiseClone();
		copy.Shares = [.. Shares];
		return copy;
	}
}

internal sealed class FriendsFile {
	public List<FriendRecord> Friends { get; set; } = [];
}

internal static class FriendText {
	// Text from a person as it will be kept: tabs and line breaks become single spaces, other control and format characters (a bell, zero-width
	// marks, bidi overrides) are dropped, at most `max` characters (whole text elements, so an emoji is not cut in two). "" when nothing is left.
	// Markup is NOT removed - every page and panel shows it as plain text; this only makes it tidy.
	public static string Clean(string? raw, int max) {
		if (string.IsNullOrWhiteSpace(raw)) {
			return "";
		}

		var builder = new StringBuilder();
		var space = false;

		foreach (var rune in raw.EnumerateRunes()) {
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

		var elements = StringInfo.GetTextElementEnumerator(builder.ToString());
		var kept = new StringBuilder();
		var count = 0;

		while (elements.MoveNext() && count < max) {
			kept.Append((string)elements.Current);
			count++;
		}

		return kept.ToString().Trim();
	}
}

// What the friend door accepts. Pure functions, so they can be tested without a PC.
internal static class FriendRules {
	public const int MaxAnswerChars = 1000;
	public const int MaxReplyChars = 2000;
	public const int MaxAnswers = 20;

	// What a friend is shown instead of the worker's real id (which holds the path of its file): stable for one friend and one worker, and the
	// same worker has another id for every other friend, so two friends can't tell they were shown the same one.
	public static string ShareId(string friendId, string workerId) =>
		"s" + RelayCommandGuard.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(friendId + "|" + workerId)))[..11];

	// The real worker id behind a share id - only among what was shared with this friend. null = not shared with them.
	public static string? FindShare(FriendRecord friend, string? shareId) =>
		string.IsNullOrEmpty(shareId) ? null : friend.Shares.FirstOrDefault(worker => string.Equals(ShareId(friend.Id, worker), shareId, StringComparison.Ordinal));

	// A friend's answers, as the phone API's answers route takes them: only the step, the answers and the reply, each limited; whatever else the
	// friend put in the body is dropped. Error text when it can't be used.
	public static (JsonObject? Body, string? Error) AnswerBody(JsonObject? body) {
		if (body is null) {
			return (null, "that wasn't understood");
		}

		if (Int(body, "command") is not { } step || step is < 0 or > 1000) {
			return (null, "which step?");
		}

		var real = new JsonObject { ["command"] = step };
		var answers = new JsonArray();

		if (body["answers"] is JsonArray given) {
			foreach (var item in given.OfType<JsonObject>().Take(MaxAnswers)) {
				if (Int(item, "i") is { } number && number is >= 0 and <= 1000 && Str(item, "answer") is { } answer) {
					if (answer.Length > MaxAnswerChars) {
						return (null, "an answer is too long");
					}

					answers.Add(new JsonObject { ["i"] = number, ["answer"] = answer });
				}
			}
		}

		var reply = Str(body, "reply");

		if (reply is not null && reply.Length > MaxReplyChars) {
			return (null, "the reply is too long");
		}

		if (answers.Count == 0 && string.IsNullOrWhiteSpace(reply)) {
			return (null, "nothing to send");
		}

		real["answers"] = answers;

		if (reply is not null) {
			real["reply"] = reply;
		}

		return (real, null);
	}

	// "carry on": only the step.
	public static (JsonObject? Body, string? Error) ContinueBody(JsonObject? body) =>
		body is not null && Int(body, "command") is { } step && step is >= 0 and <= 1000
			? (new JsonObject { ["command"] = step }, null)
			: (null, "which step?");

	public static string? Str(JsonObject obj, string name) => obj.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

	public static int? Int(JsonObject obj, string name) => obj.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}

// friends.json and everything that changes it. One instance per agent (the agent restarts with every panels load and reads the file again).
internal sealed class FriendStore {
	public const int MaxFriends = 15;
	public const int MaxShares = 40;
	public const int DefaultDays = 30;

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

	private readonly string path;
	private readonly Func<byte[], byte[]> protect;
	private readonly Func<byte[], byte[]?> unprotect;
	private readonly object gate = new();
	private readonly Dictionary<string, RelayCommandGuard> guards = new(StringComparer.Ordinal);
	private readonly List<string> wipes = [];
	private List<FriendRecord> friends = [];
	private long stamp = 1;

	public FriendStore(string folder, Func<byte[], byte[]> protect, Func<byte[], byte[]?> unprotect) {
		path = Path.Combine(folder, "friends.json");
		this.protect = protect;
		this.unprotect = unprotect;

		try {
			if (File.Exists(path) && JsonSerializer.Deserialize<FriendsFile>(File.ReadAllText(path), Json) is { } file) {
				friends = [.. file.Friends.Where(friend => friend.Id.Length > 0 && friend.KeyHash.Length > 0 && friend.Sign.Length > 0).Take(MaxFriends)];
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			friends = [];
		}
	}

	// Goes up whenever the list the relay must be told changes (a friend made, removed, expiry or label changed).
	public long Stamp {
		get {
			lock (gate) {
				return stamp;
			}
		}
	}

	public int Count {
		get {
			lock (gate) {
				return friends.Count;
			}
		}
	}

	public List<FriendRecord> List() {
		lock (gate) {
			return [.. friends.Select(friend => friend.Copy())];
		}
	}

	public FriendRecord? Get(string id) {
		lock (gate) {
			return friends.FirstOrDefault(friend => friend.Id == id)?.Copy();
		}
	}

	// A new friend. Returns the record and the code the friend's page takes (alxg1.<base64url>): it holds the key and the signing secret and is shown
	// to the owner ONCE - nothing here can make it again.
	public (FriendRecord? Friend, string? Code, string? Error) Create(string label, int days, IEnumerable<(string Name, string Url)> targets) {
		var cleaned = FriendText.Clean(label, 60);

		if (cleaned.Length == 0) {
			return (null, null, "give the token a label (who it is for)");
		}

		var list = targets.ToList();

		if (list.Count == 0) {
			return (null, null, "no server is turned on to point the link at");
		}

		lock (gate) {
			if (friends.Count >= MaxFriends) {
				return (null, null, $"that is the most friends ({MaxFriends}): revoke one first");
			}

			const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
			string id;

			do {
				id = new string(Enumerable.Range(0, 8).Select(_ => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]).ToArray());
			}
			while (friends.Any(friend => friend.Id == id));

			var key = $"alxr_{id}_{RelayCommandGuard.Base64Url(RandomNumberGenerator.GetBytes(32))}";
			var sign = RelayCommandGuard.Base64Url(RandomNumberGenerator.GetBytes(32));
			var now = DateTimeOffset.UtcNow;

			var friend = new FriendRecord {
				Id = id,
				Label = cleaned,
				Created = now,
				Expires = now.AddDays(Math.Clamp(days <= 0 ? DefaultDays : days, 1, 365)),
				KeyHash = RelayCommandGuard.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(key))),
				Sign = Convert.ToBase64String(protect(Encoding.UTF8.GetBytes(sign)))
			};

			friends.Add(friend);
			stamp++;
			Save();

			var code = new JsonObject {
				["v"] = 1,
				["id"] = id,
				["key"] = key,
				["sign"] = sign,
				["targets"] = new JsonArray(list.Select(target => (JsonNode)new JsonObject { ["name"] = target.Name, ["url"] = target.Url }).ToArray())
			};

			return (friend.Copy(), "alxg1." + RelayCommandGuard.Base64Url(Encoding.UTF8.GetBytes(code.ToJsonString())), null);
		}
	}

	// The token stops working (the agent tells every relay), and what was put out for it at the relay is overwritten.
	public bool Remove(string id) {
		lock (gate) {
			if (friends.RemoveAll(friend => friend.Id == id) == 0) {
				return false;
			}

			guards.Remove(id);
			wipes.Add(id);
			stamp++;
			Save();
			return true;
		}
	}

	public bool SetCanPrompt(string id, bool on) => Change(id, friend => friend.CanPrompt = on, registry: false);

	public bool SetNickname(string id, string name) => Change(id, friend => friend.Nickname = FriendText.Clean(name, 40), registry: false);

	public bool SetLabel(string id, string label) => FriendText.Clean(label, 60) is { Length: > 0 } cleaned && Change(id, friend => friend.Label = cleaned, registry: true);

	public bool SetDays(string id, int days) => Change(id, friend => friend.Expires = DateTimeOffset.UtcNow.AddDays(Math.Clamp(days, 1, 365)), registry: true);

	// Replaces what is shared with one friend.
	public bool SetShares(string id, IEnumerable<string> workerIds) => Change(id, friend => friend.Shares = [.. workerIds.Distinct(StringComparer.Ordinal).Take(MaxShares)], registry: false);

	// Adds (or takes away) these workers for each of these friends. Returns how many shares changed.
	public int Share(IEnumerable<string> friendIds, IEnumerable<string> workerIds, bool on) {
		var changed = 0;
		var workers = workerIds.Distinct(StringComparer.Ordinal).ToList();
		var wanted = friendIds.ToHashSet(StringComparer.Ordinal);

		lock (gate) {
			foreach (var friend in friends.Where(friend => wanted.Contains(friend.Id)))
			foreach (var worker in workers) {
				if (on && !friend.Shares.Contains(worker, StringComparer.Ordinal) && friend.Shares.Count < MaxShares) {
					friend.Shares.Add(worker);
					changed++;
				}
				else if (!on && friend.Shares.RemoveAll(item => item == worker) > 0) {
					changed++;
				}
			}

			if (changed > 0) {
				Save();
			}
		}

		return changed;
	}

	// Drops a worker everywhere (it was deleted or moved: its id no longer resolves).
	public void Forget(string workerId) {
		lock (gate) {
			if (friends.Sum(friend => friend.Shares.RemoveAll(item => item == workerId)) > 0) {
				Save();
			}
		}
	}

	private bool Change(string id, Action<FriendRecord> change, bool registry) {
		lock (gate) {
			if (friends.FirstOrDefault(friend => friend.Id == id) is not { } friend) {
				return false;
			}

			change(friend);

			if (registry) {
				stamp++;
			}

			Save();
			return true;
		}
	}

	// What the relay is told: the keys of the friends whose time hasn't run out - hashes and labels, never a key or a secret.
	public string RegistryJson(DateTimeOffset now) {
		lock (gate) {
			var keys = new JsonArray();

			foreach (var friend in friends.Where(friend => friend.Active(now))) {
				var item = new JsonObject { ["id"] = friend.Id, ["label"] = friend.Label, ["hash"] = friend.KeyHash };

				if (friend.Expires is { } until) {
					item["expires"] = until.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
				}

				keys.Add(item);
			}

			return new JsonObject { ["keys"] = keys }.ToJsonString();
		}
	}

	public List<FriendRecord> Active(DateTimeOffset now) {
		lock (gate) {
			return [.. friends.Where(friend => friend.Active(now)).Select(friend => friend.Copy())];
		}
	}

	// The relay's own view of the friends: the name each gave, first and last time seen, how often. Only what changed is saved.
	public void ApplyProfiles(JsonArray? guests) {
		if (guests is null) {
			return;
		}

		lock (gate) {
			var changed = false;

			foreach (var item in guests.OfType<JsonObject>()) {
				if (FriendRules.Str(item, "id") is not { } id || friends.FirstOrDefault(friend => friend.Id == id) is not { } friend) {
					continue;
				}

				var name = FriendText.Clean(FriendRules.Str(item, "name"), 24);
				var first = Time(FriendRules.Str(item, "firstSeen"));
				var last = Time(FriendRules.Str(item, "lastSeen"));
				var visits = item.TryGetPropertyValue("visits", out var number) && number is JsonValue value && value.TryGetValue<long>(out var count) ? count : friend.Visits;

				if (friend.Name != name || friend.FirstSeen != first || friend.LastSeen != last || friend.Visits != visits) {
					(friend.Name, friend.FirstSeen, friend.LastSeen, friend.Visits) = (name, first, last, visits);
					changed = true;
				}
			}

			if (changed) {
				Save();
			}
		}
	}

	// The guard for one friend's commands: their own secret, friend mode (two routes, tighter limits). null when the friend isn't there, has
	// run out, or the secret can't be opened (made by another Windows user).
	public RelayCommandGuard? GuardFor(string id, DateTimeOffset now) {
		lock (gate) {
			if (friends.FirstOrDefault(friend => friend.Id == id) is not { } friend || !friend.Active(now)) {
				return null;
			}

			if (guards.TryGetValue(id, out var known)) {
				return known;
			}

			try {
				if (unprotect(Convert.FromBase64String(friend.Sign)) is { } bytes && RelayCommandGuard.FromBase64Url(Encoding.UTF8.GetString(bytes)) is { } secret) {
					return guards[id] = new RelayCommandGuard(secret, friendMode: true);
				}
			}
			catch (FormatException) {
				// Not readable: no guard.
			}

			return null;
		}
	}

	// Friends taken away since the last look: the agent overwrites what was put out for them.
	public string[] TakeWipes() {
		lock (gate) {
			var taken = wipes.ToArray();
			wipes.Clear();
			return taken;
		}
	}

	private static DateTimeOffset? Time(string? text) =>
		DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

	private void Save() {
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			var temporary = path + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(new FriendsFile { Friends = friends }, Json));
			File.Move(temporary, path, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Kept in memory; the next change tries again.
		}
	}
}
