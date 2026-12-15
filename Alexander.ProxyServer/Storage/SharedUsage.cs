namespace Alexander.ProxyServer;

// Keeps the UsageMeter's counts in step with the shared store: every few seconds this instance adds what it counted since its
// last visit to the store's total for the period (an atomic add - two instances can't overwrite each other) and takes the total
// back, so the limit check and /v1/status speak for the whole relay. The total of a period is one row (u/<period>); a new
// period is a new row, and the old one is left to be read, not dropped.
// A visit that fails changes nothing (the counts stay here and go with the next visit); a visit is never made more often than
// `every`, so an idle relay costs one write per visit, not one per request.
public sealed class SharedUsage(IRelayTable table, UsageMeter meter, Action<string>? log = null) {
	private static readonly string[] Names = ["rq", "bi", "bo", "cpu", "aw"];

	private readonly SemaphoreSlim gate = new(1, 1);
	private long lastTicks;
	private bool failing;

	public async Task SyncAsync(DateTimeOffset now, TimeSpan every) {
		if (now.UtcTicks - Volatile.Read(ref lastTicks) < every.Ticks) {
			return;
		}

		if (!await gate.WaitAsync(0).ConfigureAwait(false)) {
			return;
		}

		try {
			var (period, delta) = meter.TakeDelta();
			Row row;

			// Nothing new to give: just read the total (cheaper than a write).
			if (delta.All(value => value <= 0) && await table.GetAsync("u", period, consistent: true).ConfigureAwait(false) is { } found) {
				row = found;
			}
			else {
				var add = new Dictionary<string, double>();

				for (var i = 0; i < Names.Length; i++) {
					add[Names[i]] = delta[i];
				}

				row = await table.AddAsync("u", period, add).ConfigureAwait(false);
			}

			meter.Reconcile(period, delta, Names.Select(name => row.D(name)).ToArray());

			if (failing) {
				failing = false;
				log?.Invoke("usage: the shared store is back");
			}
		}
		catch (Exception exception) {
			if (!failing) {
				failing = true;
				log?.Invoke("usage: the shared store can't be reached (" + exception.GetType().Name + "); counting here until it is");
			}
		}
		finally {
			Volatile.Write(ref lastTicks, now.UtcTicks);
			gate.Release();
		}
	}
}
