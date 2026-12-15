using System.Net.Http;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Relay;

// The agent's half of access requests (see RelayAccess.cs): it tells the relay whether the form is on (with the list of friends' keys, "access": true or
// false), reads the waiting requests back, and does what the owner decides in the Users panel - approve (make the user, seal the link to the
// requester's public key, hand only the ciphertext to the relay) or deny (and perhaps block that device for a while, at the relay).
// Nothing here ever gives a request to an AI or a worker, and nothing here logs a name, a note, a key or a link: only ids and counts.
internal sealed partial class RelayAgent {
	private AccessStore? accessStore;
	private readonly object accessGate = new();
	private volatile bool accessNow;
	private volatile string accessOld = "";
	private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Connection, AccessExtras> accessExtras = new();

	// What this agent keeps per connection for access requests: when to look next, and whether this relay is too old to have the form.
	private sealed class AccessExtras {
		public DateTimeOffset Next;
		public bool Unsupported;
	}

	// What strangers asked, kept on this PC (the Users panel shows it).
	public AccessStore Access {
		get {
			lock (accessGate) {
				return accessStore ??= new AccessStore(store.Folder);
			}
		}
	}

	// The owner's switch: while it is off the relay answers "closed" to the form and keeps nothing. It reaches the relay with the next list of friends.
	public bool AccessOpen => friends.AccessOpen;

	public void SetAccessOpen(bool open) {
		if (friends.SetAccessOpen(open)) {
			Log(open ? "access requests: switched on" : "access requests: switched off");
		}

		accessNow = true;
	}

	// The relay that is too old to have the form (its name), or "".
	public string AccessUnsupportedRelay => accessOld;

	// The address people open to ask: the relay in use (or the first one that is on) and /access.
	public string? AccessUrl() {
		var target = connection?.Target ?? Snapshot().FirstOrDefault(item => item.Config.Enabled);
		return target is null || target.PublicUrl.Length == 0 ? null : target.PublicUrl.TrimEnd('/') + "/access";
	}

	// Look at the relay now (the panel's refresh).
	public void RequestAccessNow() => accessNow = true;

