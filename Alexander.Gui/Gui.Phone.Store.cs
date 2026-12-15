using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.Gui;

// What the phone gateway keeps on disk, in %AppData%\Alexander\Gui\phone\ (never in the repo):
//   settings.json   enabled, port, the tailnet name            (no secrets)
//   account.json    the owner: user name, PBKDF2 salt + hash    (the password itself is never kept)
//   sessions.json   a session per signed-in device: SHA-256 of its token
//   keys.json       API keys: SHA-256 of each key, its scopes, expiry
//   audit.jsonl     what the phone did, one JSON line each (never a body, a prompt or a key)
// A session token or an API key is 256 random bits, shown once and never kept: only its hash is. The password is
// PBKDF2-SHA256 (600 000 rounds, its own salt). Everything compared is compared in constant time.
internal sealed class PhoneSettings {
	public bool Enabled { get; set; }

	// The port on 127.0.0.1. Fixed (not scanned for), because "tailscale serve" is told it once.
	public int Port { get; set; } = 47640;

	// The name Tailscale Serve answers on ("pc.tail1234.ts.net"); null = this computer only.
	public string? Host { get; set; }
}

internal sealed class PhoneAccount {
	public string Username { get; set; } = "";
	public string Salt { get; set; } = "";
	public string Hash { get; set; } = "";
	public int Iterations { get; set; }
	public DateTimeOffset Created { get; set; }
}

internal sealed class PhoneSession {
	public string Id { get; set; } = "";
	public string Hash { get; set; } = "";
	public string Device { get; set; } = "";
	public DateTimeOffset Created { get; set; }
	public DateTimeOffset LastSeen { get; set; }
	public DateTimeOffset? StepUpUntil { get; set; }
}

internal sealed class PhoneKey {
	public string Id { get; set; } = "";
	public string Label { get; set; } = "";
	public string Hash { get; set; } = "";
	public string[] Scopes { get; set; } = [];
	public DateTimeOffset Created { get; set; }
	public DateTimeOffset? Expires { get; set; }
	public DateTimeOffset? LastUsed { get; set; }
}

internal sealed record PhoneAuditLine(DateTimeOffset T, string Who, string Action, string Target, string Result);

internal enum PhoneSignIn { Ok, Failed, Locked, NoAccount }

internal enum PhonePairing { Ok, NoCode, WrongCode, BadName, WeakPassword, AccountExists }

internal sealed class PhoneStore {
	public static readonly string[] AllScopes = ["read", "run", "edit"];

	public const int MinPasswordLength = 12;
	public const int DefaultIterations = 600_000;
	public static readonly TimeSpan SessionIdle = TimeSpan.FromHours(12);
	public static readonly TimeSpan SessionLife = TimeSpan.FromDays(30);
	public static readonly TimeSpan StepUpFor = TimeSpan.FromMinutes(5);
	public static readonly TimeSpan PairingFor = TimeSpan.FromMinutes(5);

	private const int MaxAuditBytes = 4 * 1024 * 1024;
	private const int KeptAuditFiles = 5;
	private const int PairingTries = 5;
	private const int LockAfterFailures = 5;

	private static readonly Regex UserName = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$", RegexOptions.CultureInvariant);
	private static readonly Regex Label = new("^[A-Za-z0-9][A-Za-z0-9._ -]{0,39}$", RegexOptions.CultureInvariant);

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

	private readonly string folder;
	private readonly Func<DateTimeOffset> clock;
	private readonly int iterations;
	private readonly object gate = new();
	private readonly Dictionary<string, Queue<DateTimeOffset>> hits = new(StringComparer.Ordinal);

	private PhoneAccount? account;
	private List<PhoneSession> sessions = [];
	private List<PhoneKey> keys = [];
	private byte[]? pairingHash;
	private DateTimeOffset pairingExpires;
	private int pairingFailures;
	private int loginFailures;
	private DateTimeOffset lockedUntil;
	private DateTimeOffset lastTouchSaved;

	public PhoneStore(string folder, Func<DateTimeOffset>? clock = null, int iterations = DefaultIterations) {
		this.folder = folder;
		this.clock = clock ?? (() => DateTimeOffset.UtcNow);
		this.iterations = iterations;
		Directory.CreateDirectory(folder);
		Reload();
	}

	public string Folder => folder;

	private DateTimeOffset Now => clock();

	private void Reload() {
		lock (gate) {
			Settings = Read<PhoneSettings>("settings.json") ?? new PhoneSettings();
			account = Read<PhoneAccount>("account.json");
			sessions = Read<List<PhoneSession>>("sessions.json") ?? [];
			keys = Read<List<PhoneKey>>("keys.json") ?? [];
		}
	}

