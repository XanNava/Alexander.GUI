using System.Net.Http;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Relay;

// The agent's half of friends (see RelayFriends.cs): it tells the relay whose keys are friends', keeps one channel per friend ("share-<id>") up to
// date with what was shared with them, takes in the friends' own signed commands, and reads back the name each friend gave and when they came.
// Nothing here knows what a worker is: the share channel and the two things a friend may do are answered by PhoneFriends, through the same
// PhoneApi router everything else uses.
internal sealed partial class RelayAgent {
	private const string FriendRoutePrefix = "/v1/guest/";

	private FriendStore friends = null!;
	private readonly HashSet<string> noFriends = new(StringComparer.OrdinalIgnoreCase);
	private long broadcastStamp;
	private volatile bool profilesNow;
	private volatile bool requestsNow;
	private volatile IReadOnlyList<ThemeChoice> themes = FriendRules.BuiltInThemes;
	private RequestStore? requestStore;
	private readonly object requestGate = new();
	private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Connection, FriendExtras> extras = new();

	// What this agent keeps per relay that the connection itself doesn't (the requests box and the list of looks: when to look next, and whether this
	// relay is too old to have a requests box).
	private sealed class FriendExtras {
		public DateTimeOffset NextRequests, NextThemes;
		public bool RequestsUnsupported;
	}

	// What the friends wrote to the owner, kept on this PC (the Users panel shows it; nothing here ever hands it to an AI or a worker).
	public RequestStore Requests {
		get {
			lock (requestGate) {
				return requestStore ??= new RequestStore(store.Folder);
			}
		}
	}

	// The looks the relay in use has (or the built-in two until it says).
	public IReadOnlyList<ThemeChoice> Themes() => themes;

	public FriendStore Friends => friends;

	// A relay deployed before friends existed answers "not a route" (404): the agent leaves friends alone there and says so, instead of calling it broken.
	public IReadOnlyList<string> FriendsUnsupportedTargets() {
		lock (gate) {
			return [.. noFriends.Order(StringComparer.OrdinalIgnoreCase)];
		}
	}

	// The servers a new friend's link can point at: every one that is switched on (name and address people use). A relay run on this PC ("local", for testing at
	// home) is left out while any other one is on, so a link made now still works for a friend who is away; with only the local one on, it is the link.
	public List<(string Name, string Url)> FriendTargets() {
		var on = Snapshot().Where(target => target.Config.Enabled).ToList();
		var chosen = on.Any(target => target.Config.Kind != "local") ? on.Where(target => target.Config.Kind != "local") : on;
		return [.. chosen.Select(target => (target.Name, target.PublicUrl))];
	}

	// Which kind of friend link does the page on this relay read? The page is a static file that ships with the relay, so one deployed before 2026-12-11 reads only
	// /friend#<code>. /relay.json (open, no key) lists what the page reads: "p" is /f/<token> (the link made now), "k" is /friend?k=<code>. Anything else - an old
	// relay, one that can't be reached - gives "#", which every version of the page reads: a link never opens an empty page.
	public async Task<string> FriendLinkKindAsync(string url, CancellationToken token) {
		try {
			var result = await wire.SendAsync(url, HttpMethod.Get, "/relay.json", "", null, TimeSpan.FromSeconds(6), token).ConfigureAwait(false);

			if (result.Status == 200 && result.Json is { } json) {
				var kinds = json["links"] is JsonArray list ? list.OfType<JsonValue>().Select(value => value.TryGetValue<string>(out var kind) ? kind : "").ToList() : [];

				if (kinds.Contains("p")) {
					return "p";
				}

				if (kinds.Contains("k") || json["link"] is JsonValue old && old.TryGetValue<string>(out var one) && one == "k") {
					return "k";
				}
			}
		}
		catch (OperationCanceledException) when (!token.IsCancellationRequested) {
			// Too slow: the link every page reads.
		}
		catch (Exception exception) when (exception is HttpRequestException or ObjectDisposedException or InvalidOperationException) {
			// Not reachable: the same.
		}

		return "#";
	}

	// A line in the agent's log, for the panel (what was done to friends: never a key).
	public void Note(string text) => Log(text);

	// Look at what the friends did now (the panel's refresh): the names they gave, when they came.
	public void RequestFriendProfiles() {
		profilesNow = true;
		requestsNow = true;
		accessNow = true;
	}

	// A friend's token stops working (everywhere the agent can reach, now), what was put out for it is overwritten, and the key id goes on the revoked
	// list too, which every relay is given each time the PC connects - so even a relay that was off meanwhile refuses it as soon as the PC is back.
	public bool RemoveFriend(string id) {
		if (!friends.Remove(id)) {
			return false;
		}

		Revoke(id);
		Log($"friend {id} removed: the token is revoked");
		return true;
	}

	// The lists pushed to the relay: the static ones and, for each friend whose token is still good, what is shared with them.
	private IEnumerable<(string Channel, string Path, int FastS, int IdleS)> PushedChannels(Connection c) {
		foreach (var channel in Channels) {
			yield return channel;
		}

		if (c.FriendsUnsupported) {
			yield break;
		}

		foreach (var friend in friends.Active(DateTimeOffset.UtcNow)) {
			yield return ("share-" + friend.Id, $"/v1/friends/{friend.Id}/share", 10, 60);
		}
	}