	private async Task AccessTickAsync(Connection c, DateTimeOffset now, CancellationToken token) {
		var extra = accessExtras.GetOrCreateValue(c);
		var target = c.Target;
		var open = friends.AccessOpen;

		if (!accessNow && now < extra.Next) {
			return;
		}

		// Nobody can have asked (the form was never on) and nothing waits: no calls at all.
		if (!open && !Access.List().Any(item => item.Open)) {
			return;
		}

		accessNow = false;
		extra.Next = now + (extra.Unsupported ? TimeSpan.FromMinutes(10) : open ? TimeSpan.FromSeconds(target.PhonePresent ? 15 : 30) : TimeSpan.FromMinutes(5));

		// Answers that couldn't be handed over yet (the relay was out of reach): only once the relay has the list of users they belong to.
		if (c.FriendsSent == friends.Stamp) {
			foreach (var item in Access.List().Where(item => item.Status == "sending" && item.Relay == target.Name)) {
				await HandOverAsync(target, item, token).ConfigureAwait(false);
			}
		}

		var read = await wire.SendAsync(target.Url, HttpMethod.Get, "/v1/agent/access", target.AgentKey, null, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

		if (read.Status == 404) {
			if (!extra.Unsupported) {
				Log($"{target.Name}: this relay has no form for access requests yet (deploy it again to get one)");
			}

			extra.Unsupported = true;
			accessOld = target.Name;
			return;
		}

		if (!read.Ok || read.Json?["requests"] is not JsonArray list) {
			return;
		}

		extra.Unsupported = false;
		accessOld = "";
		var fetched = new List<AccessRecord>();

		foreach (var item in list.OfType<JsonObject>().Take(100)) {
			var id = FriendRules.Str(item, "id");
			var key = FriendRules.Str(item, "key");
			var name = FriendText.Clean(FriendRules.Str(item, "name"), 40);

			if (!AccessIds.Valid(id) || AccessCrypto.PublicKey(key) is null || name.Length == 0 || fetched.Any(other => other.Id == id)) {
				continue;
			}

			var at = DateTimeOffset.TryParse(FriendRules.Str(item, "at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when) ? when : now;
			fetched.Add(new AccessRecord { Id = id!, Name = name, Note = FriendText.CleanMultiline(FriendRules.Str(item, "note"), 300), Key = key!, At = at });
		}

		var added = Access.Merge(target.Name, fetched, now);

		if (added > 0) {
			Log($"{added} new access request{(added == 1 ? "" : "s")} waiting");
		}
	}

	// The owner says yes: the user is made the usual way, the link is sealed to the requester's public key, and the ciphertext goes to the relay. If the
	// relay can't be reached the sealed answer is kept (ciphertext only) and handed over by the next round; if the request ran out meanwhile, the user
	// is taken away again.
	public async Task<(bool Ok, string Message)> ApproveAccessAsync(string id, string label, int days) {
		if (Access.Get(id) is not { Status: "waiting" } request) {
			return (false, "That request isn't waiting any more.");
		}

		if (Snapshot().FirstOrDefault(item => item.Name == request.Relay && item.Config.Enabled && item.AgentKey.Length > 0) is not { } target) {
			return (false, $"{request.Relay} isn't switched on, so it can't be answered now.");
		}

		var (friend, code, error) = friends.Create(label, days, FriendTargets());

		if (friend is null || code is null) {
			return (false, $"No user was made: {error}.");
		}

		friends.SetNickname(friend.Id, request.Name);
		var bundle = AccessCrypto.Seal(request.Key, request.Id, code);

		if (bundle is null) {
			RemoveFriend(friend.Id);
			return (false, "Their key isn't a valid one, so nothing was sent. Ask them to try again.");
		}

		Access.Mark(id, "sending", friend.Id, bundle);
		Log($"access request {id} approved: user {friend.Id} made");
		var (done, message) = await HandOverAsync(target, Access.Get(id)!, CancellationToken.None).ConfigureAwait(false);

		if (done) {
			return (true, "They are in: their page opens by itself within a few seconds. Nothing is shared with them yet: use Workers… in the Relay panel.");
		}

		return Access.Get(id) is { Status: "expired" }
			? (false, message)
			: (true, $"Approved, but the answer couldn't be handed over yet ({message}). It is kept and sent as soon as the relay can be reached.");
	}

	// No: they are told the owner declined. With block, the relay also turns that device away for a week.
	public async Task<(bool Ok, string Message)> DenyAccessAsync(string id, bool block) {
		if (Access.Get(id) is not { Status: "waiting" } request) {
			return (false, "That request isn't waiting any more.");
		}

		if (Snapshot().FirstOrDefault(item => item.Name == request.Relay && item.Config.Enabled && item.AgentKey.Length > 0) is not { } target) {
			return (false, $"{request.Relay} isn't switched on, so it can't be answered now.");
		}

		var result = await wire.SendAsync(target.Url, HttpMethod.Post, $"/v1/agent/access/{id}/deny", target.AgentKey, new JsonObject { ["block"] = block }.ToJsonString(), TimeSpan.FromSeconds(15), CancellationToken.None).ConfigureAwait(false);

		if (result.Ok) {
			Access.Mark(id, block ? "blocked" : "denied");
			Log($"access request {id} {(block ? "blocked" : "denied")}");
			return (true, block ? "Denied, and that device is turned away for a week." : "Denied.");
		}

		if (result.Status == 404) {
			Access.Mark(id, "expired");
			return (true, "It had already run out or been withdrawn.");
		}

		return (false, result.Status == 0 ? "The relay couldn't be reached. Nothing was changed." : $"The relay said {result.Status}. Nothing was changed.");
	}

	// The sealed link goes to the relay - after the relay has the list of users that includes the new one (the requester's page uses the link at once).
	private async Task<(bool Done, string Message)> HandOverAsync(RelayTarget target, AccessRecord item, CancellationToken token) {
		var registry = await wire.SendAsync(target.Url, HttpMethod.Put, "/v1/agent/guests", target.AgentKey, friends.RegistryJson(DateTimeOffset.UtcNow), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

		if (!registry.Ok) {
			return (false, registry.Status == 0 ? "the relay couldn't be reached" : $"the relay refused the list of users ({registry.Status})");
		}

		var put = await wire.SendAsync(target.Url, HttpMethod.Put, $"/v1/agent/access/{item.Id}", target.AgentKey, item.Bundle, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

		if (put.Ok) {
			Access.Mark(item.Id, "approved", item.FriendId);
			Log($"access request {item.Id}: the sealed link was handed to the relay");
			return (true, "");
		}

		if (put.Status == 404) {
			// Ran out (7 days) or the person withdrew it meanwhile: the user made for it is taken away again.
			RemoveFriend(item.FriendId);
			Access.Mark(item.Id, "expired");
			Log($"access request {item.Id} ran out before it could be answered: user {item.FriendId} removed again");
			return (false, "the request had run out or was withdrawn, so the user was taken away again");
		}

		return (false, put.Status == 0 ? "the relay couldn't be reached" : $"the relay said {put.Status}");
	}
}
