using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels.Relay;

// The PC's side of the relay (Alexander.ProxyServer). It only ever calls OUT - nothing on this PC listens for the relay.
//
//   state up       the phone app's own lists (projects, runs, usage - what PhoneApi answers) are read here and pushed to the relay
//                  when they change: often while a phone is looking, rarely while not, so a relay that sleeps can sleep;
//   commands down  the agent asks the relay for commands the phone queued, proves each one (RelayCommandGuard: signature, time,
//                  nonce, route), hands it to PhoneApi - the same router the Tailscale gateway uses, with the same safety rules -
//                  and posts the answer back;
//   failover       it works through ONE target at a time (the first of the configured ones that is healthy and not near its
//                  limit). When the relay reports it is near a limit (X-Alexander-Limit: near), over it (429), or can't be
//                  reached, the agent moves to the next, pushes the state there, and leaves a note on the old one saying where it
//                  went. Phones follow: they keep the whole list and look for the target whose PC is online.
//
// Off until targets.json says "enabled": true (the Relay panel's switch) and has at least one enabled target. Lives in the panels
// assembly and starts with PhoneApi.Attach, so it restarts on every panels reload - it just connects again.
internal sealed partial class RelayAgent : IDisposable {
	public delegate Task<(int Status, string Json)> Handle(string method, string path, string query, string body, string who, bool stepUp, CancellationToken token);

	// The lists pushed to the relay: channel, the PhoneApi route that answers it, and how often to look (seconds) while a phone is looking / not.
	private static readonly (string Channel, string Path, int FastS, int IdleS)[] Channels = [
		("projects", "/v1/projects", 5, 240),
		("runs", "/v1/runs", 2, 90),
		("usage", "/v1/usage", 60, 900),

		// The home-screen widget's few numbers (PhoneApi route /v1/widget). The widget polls with a read-only key and doesn't count as a phone
		// looking, so this is only as often as it needs to be.
		("widget", "/v1/widget", 30, 240)
	];

	private static readonly TimeSpan StandbyProbe = TimeSpan.FromMinutes(15);
	private static readonly TimeSpan ActiveProbe = TimeSpan.FromMinutes(5);

	private readonly RelayStore store;
	private readonly Handle handle;
	private readonly Func<byte[], byte[]> protect;
	private readonly Func<byte[], byte[]?> unprotect;
	private readonly RelayWire wire = new();
	private readonly CancellationTokenSource stop = new();
	private readonly object gate = new();
	private readonly Queue<string> log = new();
	private readonly Dictionary<string, RelaySeen> seen;

	private List<RelayTarget> targets = [];
	private RelayConfigFile config = new();
	private DateTimeOffset configStamp = DateTimeOffset.MinValue;
	private RelayCommandGuard? guard;
	private Connection? connection;

	// The target we last worked through, kept after its connection is gone: when a relay answers "over" or goes down the loops give
	// up first, and the note for the phones ("the PC went to ...") is still left on the target we came from.
	private RelayTarget? lastWorked;
	private string? pinned;
	private string? problem;
	private int done, refused;
	private DateTimeOffset? lastPush, lastCommand;
	private DateTimeOffset lastStatusWrite = DateTimeOffset.MinValue;
	private Task? loop;

	public RelayAgent(string folder, Handle handle, Func<byte[], byte[]> protect, Func<byte[], byte[]?> unprotect) {
		store = new RelayStore(folder);
		this.handle = handle;
		this.protect = protect;
		this.unprotect = unprotect;
		friends = new FriendStore(store.Folder, protect, unprotect);
		broadcastStamp = friends.Stamp;
		seen = store.LoadSeen();
		Current = this;
	}

	public static RelayAgent? Current { get; private set; }

	public RelayStore Store => store;

	public void Start() {
		loop ??= Task.Run(() => SuperviseAsync(stop.Token));
	}

	public void Dispose() {
		if (ReferenceEquals(Current, this)) {
			Current = null;
		}

		stop.Cancel();

		// Called on the UI thread, under PhoneApi's lock, while the panels reload: never wait here. The loop ends by itself within a
		// moment (everything it awaits takes the token) and the wire goes with it.
		if (loop is { } running) {
			_ = running.ContinueWith(_ => {
				wire.Dispose();
				stop.Dispose();
			}, TaskScheduler.Default);
		}
		else {
			wire.Dispose();
			stop.Dispose();
		}
	}

	// --- what the panel and the scripts see ---------------------------------------------------------------------------

