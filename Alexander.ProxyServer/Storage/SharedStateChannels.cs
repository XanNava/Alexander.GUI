namespace Alexander.ProxyServer;

// StateChannels over a shared table, so every instance of the relay shows the phone the same state.
//
//   s/<channel>   the channel's version, hash, time and size - small, so asking "what changed?" is cheap
//   d/<channel>   the same version, time, and the JSON
//
// A push compares the hash first and writes nothing when the content is the same (the PC pushes only changes, so this is
// mostly after a reconnect). A change writes the data, then moves the version with a compare-and-set: two instances pushing
// the same channel at once can't both claim the same version.
public sealed class SharedStateChannels(IRelayTable table) : IStateChannels {
	private const string Meta = "s";
	private const string Data = "d";

	public async Task<(StatePut? Put, string? Error)> PutAsync(string name, string json, DateTimeOffset now) {
		if (StateRules.Check(name, json) is { } problem) {
			return (null, problem);
		}

		var hash = StateRules.Hash(json);

		for (var attempt = 0; attempt < 4; attempt++) {
			var metas = await table.QueryAsync(Meta, consistent: true).ConfigureAwait(false);
			var mine = metas.FirstOrDefault(row => row.Sk == name);

			if (mine is null && metas.Count >= StateRules.MaxChannels) {
				return (null, "too many channels");
			}

			if (metas.Where(row => row.Sk != name).Sum(row => row.D("len")) + json.Length > StateRules.MaxTotalBytes) {
				return (null, "too much state");
			}

			if (mine is not null && mine.S("h") == hash) {
				return (new StatePut(mine.L("v"), false), null);
			}

			var version = (mine?.L("v") ?? 0) + 1;
			var at = (double)now.ToUnixTimeMilliseconds();

			await table.PutAsync(Data, name, new Dictionary<string, object> { ["v"] = (double)version, ["at"] = at, ["j"] = json }).ConfigureAwait(false);

			var moved = await table.UpdateAsync(Meta, name,
				new Dictionary<string, object> { ["v"] = (double)version, ["h"] = hash, ["at"] = at, ["len"] = (double)json.Length },
				mine is null ? Condition.Absent("v") : Condition.Is("v", mine.L("v"))).ConfigureAwait(false);

			if (moved is not null) {
				return (new StatePut(version, true), null);
			}

			// Another instance moved this channel first: look again (its content may even be ours).
		}

		return (null, "busy, try again");
	}

	public async Task<StateEntry?> GetAsync(string name, long since = 0) {
		// A phone asking "anything newer?" reads the small row first.
		if (since > 0) {
			var meta = await table.GetAsync(Meta, name).ConfigureAwait(false);

			if (meta is null) {
				return null;
			}

			if (meta.L("v") <= since) {
				return new StateEntry(name, meta.L("v"), FromMs(meta.D("at")), "");
			}
		}

		var row = await table.GetAsync(Data, name).ConfigureAwait(false);
		return row is null || row.L("v") <= 0 ? null : new StateEntry(name, row.L("v"), FromMs(row.D("at")), row.S("j"));
	}

	// The same long wait as the in-memory version, by looking once a second (only used where the host allows long requests).
	public async Task<StateEntry?> WaitAsync(string name, long since, TimeSpan wait, CancellationToken token) {
		var deadline = DateTimeOffset.UtcNow + wait;

		while (true) {
			var meta = await table.GetAsync(Meta, name, token: token).ConfigureAwait(false);

			if (meta is not null && meta.L("v") > since && await GetAsync(name).ConfigureAwait(false) is { } entry) {
				return entry;
			}

			var left = deadline - DateTimeOffset.UtcNow;

			if (left <= TimeSpan.Zero) {
				return null;
			}

			try {
				await Task.Delay(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) {
				return null;
			}
		}
	}

	public async Task<IReadOnlyDictionary<string, long>> VersionsAsync() =>
		(await table.QueryAsync(Meta, consistent: false).ConfigureAwait(false)).Where(row => row.L("v") > 0).ToDictionary(row => row.Sk, row => row.L("v"));

	private static DateTimeOffset FromMs(double ms) => DateTimeOffset.FromUnixTimeMilliseconds((long)ms);
}
