using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.ProxyServer;

// Friends: people the owner gave a token to, so they can look at the workers the owner shared with them (and, if the owner allows it, answer
// a worker's questions). A friend's key is NOT in Relay__KeysJson: the PC registers the list at run time (PUT /v1/agent/guests), so a new token
// needs no deploy. What the relay holds per friend is the key's hash, a label, and what the friend told it about themselves (a name) - never a
// key, never what was shared (the PC puts that on the friend's own channel, "share-<id>").

// A friend's key as the PC registered it: only the hash, the page theme the owner picked for them (Theme, set at ThemeAt: Unix ms), and the addresses
// the owner turned away (Blocked: addresses as GuestRules.NormalizeIp makes them; a request with this key from one of them is refused).
public sealed record GuestKey(string Id, string Label, string Hash, DateTimeOffset? Expires, string Theme = "", long ThemeAt = 0, IReadOnlyList<string>? Blocked = null);

// One address a friend's key was used from, for the owner's list under the link: the kind of device (from its User-Agent, e.g. "iPhone, Safari"), when it first
// and last came, and how many times it was noted (a visit is noted at most every few seconds, so this is a size, not a count of requests).
public sealed record GuestSession(string Guest, string Ip, string Device, DateTimeOffset First, DateTimeOffset Last, long Hits);

// What a friend told the relay (a name, free text from a stranger: a label, never a credential), the theme they picked themselves (ThemeAt:
// Unix ms; the newer of that and the owner's pick is the one in force) and when they were here.
public sealed record GuestProfile(string Id, string Name, DateTimeOffset? FirstSeen, DateTimeOffset? LastSeen, long Visits, string Theme = "", long ThemeAt = 0);

// A request a friend posted (free text from a stranger: shown as plain text, never acted on by itself, never given to an AI or a worker).
public sealed record GuestRequest(string Id, string Guest, string Type, string Text, DateTimeOffset At);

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

	// The friend picks a page theme for themselves (the id is checked against the installed themes before this is called). Error text when it
	// can't be taken (unknown key, too many changes lately); otherwise the theme.
	Task<(string? Theme, string? Error)> SetThemeAsync(string id, string theme, DateTimeOffset now);

	// The friend posts a request (free text). Error text when it can't be taken (bad type, nothing written, too many lately, too many waiting).
	Task<(GuestRequest? Request, string? Error)> PostRequestAsync(string id, string type, string text, DateTimeOffset now);

	// The requests that are waiting for the PC to fetch them (oldest first), and the PC saying it has them: those are deleted.
	Task<IReadOnlyList<GuestRequest>> RequestsAsync(DateTimeOffset now);

	Task<int> AckRequestsAsync(IReadOnlyCollection<string> ids);

	// This friend was here (a shared store writes it at most every few seconds per friend), from this address (as NormalizeIp made it; "" = unknown) and
	// kind of device. `visit: false` notes only the address (a request that was turned away: it is not a visit of the friend's).
	Task SeenAsync(string id, DateTimeOffset now, string ip = "", string device = "", bool visit = true);

	// Is this address on the friend's list of blocked ones? (Answered from the registered list: no store is asked.)
	bool IsBlocked(string id, string ip);

	// The addresses each friend's key was used from, newest first (at most GuestRules.MaxSessions for each).
	Task<IReadOnlyList<GuestSession>> SessionsAsync();

	Task<GuestProfile?> ProfileAsync(string id);

	Task<IReadOnlyList<GuestProfile>> ProfilesAsync();
}

public static partial class GuestRules {
	public const int MaxKeys = 50;
	public const int MaxNameLength = 24;
	public const int NameChangesPerHour = 5;
	public static readonly TimeSpan NameWindow = TimeSpan.FromHours(1);