	private T? Read<T>(string name) where T : class {
		try {
			var path = Path.Combine(folder, name);
			return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return null;
		}
	}

	// Written beside the file and swapped in, so a crash leaves the old one whole.
	private void Write(string name, object value) {
		var path = Path.Combine(folder, name);
		var temporary = path + ".tmp";
		File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
		File.Move(temporary, path, overwrite: true);
	}

	// --- settings -----------------------------------------------------------

	public PhoneSettings Settings { get; private set; } = new();

	public void SaveSettings(Action<PhoneSettings> change) {
		lock (gate) {
			change(Settings);
			Write("settings.json", Settings);
		}
	}

	// --- owner account --------------------------------------------------------

	public bool HasAccount {
		get {
			lock (gate) {
				return account is not null;
			}
		}
	}

	public string? Username {
		get {
			lock (gate) {
				return account?.Username;
			}
		}
	}

	// A one-time code for the PC to show: 8 digits, 5 minutes, five wrong tries and it's gone. It is only kept as a hash,
	// in memory. Making the account (or making it again after ResetAccount) needs it.
	public string NewPairingCode() {
		var code = RandomNumberGenerator.GetInt32(0, 100_000_000).ToString("D8", System.Globalization.CultureInfo.InvariantCulture);

		lock (gate) {
			pairingHash = SHA256.HashData(Encoding.UTF8.GetBytes(code));
			pairingExpires = Now + PairingFor;
			pairingFailures = 0;
		}

		return code;
	}

	// The owner account, from the phone, with the code the PC showed. Returns the session token on success.
	public (PhonePairing Result, string? Token) CreateAccount(string code, string username, string password, string device) {
		lock (gate) {
			if (account is not null) {
				return (PhonePairing.AccountExists, null);
			}

			if (pairingHash is null || Now > pairingExpires) {
				return (PhonePairing.NoCode, null);
			}

			var given = SHA256.HashData(Encoding.UTF8.GetBytes((code ?? "").Trim().Replace("-", "").Replace(" ", "")));

			if (!CryptographicOperations.FixedTimeEquals(given, pairingHash)) {
				if (++pairingFailures >= PairingTries) {
					pairingHash = null;
				}

				return (PhonePairing.WrongCode, null);
			}

			if (!UserName.IsMatch(username ?? "")) {
				return (PhonePairing.BadName, null);
			}

			if ((password ?? "").Length < MinPasswordLength) {
				return (PhonePairing.WeakPassword, null);
			}

			var salt = RandomNumberGenerator.GetBytes(16);

			account = new PhoneAccount {
				Username = username!,
				Salt = Convert.ToBase64String(salt),
				Hash = Convert.ToBase64String(Derive(password!, salt, iterations)),
				Iterations = iterations,
				Created = Now
			};

			Write("account.json", account);
			pairingHash = null;
			loginFailures = 0;
			return (PhonePairing.Ok, NewSessionLocked(device));
		}
	}

	// Takes the account and every session away, so the next pairing makes a new one. Keys stay (they're the PC's to revoke).
	public void ResetAccount() {
		lock (gate) {
			account = null;
			sessions = [];

			try {
				File.Delete(Path.Combine(folder, "account.json"));
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			}

			Write("sessions.json", sessions);
		}
	}

