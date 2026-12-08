using System.Security.Cryptography;

namespace Alexander.ProxyServer;

// What the phone asks the PC to do. The relay only carries it: it can't read the command's signature (it doesn't have the
// secret) and it doesn't try - the PC checks the signature, the time and the nonce, and what the command may touch, before
// it does anything. The relay's job is to hold it until the PC comes by (the PC calls out; nothing calls in), to hand it over
// once, and to hold the answer until the phone asks for it.
//
// Rules: a command is handed to the PC at most once (a PC that dies mid-command leaves it "taken": the phone sees it expire
// rather than running a worker twice); it expires CommandTtlSeconds after it was queued; the same nonce from the same key
// returns the first command (a retry over a bad network doesn't run twice); at most MaxPending waiting, MaxPerKey per key.
public sealed class CommandQueue(RelayOptions options) {
	public const int MaxPending = 60;
	public const int MaxPerKey = 20;
	public const int MaxBodyChars = 64_000;
	public const int MaxResultChars = 250_000;

	public const string Pending = "pending";
	public const string Taken = "taken";
	public const string Done = "done";
	public const string Expired = "expired";

	private readonly object gate = new();
	private readonly Dictionary<string, Item> items = new(StringComparer.Ordinal);
	private readonly List<string> order = [];
	private TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

	public sealed record Command(string Id, string By, string Method, string Path, string Query, string Body, string Nonce, long Ts, string Sig, DateTimeOffset Created, DateTimeOffset Expires);

	public sealed record Status(string Id, string State, int HttpStatus, string? ResultJson, DateTimeOffset Expires);

	private sealed class Item {
		public required Command Command;
		public string State = Pending;
		public int HttpStatus;
		public string? ResultJson;
		public TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	// Queues a command. Error text when it can't (the queue is full).
	public (Command? Command, bool Duplicate, string? Error) Enqueue(string by, string method, string path, string query, string body, string nonce, long ts, string sig, DateTimeOffset now) {
		lock (gate) {
			Sweep(now);

			var same = items.Values.FirstOrDefault(item => item.Command.By == by && item.Command.Nonce == nonce);

			if (same is not null) {
				return (same.Command, true, null);
			}

			var waiting = items.Values.Where(item => item.State == Pending).ToList();

			if (waiting.Count >= MaxPending || waiting.Count(item => item.Command.By == by) >= MaxPerKey) {
				return (null, false, "too many commands are waiting for the PC");
			}

			var command = new Command(NewId(), by, method, path, query, body, nonce, ts, sig, now, now + TimeSpan.FromSeconds(options.CommandTtlSeconds));
			items[command.Id] = new Item { Command = command };
			order.Add(command.Id);

			var woken = arrived;
			arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			woken.TrySetResult();
			return (command, false, null);
		}
	}

	// Up to `max` waiting commands, handed over now (and marked taken); waits up to `wait` for the first one.
	public async Task<List<Command>> TakeAsync(int max, TimeSpan wait, CancellationToken token) {
		var deadline = DateTimeOffset.UtcNow + wait;

		while (true) {
			Task signal;

			lock (gate) {
				Sweep(DateTimeOffset.UtcNow);
				var taken = new List<Command>();

				foreach (var id in order) {
					if (taken.Count >= max) {
						break;
					}

					if (items[id].State == Pending) {
						items[id].State = Taken;
						taken.Add(items[id].Command);
					}
				}

				if (taken.Count > 0) {
					return taken;
				}

				signal = arrived.Task;
			}

			var left = deadline - DateTimeOffset.UtcNow;

			if (left <= TimeSpan.Zero) {
				return [];
			}

			try {
				await Task.WhenAny(signal, Task.Delay(left, token)).ConfigureAwait(false);
			}
			catch (OperationCanceledException) {
				return [];
			}

			if (token.IsCancellationRequested) {
				return [];
			}
		}
	}

	// The PC's answer. False if there is no such command (expired, or never handed over).
	public bool Complete(string id, int httpStatus, string resultJson, DateTimeOffset now) {
		lock (gate) {
			Sweep(now);

			if (!items.TryGetValue(id, out var item) || item.State != Taken) {
				return false;
			}

			item.State = Done;
			item.HttpStatus = httpStatus;
			item.ResultJson = resultJson.Length <= MaxResultChars ? resultJson : "{\"error\":\"the answer was too big for the relay\"}";
			item.Finished.TrySetResult();
			return true;
		}
	}

	// Where a command stands; waits up to `wait` for it to finish. null = unknown (never queued, or long gone).
	public async Task<Status?> GetAsync(string id, string by, bool anyKey, TimeSpan wait, CancellationToken token) {
		Task finished;

		lock (gate) {
			Sweep(DateTimeOffset.UtcNow);

			if (!items.TryGetValue(id, out var item) || !anyKey && item.Command.By != by) {
				return null;
			}

			if (item.State is Done or Expired || wait <= TimeSpan.Zero) {
				return Describe(item);
			}

			finished = item.Finished.Task;
		}

		try {
			await Task.WhenAny(finished, Task.Delay(wait, token)).ConfigureAwait(false);
		}
		catch (OperationCanceledException) {
			// Answer with where it stands.
		}

		lock (gate) {
			Sweep(DateTimeOffset.UtcNow);
			return items.TryGetValue(id, out var item) ? Describe(item) : null;
		}
	}

	public (int Pending, int Taken) Counts() {
		lock (gate) {
			return (items.Values.Count(item => item.State == Pending), items.Values.Count(item => item.State == Taken));
		}
	}

	private static Status Describe(Item item) => new(item.Command.Id, item.State, item.HttpStatus, item.ResultJson, item.Command.Expires);

	// Called with the lock held. Waiting and taken commands past their time become expired; anything else is dropped a while after.
	private void Sweep(DateTimeOffset now) {
		var gone = new List<string>();

		foreach (var id in order) {
			var item = items[id];

			if (item.State is Pending or Taken && item.Command.Expires <= now) {
				item.State = Expired;
				item.Finished.TrySetResult();
			}

			if (item.State is Done or Expired && item.Command.Expires + TimeSpan.FromMinutes(5) <= now) {
				gone.Add(id);
			}
		}

		foreach (var id in gone) {
			items.Remove(id);
			order.Remove(id);
		}
	}

	private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
}
