using System.Text.Json;

namespace Alexander.ProxyServer;

// RelayState over a shared table: one row (m/relay) with when the PC's agent and a phone were last seen, where the PC said to go
// next, which keys are revoked, and when this store began (the relay's "uptime" for the PC, which gives its usage counts back
// when it sees that move backwards - an instance that is recycled must not look like a restart).
//
// Each instance keeps what it saw itself (always right and free) and a copy of the row (read at most every few seconds). Writing
// what it saw is throttled too: the first visit after a quiet spell is written at once, later ones every few seconds. A
// presence that is a few seconds old is fine - the windows it feeds are a minute and more.
public sealed class SharedRelayState(IRelayTable table, RelayOptions options, TimeSpan? pullEvery = null, TimeSpan? pushEvery = null) : IRelayState {
	private const string Pk = "m";
	private const string Sk = "relay";

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

	private readonly TimeSpan pull = pullEvery ?? TimeSpan.FromSeconds(3);
	private readonly TimeSpan push = pushEvery ?? TimeSpan.FromSeconds(15);
	private readonly SemaphoreSlim gate = new(1, 1);
	private readonly DateTimeOffset began = DateTimeOffset.UtcNow;

	private long agentTicks, phoneTicks;
	private long agentPushed, phonePushed;
	private long agentShared, phoneShared;
	private long epochMs;
	private long pulledTicks;
	private Handoff? handoff;
	private string handoffJson = "null";
	private string[] revoked = [];
	private string revokedJson = "[]";
	private long revokedStamp;

	public DateTimeOffset Started => Volatile.Read(ref epochMs) is > 0 and var ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : began;

	public bool Shared => true;

	public void PhoneSeen(DateTimeOffset now) => Interlocked.Exchange(ref phoneTicks, now.UtcTicks);

	public void AgentSeen(DateTimeOffset now) => Interlocked.Exchange(ref agentTicks, now.UtcTicks);

	public async Task SyncAsync(DateTimeOffset now) {
		var agent = Volatile.Read(ref agentTicks);
		var phone = Volatile.Read(ref phoneTicks);
		var agentDirty = agent > Volatile.Read(ref agentPushed) && agent - Volatile.Read(ref agentPushed) >= push.Ticks;
		var phoneDirty = phone > Volatile.Read(ref phonePushed) && phone - Volatile.Read(ref phonePushed) >= push.Ticks;
		var stale = now.UtcTicks - Volatile.Read(ref pulledTicks) >= pull.Ticks;

		if (!stale && !agentDirty && !phoneDirty) {
			return;
		}

		// Someone is already visiting the store for this instance: use what is here.
		if (!await gate.WaitAsync(0).ConfigureAwait(false)) {
			return;
		}

		try {
			var set = new Dictionary<string, object>();

			if (agentDirty) {
				set["ag"] = (double)Ms(agent);
			}

			if (phoneDirty) {
				set["ph"] = (double)Ms(phone);
			}

			var row = set.Count > 0 ? await table.UpdateAsync(Pk, Sk, set).ConfigureAwait(false) : await table.GetAsync(Pk, Sk).ConfigureAwait(false);

			if (agentDirty) {
				Volatile.Write(ref agentPushed, agent);
			}

			if (phoneDirty) {
				Volatile.Write(ref phonePushed, phone);
			}

			// The first instance ever to look says when the store began.
			if (row is null || row.L("ep") <= 0) {
				row = await table.UpdateAsync(Pk, Sk, new Dictionary<string, object> { ["ep"] = (double)now.ToUnixTimeMilliseconds() }, Condition.Absent("ep")).ConfigureAwait(false)
					?? await table.GetAsync(Pk, Sk, consistent: true).ConfigureAwait(false);
			}

			if (row is not null) {
				Apply(row);
			}
		}
		catch (Exception) {
			// The store can't be reached just now: carry on with the last view, and look again after the usual wait.
		}
		finally {
			Volatile.Write(ref pulledTicks, now.UtcTicks);
			gate.Release();
		}
	}

	private void Apply(Row row) {
		if (row.L("ep") > 0) {
			Volatile.Write(ref epochMs, row.L("ep"));
		}

		if (row.L("ag") > 0) {
			Volatile.Write(ref agentShared, DateTimeOffset.FromUnixTimeMilliseconds(row.L("ag")).UtcTicks);
		}

		if (row.L("ph") > 0) {
			Volatile.Write(ref phoneShared, DateTimeOffset.FromUnixTimeMilliseconds(row.L("ph")).UtcTicks);
		}

		var ho = row.S("ho");

		if (ho.Length > 0 && ho != handoffJson) {
			try {
				Volatile.Write(ref handoff, JsonSerializer.Deserialize<Handoff?>(ho, Json));
				handoffJson = ho;
			}
			catch (JsonException) {
				// A row this version can't read: keep what we have.
			}
		}

		var rv = row.S("rv");

		if (rv.Length > 0 && rv != revokedJson) {
			try {
				Volatile.Write(ref revoked, JsonSerializer.Deserialize<string[]>(rv, Json) ?? []);
				revokedJson = rv;
				Interlocked.Increment(ref revokedStamp);
			}
			catch (JsonException) {
				// Keep what we have.
			}
		}
	}

	public DateTimeOffset? LastAgent => Math.Max(Volatile.Read(ref agentTicks), Volatile.Read(ref agentShared)) is > 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

	public bool PhonePresent(DateTimeOffset now) =>
		Math.Max(Volatile.Read(ref phoneTicks), Volatile.Read(ref phoneShared)) is > 0 and var ticks && now - new DateTimeOffset(ticks, TimeSpan.Zero) <= TimeSpan.FromSeconds(options.PresenceSeconds);

	public bool AgentOnline(DateTimeOffset now) =>
		LastAgent is { } at && now - at <= TimeSpan.FromSeconds(Math.Max(60, options.IdlePollSeconds * 2 + 30));

	public int PollHintMs(DateTimeOffset now) => PhonePresent(now) ? 0 : options.IdlePollSeconds * 1000;

	public Handoff? Handoff => Volatile.Read(ref handoff);

	public async Task SetHandoffAsync(Handoff? value) {
		var text = value is null ? "null" : JsonSerializer.Serialize(value, Json);
		Volatile.Write(ref handoff, value);
		handoffJson = text;
		await table.UpdateAsync(Pk, Sk, new Dictionary<string, object> { ["ho"] = text }).ConfigureAwait(false);
	}

	public IReadOnlyCollection<string> Revoked => Volatile.Read(ref revoked);

	public long RevokedStamp => Volatile.Read(ref revokedStamp);

	// Written before it is trusted here: a list that didn't reach the store would only protect this instance.
	public async Task SetRevokedAsync(IReadOnlyCollection<string> ids) {
		var list = ids.ToArray();
		var text = JsonSerializer.Serialize(list, Json);
		await table.UpdateAsync(Pk, Sk, new Dictionary<string, object> { ["rv"] = text }).ConfigureAwait(false);
		Volatile.Write(ref revoked, list);
		revokedJson = text;
		Interlocked.Increment(ref revokedStamp);
	}

	private static long Ms(long ticks) => new DateTimeOffset(ticks, TimeSpan.Zero).ToUnixTimeMilliseconds();
}
