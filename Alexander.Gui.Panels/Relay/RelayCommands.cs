using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels.Relay;

// A command a phone queued at a relay. The relay passes it on untouched.
internal sealed record RelayCommand(string Id, string By, string Method, string Path, string Query, string Body, string Nonce, long Ts, string Sig);

// What the PC does with a command before it lets the phone app's API see it. The relay is a machine on the internet that the
// PC does not control, so nothing it says is believed until it is proved:
//   1. signature - HMAC-SHA256 with the secret shared with the phone at pairing (never sent to a relay), over the version, time,
//      nonce, method, path, query and a hash of the body. A relay can queue, drop, delay and read - but not make up a command;
//   2. time - within five minutes of this PC's clock;
//   3. nonce - never seen before (kept 15 minutes, 4000 of them), so a copied command can't be played again;
//   4. what - only the routes the phone app uses (below), with the same rate limits the Tailscale gateway has (10 runs and 20 edits an hour).
// Everything the phone API itself checks (the usage cap, a game running, "type the worker's name" for risky ones, one phone run at a
// time) is still checked there: this is the door, not the room.
//
// A friend's commands (see RelayFriends.cs) go through a guard of their own, built on THEIR secret (friendMode): two routes only - answering a shared
// worker's questions and letting it carry on - a small body, and tighter limits. The room behind it (PhoneFriends) checks what was shared with them.
internal sealed class RelayCommandGuard(byte[] secret, bool friendMode = false) {
	public const int MaxBodyChars = 64_000;
	public const int FriendMaxBodyChars = 8_000;
	private static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan Remember = TimeSpan.FromMinutes(15);

	private const string Id = @"[A-Za-z0-9._-]{1,400}";

	private static readonly (string Method, Regex Path, string Kind)[] Allowed = [
		("GET", new Regex(@"^/v1/projects$", RegexOptions.CultureInvariant), "read"),
		("GET", new Regex($@"^/v1/projects/{Id}/workers$", RegexOptions.CultureInvariant), "read"),
		("GET", new Regex($@"^/v1/workers/{Id}$", RegexOptions.CultureInvariant), "read"),
		("GET", new Regex(@"^/v1/runs$", RegexOptions.CultureInvariant), "read"),
		("GET", new Regex($@"^/v1/runs/{Id}$", RegexOptions.CultureInvariant), "read"),
		("GET", new Regex(@"^/v1/usage$", RegexOptions.CultureInvariant), "read"),
		("POST", new Regex(@"^/v1/runs$", RegexOptions.CultureInvariant), "run"),
		("POST", new Regex($@"^/v1/runs/{Id}/stop$", RegexOptions.CultureInvariant), "stop"),
		("POST", new Regex($@"^/v1/workers/{Id}/answers$", RegexOptions.CultureInvariant), "answer"),
		("POST", new Regex($@"^/v1/workers/{Id}/continue$", RegexOptions.CultureInvariant), "run"),
		("PATCH", new Regex($@"^/v1/workers/{Id}$", RegexOptions.CultureInvariant), "edit"),

		// The owner's phone: who the friends are, and which workers are shared with them. (Making and revoking tokens is the Relay panel's, on this PC.)
		("GET", new Regex(@"^/v1/friends$", RegexOptions.CultureInvariant), "read"),
		("POST", new Regex(@"^/v1/shares$", RegexOptions.CultureInvariant), "edit")
	];

	private static readonly (string Method, Regex Path, string Kind)[] FriendAllowed = [
		("POST", new Regex(@"^/v1/guest/answers$", RegexOptions.CultureInvariant), "answer"),
		("POST", new Regex(@"^/v1/guest/continue$", RegexOptions.CultureInvariant), "run")
	];

	private readonly object gate = new();
	private readonly Dictionary<string, DateTimeOffset> nonces = new(StringComparer.Ordinal);
	private readonly Queue<DateTimeOffset> runs = new();
	private readonly Queue<DateTimeOffset> edits = new();

	// The text that is signed. The body is hashed so a newline inside it can't blur where one part ends.
	public static string Message(long ts, string nonce, string method, string path, string query, string body) =>
		$"v1\n{ts}\n{nonce}\n{method}\n{path}\n{query}\n{Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(body)))}";

	public static string Sign(byte[] secret, string message) => Base64Url(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(message)));

	public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

	public static byte[]? FromBase64Url(string text) {
		try {
			var padded = text.Replace('-', '+').Replace('_', '/');
			return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
		}
		catch (FormatException) {
			return null;
		}
	}

	// null = go on. Otherwise the HTTP status and the (short, harmless) reason for the phone.
	public (int Status, string Error)? Check(RelayCommand command, DateTimeOffset now) {
		if (command.Body.Length > (friendMode ? FriendMaxBodyChars : MaxBodyChars) || command.Path.Length > 500 || command.Query.Length > 300) {
			return (413, "that command is too big");
		}

		var expected = Sign(secret, Message(command.Ts, command.Nonce, command.Method, command.Path, command.Query, command.Body));

		// Constant time, on the text as given: a wrong length is simply wrong.
		if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(command.Sig))) {
			return (403, "the signature doesn't match: this phone isn't paired with this PC (or its clock or pairing code is off)");
		}

		if (Math.Abs((DateTimeOffset.FromUnixTimeSeconds(command.Ts) - now).TotalSeconds) > Skew.TotalSeconds) {
			return (403, "the phone's clock and the PC's differ by more than five minutes");
		}

		var kind = (friendMode ? FriendAllowed : Allowed).FirstOrDefault(rule => rule.Method == command.Method && rule.Path.IsMatch(command.Path)).Kind;

		if (kind is null) {
			return (404, "not a route the phone may use");
		}

		lock (gate) {
			foreach (var stale in nonces.Where(pair => now - pair.Value > Remember).Select(pair => pair.Key).ToList()) {
				nonces.Remove(stale);
			}

			if (nonces.ContainsKey(command.Nonce)) {
				return (409, "that command was already seen");
			}

			if (nonces.Count >= 4000) {
				return (429, "too many commands lately");
			}

			var limited = kind switch {
				"run" => Count(runs, friendMode ? 6 : 10, now),
				"edit" => Count(edits, 20, now),
				"answer" when friendMode => Count(edits, 30, now),
				_ => false
			};

			if (limited) {
				return (429, "too many " + (kind == "run" ? "runs" : "edits") + (friendMode ? " from this friend" : " from the phone") + " this hour");
			}

			nonces[command.Nonce] = now;
		}

		return null;
	}

	private static bool Count(Queue<DateTimeOffset> window, int max, DateTimeOffset now) {
		while (window.Count > 0 && now - window.Peek() > TimeSpan.FromHours(1)) {
			window.Dequeue();
		}

		if (window.Count >= max) {
			return true;
		}

		window.Enqueue(now);
		return false;
	}
}
