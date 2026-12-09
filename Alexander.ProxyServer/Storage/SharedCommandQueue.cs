namespace Alexander.ProxyServer;

// CommandQueue over a shared table: the phone queues on one instance, the PC takes it on another, answers on a third, and the
// phone reads the answer on a fourth - which is what AWS Lambda does when requests overlap.
//
//   c/<id>               the command, its state (pending, taken, done), and the answer
//   q/<queued ms>-<id>   the line the PC reads: only commands that are waiting or just taken, oldest first (small rows)
//   n/<key>#<nonce>      "this key already sent this nonce" -> the first command's id (a retry doesn't run twice)
//
// Each change of state is a conditional write (pending -> taken, taken -> done), so a command is handed over once even when
// two instances look at the same moment. A command that has passed its time reads as expired; the database drops the rows
// a few minutes later (a time-to-live on them), so nothing has to sweep.
public sealed class SharedCommandQueue(IRelayTable table, RelayOptions options) : ICommandQueue {
	private const string Commands = "c";
	private const string Line = "q";
	private const string Nonces = "n";

	private static readonly TimeSpan KeepAfterExpiry = TimeSpan.FromMinutes(5);

	public async Task<(Command? Command, bool Duplicate, string? Error)> EnqueueAsync(string by, string method, string path, string query, string body, string nonce, long ts, string sig, DateTimeOffset now) {
		var id = CommandLimits.NewId();
		var expires = now + TimeSpan.FromSeconds(options.CommandTtlSeconds);
		var gone = Ttl(expires);
		var nonceKey = by + "#" + nonce;

		// The same nonce from the same key returns the first command, whatever the queue looks like now.
		if (!await table.PutIfAbsentAsync(Nonces, nonceKey, new Dictionary<string, object> { ["id"] = id }, gone).ConfigureAwait(false)) {
			var first = await table.GetAsync(Nonces, nonceKey, consistent: true).ConfigureAwait(false);
			var existing = first is null ? null : await table.GetAsync(Commands, first.S("id"), consistent: true).ConfigureAwait(false);

			if (existing is not null) {
				return (ToCommand(existing), true, null);
			}

			// The note is there but its command isn't (the instance died in between): this is a new command.
			await table.PutAsync(Nonces, nonceKey, new Dictionary<string, object> { ["id"] = id }, gone).ConfigureAwait(false);
		}

		var waiting = (await table.QueryAsync(Line, consistent: true).ConfigureAwait(false))
			.Where(row => row.L("ex") > now.ToUnixTimeMilliseconds() && row.S("st") == CommandLimits.Pending).ToList();

		if (waiting.Count >= CommandLimits.MaxPending || waiting.Count(row => row.S("by") == by) >= CommandLimits.MaxPerKey) {
			await table.DeleteAsync(Nonces, nonceKey).ConfigureAwait(false);
			return (null, false, "too many commands are waiting for the PC");
		}

		var created = now.ToUnixTimeMilliseconds();
		var lineKey = $"{created:D13}-{id}";

		await table.PutAsync(Commands, id, new Dictionary<string, object> {
			["by"] = by, ["m"] = method, ["p"] = path, ["q"] = query, ["b"] = body, ["n"] = nonce, ["ts"] = (double)ts, ["sig"] = sig,
			["cr"] = (double)created, ["ex"] = (double)expires.ToUnixTimeMilliseconds(), ["st"] = CommandLimits.Pending, ["lk"] = lineKey
		}, gone).ConfigureAwait(false);

		await table.PutAsync(Line, lineKey, new Dictionary<string, object> { ["id"] = id, ["by"] = by, ["ex"] = (double)expires.ToUnixTimeMilliseconds(), ["st"] = CommandLimits.Pending }, gone).ConfigureAwait(false);
		return (new Command(id, by, method, path, query, body, nonce, ts, sig, now, expires), false, null);
	}