	public const int ThemeChangesPerHour = 20;
	public const int RequestsPerHour = 3;
	public const int MaxRequestChars = 2000;
	public const int MaxPendingRequests = 10;
	public const int MaxBlocked = 20;
	public const int MaxSessions = 20;
	public const int NewAddressesPerHour = 12;
	public static readonly TimeSpan SessionKeep = TimeSpan.FromDays(45);
	public static readonly TimeSpan SessionWrite = TimeSpan.FromSeconds(30);
	public static readonly TimeSpan RequestKeep = TimeSpan.FromDays(30);
	public static readonly string[] RequestTypes = ["theme", "feature", "problem", "other"];

	[GeneratedRegex("^[a-z][a-z0-9-]{0,23}$", RegexOptions.CultureInvariant)]
	private static partial Regex ThemeShape();

	[GeneratedRegex("^[a-f0-9]{12}$", RegexOptions.CultureInvariant)]
	private static partial Regex RequestIdShape();

	public static bool ValidTheme(string? id) => id is not null && ThemeShape().IsMatch(id);

	public static bool ValidRequestId(string? id) => id is not null && RequestIdShape().IsMatch(id);

	// Which theme a friend's page uses: the newer of the owner's pick (on the key) and the friend's own (in the profile); a tie goes to the
	// friend, who is the one looking at it. "" when neither picked: the page then uses the default.
	public static string Effective(GuestKey key, GuestProfile? profile) =>
		profile is { Theme.Length: > 0 } && profile.ThemeAt >= key.ThemeAt ? profile.Theme : key.Theme;

	// One request's text as it will be kept: control and format characters dropped, tabs and odd spaces made one space, line breaks kept (at
	// most one empty line in a row), cut at `max` characters (never in the middle of one). null when nothing is left. It is only ever shown
	// as plain text: this makes it tidy, the escaping where it is shown is what makes it safe.
	public static string? CleanRequest(string? raw, int max = MaxRequestChars) {
		if (string.IsNullOrWhiteSpace(raw)) {
			return null;
		}

		var builder = new StringBuilder();
		var breaks = 0;
		var space = false;

		foreach (var rune in raw.Replace("\r\n", "\n", StringComparison.Ordinal).EnumerateRunes()) {
			if (rune.Value is '\n' or '\r' or 0x2028 or 0x2029 or 0x85) {
				breaks = builder.Length > 0 ? breaks + 1 : 0;
				space = false;
				continue;
			}

			if (Rune.IsWhiteSpace(rune)) {
				space = builder.Length > 0 && breaks == 0;
				continue;
			}

			if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse) {
				continue;
			}

			if (breaks > 0) {
				builder.Append(breaks == 1 ? "\n" : "\n\n");
				breaks = 0;
				space = false;
			}
			else if (space) {
				builder.Append(' ');
				space = false;
			}

			builder.Append(rune.ToString());
		}

		var text = builder.ToString();

		if (text.Length == 0) {
			return null;
		}

		var elements = StringInfo.GetTextElementEnumerator(text);
		var kept = new StringBuilder();
		var count = 0;

		while (elements.MoveNext() && count < max) {
			kept.Append((string)elements.Current);
			count++;
		}