	// Once in each round of the state loop: register the friends' keys at this relay when it hasn't had them (a new connection, a change, a relay that
	// restarted and forgot), and now and then read the friends' names back.
	private async Task FriendsTickAsync(Connection c, CancellationToken token) {
		var target = c.Target;
		var now = DateTimeOffset.UtcNow;

		if (c.FriendsUnsupported) {
			// A relay that didn't know friends may have been deployed since: look again once a minute, not only at the next connection (or the panel
			// keeps saying "needs an update" until Alexander is restarted or the relay is switched off and on).
			if (now < c.NextFriendsProbe) {
				return;
			}

			c.FriendsUnsupported = false;
		}
		var restarted = c.LastUptimeS > 0 && target.UptimeS < c.LastUptimeS;
		c.LastUptimeS = target.UptimeS;
		var stamp = friends.Stamp;

		if (restarted || c.FriendsSent != stamp) {
			var count = friends.Active(now).Count;
			var result = await wire.SendAsync(target.Url, HttpMethod.Put, "/v1/agent/guests", target.AgentKey, friends.RegistryJson(now), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

			if (result.Status == 404) {
				MarkFriendsUnsupported(c);
				return;
			}

			if (result.Status is 400 or 413) {
				Log($"{target.Name}: the list of friends was refused ({result.Status})");
				c.FriendsSent = stamp;
				return;
			}

			Classify(target, result, now);

			if (!result.Ok) {
				return;
			}

			c.FriendsSent = stamp;

			lock (gate) {
				noFriends.Remove(target.Name);
			}

			if (count > 0 || restarted) {
				Log($"{target.Name}: {count} friend key{(count == 1 ? "" : "s")} registered");
			}
		}

		if (c.FriendsSent == 0) {
			return;
		}

		await ThemesTickAsync(c, now, token).ConfigureAwait(false);
		await AccessTickAsync(c, now, token).ConfigureAwait(false);

		if (friends.Count == 0) {
			return;
		}

		await RequestsTickAsync(c, now, token).ConfigureAwait(false);

		if (!profilesNow && now < c.NextProfiles) {
			return;
		}

		profilesNow = false;
		c.NextProfiles = now + TimeSpan.FromSeconds(target.PhonePresent ? 30 : 300);
		var read = await wire.SendAsync(target.Url, HttpMethod.Get, "/v1/agent/guests", target.AgentKey, null, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

		if (read.Ok && read.Json?["guests"] is JsonArray guests) {
			friends.ApplyProfiles(guests);
		}
	}

	// The looks this relay has: for the owner's choice of one per friend. An older relay doesn't answer (404): the built-in list stays.
	private async Task ThemesTickAsync(Connection c, DateTimeOffset now, CancellationToken token) {
		var extra = extras.GetOrCreateValue(c);

		if (now < extra.NextThemes) {
			return;
		}

		extra.NextThemes = now + TimeSpan.FromMinutes(5);
		var read = await wire.SendAsync(c.Target.Url, HttpMethod.Get, "/v1/themes", c.Target.AgentKey, null, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

		if (!read.Ok || read.Json?["themes"] is not JsonArray list) {
			return;
		}

		var found = new List<ThemeChoice>();

		foreach (var item in list.OfType<JsonObject>().Take(24)) {
			var id = FriendRules.Str(item, "id");

			if (!FriendRules.ValidTheme(id) || found.Any(theme => theme.Id == id)) {
				continue;
			}

			var name = FriendText.Clean(FriendRules.Str(item, "name"), 40);
			found.Add(new ThemeChoice(id!, name.Length > 0 ? name : id!, FriendText.Clean(FriendRules.Str(item, "description"), 160)));
		}

		if (found.Count > 0) {
			themes = found;
		}
	}

	// What the friends wrote: fetched (every minute, sooner while the phone app is open), kept on this PC, THEN the relay is told it can let go of them.
	// Nothing here reads, runs or forwards what was written: it is only stored, for the owner to read in the Users panel.
	private async Task RequestsTickAsync(Connection c, DateTimeOffset now, CancellationToken token) {
		var extra = extras.GetOrCreateValue(c);

		if (!requestsNow && now < extra.NextRequests) {
			return;
		}

		requestsNow = false;
		var target = c.Target;
		extra.NextRequests = now + (extra.RequestsUnsupported ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(target.PhonePresent ? 20 : 60));
		var read = await wire.SendAsync(target.Url, HttpMethod.Get, "/v1/agent/guest-requests", target.AgentKey, null, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

		if (read.Status == 404) {
			if (!extra.RequestsUnsupported) {
				Log($"{target.Name}: this relay has no box for friends' requests yet (deploy it again to get one)");
			}

			extra.RequestsUnsupported = true;
			return;
		}

		if (!read.Ok || read.Json?["requests"] is not JsonArray list) {
			return;
		}

		extra.RequestsUnsupported = false;
		var known = friends.List().Select(friend => friend.Id).ToHashSet(StringComparer.Ordinal);
		var fresh = new List<FriendRequest>();
		var ids = new JsonArray();

		foreach (var item in list.OfType<JsonObject>().Take(100)) {
			var id = FriendRules.Str(item, "id");

			if (!FriendRules.ValidRequestId(id)) {
				continue;
			}

			// Whatever arrives is let go of at the relay once it is kept here, or dropped here (an unknown friend, a bad type, nothing written).
			ids.Add(id);
			var guest = FriendRules.Str(item, "guest") ?? "";
			var type = FriendRules.Str(item, "type") ?? "";
			var text = FriendText.CleanMultiline(FriendRules.Str(item, "text"), FriendRules.MaxRequestChars);

			if (known.Contains(guest) && FriendRules.RequestTypes.Contains(type) && text.Length > 0) {
				var at = DateTimeOffset.TryParse(FriendRules.Str(item, "at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when) ? when : now;
				fresh.Add(new FriendRequest { Id = id!, FriendId = guest, Type = type, Text = text, At = at, Received = now });
			}
		}

		var added = Requests.Add(fresh);

		if (ids.Count > 0) {
			var ack = await wire.SendAsync(target.Url, HttpMethod.Post, "/v1/agent/guest-requests/ack", target.AgentKey, new JsonObject { ["ids"] = ids }.ToJsonString(), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

			if (!ack.Ok) {
				Log($"{target.Name}: the relay couldn't be told the requests arrived ({ack.Status}); they are not counted twice");
			}
		}

		if (added > 0) {
			Log($"{added} new request{(added == 1 ? "" : "s")} from friends");
		}
	}

	private void MarkFriendsUnsupported(Connection c) {
		c.FriendsUnsupported = true;
		c.NextFriendsProbe = DateTimeOffset.UtcNow.AddMinutes(1);
		NoteFriendsUnsupported(c.Target.Name);
	}

	// The server goes on the "doesn't know friends yet" list (the panel says so), and the log says what to do about it - once, however it was found out
	// (the state loop's registration or the broadcast of a change).
	private void NoteFriendsUnsupported(string name) {
		bool first;

		lock (gate) {
			first = noFriends.Add(name);
		}

		if (first) {
			Log($"{name}: this relay doesn't know friends yet (deploy it again to get them); everything else works as before");
		}
	}

	// A change of friends (one made or taken away, an expiry) goes to every server that is switched on, not only the one in use: a standby one would
	// otherwise keep accepting a token that was revoked here, until the PC next worked through it.
	private async Task BroadcastFriendsAsync(CancellationToken token) {
		var stamp = friends.Stamp;
		var now = DateTimeOffset.UtcNow;
		var wipes = friends.TakeWipes();
		var json = friends.RegistryJson(now);

		foreach (var target in Snapshot().Where(item => item.Config.Enabled && item.AgentKey.Length > 0)) {
			lock (gate) {
				if (noFriends.Contains(target.Name)) {
					continue;
				}
			}

			var result = await wire.SendAsync(target.Url, HttpMethod.Put, "/v1/agent/guests", target.AgentKey, json, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

			if (result.Status == 404) {
				NoteFriendsUnsupported(target.Name);
				continue;
			}

			if (!result.Ok) {
				continue;
			}

			foreach (var id in wipes) {
				await wire.SendAsync(target.Url, HttpMethod.Put, "/v1/state/share-" + id, target.AgentKey, "{\"v\":1,\"revoked\":true}", TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
			}

			if (connection is { } live && ReferenceEquals(live.Target, target)) {
				live.FriendsSent = stamp;
			}
		}
	}

	// A friend's command: proved with THEIR secret (not the phone's), then answered by PhoneFriends - which only ever looks at what was shared with them.
	private async Task<(int Status, string Json)> RunFriendCommandAsync(RelayCommand command, CancellationToken token) {
		var now = DateTimeOffset.UtcNow;
		var shape = $"friend {command.By} {command.Method} {command.Path}";

		if (friends.GuardFor(command.By, now) is not { } friendGuard) {
			Interlocked.Increment(ref refused);
			Log($"refused {shape}: not a friend of this PC (or run out)");
			return (403, Error("this token isn't a friend of this PC any more"));
		}

		if (friendGuard.Check(command, now) is { } refusal) {
			Interlocked.Increment(ref refused);
			Log($"refused {shape}: {refusal.Status} {refusal.Error}");
			return (refusal.Status, Error(refusal.Error));
		}

		// The guard only lets /v1/guest/answers and /v1/guest/continue through, so the rest of the path is one of those two words.
		var (status, json) = await handle("POST", $"/v1/friends/{command.By}/{command.Path[FriendRoutePrefix.Length..]}", "", command.Body, "relay:friend", false, token).ConfigureAwait(false);
		Interlocked.Increment(ref done);
		lastCommand = DateTimeOffset.UtcNow;
		Log($"{shape} -> {status}");
		return (status, json);
	}
}