	public async Task<List<Command>> TakeAsync(int max, TimeSpan wait, CancellationToken token) {
		var deadline = DateTimeOffset.UtcNow + wait;

		while (true) {
			var now = DateTimeOffset.UtcNow;
			var taken = new List<Command>();

			foreach (var line in await table.QueryAsync(Line, consistent: true, token).ConfigureAwait(false)) {
				if (taken.Count >= max) {
					break;
				}

				if (line.S("st") != CommandLimits.Pending || line.L("ex") <= now.ToUnixTimeMilliseconds()) {
					continue;
				}

				// The claim: only one instance can move this command from pending to taken.
				var claimed = await table.UpdateAsync(Commands, line.S("id"),
					new Dictionary<string, object> { ["st"] = CommandLimits.Taken, ["tk"] = (double)now.ToUnixTimeMilliseconds() }, Condition.Is("st", CommandLimits.Pending)).ConfigureAwait(false);

				if (claimed is null) {
					continue;
				}

				// The line says "taken" (so the count is right); it can't be made again if it has gone (condition).
				await table.UpdateAsync(Line, line.Sk, new Dictionary<string, object> { ["st"] = CommandLimits.Taken }, Condition.Is("st", CommandLimits.Pending)).ConfigureAwait(false);

				if (claimed.L("ex") > now.ToUnixTimeMilliseconds()) {
					taken.Add(ToCommand(claimed));
				}
			}

			if (taken.Count > 0) {
				return taken;
			}

			var left = deadline - DateTimeOffset.UtcNow;

			if (left <= TimeSpan.Zero) {
				return [];
			}

			try {
				await Task.Delay(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) {
				return [];
			}
		}
	}

	public async Task<bool> CompleteAsync(string id, int httpStatus, string resultJson, DateTimeOffset now) {
		var row = await table.GetAsync(Commands, id, consistent: true).ConfigureAwait(false);

		// Like the in-memory queue: an answer for a command that expired, or was never handed over, is refused.
		if (row is null || row.S("st") != CommandLimits.Taken || row.L("ex") <= now.ToUnixTimeMilliseconds()) {
			return false;
		}

		var result = resultJson.Length <= CommandLimits.MaxResultChars ? resultJson : "{\"error\":\"the answer was too big for the relay\"}";

		var done = await table.UpdateAsync(Commands, id,
			new Dictionary<string, object> { ["st"] = CommandLimits.Done, ["hs"] = (double)httpStatus, ["rj"] = result }, Condition.Is("st", CommandLimits.Taken)).ConfigureAwait(false);

		if (done is null) {
			return false;
		}

		await table.DeleteAsync(Line, row.S("lk")).ConfigureAwait(false);
		return true;
	}

	public async Task<CommandStatus?> GetAsync(string id, string by, bool anyKey, TimeSpan wait, CancellationToken token) {
		var deadline = DateTimeOffset.UtcNow + wait;

		while (true) {
			var row = await table.GetAsync(Commands, id, consistent: true, token).ConfigureAwait(false);

			if (row is null || !anyKey && row.S("by") != by) {
				return null;
			}

			var status = Describe(row, DateTimeOffset.UtcNow);
			var left = deadline - DateTimeOffset.UtcNow;

			if (status.State is CommandLimits.Done or CommandLimits.Expired || left <= TimeSpan.Zero) {
				return status;
			}

			try {
				await Task.Delay(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) {
				return status;
			}
		}
	}

	public async Task<(int Pending, int Taken)> CountsAsync() {
		var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		var live = (await table.QueryAsync(Line, consistent: false).ConfigureAwait(false)).Where(row => row.L("ex") > now).ToList();
		return (live.Count(row => row.S("st") == CommandLimits.Pending), live.Count(row => row.S("st") == CommandLimits.Taken));
	}

	private static CommandStatus Describe(Row row, DateTimeOffset now) {
		var expires = DateTimeOffset.FromUnixTimeMilliseconds(row.L("ex"));
		var state = row.S("st");

		if (state is CommandLimits.Pending or CommandLimits.Taken && expires <= now) {
			state = CommandLimits.Expired;
		}

		return new CommandStatus(row.Sk, state, (int)row.L("hs"), state == CommandLimits.Done ? row.S("rj") : null, expires);
	}

	private static Command ToCommand(Row row) =>
		new(row.Sk, row.S("by"), row.S("m"), row.S("p"), row.S("q"), row.S("b"), row.S("n"), row.L("ts"), row.S("sig"),
			DateTimeOffset.FromUnixTimeMilliseconds(row.L("cr")), DateTimeOffset.FromUnixTimeMilliseconds(row.L("ex")));

	private static long Ttl(DateTimeOffset expires) => (expires + KeepAfterExpiry).ToUnixTimeSeconds();
}