		return kept.ToString().Trim();
	}

	// The same counting as CountChange, for any allowance: `limit` uses in a window of `window`.
	public static (DateTimeOffset Start, int Count)? CountUse(DateTimeOffset? start, int count, DateTimeOffset now, int limit, TimeSpan window) {
		if (start is not { } began || now - began >= window) {
			return (now, 1);
		}

		return count >= limit ? null : (began, count + 1);
	}

	[GeneratedRegex("^[a-z0-9]{4,12}$", RegexOptions.CultureInvariant)]
	private static partial Regex IdShape();

	[GeneratedRegex("^[A-Za-z0-9_-]{40,64}$", RegexOptions.CultureInvariant)]
	private static partial Regex HashShape();

	public static bool ValidId(string id) => IdShape().IsMatch(id);

	// An address as it is listed and blocked: IPv4 as it is; IPv6 cut to its /64 (the part one subscriber has; the rest changes by itself, so blocking all of
	// it would block nothing), "2600:1700:abcd:1234::"; an IPv4 address in IPv6 clothes as the IPv4 one. "" when it isn't an address.
	public static string NormalizeIp(string? text) {
		if (string.IsNullOrWhiteSpace(text) || text.Length > 64 || !System.Net.IPAddress.TryParse(text.Trim(), out var address)) {
			return "";
		}

		if (address.IsIPv4MappedToIPv6) {
			address = address.MapToIPv4();
		}

		if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) {
			return address.ToString();
		}

		var bytes = address.GetAddressBytes();
		Array.Clear(bytes, 8, 8);
		return new System.Net.IPAddress(bytes).ToString();
	}

	// The blocked addresses the PC sent, as far as they are addresses: normalized, no repeat, MaxBlocked at most.
	public static List<string> CleanAddresses(IEnumerable<string>? list) {
		var clean = new List<string>();

		foreach (var text in list ?? []) {
			if (NormalizeIp(text) is { Length: > 0 } address && !clean.Contains(address)) {
				clean.Add(address);

				if (clean.Count >= MaxBlocked) {
					break;
				}
			}
		}

		return clean;
	}

	public static bool IsBlocked(IReadOnlyList<GuestKey> keys, string id, string ip) =>
		ip.Length > 0 && keys.FirstOrDefault(key => key.Id == id)?.Blocked is { } blocked && blocked.Contains(ip);

	// "iPhone \u00b7 Safari" (system, browser): what kind of device a User-Agent says, in a few words ("" when it says nothing usable). For the owner to tell one address from
	// another; never trusted for anything else.
	public static string Device(string? userAgent) {
		if (string.IsNullOrWhiteSpace(userAgent)) {
			return "";
		}

		var ua = userAgent.Length > 400 ? userAgent[..400] : userAgent;

		bool Has(string part) => ua.Contains(part, StringComparison.Ordinal);

		var system = Has("iPhone") ? "iPhone" : Has("iPad") ? "iPad" : Has("Android") ? "Android" : Has("Windows") ? "Windows" : Has("CrOS") ? "ChromeOS" : Has("Macintosh") || Has("Mac OS X") ? "Mac" : Has("Linux") ? "Linux" : "";
		var browser = Has("EdgA/") || Has("EdgiOS/") || Has("Edg/") ? "Edge" : Has("OPR/") || Has("OPiOS/") ? "Opera" : Has("SamsungBrowser") ? "Samsung Internet" : Has("FxiOS/") || Has("Firefox/") ? "Firefox" : Has("CriOS/") || Has("Chrome/") ? "Chrome" : Has("Safari/") ? "Safari" : "";
		return string.Join(" \u00b7 ", new[] { system, browser }.Where(part => part.Length > 0));
	}

	// A friend's key from a new address again and again (a page behind a VPN that changes it, somebody trying): at most NewAddressesPerHour new rows an hour
	// per friend. `book` is guarded by the caller.
	public static bool NewAddressAllowed(Dictionary<string, (DateTimeOffset Start, int Count)> book, string id, DateTimeOffset now) {
		var (start, count) = book.TryGetValue(id, out var found) ? found : (now, 0);

		if (now - start >= TimeSpan.FromHours(1)) {
			(start, count) = (now, 0);
		}

		if (count >= NewAddressesPerHour) {
			book[id] = (start, count);
			return false;
		}

		book[id] = (start, count + 1);
		return true;
	}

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

			list.Add(key with { Label = CleanText(key.Label, 60) ?? "friend", Theme = ValidTheme(key.Theme) ? key.Theme : "", ThemeAt = Math.Max(0, key.ThemeAt), Blocked = CleanAddresses(key.Blocked) });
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
		public string Name = "", Theme = "";
		public DateTimeOffset? First, Last, WindowStart, ThemeWindow, RequestWindow;
		public long Visits, ThemeAt;
		public int Changes, ThemeChanges, RequestCount;
	}

	private readonly object gate = new();
	private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
	private readonly List<GuestRequest> requests = [];
	private readonly Dictionary<string, List<GuestSession>> sessions = new(StringComparer.Ordinal);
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

			requests.RemoveAll(request => clean.All(key => key.Id != request.Guest));

			foreach (var gone in sessions.Keys.Where(id => clean.All(key => key.Id != id)).ToList()) {
				sessions.Remove(gone);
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

	public Task<(string? Theme, string? Error)> SetThemeAsync(string id, string theme, DateTimeOffset now) {
		if (!GuestRules.ValidTheme(theme)) {
			return Task.FromResult<(string?, string?)>((null, "unknown theme"));
		}

		lock (gate) {
			if (Keys.All(key => key.Id != id)) {
				return Task.FromResult<(string?, string?)>((null, "unknown key"));
			}

			var entry = Get(id);

			// The same theme again is a pick too (it may be newer than the owner's): it takes the time, but doesn't use up the allowance.
			if (entry.Theme == theme) {
				entry.ThemeAt = now.ToUnixTimeMilliseconds();
				return Task.FromResult<(string?, string?)>((theme, null));
			}

			if (GuestRules.CountUse(entry.ThemeWindow, entry.ThemeChanges, now, GuestRules.ThemeChangesPerHour, GuestRules.NameWindow) is not { } next) {
				return Task.FromResult<(string?, string?)>((null, "too many theme changes: try again in a while"));
			}

			(entry.ThemeWindow, entry.ThemeChanges) = (next.Start, next.Count);
			entry.Theme = theme;
			entry.ThemeAt = now.ToUnixTimeMilliseconds();
			return Task.FromResult<(string?, string?)>((theme, null));
		}
	}

	public Task<(GuestRequest? Request, string? Error)> PostRequestAsync(string id, string type, string text, DateTimeOffset now) {
		if (!GuestRules.RequestTypes.Contains(type)) {
			return Task.FromResult<(GuestRequest?, string?)>((null, "unknown type"));
		}

		var clean = GuestRules.CleanRequest(text);

		if (clean is null) {
			return Task.FromResult<(GuestRequest?, string?)>((null, "write something"));
		}

		lock (gate) {
			if (Keys.All(key => key.Id != id)) {
				return Task.FromResult<(GuestRequest?, string?)>((null, "unknown key"));
			}

			requests.RemoveAll(request => now - request.At > GuestRules.RequestKeep);

			if (requests.Count(request => request.Guest == id) >= GuestRules.MaxPendingRequests) {
				return Task.FromResult<(GuestRequest?, string?)>((null, "too many requests are waiting: the owner has to read them first"));
			}

			var entry = Get(id);

			if (GuestRules.CountUse(entry.RequestWindow, entry.RequestCount, now, GuestRules.RequestsPerHour, GuestRules.NameWindow) is not { } next) {
				return Task.FromResult<(GuestRequest?, string?)>((null, "too many requests lately: try again in a while"));
			}

			(entry.RequestWindow, entry.RequestCount) = (next.Start, next.Count);
			var made = new GuestRequest(Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(), id, type, clean, now);
			requests.Add(made);
			return Task.FromResult<(GuestRequest?, string?)>((made, null));
		}
	}

	public Task<IReadOnlyList<GuestRequest>> RequestsAsync(DateTimeOffset now) {
		lock (gate) {
			requests.RemoveAll(request => now - request.At > GuestRules.RequestKeep);
			return Task.FromResult<IReadOnlyList<GuestRequest>>([.. requests.OrderBy(request => request.At)]);
		}
	}

	public Task<int> AckRequestsAsync(IReadOnlyCollection<string> ids) {
		lock (gate) {
			return Task.FromResult(requests.RemoveAll(request => ids.Contains(request.Id)));
		}
	}

	public Task SeenAsync(string id, DateTimeOffset now, string ip = "", string device = "", bool visit = true) {
		lock (gate) {
			if (Keys.Any(key => key.Id == id)) {
				if (visit) {
					var entry = Get(id);
					entry.First ??= now;
					entry.Last = now;
					entry.Visits++;
				}

				if (ip.Length > 0) {
					NoteSession(id, ip, device, now);
				}
			}
		}

		return Task.CompletedTask;
	}

	public bool IsBlocked(string id, string ip) => GuestRules.IsBlocked(Keys, id, ip);

	public Task<IReadOnlyList<GuestSession>> SessionsAsync() {
		lock (gate) {
			return Task.FromResult<IReadOnlyList<GuestSession>>([.. sessions.Where(pair => Keys.Any(key => key.Id == pair.Key)).SelectMany(pair => pair.Value.OrderByDescending(item => item.Last))]);
		}
	}

	private void NoteSession(string id, string ip, string device, DateTimeOffset now) {
		if (!sessions.TryGetValue(id, out var list)) {
			sessions[id] = list = [];
		}

		var at = list.FindIndex(item => item.Ip == ip);

		if (at >= 0) {
			list[at] = list[at] with { Device = device.Length > 0 ? device : list[at].Device, Last = now, Hits = list[at].Hits + 1 };
			return;
		}

		if (list.Count >= GuestRules.MaxSessions) {
			list.Remove(list.OrderBy(item => item.Last).First());
		}

		list.Add(new GuestSession(id, ip, device, now, now, 1));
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
		return new GuestProfile(id, entry.Name, entry.First, entry.Last, entry.Visits, entry.Theme, entry.ThemeAt);
	}
}

