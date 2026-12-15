namespace Alexander.ProxyServer;

// The PC's state as the phone sees it: a few named channels ("projects", "runs", "usage") each holding the latest JSON the PC
// pushed. Only the latest is kept, and only in memory - the PC is the source of truth and pushes again after any restart.
// A channel's version goes up only when its content changes, so a phone that waits for news isn't woken by a repeat.
// This is the one-process version; SharedStateChannels is the same thing over a shared table (see Storage\).
public sealed class StateChannels : IStateChannels {
	private readonly object gate = new();
	private readonly Dictionary<string, Channel> channels = new(StringComparer.Ordinal);
	private TaskCompletionSource anyPut = new(TaskCreationOptions.RunContinuationsAsynchronously);

	public Task<(StatePut? Put, string? Error)> PutAsync(string name, string json, DateTimeOffset now) => Task.FromResult(Put(name, json, now));

	// Stores the channel. Returns whether the content differed (false = a repeat, the version stays), or the error text.
	private (StatePut? Put, string? Error) Put(string name, string json, DateTimeOffset now) {
		if (StateRules.Check(name, json) is { } problem) {
			return (null, problem);
		}

		var hash = StateRules.Hash(json);

		lock (gate) {
			if (!channels.TryGetValue(name, out var channel)) {
				if (channels.Count >= StateRules.MaxChannels) {
					return (null, "too many channels");
				}

				channel = channels[name] = new Channel();
			}

			var others = channels.Where(pair => pair.Key != name).Sum(pair => (long)pair.Value.Json.Length);

			if (others + json.Length > StateRules.MaxTotalBytes) {
				return (null, "too much state");
			}

			if (channel.Hash == hash) {
				channel.At = now;
				return (new StatePut(channel.Version, false), null);
			}

			channel.Hash = hash;
			channel.Json = json;
			channel.At = now;
			channel.Version++;

			var woken = channel.Changed;
			channel.Changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			woken.TrySetResult();

			var wokenAny = anyPut;
			anyPut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			wokenAny.TrySetResult();
			return (new StatePut(channel.Version, true), null);
		}
	}

	public Task<StateEntry?> GetAsync(string name, long since = 0) {
		lock (gate) {
			return Task.FromResult(channels.TryGetValue(name, out var channel) && channel.Version > 0 ? new StateEntry(name, channel.Version, channel.At, channel.Json) : null);
		}
	}

	// The entry once its version is above `since`; null if `wait` passes first (or there is nothing yet and no wait).
	// Waiting never makes a channel: a name that isn't there yet waits for any push.
	public async Task<StateEntry?> WaitAsync(string name, long since, TimeSpan wait, CancellationToken token) {
		var deadline = DateTimeOffset.UtcNow + wait;

		while (true) {
			Task changed;

			lock (gate) {
				if (channels.TryGetValue(name, out var found) && found.Version > 0) {
					if (found.Version > since) {
						return new StateEntry(name, found.Version, found.At, found.Json);
					}

					changed = found.Changed.Task;
				}
				else {
					changed = anyPut.Task;
				}
			}

			var left = deadline - DateTimeOffset.UtcNow;

			if (left <= TimeSpan.Zero) {
				return null;
			}

			try {
				await Task.WhenAny(changed, Task.Delay(left, token)).ConfigureAwait(false);
			}
			catch (OperationCanceledException) {
				return null;
			}

			if (token.IsCancellationRequested) {
				return null;
			}
		}
	}

	// name -> version, for /v1/status.
	public Task<IReadOnlyDictionary<string, long>> VersionsAsync() {
		lock (gate) {
			return Task.FromResult<IReadOnlyDictionary<string, long>>(channels.Where(pair => pair.Value.Version > 0).ToDictionary(pair => pair.Key, pair => pair.Value.Version));
		}
	}

	private sealed class Channel {
		public long Version;
		public DateTimeOffset At;
		public string Json = "";
		public string Hash = "";
		public TaskCompletionSource Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}
}