	public RelayStatus Status() {
		var now = DateTimeOffset.UtcNow;
		var current = connection?.Target;
		RelayTarget[] list;
		RelayConfigFile cfg;

		lock (gate) {
			list = [.. targets];
			cfg = config;
		}

		return new RelayStatus(
			cfg.Enabled,
			current is not null,
			current?.Name,
			pinned is not null,
			guard is not null,
			[.. list.Select(target => Describe(target, now, ReferenceEquals(target, current)))],
			done,
			refused,
			lastPush is { } push ? Iso(push) : null,
			lastCommand is { } command ? Iso(command) : null,
			problem);
	}

	public IReadOnlyList<string> LogLines() {
		lock (gate) {
			return [.. log];
		}
	}

	public void SetEnabled(bool on) {
		lock (gate) {
			var cfg = store.Load();
			cfg.Enabled = on;
			store.Save(cfg);
			configStamp = DateTimeOffset.MinValue;
		}

		Log(on ? "relay turned on" : "relay turned off");
	}

	// Stay on one target (null = go back to choosing by itself).
	public void Pin(string? name) {
		pinned = name;
		Log(name is null ? "choosing the target by itself again" : $"pinned to {name}");
	}

	public void SetTargetEnabled(string name, bool on) {
		lock (gate) {
			var cfg = store.Load();

			if (cfg.Targets.FirstOrDefault(target => target.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } found) {
				found.Enabled = on;
				store.Save(cfg);
				configStamp = DateTimeOffset.MinValue;
			}
		}
	}

	public bool RemoveTarget(string name) {
		lock (gate) {
			var cfg = store.Load();

			if (cfg.Targets.RemoveAll(target => target.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) == 0) {
				return false;
			}

			store.Save(cfg);
			configStamp = DateTimeOffset.MinValue;
		}

		Log($"{name} removed");
		return true;
	}

	// Phone keys that must stop working: the ids go to every target each time the agent connects (and now, to the active one).
	public void Revoke(string keyId) {
		lock (gate) {
			var cfg = store.Load();

			if (!cfg.Revoked.Contains(keyId)) {
				cfg.Revoked.Add(keyId);
				store.Save(cfg);
				configStamp = DateTimeOffset.MinValue;
			}
		}

		Log($"phone key {keyId} revoked");
	}

	// Looks at every enabled target now (for the panel's "Check now").
	public async Task ProbeAllAsync(CancellationToken token) {
		foreach (var target in Snapshot().Where(target => target.Config.Enabled)) {
			await ProbeAsync(target, token).ConfigureAwait(false);
		}
	}

	// The request log of one target (the admin key; the relay keeps the last 2000 lines): "time route status ms key ip note", one per line.
	public async Task<string> ServerLogAsync(string name, CancellationToken token) {
		var target = Snapshot().FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

		if (target is null || target.AdminKey.Length == 0) {
			return "no admin key for that target";
		}

		var result = await wire.SendAsync(target.Url, HttpMethod.Get, "/v1/logs?n=200", target.AdminKey, null, TimeSpan.FromSeconds(20), token).ConfigureAwait(false);

		if (!result.Ok || result.Json?["entries"] is not JsonArray entries) {
			return $"the server's log couldn't be read ({(result.Status == 0 ? result.Error : "HTTP " + result.Status)})";
		}

		var lines = entries.OfType<JsonObject>().Select(entry =>
			$"{entry["at"]?.GetValue<string>()?[11..19]}  {entry["method"]?.GetValue<string>(),-5} {entry["route"]?.GetValue<string>(),-22} {entry["status"]?.GetValue<int>(),3}  {entry["ms"]?.GetValue<int>(),4} ms  key {entry["key"]?.GetValue<string>()}  {entry["ip"]?.GetValue<string>()}  {entry["note"]?.GetValue<string>()}");
		return string.Join(Environment.NewLine, lines);
	}

	// What the phone is given to pair: every enabled target's address and phone key, and the signing secret. Shown to the user on
	// the PC only - it holds keys. null with the reason when it can't be made.
	public string? PairingText(out string why) {
		why = "";
		var secret = SignSecret();

		if (secret is null) {
			why = "this PC has no signing secret yet";
			return null;
		}

		var list = new JsonArray();

		foreach (var target in Snapshot().Where(item => item.Config.Enabled && item.Config.PhoneKey.Length > 0)) {
			if (Read(target.Config.PhoneKey) is { Length: > 0 } key) {
				list.Add(new JsonObject { ["name"] = target.Name, ["url"] = target.PublicUrl, ["key"] = key });
			}
		}

		if (list.Count == 0) {
			why = "no target has a phone key this PC can read";
			return null;
		}

		var bundle = new JsonObject { ["v"] = 1, ["targets"] = list, ["sign"] = secret };
		return "alxp1." + RelayCommandGuard.Base64Url(Encoding.UTF8.GetBytes(bundle.ToJsonString()));
	}

