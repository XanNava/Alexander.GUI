namespace Alexander.ProxyServer;

// Counts events in a sliding window, per name (a key id, an address). In memory only: a relay that restarts starts from zero,
// which is fine - these limits are there to stop a runaway client and a guesser, not to bill anyone.
public sealed class Throttle {
	private const int MaxBuckets = 5000;

	private readonly object gate = new();
	private readonly Dictionary<string, Queue<DateTimeOffset>> buckets = new(StringComparer.Ordinal);

	// Records one event and says whether it is within `max` in `window`.
	public bool Allow(string bucket, int max, TimeSpan window, DateTimeOffset now) {
		lock (gate) {
			var queue = Take(bucket);
			Trim(queue, window, now);

			if (queue.Count >= max) {
				return false;
			}

			queue.Enqueue(now);
			return true;
		}
	}

	// How many events the bucket holds now (without recording one).
	public int Count(string bucket, TimeSpan window, DateTimeOffset now) {
		lock (gate) {
			if (!buckets.TryGetValue(bucket, out var queue)) {
				return 0;
			}

			Trim(queue, window, now);
			return queue.Count;
		}
	}

	// Records one event unconditionally.
	public void Hit(string bucket, TimeSpan window, DateTimeOffset now) {
		lock (gate) {
			var queue = Take(bucket);
			Trim(queue, window, now);
			queue.Enqueue(now);
		}
	}

	// Seconds until the oldest event leaves the window (at least 1).
	public int RetryAfter(string bucket, TimeSpan window, DateTimeOffset now) {
		lock (gate) {
			if (!buckets.TryGetValue(bucket, out var queue) || queue.Count == 0) {
				return 1;
			}

			return Math.Max(1, (int)Math.Ceiling((queue.Peek() + window - now).TotalSeconds));
		}
	}

	private Queue<DateTimeOffset> Take(string bucket) {
		if (!buckets.TryGetValue(bucket, out var queue)) {
			if (buckets.Count >= MaxBuckets) {
				// A flood of made-up names: forget the lot rather than grow without end.
				buckets.Clear();
			}

			queue = buckets[bucket] = new Queue<DateTimeOffset>();
		}

		return queue;
	}

	private static void Trim(Queue<DateTimeOffset> queue, TimeSpan window, DateTimeOffset now) {
		while (queue.Count > 0 && queue.Peek() + window <= now) {
			queue.Dequeue();
		}
	}
}
