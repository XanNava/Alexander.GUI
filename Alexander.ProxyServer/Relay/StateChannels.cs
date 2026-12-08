using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.ProxyServer;

// The PC's state as the phone sees it: a few named channels ("projects", "runs", "usage") each holding the latest JSON the PC
// pushed. Only the latest is kept, and only in memory - the PC is the source of truth and pushes again after any restart.
// A channel's version goes up only when its content changes, so a phone that waits for news isn't woken by a repeat.
public sealed partial class StateChannels {
	public const int MaxChannels = 24;
	public const int MaxBytes = 200_000;
	public const int MaxTotalBytes = 1_500_000;

	private readonly object gate = new();
	private readonly Dictionary<string, Channel> channels = new(StringComparer.Ordinal);
	private TaskCompletionSource anyPut = new(TaskCreationOptions.RunContinuationsAsynchronously);

	[GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,39}$", RegexOptions.CultureInvariant)]
	private static partial Regex NameShape();

	public static bool ValidName(string name) => NameShape().IsMatch(name);

	public sealed record Entry(string Name, long Version, DateTimeOffset At, string Json);

	// Stores the channel. Returns its entry, and whether the content differed (false = a repeat, the version stays).
	// Error text when it can't be stored (too many channels, too big, not JSON).
	public (Entry? Entry, bool Changed, string? Error) Put(string name, string json, DateTimeOffset now) {
		if (!ValidName(name)) {
			return (null, false, "bad channel name");
		}

		if (Encoding.UTF8.GetByteCount(json) > MaxBytes) {
			return (null, false, "too big");
		}

		try {
			using var document = JsonDocument.Parse(json);

			if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) {
				return (null, false, "state must be a JSON object or array");
			}
		}
		catch (JsonException) {
			return (null, false, "not JSON");
		}

		var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

		lock (gate) {
			if (!channels.TryGetValue(name, out var channel)) {
				if (channels.Count >= MaxChannels) {
					return (null, false, "too many channels");
				}

				channel = channels[name] = new Channel();
			}

			var others = channels.Where(pair => pair.Key != name).Sum(pair => (long)pair.Value.Json.Length);

			if (others + json.Length > MaxTotalBytes) {
				return (null, false, "too much state");
			}

			if (channel.Hash == hash) {
				channel.At = now;
				return (new Entry(name, channel.Version, channel.At, channel.Json), false, null);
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
			return (new Entry(name, channel.Version, channel.At, channel.Json), true, null);
		}
	}

	public Entry? Get(string name) {
		lock (gate) {
			return channels.TryGetValue(name, out var channel) && channel.Version > 0 ? new Entry(name, channel.Version, channel.At, channel.Json) : null;
		}
	}

	// The entry once its version is above `since`; null if `wait` passes first (or there is nothing yet and no wait).
	// Waiting never makes a channel: a name that isn't there yet waits for any push.
	public async Task<Entry?> WaitAsync(string name, long since, TimeSpan wait, CancellationToken token) {
		var deadline = DateTimeOffset.UtcNow + wait;

		while (true) {
			Task changed;

			lock (gate) {
				if (channels.TryGetValue(name, out var found) && found.Version > 0) {
					if (found.Version > since) {
						return new Entry(name, found.Version, found.At, found.Json);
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
	public Dictionary<string, long> Versions() {
		lock (gate) {
			return channels.Where(pair => pair.Value.Version > 0).ToDictionary(pair => pair.Key, pair => pair.Value.Version);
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