	// What the home-screen widget (Alexander.UI.Mobile\widget) is given: every enabled target's address and its READ-ONLY widget key. Never the phone key and
	// never the signing secret, so a widget (or a leaked code) can look at the state but can't send anything to the PC. null with the reason when it can't be made.
	public string? WidgetPairingText(out string why) {
		why = "";
		var list = new JsonArray();

		foreach (var target in Snapshot().Where(item => item.Config.Enabled)) {
			if (target.Config.WidgetKey.Length > 0 && Read(target.Config.WidgetKey) is { Length: > 0 } key) {
				list.Add(new JsonObject { ["name"] = target.Name, ["url"] = target.PublicUrl, ["key"] = key });
			}
		}

		if (list.Count == 0) {
			why = "no server has a widget key yet (deploy it again with Deploy-Aws.ps1 -Update: that makes one)";
			return null;
		}

		return "alxw1." + RelayCommandGuard.Base64Url(Encoding.UTF8.GetBytes(new JsonObject { ["v"] = 1, ["targets"] = list }.ToJsonString()));
	}

	// A new signing secret: every phone paired so far stops working until it is paired again.
	public void NewSignSecret() {
		Directory.CreateDirectory(store.Folder);
		var secret = RelayCommandGuard.Base64Url(RandomNumberGenerator.GetBytes(32));
		File.WriteAllText(store.SignPath, Convert.ToBase64String(protect(Encoding.UTF8.GetBytes(secret))));
		guard = new RelayCommandGuard(RelayCommandGuard.FromBase64Url(secret)!);
		Log("a new signing secret was made: phones must be paired again");
	}

	// --- the loop ---------------------------------------------------------------------------------------------------------

	private async Task SuperviseAsync(CancellationToken token) {
		try {
			while (!token.IsCancellationRequested) {
				try {
					Reload();

					if (!config.Enabled || Snapshot().All(target => !target.Config.Enabled)) {
						if (connection is not null) {
							await StopConnectionAsync().ConfigureAwait(false);
							Log("relay is off");
						}

						lastWorked = null;
						WriteStatusFile();
						await Task.Delay(2000, token).ConfigureAwait(false);
						continue;
					}

					// A loop gave up (the relay failed or refused): stop its twin too, and choose again.
					if (connection is { Failed: true }) {
						await StopConnectionAsync().ConfigureAwait(false);
					}

					// A key revoked while the agent runs goes to the relay now, not at the next connection.
					if (connection is { } live && !config.Revoked.Take(100).SequenceEqual(live.RevokedSent)) {
						var now100 = config.Revoked.Take(100).ToList();

						if (await SendRevokedAsync(live.Target, now100, token).ConfigureAwait(false)) {
							live.RevokedSent = now100;
						}
					}

					// A friend made, taken away or changed goes to every server that is on, not only this one.
					if (friends.Stamp != broadcastStamp) {
						broadcastStamp = friends.Stamp;
						await BroadcastFriendsAsync(token).ConfigureAwait(false);
					}

					await ProbeDueAsync(token).ConfigureAwait(false);
					var choice = Choose(DateTimeOffset.UtcNow);

					if (!ReferenceEquals(choice, connection?.Target)) {
						var previous = connection?.Target ?? lastWorked;
						await StopConnectionAsync().ConfigureAwait(false);

						if (choice is not null) {
							connection = await ConnectAsync(choice, previous, token).ConfigureAwait(false);

							if (connection is not null) {
								lastWorked = choice;
							}
						}
					}

					problem = connection is null && Choose(DateTimeOffset.UtcNow) is null ? "no target is usable right now (see each one's state)" : null;
					WriteStatusFile();
					await Task.Delay(1000, token).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested) {
					break;
				}
				catch (Exception exception) {
					Log("agent error: " + exception.GetType().Name);
					await Task.Delay(5000, token).ConfigureAwait(false);
				}
			}
		}
		catch (OperationCanceledException) {
			// Stopped.
		}
		finally {
			await StopConnectionAsync().ConfigureAwait(false);
		}
	}

	private RelayTarget[] Snapshot() {
		lock (gate) {
			return [.. targets];
		}
	}