	private static byte[] Derive(string password, byte[] salt, int rounds) {
		return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, rounds, HashAlgorithmName.SHA256, 32);
	}

	// The password again (step-up), without a new session. Wrong ones count against the same limit as sign-in.
	public (bool Ok, TimeSpan RetryAfter) VerifyPassword(string password) {
		lock (gate) {
			if (Now < lockedUntil) {
				return (false, lockedUntil - Now);
			}

			if (CheckPasswordLocked("", password ?? "", requireUser: false) == PhoneSignIn.Ok) {
				loginFailures = 0;
				return (true, TimeSpan.Zero);
			}

			return (false, NoteFailureLocked());
		}
	}

	// A wrong password: five in a row lock sign-in (and step-up) for 1, 2, 4... up to 60 minutes. Zero = not locked (yet).
	private TimeSpan NoteFailureLocked() {
		if (++loginFailures < LockAfterFailures) {
			return TimeSpan.Zero;
		}

		var minutes = Math.Min(60, 1 << Math.Min(10, loginFailures - LockAfterFailures));
		lockedUntil = Now + TimeSpan.FromMinutes(minutes);
		return lockedUntil - Now;
	}

	// Sign in. Failures are counted (all of them together: there is one account) and five in a row lock
	// sign-in for 1, 2, 4... up to 60 minutes. The same work is done for an unknown user name as for a wrong password.
	public (PhoneSignIn Result, string? Token, TimeSpan RetryAfter) SignIn(string username, string password, string device) {
		lock (gate) {
			if (Now < lockedUntil) {
				return (PhoneSignIn.Locked, null, lockedUntil - Now);
			}

			var result = CheckPasswordLocked(username ?? "", password ?? "", requireUser: true);

			if (result == PhoneSignIn.Ok) {
				loginFailures = 0;
				return (PhoneSignIn.Ok, NewSessionLocked(device), TimeSpan.Zero);
			}

			if (result == PhoneSignIn.NoAccount) {
				return (PhoneSignIn.NoAccount, null, TimeSpan.Zero);
			}

			return NoteFailureLocked() is { } wait && wait > TimeSpan.Zero
				? (PhoneSignIn.Locked, null, wait)
				: (PhoneSignIn.Failed, null, TimeSpan.Zero);
		}
	}

	// Locked: the step-up password counts against the same limit as sign-in.
	private PhoneSignIn CheckPasswordLocked(string username, string password, bool requireUser) {
		if (account is null) {
			// Same cost as a real check, so the answer's timing says nothing.
			Derive(password, new byte[16], iterations);
			return PhoneSignIn.NoAccount;
		}

		var salt = Convert.FromBase64String(account.Salt);
		var derived = Derive(password, salt, account.Iterations > 0 ? account.Iterations : iterations);
		var passwordOk = CryptographicOperations.FixedTimeEquals(derived, Convert.FromBase64String(account.Hash));

		var userOk = !requireUser || CryptographicOperations.FixedTimeEquals(
			SHA256.HashData(Encoding.UTF8.GetBytes(username)),
			SHA256.HashData(Encoding.UTF8.GetBytes(account.Username)));

		return passwordOk && userOk ? PhoneSignIn.Ok : PhoneSignIn.Failed;
	}

	// --- sessions ---------------------------------------------------------------

	private string NewSessionLocked(string device) {
		var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

		sessions.Add(new PhoneSession {
			Id = RandomNumberGenerator.GetHexString(8, lowercase: true),
			Hash = HashOf(token),
			Device = Clean(device, 80),
			Created = Now,
			LastSeen = Now
		});

		Write("sessions.json", sessions);
		return token;
	}

	// The session this cookie value belongs to - not expired (12 h idle, 30 days in all) - or null. Seeing it
	// moves its idle time on (saved at most once a minute).
	public PhoneSession? FindSession(string? token) {
		if (string.IsNullOrEmpty(token)) {
			return null;
		}

		var given = Encoding.ASCII.GetBytes(HashOf(token));

		lock (gate) {
			PhoneSession? found = null;

			foreach (var session in sessions) {
				if (CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(session.Hash))) {
					found = session;
				}
			}

			if (found is null) {
				return null;
			}

			if (Now - found.LastSeen > SessionIdle || Now - found.Created > SessionLife) {
				sessions.Remove(found);
				Write("sessions.json", sessions);
				return null;
			}

			found.LastSeen = Now;
			SaveTouches();
			return found;
		}
	}

	private void SaveTouches() {
		if (Now - lastTouchSaved > TimeSpan.FromMinutes(1)) {
			lastTouchSaved = Now;
			Write("sessions.json", sessions);
			Write("keys.json", keys);
		}
	}

	public void StepUp(string sessionId) {
		lock (gate) {
			if (sessions.FirstOrDefault(session => session.Id == sessionId) is { } session) {
				session.StepUpUntil = Now + StepUpFor;
				Write("sessions.json", sessions);
			}
		}
	}

	public bool HasStepUp(PhoneSession session) {
		lock (gate) {
			return session.StepUpUntil is { } until && until > Now;
		}
	}

	public List<PhoneSession> Sessions() {
		lock (gate) {
			return sessions.ToList();
		}
	}

	public bool RevokeSession(string id) {
		lock (gate) {
			var removed = sessions.RemoveAll(session => session.Id == id) > 0;

			if (removed) {
				Write("sessions.json", sessions);
			}

			return removed;
		}
	}

	public int RevokeAllSessions() {
		lock (gate) {
			var count = sessions.Count;
			sessions = [];
			Write("sessions.json", sessions);
			return count;
		}
	}

	// --- API keys ----------------------------------------------------------------

	// Makes a key: returns it ONCE (only its hash is kept). days: 1-365 (anything else: 90).
	public (PhoneKey Key, string Plain)? CreateKey(string label, IEnumerable<string> scopes, int? days, out string? problem) {
		problem = null;
		label = (label ?? "").Trim();
		var wanted = scopes.Select(scope => (scope ?? "").Trim().ToLowerInvariant()).Distinct().ToArray();

		if (!Label.IsMatch(label)) {
			problem = "a label of 1-40 letters, digits, space . _ - is needed";
			return null;
		}

		if (wanted.Length == 0 || wanted.Any(scope => !AllScopes.Contains(scope))) {
			problem = $"scopes are {string.Join(", ", AllScopes)}";
			return null;
		}

		lock (gate) {
			if (keys.Any(key => string.Equals(key.Label, label, StringComparison.OrdinalIgnoreCase))) {
				problem = $"there is a key labelled '{label}' already";
				return null;
			}

			var plain = "alx_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
			var span = days is >= 1 and <= 365 ? days.Value : 90;

			var key = new PhoneKey {
				Id = RandomNumberGenerator.GetHexString(8, lowercase: true),
				Label = label,
				Hash = HashOf(plain),
				Scopes = wanted,
				Created = Now,
				Expires = Now + TimeSpan.FromDays(span)
			};

			keys.Add(key);
			Write("keys.json", keys);
			return (key, plain);
		}
	}

	public PhoneKey? FindKey(string? plain) {
		if (string.IsNullOrEmpty(plain) || !plain.StartsWith("alx_", StringComparison.Ordinal)) {
			return null;
		}

		var given = Encoding.ASCII.GetBytes(HashOf(plain));

		lock (gate) {
			PhoneKey? found = null;

			foreach (var key in keys) {
				if (CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(key.Hash))) {
					found = key;
				}
			}

			if (found is null || found.Expires is { } until && until <= Now) {
				return null;
			}

			found.LastUsed = Now;
			SaveTouches();
			return found;
		}
	}

	public List<PhoneKey> Keys() {
		lock (gate) {
			return keys.ToList();
		}
	}

	public bool RevokeKey(string idOrLabel) {
		lock (gate) {
			var removed = keys.RemoveAll(key => key.Id == idOrLabel || string.Equals(key.Label, idOrLabel, StringComparison.OrdinalIgnoreCase)) > 0;

			if (removed) {
				Write("keys.json", keys);
			}

			return removed;
		}
	}

	private static string HashOf(string secret) {
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
	}

	// --- rate limits ---------------------------------------------------------------

	// True while "bucket" has had fewer than limit hits in the last window; counts this one.
	public bool Allow(string bucket, int limit, TimeSpan window) {
		lock (gate) {
			if (!hits.TryGetValue(bucket, out var queue)) {
				queue = hits[bucket] = new Queue<DateTimeOffset>();
			}

			var cutoff = Now - window;

			while (queue.Count > 0 && queue.Peek() < cutoff) {
				queue.Dequeue();
			}

			if (queue.Count >= limit) {
				return false;
			}

			queue.Enqueue(Now);
			return true;
		}
	}

	// --- audit -------------------------------------------------------------------------

	private static string AuditPath(string folder) => Path.Combine(folder, "audit.jsonl");

	// One line. What goes in is only who / what / which / how it ended: a caller never gives a body, a prompt or a key.
	// The phone has no way to change or turn off this log.
	public void Audit(string who, string action, string target, string result) {
		var line = JsonSerializer.Serialize(new PhoneAuditLine(Now, Clean(who, 80), Clean(action, 80), Clean(target, 200), Clean(result, 120)), Json)
			.ReplaceLineEndings("");

		lock (gate) {
			try {
				var path = AuditPath(folder);

				if (File.Exists(path) && new FileInfo(path).Length > MaxAuditBytes) {
					Rotate(path);
				}

				File.AppendAllText(path, line + Environment.NewLine);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// An audit line that can't be written must not take the request with it.
			}
		}
	}

	private void Rotate(string path) {
		var stamp = Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
		File.Move(path, Path.Combine(folder, $"audit-{stamp}.jsonl"), overwrite: true);

		foreach (var old in Directory.EnumerateFiles(folder, "audit-*.jsonl").OrderByDescending(name => name, StringComparer.Ordinal).Skip(KeptAuditFiles)) {
			File.Delete(old);
		}
	}

	public List<PhoneAuditLine> AuditTail(int count) {
		count = Math.Clamp(count, 1, 1000);

		lock (gate) {
			try {
				var path = AuditPath(folder);

				if (!File.Exists(path)) {
					return [];
				}

				return File.ReadLines(path)
					.TakeLast(count)
					.Select(line => {
						try {
							return JsonSerializer.Deserialize<PhoneAuditLine>(line, Json);
						}
						catch (JsonException) {
							return null;
						}
					})
					.OfType<PhoneAuditLine>()
					.ToList();
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				return [];
			}
		}
	}

	// No control characters, cut short: nothing a client sent can start a new log line or fill the disk.
	internal static string Clean(string? text, int max) {
		var clean = new string((text ?? "").Where(character => !char.IsControl(character)).ToArray());
		return clean.Length > max ? clean[..max] : clean;
	}
}
