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

	public FriendStore Friends => friends;

	// A relay deployed before friends existed answers "not a route" (404): the agent leaves friends alone there and says so, instead of calling it broken.
	public IReadOnlyList<string> FriendsUnsupportedTargets() {
		lock (gate) {
			return [.. noFriends.Order(StringComparer.OrdinalIgnoreCase)];
		}
	}

	// The servers a new friend's link can point at: every one that is switched on (name and address).
	public List<(string Name, string Url)> FriendTargets() => [.. Snapshot().Where(target => target.Config.Enabled).Select(target => (target.Name, target.Url))];

	// A line in the agent's log, for the panel (what was done to friends: never a key).
	public void Note(string text) => Log(text);

	// Look at what the friends did now (the panel's refresh): the names they gave, when they came.
	public void RequestFriendProfiles() => profilesNow = true;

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
		if (c.FriendsUnsupported) {
			return;
		}

		var target = c.Target;
		var now = DateTimeOffset.UtcNow;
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

			if (count > 0 || restarted) {
				Log($"{target.Name}: {count} friend key{(count == 1 ? "" : "s")} registered");
			}
		}

		if (c.FriendsSent == 0 || friends.Count == 0 || (!profilesNow && now < c.NextProfiles)) {
			return;
		}

		profilesNow = false;
		c.NextProfiles = now + TimeSpan.FromSeconds(target.PhonePresent ? 30 : 300);
		var read = await wire.SendAsync(target.Url, HttpMethod.Get, "/v1/agent/guests", target.AgentKey, null, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

		if (read.Ok && read.Json?["guests"] is JsonArray guests) {
			friends.ApplyProfiles(guests);
		}
	}

	private void MarkFriendsUnsupported(Connection c) {
		c.FriendsUnsupported = true;

		lock (gate) {
			noFriends.Add(c.Target.Name);
		}

		Log($"{c.Target.Name}: this relay doesn't know friends yet (deploy it again to get them); everything else works as before");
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
				lock (gate) {
					noFriends.Add(target.Name);
				}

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