	// targets.json (and the inbox) when they changed; keys are opened here.
	private void Reload() {
		var inbox = Directory.Exists(store.InboxPath) && Directory.EnumerateFiles(store.InboxPath, "*.json").Any();
		var stamp = File.Exists(store.ConfigPath) ? File.GetLastWriteTimeUtc(store.ConfigPath) : DateTimeOffset.MinValue;

		if (!inbox && stamp == configStamp && configStamp != DateTimeOffset.MinValue) {
			return;
		}

		foreach (var line in store.ImportInbox()) {
			Log("inbox: " + line);
		}

		var loaded = store.Load();
		var secretText = SignSecret();

		lock (gate) {
			config = loaded;
			configStamp = File.Exists(store.ConfigPath) ? File.GetLastWriteTimeUtc(store.ConfigPath) : DateTimeOffset.MinValue;
			var next = new List<RelayTarget>();

			foreach (var entry in loaded.Targets) {
				var target = targets.FirstOrDefault(item => item.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)) ?? new RelayTarget(entry);
				var changed = target.Config.AgentKey != entry.AgentKey || target.Config.Url != entry.Url || target.AgentKey.Length == 0;
				target.Config = entry;

				if (changed) {
					target.AgentKey = Read(entry.AgentKey) ?? "";
					target.AdminKey = Read(entry.AdminKey) ?? "";

					if (target.AgentKey.Length == 0) {
						target.Problem = "rejected";
						target.Error = "the agent key can't be read (it was made by another Windows user?)";
						target.RetryAt = DateTimeOffset.MaxValue;
					}
					else if (target.Problem == "rejected" && target.Error?.StartsWith("the agent key", StringComparison.Ordinal) == true) {
						target.Problem = "";
						target.Error = null;
					}
				}

				next.Add(target);
			}

			targets = next;
		}