// The same over a shared table (every Lambda instance sees one list and one set of profiles). Rows, partition "g": "keys" (attribute k: the
// list as JSON), "p:<id>" per friend (nm name, fs/ls first and last seen in ms, vs visits, nw/nc the name-change window, th/ta the friend's own
// theme and when, tw/tc its change window, rw/rc the request window) and "q:<ms>-<id>" per waiting request (g friend, ty type, tx text, at ms;
// the row has a time to live, so a request nobody fetched goes away by itself).
public sealed class SharedGuestBook : IGuestBook {
	private const string Pk = "g";
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

	private readonly IRelayTable table;
	private readonly Func<string, bool> taken;
	private readonly TimeSpan pull;
	private readonly TimeSpan write;
	private readonly SemaphoreSlim gate = new(1, 1);
	private readonly Dictionary<string, long> wrote = new(StringComparer.Ordinal);
	private readonly Dictionary<string, (DateTimeOffset Start, int Count)> newAddresses = new(StringComparer.Ordinal);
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
			if (row.Sk.StartsWith("p:", StringComparison.Ordinal) && clean.All(key => "p:" + key.Id != row.Sk)
				|| row.Sk.StartsWith("q:", StringComparison.Ordinal) && clean.All(key => key.Id != row.S("g"))
				|| row.Sk.StartsWith("s:", StringComparison.Ordinal) && clean.All(key => !row.Sk.StartsWith("s:" + key.Id + "|", StringComparison.Ordinal))) {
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

	public async Task<(string? Theme, string? Error)> SetThemeAsync(string id, string theme, DateTimeOffset now) {
		if (!GuestRules.ValidTheme(theme)) {
			return (null, "unknown theme");
		}

		if (Keys.All(key => key.Id != id)) {
			return (null, "unknown key");
		}

		var row = await table.GetAsync(Pk, "p:" + id, consistent: true).ConfigureAwait(false);

		// The same theme again is a pick too (it may be newer than the owner's): it takes the time, but doesn't use up the allowance.
		if (row?.S("th") == theme) {
			await table.UpdateAsync(Pk, "p:" + id, new Dictionary<string, object> { ["ta"] = (double)now.ToUnixTimeMilliseconds() }).ConfigureAwait(false);
			return (theme, null);
		}

		DateTimeOffset? start = row is not null && row.L("tw") > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(row.L("tw")) : null;

		if (GuestRules.CountUse(start, (int)(row?.L("tc") ?? 0), now, GuestRules.ThemeChangesPerHour, GuestRules.NameWindow) is not { } next) {
			return (null, "too many theme changes: try again in a while");
		}

		await table.UpdateAsync(Pk, "p:" + id, new Dictionary<string, object> { ["th"] = theme, ["ta"] = (double)now.ToUnixTimeMilliseconds(), ["tw"] = (double)next.Start.ToUnixTimeMilliseconds(), ["tc"] = (double)next.Count }).ConfigureAwait(false);
		return (theme, null);
	}

	public async Task<(GuestRequest? Request, string? Error)> PostRequestAsync(string id, string type, string text, DateTimeOffset now) {
		if (!GuestRules.RequestTypes.Contains(type)) {
			return (null, "unknown type");
		}

		var clean = GuestRules.CleanRequest(text);

		if (clean is null) {
			return (null, "write something");
		}

		if (Keys.All(key => key.Id != id)) {
			return (null, "unknown key");
		}

		var rows = await table.QueryAsync(Pk).ConfigureAwait(false);

		if (rows.Count(row => row.Sk.StartsWith("q:", StringComparison.Ordinal) && row.S("g") == id) >= GuestRules.MaxPendingRequests) {
			return (null, "too many requests are waiting: the owner has to read them first");
		}

		var profile = await table.GetAsync(Pk, "p:" + id, consistent: true).ConfigureAwait(false);
		DateTimeOffset? start = profile is not null && profile.L("rw") > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(profile.L("rw")) : null;

		if (GuestRules.CountUse(start, (int)(profile?.L("rc") ?? 0), now, GuestRules.RequestsPerHour, GuestRules.NameWindow) is not { } next) {
			return (null, "too many requests lately: try again in a while");
		}

		var made = new GuestRequest(Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(), id, type, clean, now);
		var ms = now.ToUnixTimeMilliseconds();

		await table.PutAsync(Pk, $"q:{ms:D13}-{made.Id}", new Dictionary<string, object> { ["g"] = id, ["ty"] = type, ["tx"] = clean, ["at"] = (double)ms }, (now + GuestRules.RequestKeep).ToUnixTimeSeconds()).ConfigureAwait(false);
		await table.UpdateAsync(Pk, "p:" + id, new Dictionary<string, object> { ["rw"] = (double)next.Start.ToUnixTimeMilliseconds(), ["rc"] = (double)next.Count }).ConfigureAwait(false);
		return (made, null);
	}

	public async Task<IReadOnlyList<GuestRequest>> RequestsAsync(DateTimeOffset now) {
		var list = new List<GuestRequest>();

		foreach (var row in await table.QueryAsync(Pk).ConfigureAwait(false)) {
			if (RequestId(row.Sk) is not { } requestId) {
				continue;
			}

			var at = DateTimeOffset.FromUnixTimeMilliseconds(row.L("at"));

			if (now - at <= GuestRules.RequestKeep && Keys.Any(key => key.Id == row.S("g"))) {
				list.Add(new GuestRequest(requestId, row.S("g"), row.S("ty"), row.S("tx"), at));
			}
		}

		return list;
	}

	public async Task<int> AckRequestsAsync(IReadOnlyCollection<string> ids) {
		var removed = 0;

		foreach (var row in await table.QueryAsync(Pk).ConfigureAwait(false)) {
			if (RequestId(row.Sk) is { } requestId && ids.Contains(requestId)) {
				await table.DeleteAsync(Pk, row.Sk).ConfigureAwait(false);
				removed++;
			}
		}

		return removed;
	}

	// "q:<ms>-<id>" -> the id, or null when the sort key isn't a request's.
	private static string? RequestId(string sk) {
		var dash = sk.LastIndexOf('-');
		return sk.StartsWith("q:", StringComparison.Ordinal) && dash > 2 && GuestRules.ValidRequestId(sk[(dash + 1)..]) ? sk[(dash + 1)..] : null;
	}

	public async Task SeenAsync(string id, DateTimeOffset now, string ip = "", string device = "", bool visit = true) {
		if (Keys.All(key => key.Id != id)) {
			return;
		}

		if (visit) {
			await VisitAsync(id, now).ConfigureAwait(false);
		}

		if (ip.Length > 0) {
			await NoteSessionAsync(id, ip, device, now).ConfigureAwait(false);
		}
	}

	public bool IsBlocked(string id, string ip) => GuestRules.IsBlocked(Keys, id, ip);

	// "s:<id>|<address>": one row per address a friend's key was used from (ip, dv the kind of device, fs/ls first and last noted in ms, hs how often it was
	// noted). Written at most every SessionWrite per address, and a row for a new address at most NewAddressesPerHour an hour per friend; a row nobody
	// touched for SessionKeep goes by itself (its time to live moves on with every write).
	private async Task NoteSessionAsync(string id, string ip, string device, DateTimeOffset now) {
		var sk = "s:" + id + "|" + ip;
		var gap = write == TimeSpan.Zero ? TimeSpan.Zero : GuestRules.SessionWrite;

		lock (wrote) {
			if (wrote.TryGetValue(sk, out var last)) {
				if (now.UtcTicks - last < gap.Ticks) {
					return;
				}
			}
			else if (!GuestRules.NewAddressAllowed(newAddresses, id, now)) {
				return;
			}

			wrote[sk] = now.UtcTicks;
		}

		try {
			var ms = (double)now.ToUnixTimeMilliseconds();
			var ttl = (now + GuestRules.SessionKeep).ToUnixTimeSeconds();
			var set = new Dictionary<string, object> { ["ip"] = ip, ["ls"] = ms };

			if (device.Length > 0) {
				set["dv"] = device;
			}

			await table.UpdateAsync(Pk, sk, set, null, ttl).ConfigureAwait(false);
			await table.UpdateAsync(Pk, sk, new Dictionary<string, object> { ["fs"] = ms }, Condition.Absent("fs"), ttl).ConfigureAwait(false);
			await table.AddAsync(Pk, sk, new Dictionary<string, double> { ["hs"] = 1 }, ttl).ConfigureAwait(false);
		}
		catch (Exception) {
			// Only a convenience for the owner's list.
		}
	}

	public async Task<IReadOnlyList<GuestSession>> SessionsAsync() {
		var list = new List<GuestSession>();

		foreach (var row in await table.QueryAsync(Pk).ConfigureAwait(false)) {
			var bar = row.Sk.IndexOf('|');

			if (!row.Sk.StartsWith("s:", StringComparison.Ordinal) || bar < 3 || Keys.All(key => key.Id != row.Sk[2..bar])) {
				continue;
			}

			var last = row.L("ls") > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(row.L("ls")) : DateTimeOffset.UnixEpoch;
			list.Add(new GuestSession(row.Sk[2..bar], row.Sk[(bar + 1)..], row.S("dv"), row.L("fs") > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(row.L("fs")) : last, last, row.L("hs")));
		}

		return [.. list.GroupBy(item => item.Guest, StringComparer.Ordinal).SelectMany(group => group.OrderByDescending(item => item.Last).Take(GuestRules.MaxSessions))];
	}

	private async Task VisitAsync(string id, DateTimeOffset now) {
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
		row?.L("vs") ?? 0,
		row?.S("th") ?? "",
		row?.L("ta") ?? 0);
}