		// The signing secret is made the first time it's needed, so a phone can be paired.
		if (secretText is null && targets.Count > 0) {
			NewSignSecret();
		}
		else if (secretText is not null && guard is null && RelayCommandGuard.FromBase64Url(secretText) is { } bytes) {
			guard = new RelayCommandGuard(bytes);
		}
	}

	private string? SignSecret() {
		try {
			return File.Exists(store.SignPath) ? Read(File.ReadAllText(store.SignPath).Trim()) : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return null;
		}
	}

	private string? Read(string protectedBase64) {
		try {
			return protectedBase64.Length == 0 || unprotect(Convert.FromBase64String(protectedBase64)) is not { } bytes ? null : Encoding.UTF8.GetString(bytes);
		}
		catch (FormatException) {
			return null;
		}
	}

	// --- choosing ----------------------------------------------------------------------------------------------------------

	// The first configured target that works and isn't near a limit; failing that the first that works.
	private RelayTarget? Choose(DateTimeOffset now) {
		var usable = Snapshot().Where(target => target.Usable(now) && target.Level != "over").ToList();

		if (usable.Count == 0) {
			return null;
		}

		if (pinned is { } name && usable.FirstOrDefault(target => target.Name == name) is { } pin) {
			return pin;
		}

		return usable.FirstOrDefault(target => target.Level != "near") ?? usable[0];
	}

	// Looks at the targets whose turn it is: ones never asked, ones whose waiting time is up, the active one now and then, standbys rarely.
	private async Task ProbeDueAsync(CancellationToken token) {
		var now = DateTimeOffset.UtcNow;

		foreach (var target in Snapshot().Where(item => item.Config.Enabled)) {
			var active = ReferenceEquals(target, connection?.Target);

			var due = target.LastStatusAt is null && target.Problem.Length == 0
				|| target.Problem.Length > 0 && now >= target.RetryAt && target.RetryAt != DateTimeOffset.MaxValue
				|| target.LastStatusAt is { } at && target.Problem.Length == 0 && now - at >= (active ? ActiveProbe : StandbyProbe);

			if (due) {
				await ProbeAsync(target, token).ConfigureAwait(false);
			}
		}
	}

	private async Task<bool> ProbeAsync(RelayTarget target, CancellationToken token) {
		if (target.AgentKey.Length == 0) {
			return false;
		}

		var result = await wire.SendAsync(target.Url, HttpMethod.Get, "/v1/status", target.AgentKey, null, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
		var now = DateTimeOffset.UtcNow;
		Classify(target, result, now);

		if (result.Ok && result.Json is null) {
			target.Problem = "down";
			target.Error = "the relay's answer wasn't JSON";
			target.RetryAt = now + TimeSpan.FromMinutes(1);
			return false;
		}

		if (!result.Ok || result.Json is not { } json) {
			return false;
		}

		target.LastStatusAt = now;
		target.AgentOnline = json["agent"]?["online"]?.GetValue<bool>();
		target.MaxWaitS = json["maxWaitS"]?.GetValue<int>() ?? 0;
		target.UptimeS = json["uptimeS"]?.GetValue<int>() ?? 0;
		target.PhonePresent = (json["pollHintMs"]?.GetValue<int>() ?? 1) == 0;
		target.Channels = ReadChannels(json["channels"]);

		if (json["limit"] is JsonObject limit) {
			target.ReadMeters(limit);
			target.Level = limit["level"]?.GetValue<string>() ?? target.Level;
			RememberUsage(target);
		}

		return true;
	}

	// One call's outcome, for the target it went to: what is wrong with it (if anything) and when to try again.
	private void Classify(RelayTarget target, WireResult result, DateTimeOffset now) {
		target.LatencyMs = result.Status == 0 ? null : result.Ms;

		if (result.Limit is { } level && result.Status != 0) {
			target.Level = level;
		}

		if (result.Ok) {
			target.Problem = "";
			target.Error = null;
			target.Fails = 0;
			target.LastOk = now;
			return;
		}

		string reason;
		string kind;
		TimeSpan wait;

		if (result.FromRelay && result.Status == 429 && result.Limit == "over") {
			kind = "over";
			reason = "over its limit";
			var reset = DateTimeOffset.TryParse(result.Reset, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at - now + TimeSpan.FromMinutes(1) : TimeSpan.FromHours(1);
			wait = reset < TimeSpan.FromHours(1) ? reset : TimeSpan.FromHours(1);
			target.Level = "over";
		}
		else if (result.FromRelay && result.Status is 401 or 403) {
			kind = "rejected";
			reason = "the relay refused this PC's key (revoked, expired, or the server was set up with other keys)";
			wait = TimeSpan.FromMinutes(15);
		}
		else if (result.FromRelay && result.Status == 429) {
			kind = "down";
			reason = "the relay is slowing this PC down (too many requests, or too many wrong keys)";
			wait = TimeSpan.FromMinutes(2);
		}
		else {
			// No answer, a gateway error, or a page that isn't the relay's (a host that has stopped the app for going over its quota).
			target.Fails++;
			kind = "down";
			reason = result.Status == 0 ? result.Error ?? "can't connect" : $"the host answered {result.Status}";
			var seconds = Math.Min(900, 15 * Math.Pow(2, Math.Min(target.Fails - 1, 6)));
			wait = TimeSpan.FromSeconds(!result.FromRelay && result.Status is 403 or 429 or 503 ? Math.Max(seconds, 600) : seconds);
		}

		if (target.Problem != kind || target.Error != reason) {
			Log($"{target.Name}: {reason}; trying again in {(wait.TotalMinutes >= 1 ? $"{wait.TotalMinutes:0} min" : $"{wait.TotalSeconds:0} s")}");
		}

		target.Problem = kind;
		target.Error = reason;
		target.RetryAt = now + wait;
	}

	// --- connecting ----------------------------------------------------------------------------------------------------

	private async Task<Connection?> ConnectAsync(RelayTarget target, RelayTarget? previous, CancellationToken token) {
		if (!await ProbeAsync(target, token).ConfigureAwait(false) || !target.Usable(DateTimeOffset.UtcNow) || target.Level == "over") {
			return null;
		}

		// The keys that must stop working, said first: a relay that was restarted forgot them.
		var revoked = config.Revoked.Take(100).ToList();

		if (!await SendRevokedAsync(target, revoked, token).ConfigureAwait(false)) {
			return null;
		}

		// A relay that restarted lost its counts; give back what we last read there (same period only, and never lowers a count).
		if (seen.TryGetValue(target.Name, out var before) && before.Period == target.Period && (target.UptimeS < before.UptimeS || target.Used("requests") < before.Requests)) {
			await PostAsync(target, "/v1/agent/seed", new JsonObject {
				["period"] = before.Period, ["requests"] = before.Requests, ["bytesIn"] = before.BytesIn, ["bytesOut"] = before.BytesOut,
				["cpuSeconds"] = before.CpuSeconds, ["awakeSeconds"] = before.AwakeSeconds
			}, token).ConfigureAwait(false);
			Log($"{target.Name}: it had restarted; its counts were given back");
		}

		// Nobody is sent away from the target we work through.
		await PutAsync(target, "/v1/agent/handoff", new JsonObject { ["to"] = new JsonArray() }, token).ConfigureAwait(false);

		var created = new Connection(target) { RevokedSent = revoked };
		created.Commands = Task.Run(() => CommandLoopAsync(created, created.Cts.Token));
		created.Snapshots = Task.Run(() => SnapshotLoopAsync(created, created.Cts.Token));

		if (previous is not null && previous.Problem != "rejected" && !ReferenceEquals(previous, target)) {
			var why = previous.Level is "near" or "over" ? "near its limit" : previous.Problem.Length > 0 ? "not reachable" : "moved";
			Log($"moved from {previous.Name} to {target.Name} ({why})");

			// The note for the phones still on the old target goes out beside the new work, not before it: a relay that is down
			// would otherwise hold things up for its whole timeout.
			_ = Task.Run(() => PutAsync(previous, "/v1/agent/handoff", new JsonObject { ["to"] = new JsonArray(target.PublicUrl), ["reason"] = why }, token), token);
		}
		else {
			Log($"working through {target.Name}");
		}

		return created;
	}

	private async Task StopConnectionAsync() {
		var old = connection;
		connection = null;

		if (old is null) {
			return;
		}

		old.Cts.Cancel();

		try {
			await Task.WhenAll(old.Commands, old.Snapshots).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is OperationCanceledException or TimeoutException) {
			// Going anyway.
		}

		old.Cts.Dispose();
	}

	private Task<bool> SendRevokedAsync(RelayTarget target, List<string> ids, CancellationToken token) {
		var array = new JsonArray();

		foreach (var id in ids) {
			array.Add(id);
		}

		return PutAsync(target, "/v1/agent/revoked", new JsonObject { ["ids"] = array }, token);
	}

	private async Task<bool> PutAsync(RelayTarget target, string path, JsonObject body, CancellationToken token) {
		var result = await wire.SendAsync(target.Url, HttpMethod.Put, path, target.AgentKey, body.ToJsonString(), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
		Classify(target, result, DateTimeOffset.UtcNow);
		return result.Ok;
	}

	private async Task<bool> PostAsync(RelayTarget target, string path, JsonObject body, CancellationToken token) {
		var result = await wire.SendAsync(target.Url, HttpMethod.Post, path, target.AgentKey, body.ToJsonString(), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
		Classify(target, result, DateTimeOffset.UtcNow);
		return result.Ok;
	}

	// --- commands down -------------------------------------------------------------------------------------------------

	private async Task CommandLoopAsync(Connection c, CancellationToken token) {
		var target = c.Target;
		var hintMs = 0;

		try {
			while (!token.IsCancellationRequested) {
				var waitS = hintMs == 0 ? Math.Min(25, target.MaxWaitS) : 0;
				var result = await wire.SendAsync(target.Url, HttpMethod.Get, $"/v1/agent/next?wait={waitS}&max=5", target.AgentKey, null, TimeSpan.FromSeconds(waitS + 15), token).ConfigureAwait(false);
				Classify(target, result, DateTimeOffset.UtcNow);

				if (!result.Ok || result.Json is not { } json) {
					c.Failed = true;
					return;
				}

				hintMs = json["pollHintMs"]?.GetValue<int>() ?? 120_000;
				target.PhonePresent = hintMs == 0;
				target.UptimeS = json["uptimeS"]?.GetValue<int>() ?? target.UptimeS;
				target.Channels = ReadChannels(json["channels"]);
				var any = false;

				if (json["commands"] is JsonArray array) {
					foreach (var item in array.OfType<JsonObject>()) {
						any = true;
						var command = ReadCommand(item);

						if (command is not null) {
							_ = Task.Run(() => RunCommandAsync(c, command, token), CancellationToken.None);
						}
					}
				}

				if (!any) {
					if (hintMs != 0) {
						await Task.Delay(Math.Min(hintMs, 600_000), token).ConfigureAwait(false);
					}
					else if (waitS == 0) {
						// A phone is looking, but this host can't hold a request open: ask again soon.
						await Task.Delay(2000, token).ConfigureAwait(false);
					}
				}
			}
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) {
			// Stopped.
		}
		catch (Exception exception) {
			Log($"{target.Name}: command loop ended ({exception.GetType().Name})");
			c.Failed = true;
		}
	}

	private static RelayCommand? ReadCommand(JsonObject item) {
		string Text(string name) => item[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

		var ts = item["ts"] is JsonValue stamp && stamp.TryGetValue<long>(out var number) ? number : 0;
		var command = new RelayCommand(Text("id"), Text("by"), Text("method"), Text("path"), Text("query"), Text("body"), Text("nonce"), ts, Text("sig"));
		return command.Id.Length is >= 8 and <= 32 && command.Nonce.Length > 0 ? command : null;
	}

	private async Task RunCommandAsync(Connection c, RelayCommand command, CancellationToken token) {
		int status;
		string json;
		var shape = $"{command.Method} {Template(command.Path)}";

		try {
			if (command.Path.StartsWith(FriendRoutePrefix, StringComparison.Ordinal)) {
				// A friend's, not the phone's: its own secret, its own two routes (RelayAgentFriends.cs).
				(status, json) = await RunFriendCommandAsync(command, token).ConfigureAwait(false);
			}
			else if (guard is null) {
				status = 503;
				json = Error("this PC has no signing secret yet");
			}
			else if (guard.Check(command, DateTimeOffset.UtcNow) is { } refusal) {
				status = refusal.Status;
				json = Error(refusal.Error);
				Interlocked.Increment(ref refused);
				Log($"refused {shape}: {refusal.Status} {refusal.Error}");
			}
			else {
				(status, json) = await handle(command.Method, command.Path, command.Query, command.Body, "relay:" + command.By, false, token).ConfigureAwait(false);
				Interlocked.Increment(ref done);
				lastCommand = DateTimeOffset.UtcNow;
				Log($"{shape} -> {status}");
			}
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) {
			return;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			status = 500;
			json = Error("that failed on the PC");
			Log($"{shape} failed ({exception.GetType().Name})");
		}

		var body = new JsonObject { ["status"] = status, ["result"] = ParseOrWrap(json) };

		for (var attempt = 0; attempt < 3 && !token.IsCancellationRequested; attempt++) {
			var result = await wire.SendAsync(c.Target.Url, HttpMethod.Post, "/v1/agent/result/" + command.Id, c.Target.AgentKey, body.ToJsonString(), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);

			if (result.Ok || result.Status == 404) {
				return;
			}

			await Task.Delay(1000 * (attempt + 1), token).ConfigureAwait(false);
		}
	}

	// --- state up ---------------------------------------------------------------------------------------------------------

	private async Task SnapshotLoopAsync(Connection c, CancellationToken token) {
		var target = c.Target;
		var pushed = new Dictionary<string, string>(StringComparer.Ordinal);
		var next = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

		try {
			while (!token.IsCancellationRequested) {
				var now = DateTimeOffset.UtcNow;
				await FriendsTickAsync(c, token).ConfigureAwait(false);

				foreach (var (channel, path, fastS, idleS) in PushedChannels(c).ToList()) {
					// The relay had it and no longer does (it started again): push it again at once.
					if (pushed.ContainsKey(channel) && !target.Channels.ContainsKey(channel)) {
						pushed.Remove(channel);
						next.Remove(channel);
					}

					if (next.TryGetValue(channel, out var at) && now < at) {
						continue;
					}

					next[channel] = now + TimeSpan.FromSeconds(target.PhonePresent ? fastS : idleS);
					var (status, json) = await handle("GET", path, "", "", "relay:snapshot", false, token).ConfigureAwait(false);

					if (status != 200) {
						continue;
					}

					var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

					if (pushed.TryGetValue(channel, out var last) && last == hash) {
						continue;
					}

					var result = await wire.SendAsync(target.Url, HttpMethod.Put, "/v1/state/" + channel, target.AgentKey, json, TimeSpan.FromSeconds(20), token).ConfigureAwait(false);

					// One friend's list that the relay won't take (too big, a bad name) is that list's problem: it must not make the server look broken
					// and send the PC away from it.
					var soft = channel.StartsWith("share-", StringComparison.Ordinal) && result.Status is 400 or 413;

					if (!soft) {
						Classify(target, result, DateTimeOffset.UtcNow);
					}

					if (!result.Ok) {
						if (soft) {
							Log($"{target.Name}: {channel} was refused ({result.Status})");
							continue;
						}

						c.Failed = true;
						return;
					}

					pushed[channel] = hash;
					lastPush = DateTimeOffset.UtcNow;

					// The relay now has it: remember that, so it isn't pushed again before the next poll says otherwise.
					target.Channels[channel] = result.Json?["version"]?.GetValue<long>() ?? 1;
				}

				await Task.Delay(target.PhonePresent ? 1500 : 5000, token).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) {
			// Stopped.
		}
		catch (Exception exception) {
			Log($"{target.Name}: state loop ended ({exception.GetType().Name})");
			c.Failed = true;
		}
	}

	// --- bookkeeping -------------------------------------------------------------------------------------------------------

	private void RememberUsage(RelayTarget target) {
		if (target.Period is not { Length: > 0 } period) {
			return;
		}

		seen[target.Name] = new RelaySeen {
			Period = period,
			Requests = target.Used("requests"),
			BytesOut = target.Used("bytesOut"),
			CpuSeconds = target.Used("cpuSeconds"),
			AwakeSeconds = target.Used("awakeSeconds"),
			UptimeS = target.UptimeS
		};

		store.SaveSeen(seen);
	}

	private static Dictionary<string, long> ReadChannels(JsonNode? node) {
		var map = new Dictionary<string, long>(StringComparer.Ordinal);

		if (node is JsonObject obj) {
			foreach (var (name, value) in obj) {
				if (value is JsonValue number && number.TryGetValue<long>(out var version)) {
					map[name] = version;
				}
			}
		}

		return map;
	}

	private static RelayTargetStatus Describe(RelayTarget target, DateTimeOffset now, bool active) {
		var state = !target.Config.Enabled ? "off"
			: active ? "active"
			: target.Problem.Length > 0 && now < target.RetryAt ? target.Problem
			: target.Level == "near" ? "near"
			: target.Level == "unknown" ? "unknown"
			: "standby";

		return new RelayTargetStatus(
			target.Name,
			target.Config.Kind,
			Uri.TryCreate(target.Url, UriKind.Absolute, out var uri) ? uri.Authority : target.Url,
			target.Config.Enabled,
			state,
			target.Level,
			target.Worst,
			target.ResetAt,
			[.. target.Meters],
			target.AgentOnline,
			target.LastOk is { } ok ? Iso(ok) : null,
			target.Error,
			target.LatencyMs,
			target.Problem.Length > 0 && target.RetryAt != DateTimeOffset.MaxValue ? Iso(target.RetryAt) : null);
	}

	private static string Iso(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

	private static string Error(string message) => new JsonObject { ["error"] = message }.ToJsonString();

	private static JsonNode? ParseOrWrap(string json) {
		try {
			return JsonNode.Parse(json);
		}
		catch (JsonException) {
			return new JsonObject { ["error"] = "the PC's answer wasn't JSON" };
		}
	}

	// /v1/workers/ab12cd.QUJD/answers -> /v1/workers/:id/answers (the log names routes, never what was typed into them).
	private static string Template(string path) => IdSegment().Replace(path, "/:id");

	[GeneratedRegex(@"(?<=/(?:projects|workers|runs)/)[^/]+", RegexOptions.CultureInvariant)]
	private static partial Regex IdSegment();

	// A line of the agent's own log: what it did, never a key, a path, a body or a prompt.
	private void Log(string text) {
		var line = $"{DateTime.Now:HH:mm:ss}  {text}";

		lock (gate) {
			log.Enqueue(line);

			while (log.Count > 300) {
				log.Dequeue();
			}
		}

		try {
			Directory.CreateDirectory(store.Folder);

			if (File.Exists(store.LogPath) && new FileInfo(store.LogPath).Length > 512_000) {
				File.Move(store.LogPath, store.LogPath + ".1", overwrite: true);
			}

			File.AppendAllText(store.LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// A log that can't be written is not worth stopping for.
		}
	}

	// status.json, for scripts (Tools\Relay.ps1 status): the same as the panel shows, no keys.
	private void WriteStatusFile() {
		var now = DateTimeOffset.UtcNow;

		if (now - lastStatusWrite < TimeSpan.FromSeconds(5)) {
			return;
		}

		lastStatusWrite = now;

		try {
			Directory.CreateDirectory(store.Folder);
			var temporary = store.StatusPath + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(Status(), new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
			File.Move(temporary, store.StatusPath, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Only a convenience.
		}
	}

	private sealed class Connection(RelayTarget target) {
		public RelayTarget Target { get; } = target;
		public CancellationTokenSource Cts { get; } = new();
		public Task Commands { get; set; } = Task.CompletedTask;
		public Task Snapshots { get; set; } = Task.CompletedTask;
		public volatile bool Failed;
		public List<string> RevokedSent { get; set; } = [];

		// Friends (RelayAgentFriends.cs): the version of the list this relay was last given, the relay's uptime when last looked (it going down means a
		// restart: it forgot the list), when to read the friends' names next, and whether this relay is too old to have them.
		public long FriendsSent { get; set; }
		public int LastUptimeS { get; set; }
		public DateTimeOffset NextProfiles { get; set; }
		public bool FriendsUnsupported { get; set; }
		public DateTimeOffset NextFriendsProbe { get; set; }
	}
}
