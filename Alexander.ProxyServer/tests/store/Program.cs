using System.Security.Cryptography;
using System.Diagnostics;

using Alexander.ProxyServer;

using StoreTests;

// Tests for the relay's stores. The same checks run against
//   - the in-memory stores (one process: what IBM / Azure / a container use),
//   - the shared stores over a fake table (what AWS Lambda uses, without AWS), several "instances" at once,
//   - the shared stores over a real DynamoDB table, if ALX_TEST_TABLE names one (it must end in "-test": the test empties it).
// No keys, no network (except that real table, only when asked), no cost.
var pass = 0;
var fail = 0;

void Check(string name, bool ok, string detail = "") {
	if (ok) { pass++; Console.WriteLine("  ok   " + name); }
	else { fail++; Console.WriteLine("  FAIL " + name + "  " + detail); }
}

RelayOptions Options(int ttl = 300) => new() { CommandTtlSeconds = ttl, PresenceSeconds = 90, IdlePollSeconds = 60, Limits = new LimitOptions { RequestsPerPeriod = 1_000_000 } };

Node InMemory(RelayOptions options) {
	var meter = new UsageMeter(options);
	return new Node(new StateChannels(), new CommandQueue(options), new RelayState(options), null, meter);
}

Node OverTable(IRelayTable table, RelayOptions options) {
	var meter = new UsageMeter(options);
	var stores = RelayStores.Shared(table, options, meter, null, TimeSpan.Zero, TimeSpan.Zero);
	return new Node(stores.State, stores.Commands, stores.Relay, stores.Usage, meter);
}

async Task<List<string>> TakeAll(ICommandQueue queue) {
	var ids = new List<string>();

	while (true) {
		var batch = await queue.TakeAsync(5, TimeSpan.Zero, CancellationToken.None);

		if (batch.Count == 0) {
			return ids;
		}

		ids.AddRange(batch.Select(command => command.Id));
	}
}

var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
const string Sig = "c2lnbmF0dXJlLWZvci10ZXN0cy0wMDAwMDAwMA";

// --- one instance: everything a store promises -------------------------------------------------------------------------------
async Task Contract(string label, Func<RelayOptions, Task<Node>> make, bool real) {
	Console.WriteLine($"\n== {label} ==");
	var n = await make(Options());
	var now = DateTimeOffset.UtcNow;

	Console.WriteLine(" state");
	Check("a new channel gets version 1", (await n.State.PutAsync("projects", "{\"a\":1}", now)).Put is { Version: 1, Changed: true });
	Check("the same content again changes nothing", (await n.State.PutAsync("projects", "{\"a\":1}", now)).Put is { Version: 1, Changed: false });
	Check("new content makes version 2", (await n.State.PutAsync("projects", "{\"a\":2}", now)).Put is { Version: 2, Changed: true });
	Check("it reads back", await n.State.GetAsync("projects") is { Version: 2, Json: "{\"a\":2}" });
	Check("asking for 'newer than 2' says version 2 (so the caller answers 204)", await n.State.GetAsync("projects", 2) is { Version: 2 });
	Check("asking for 'newer than 1' gives the content", await n.State.GetAsync("projects", 1) is { Version: 2, Json: "{\"a\":2}" });
	Check("an unknown channel is null", await n.State.GetAsync("nothing-here") is null);
	Check("a bad name is refused", (await n.State.PutAsync("Bad Name", "{}", now)).Error is not null);
	Check("text that isn't JSON is refused", (await n.State.PutAsync("x1", "nope", now)).Error == "not JSON");
	Check("JSON that isn't an object or array is refused", (await n.State.PutAsync("x1", "\"text\"", now)).Error is not null);
	Check("over 200 000 bytes is refused", (await n.State.PutAsync("x1", "{\"a\":\"" + new string('x', 200_000) + "\"}", now)).Error == "too big");
	Check("the versions list has the channel", (await n.State.VersionsAsync()).TryGetValue("projects", out var version) && version == 2);

	var waiter = n.State.WaitAsync("projects", 2, TimeSpan.FromSeconds(8), CancellationToken.None);
	await Task.Delay(300);
	await n.State.PutAsync("projects", "{\"a\":3}", DateTimeOffset.UtcNow);
	Check("a reader waiting for news is woken by a change", await waiter is { Version: 3 });
	var quiet = Stopwatch.StartNew();
	Check("a wait with nothing new gives up (null)", await n.State.WaitAsync("projects", 3, TimeSpan.FromMilliseconds(700), CancellationToken.None) is null);
	Check("and waited about as long as it was told", quiet.ElapsedMilliseconds is >= 600 and < 4000, quiet.ElapsedMilliseconds + " ms");

	var fresh = await make(Options());
	var allPut = true;

	for (var i = 0; i < StateRules.MaxChannels; i++) {
		allPut &= (await fresh.State.PutAsync($"c{i:D2}", "{\"i\":" + i + "}", now)).Put is not null;
	}

	Check("24 channels fit", allPut);
	Check("the 25th is refused", (await fresh.State.PutAsync("c-extra", "{}", now)).Error == "too many channels");
	Check("changing one of the 24 still works", (await fresh.State.PutAsync("c03", "{\"i\":99}", now)).Put is { Version: 2 });

	if (!real) {
		var big = await make(Options());
		var block = "{\"a\":\"" + new string('y', 190_000) + "\"}";
		var results = new List<string?>();

		for (var i = 0; i < 9; i++) {
			results.Add((await big.State.PutAsync("big" + i, block, now)).Error);
		}

		Check("past 1.5 MB in all, a push is refused", results.Take(7).All(error => error is null) && results.Skip(7).Any(error => error == "too much state"), string.Join(",", results.Select(error => error ?? "ok")));
	}

	Console.WriteLine(" commands");
	n = await make(Options());
	var (c1, dup1, err1) = await n.Commands.EnqueueAsync("key1", "GET", "/v1/projects", "", "", "nonce-0001", ts, Sig, now);
	Check("a command is queued", c1 is not null && !dup1 && err1 is null);
	var (c1b, dup1b, _) = await n.Commands.EnqueueAsync("key1", "GET", "/v1/projects", "", "", "nonce-0001", ts, Sig, now);
	Check("the same nonce from the same key returns the first command", dup1b && c1b?.Id == c1?.Id);
	// (a few milliseconds later: the queue's order is by the millisecond the command was queued)
	var (c2, dup2, _) = await n.Commands.EnqueueAsync("key2", "POST", "/v1/runs", "", "{\"worker\":\"w\"}", "nonce-0001", ts, Sig, now + TimeSpan.FromMilliseconds(5));
	Check("the same nonce from another key is a different command", c2 is not null && !dup2 && c2.Id != c1!.Id);
	Check("every field survives the trip", c2 is { By: "key2", Method: "POST", Path: "/v1/runs", Body: "{\"worker\":\"w\"}", Nonce: "nonce-0001", Sig: Sig } && c2.Ts == ts);

	var pendingNow = await n.Commands.GetAsync(c1!.Id, "key1", false, TimeSpan.Zero, CancellationToken.None);
	Check("it reads as pending", pendingNow is { State: "pending" });
	Check("another key can't see it", await n.Commands.GetAsync(c1.Id, "key2", false, TimeSpan.Zero, CancellationToken.None) is null);
	Check("an admin key (any key) can", await n.Commands.GetAsync(c1.Id, "admin", true, TimeSpan.Zero, CancellationToken.None) is { State: "pending" });
	Check("an unknown id is null", await n.Commands.GetAsync("0000000000000000", "key1", false, TimeSpan.Zero, CancellationToken.None) is null);
	Check("the count says two pending", await n.Commands.CountsAsync() is (2, 0));
	Check("an answer for a command that wasn't handed over is refused", !await n.Commands.CompleteAsync(c1.Id, 200, "{}", DateTimeOffset.UtcNow));

	var handed = await n.Commands.TakeAsync(5, TimeSpan.Zero, CancellationToken.None);
	Check("the PC takes both, oldest first", handed.Count == 2 && handed[0].Id == c1.Id && handed[1].Id == c2!.Id, string.Join(",", handed.Select(c => c.Id)));
	Check("a second take finds nothing (handed over once)", (await n.Commands.TakeAsync(5, TimeSpan.Zero, CancellationToken.None)).Count == 0);
	Check("they now read as taken", await n.Commands.GetAsync(c1.Id, "key1", false, TimeSpan.Zero, CancellationToken.None) is { State: "taken" } && await n.Commands.CountsAsync() is (0, 2));

	Check("the PC's answer is accepted", await n.Commands.CompleteAsync(c1.Id, 200, "{\"workers\":[1,2]}", DateTimeOffset.UtcNow));
	Check("a second answer for it is refused", !await n.Commands.CompleteAsync(c1.Id, 200, "{}", DateTimeOffset.UtcNow));
	Check("an answer for an unknown command is refused", !await n.Commands.CompleteAsync("0000000000000000", 200, "{}", DateTimeOffset.UtcNow));
	var done = await n.Commands.GetAsync(c1.Id, "key1", false, TimeSpan.Zero, CancellationToken.None);
	Check("the phone reads the answer", done is { State: "done", HttpStatus: 200, ResultJson: "{\"workers\":[1,2]}" }, done?.ToString() ?? "null");
	Check("the count follows", await n.Commands.CountsAsync() is (0, 1));

	var waitingForAnswer = n.Commands.GetAsync(c2!.Id, "key2", false, TimeSpan.FromSeconds(8), CancellationToken.None);
	await Task.Delay(300);
	await n.Commands.CompleteAsync(c2.Id, 202, "{\"started\":true}", DateTimeOffset.UtcNow);
	Check("a phone waiting for the answer gets it when it comes", await waitingForAnswer is { State: "done", HttpStatus: 202 });

	var waitingForCommand = n.Commands.TakeAsync(5, TimeSpan.FromSeconds(8), CancellationToken.None);
	await Task.Delay(300);
	var (late, _, _) = await n.Commands.EnqueueAsync("key1", "GET", "/v1/usage", "", "", "nonce-0002", ts, Sig, DateTimeOffset.UtcNow);
	var lateHanded = await waitingForCommand;
	Check("a PC waiting for a command gets the one that arrives", lateHanded.Count == 1 && lateHanded[0].Id == late!.Id);

	var (huge, _, _) = await n.Commands.EnqueueAsync("key1", "GET", "/v1/usage", "", "", "nonce-0003", ts, Sig, DateTimeOffset.UtcNow);
	await n.Commands.TakeAsync(5, TimeSpan.Zero, CancellationToken.None);
	await n.Commands.CompleteAsync(huge!.Id, 200, "{\"x\":\"" + new string('z', 260_000) + "\"}", DateTimeOffset.UtcNow);
	Check("an answer over 250 000 characters is replaced by a short error", (await n.Commands.GetAsync(huge.Id, "key1", false, TimeSpan.Zero, CancellationToken.None))?.ResultJson?.Contains("too big") == true);

	var limited = await make(Options());
	var queued = 0;
	string? lastError = null;

	for (var i = 0; i < CommandLimits.MaxPerKey + 1; i++) {
		var (queuedCommand, _, error) = await limited.Commands.EnqueueAsync("busy", "GET", "/v1/usage", "", "", $"nonce-limit-{i:D3}", ts, Sig, DateTimeOffset.UtcNow);
		queued += queuedCommand is not null ? 1 : 0;
		lastError = error;
	}

	Check("twenty commands from one key are taken in", queued == CommandLimits.MaxPerKey, queued.ToString());
	Check("the twenty-first is refused", lastError is not null);
	var (afterLimit, _, _) = await limited.Commands.EnqueueAsync("busy", "GET", "/v1/usage", "", "", "nonce-limit-000", ts, Sig, DateTimeOffset.UtcNow);
	Check("a retry of an accepted command still answers (even when the key is full)", afterLimit is not null);
	var (otherKey, _, _) = await limited.Commands.EnqueueAsync("calm", "GET", "/v1/usage", "", "", "nonce-calm-001", ts, Sig, DateTimeOffset.UtcNow);
	Check("another key is not held up by the busy one", otherKey is not null);

	var shortLived = await make(Options(ttl: 1));
	await shortLived.Commands.EnqueueAsync("key1", "GET", "/v1/usage", "", "", "nonce-short-1", ts, Sig, DateTimeOffset.UtcNow);
	var one = await shortLived.Commands.TakeAsync(1, TimeSpan.Zero, CancellationToken.None);
	var (brief, _, _) = await shortLived.Commands.EnqueueAsync("key1", "GET", "/v1/usage", "", "", "nonce-short-2", ts, Sig, DateTimeOffset.UtcNow);
	await Task.Delay(1500);
	Check("a command that waited past its time reads as expired", await shortLived.Commands.GetAsync(brief!.Id, "key1", false, TimeSpan.Zero, CancellationToken.None) is { State: "expired" });
	Check("so does one the PC had taken and never answered", one.Count == 1 && await shortLived.Commands.GetAsync(one[0].Id, "key1", false, TimeSpan.Zero, CancellationToken.None) is { State: "expired" });
	Check("an expired one is not handed over", (await shortLived.Commands.TakeAsync(5, TimeSpan.Zero, CancellationToken.None)).Count == 0);
	Check("an answer for an expired one is refused", !await shortLived.Commands.CompleteAsync(one[0].Id, 200, "{}", DateTimeOffset.UtcNow));
	Check("expired commands aren't counted", await shortLived.Commands.CountsAsync() is (0, 0));

	Console.WriteLine(" who was seen, where the PC went, revoked keys");
	n = await make(Options());
	var later = DateTimeOffset.UtcNow;
	Check("at first nobody has been seen", !n.Relay.PhonePresent(later) && n.Relay.LastAgent is null && !n.Relay.AgentOnline(later));
	Check("and the PC is told to look every idle poll", n.Relay.PollHintMs(later) == 60_000);
	n.Relay.PhoneSeen(later);
	n.Relay.AgentSeen(later);
	await n.Relay.SyncAsync(later);
	Check("a phone was seen: present, and the PC is told to wait for commands", n.Relay.PhonePresent(later) && n.Relay.PollHintMs(later) == 0);
	Check("the agent was seen: online", n.Relay.AgentOnline(later) && n.Relay.LastAgent is not null);
	Check("a phone seen two minutes ago is no longer present", !n.Relay.PhonePresent(later + TimeSpan.FromMinutes(2)));
	Check("an agent seen ten minutes ago is not online", !n.Relay.AgentOnline(later + TimeSpan.FromMinutes(10)));

	await n.Relay.SetHandoffAsync(new Handoff(["https://next.example"], later, "near limit"));
	Check("where the PC went is kept", n.Relay.Handoff is { To: ["https://next.example"], Reason: "near limit" });
	await n.Relay.SetHandoffAsync(null);
	Check("and can be cleared", n.Relay.Handoff is null);

	var before = n.Relay.RevokedStamp;
	await n.Relay.SetRevokedAsync(["abcd1234", "efgh5678"]);
	Check("revoked keys are kept, and the stamp moves", n.Relay.Revoked.Contains("abcd1234") && n.Relay.Revoked.Count == 2 && n.Relay.RevokedStamp > before);
	await n.Relay.SetRevokedAsync([]);
	Check("and the list can be emptied", n.Relay.Revoked.Count == 0);

	Console.WriteLine(" usage counts");
	var meter = new UsageMeter(Options());
	var t0 = DateTimeOffset.UtcNow;

	for (var i = 0; i < 4; i++) {
		meter.Record(t0, t0, 10, 20);
	}

	var (period, delta) = meter.TakeDelta();
	Check("what was counted since the last visit is the delta", delta[UsageMeter.CountRequests] == 4 && delta[UsageMeter.CountBytesOut] == 4 * 320);

	meter.Record(t0, t0, 10, 20);
	meter.Record(t0, t0, 10, 20);
	meter.Reconcile(period, delta, [10, 100, 2000, 1, 1]);
	var after = meter.Snapshot().Meters.First(m => m.Name == "requests").Used;
	Check("the other instances' count is taken in and what came meanwhile is kept (10 + 2)", after == 12, after.ToString());
	var (_, next) = meter.TakeDelta();
	Check("only what came meanwhile is left to send", next[UsageMeter.CountRequests] == 2);
	meter.Reconcile("1999-01", [0, 0, 0, 0, 0], [999, 0, 0, 0, 0]);
	Check("a visit for a period that has passed is ignored", meter.Snapshot().Meters.First(m => m.Name == "requests").Used == 12);
}

// --- several instances at once: what Lambda does ------------------------------------------------------------------------------
async Task Instances(string label, Func<Task<IRelayTable>> freshTable) {
	Console.WriteLine($"\n== {label}: several instances share one table ==");
	var table = await freshTable();
	var a = OverTable(table, Options());
	var b = OverTable(table, Options());
	var c = OverTable(table, Options());
	var now = DateTimeOffset.UtcNow;

	Console.WriteLine(" the failure that made this necessary: the phone's command, on four different instances");
	var (queued, _, _) = await a.Commands.EnqueueAsync("phone", "GET", "/v1/projects/p1/workers", "", "", "nonce-incident-1", ts, Sig, now);
	var onB = await b.Commands.TakeAsync(5, TimeSpan.Zero, CancellationToken.None);
	Check("instance B hands the PC the command that instance A queued", onB.Count == 1 && onB[0].Id == queued!.Id);
	Check("instance C doesn't hand it over again", (await c.Commands.TakeAsync(5, TimeSpan.Zero, CancellationToken.None)).Count == 0);
	Check("instance C takes the PC's answer", await c.Commands.CompleteAsync(queued!.Id, 200, "{\"workers\":[{\"id\":\"w1\"}]}", DateTimeOffset.UtcNow));
	var d = OverTable(table, Options());
	Check("instance A (and a brand-new instance D) give the phone the answer",
		await a.Commands.GetAsync(queued.Id, "phone", false, TimeSpan.Zero, CancellationToken.None) is { State: "done", ResultJson: "{\"workers\":[{\"id\":\"w1\"}]}" }
		&& await d.Commands.GetAsync(queued.Id, "phone", false, TimeSpan.Zero, CancellationToken.None) is { State: "done" });

	var (dupOnB, isDup, _) = await b.Commands.EnqueueAsync("phone", "GET", "/v1/projects/p1/workers", "", "", "nonce-incident-1", ts, Sig, DateTimeOffset.UtcNow);
	Check("a retry on another instance returns the same command (it doesn't run twice)", isDup && dupOnB!.Id == queued.Id);

	Console.WriteLine(" two instances take at the same moment");
	var ids = new List<string>();

	for (var i = 0; i < 12; i++) {
		var (made, _, _) = await a.Commands.EnqueueAsync("phone", "GET", "/v1/usage", "", "", $"nonce-race-{i:D3}", ts, Sig, DateTimeOffset.UtcNow);
		ids.Add(made!.Id);
	}

	var lists = await Task.WhenAll(TakeAll(b.Commands), TakeAll(c.Commands), TakeAll(d.Commands));
	var every = lists.SelectMany(list => list).ToList();
	Check("each of the 12 is handed over exactly once", every.Count == 12 && every.Distinct().Count() == 12 && ids.All(every.Contains), $"{every.Count} handed, {every.Distinct().Count()} different");
	Check("(and the work was shared, or at least none was lost)", lists.Sum(list => list.Count) == 12);

	Console.WriteLine(" state");
	Check("a push on A...", (await a.State.PutAsync("runs", "{\"running\":[]}", now)).Put is { Version: 1, Changed: true });
	Check("...is what B and C show the phone", await b.State.GetAsync("runs") is { Version: 1, Json: "{\"running\":[]}" } && await c.State.GetAsync("runs") is { Version: 1 });
	Check("the same push on B changes nothing", (await b.State.PutAsync("runs", "{\"running\":[]}", now)).Put is { Version: 1, Changed: false });
	Check("a different push on C is version 2 everywhere", (await c.State.PutAsync("runs", "{\"running\":[1]}", now)).Put is { Version: 2 } && await a.State.GetAsync("runs") is { Version: 2 });
	Check("the versions list on D has it (so the PC doesn't think the relay lost it)", (await d.State.VersionsAsync()).TryGetValue("runs", out var runsVersion) && runsVersion == 2);

	var puts = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => (i % 2 == 0 ? a : b).State.PutAsync("busy", "{\"n\":" + i + "}", DateTimeOffset.UtcNow)));
	var versions = puts.Where(result => result.Put is { Changed: true }).Select(result => result.Put!.Version).ToList();
	Check("sixteen pushes at once to one channel: no two get the same version", versions.Distinct().Count() == versions.Count, string.Join(",", versions.Order()));
	Check("and the channel ends at the highest of them", versions.Count == 0 || (await c.State.GetAsync("busy"))?.Version == versions.Max());

	Console.WriteLine(" who was seen, where the PC went, revoked keys");
	var seen = DateTimeOffset.UtcNow;
	c.Relay.AgentSeen(seen);
	await c.Relay.SyncAsync(seen);
	await a.Relay.SyncAsync(seen);
	Check("the PC came by instance C; instance A knows it is online", a.Relay.AgentOnline(seen) && a.Relay.LastAgent is not null);
	Check("nobody has looked yet: A tells the PC to look now and then", a.Relay.PollHintMs(seen) == 60_000);
	b.Relay.PhoneSeen(seen);
	await b.Relay.SyncAsync(seen);
	await c.Relay.SyncAsync(seen);
	Check("the phone looked at instance B: C tells the PC to wait for commands", c.Relay.PhonePresent(seen) && c.Relay.PollHintMs(seen) == 0);

	var oldStamp = a.Relay.RevokedStamp;
	await d.Relay.SetRevokedAsync(["deadbeef"]);
	await a.Relay.SyncAsync(DateTimeOffset.UtcNow);
	Check("a key revoked through D is revoked on A too", a.Relay.Revoked.Contains("deadbeef") && a.Relay.RevokedStamp > oldStamp);

	await a.Relay.SetHandoffAsync(new Handoff(["https://next.example"], seen, "near limit"));
	await b.Relay.SyncAsync(DateTimeOffset.UtcNow);
	Check("where the PC went, told to A, is what B says", b.Relay.Handoff is { To: ["https://next.example"] });
	await a.Relay.SetHandoffAsync(null);
	await b.Relay.SyncAsync(DateTimeOffset.UtcNow);
	Check("and clearing it clears it for B", b.Relay.Handoff is null);

	await d.Relay.SyncAsync(DateTimeOffset.UtcNow);
	Check("every instance agrees on when the store began (an instance that is recycled is not a restart)", a.Relay.Started == b.Relay.Started && b.Relay.Started == d.Relay.Started && a.Relay.Started <= DateTimeOffset.UtcNow);

	Console.WriteLine(" usage counts add up across instances");
	var t = DateTimeOffset.UtcNow;

	for (var i = 0; i < 10; i++) {
		a.Meter.Record(t, t, 0, 0);
	}

	for (var i = 0; i < 5; i++) {
		b.Meter.Record(t, t, 0, 0);
	}

	double Requests(Node node) => node.Meter.Snapshot().Meters.First(m => m.Name == "requests").Used;
	await a.Usage!.SyncAsync(DateTimeOffset.UtcNow, TimeSpan.Zero);
	await b.Usage!.SyncAsync(DateTimeOffset.UtcNow, TimeSpan.Zero);
	await a.Usage!.SyncAsync(DateTimeOffset.UtcNow, TimeSpan.Zero);
	Check("A counted 10 and B counted 5: both now say 15", Requests(a) == 15 && Requests(b) == 15, $"A={Requests(a)} B={Requests(b)}");

	for (var i = 0; i < 3; i++) {
		b.Meter.Record(t, t, 0, 0);
	}

	await b.Usage!.SyncAsync(DateTimeOffset.UtcNow, TimeSpan.Zero);
	await c.Usage!.SyncAsync(DateTimeOffset.UtcNow, TimeSpan.Zero);
	await a.Usage!.SyncAsync(DateTimeOffset.UtcNow, TimeSpan.Zero);
	Check("three more on B: A and a third instance C see 18", Requests(a) == 18 && Requests(c) == 18 && Requests(b) == 18, $"A={Requests(a)} B={Requests(b)} C={Requests(c)}");

	await a.Usage!.SyncAsync(DateTimeOffset.UtcNow + TimeSpan.FromHours(1), TimeSpan.FromHours(2));
	Check("a visit that is too soon after the last does nothing", Requests(a) == 18);

	var fresh = OverTable(table, Options());
	await fresh.Usage!.SyncAsync(DateTimeOffset.UtcNow, TimeSpan.Zero);
	Check("an instance that starts later begins from the shared total, not from zero", Requests(fresh) == 18, Requests(fresh).ToString());

	Console.WriteLine(" the shared store can't be reached");
	var broken = OverTable(new Broken(), Options());
	var survived = true;

	try {
		await broken.Relay.SyncAsync(DateTimeOffset.UtcNow);
		await broken.Usage!.SyncAsync(DateTimeOffset.UtcNow, TimeSpan.Zero);
		broken.Meter.Record(t, t, 0, 0);
	}
	catch (Exception) {
		survived = false;
	}

	Check("presence and usage carry on with what they have (they never throw)", survived && Requests(broken) == 1);
	Check("a queue or a push that can't be stored fails loudly (the caller answers 500)", await Fails(() => broken.Commands.EnqueueAsync("phone", "GET", "/v1/usage", "", "", "nonce-broken-1", ts, Sig, DateTimeOffset.UtcNow)));
}

async Task<bool> Fails(Func<Task> work) {
	try { await work(); return false; } catch (IOException) { return true; }
}

// --- friends: the guest book --------------------------------------------------------------------------------------------------
async Task Guests(string label, Func<Func<string, bool>?, IGuestBook> make, Func<Func<string, bool>?, IGuestBook>? makeOther) {
	Console.WriteLine($"\n== {label}: friends ==");
	var hash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
	var book = make(id => id == "taken1");
	var at = DateTimeOffset.UtcNow;

	await book.SetKeysAsync([
		new GuestKey("dave1a", "Dave", hash, null),
		new GuestKey("dave1a", "Dave again", hash, null),
		new GuestKey("BAD!", "bad id", hash, null),
		new GuestKey("short1", "short hash", "abc", null),
		new GuestKey("taken1", "an id the relay already uses", hash, null),
		new GuestKey("erin2b", "Erin\u0007\n(laptop)", hash, at.AddDays(30))
	]);

	Check("only usable keys are kept: no repeat, no bad id, no short hash, no id the relay's own keys use", book.Keys.Select(key => key.Id).SequenceEqual(["dave1a", "erin2b"]), string.Join(",", book.Keys.Select(key => key.Id)));
	Check("a label is cleaned too", book.Keys.First(key => key.Id == "erin2b").Label == "Erin (laptop)", book.Keys.First(key => key.Id == "erin2b").Label);
	Check("a change of the list raises the stamp", book.KeysStamp > 0);

	Console.WriteLine(" the name a friend gives");
	Check("a plain name is kept", (await book.SetNameAsync("dave1a", "  Dave   Jones ", at)) is ("Dave Jones", null));
	Check("control, format and bidi characters are dropped", (await book.SetNameAsync("erin2b", "Er\u202Ein\u200B\u0000\r\n", at)) is ("Erin", null));
	Check("markup is not removed (pages and panels escape it) but is cut at 24 characters", (await book.SetNameAsync("erin2b", "<img src=x onerror=alert(1)> and more and more", at)) is (var markup, null) && markup!.Length == 24 && markup.StartsWith("<img", StringComparison.Ordinal), "");
	Check("an emoji is not cut in two", (await book.SetNameAsync("erin2b", string.Concat(Enumerable.Repeat("\U0001F600", 40)), at)).Name is { } emoji && new System.Globalization.StringInfo(emoji).LengthInTextElements == 24 && emoji.Length == 48);
	Check("nothing left after cleaning is refused", (await book.SetNameAsync("dave1a", "\u200B \n\t", at)) is (null, "give a name"));
	Check("a key that isn't there is refused", (await book.SetNameAsync("nobody", "X", at)) is (null, "unknown key"));
	Check("the same name again is no change", (await book.SetNameAsync("dave1a", "Dave Jones", at)) is ("Dave Jones", null));

	var limited = 0;

	for (var i = 0; i < 12; i++) {
		if ((await book.SetNameAsync("dave1a", "Dave " + i, at.AddMinutes(i))).Name is null) {
			limited++;
		}
	}

	Check("name changes are limited (5 an hour: Dave's first name above and four more, then refused)", limited == 8, limited.ToString());
	Check("an hour later it takes names again", (await book.SetNameAsync("dave1a", "Dave later", at.AddHours(2))).Name == "Dave later");
	Check("another friend's allowance is their own", (await book.SetNameAsync("erin2b", "Erin again", at.AddHours(2))).Name == "Erin again");

	Console.WriteLine(" who came when");
	await book.SeenAsync("dave1a", at.AddHours(3));
	await book.SeenAsync("dave1a", at.AddHours(4));
	await book.SeenAsync("nobody", at.AddHours(4));
	var profile = await book.ProfileAsync("dave1a");
	Check("a friend's profile has the name, first and last visit and the number of visits", profile is { Name: "Dave later", Visits: 2 } && profile.FirstSeen is not null && profile.LastSeen >= profile.FirstSeen, profile?.ToString());
	Check("somebody who isn't a friend has no profile and none is made", await book.ProfileAsync("nobody") is null && (await book.ProfilesAsync()).Count == 2);

	Console.WriteLine(" the addresses a key was used from, and blocking one");
	Check("an IPv4 address is listed as it is", GuestRules.NormalizeIp(" 203.0.113.7 ") == "203.0.113.7");
	Check("an IPv6 address is cut to its /64", GuestRules.NormalizeIp("2600:1700:abcd:1234:aaaa:bbbb:cccc:dddd") == "2600:1700:abcd:1234::", GuestRules.NormalizeIp("2600:1700:abcd:1234:aaaa:bbbb:cccc:dddd"));
	Check("an IPv4 address in IPv6 clothes is the IPv4 one", GuestRules.NormalizeIp("::ffff:198.51.100.9") == "198.51.100.9");
	Check("what isn't an address is nothing", GuestRules.NormalizeIp("not an ip") == "" && GuestRules.NormalizeIp(null) == "" && GuestRules.NormalizeIp("") == "" && GuestRules.NormalizeIp(new string('1', 100)) == "");
	Check("a blocked list is cleaned: addresses only, no repeat, 20 at most", GuestRules.CleanAddresses(["203.0.113.7", "203.0.113.7", "junk", "2600:1700:abcd:1234:1:2:3:4", "<script>"]).SequenceEqual(["203.0.113.7", "2600:1700:abcd:1234::"]) && GuestRules.CleanAddresses(Enumerable.Range(1, 60).Select(n => "10.0.0." + n)).Count == 20);
	Check("an iPhone's Safari is told from its User-Agent", GuestRules.Device("Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1") == "iPhone \u00b7 Safari");
	Check("so is Chrome on Android, Edge on Windows, Firefox on a Mac", GuestRules.Device("Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Mobile Safari/537.36") == "Android \u00b7 Chrome"
		&& GuestRules.Device("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36 Edg/126.0") == "Windows \u00b7 Edge"
		&& GuestRules.Device("Mozilla/5.0 (Macintosh; Intel Mac OS X 10.15; rv:127.0) Gecko/20100101 Firefox/127.0") == "Mac \u00b7 Firefox");
	Check("nothing usable says nothing", GuestRules.Device("") == "" && GuestRules.Device(null) == "" && GuestRules.Device("curl/8.0") == "");

	await book.SeenAsync("dave1a", at.AddHours(5), "203.0.113.7", "iPhone \u00b7 Safari");
	await book.SeenAsync("dave1a", at.AddHours(6), "203.0.113.7", "iPhone \u00b7 Safari");
	await book.SeenAsync("dave1a", at.AddHours(7), "198.51.100.20", "Windows \u00b7 Chrome");
	await book.SeenAsync("nobody", at.AddHours(7), "198.51.100.99", "Linux");
	var visitsBefore = (await book.ProfileAsync("dave1a"))!.Visits;
	var seen = (await book.SessionsAsync()).Where(item => item.Guest == "dave1a").ToList();
	Check("two addresses are listed for the friend, the newest first, with what was told about the device", seen.Count == 2 && seen[0].Ip == "198.51.100.20" && seen[0].Device == "Windows \u00b7 Chrome" && seen[1].Ip == "203.0.113.7" && seen[1].Device == "iPhone \u00b7 Safari", string.Join(" | ", seen.Select(item => item.Ip + " " + item.Device)));
	Check("an address has when it first and last came, and how often it was noted", seen[1].Hits == 2 && seen[1].First < seen[1].Last, seen[1].Hits + " " + seen[1].First + " " + seen[1].Last);
	Check("somebody who isn't a friend gets no address listed", (await book.SessionsAsync()).All(item => item.Guest != "nobody"));

	await book.SeenAsync("dave1a", at.AddHours(8), "203.0.113.7", "", visit: false);
	seen = (await book.SessionsAsync()).Where(item => item.Guest == "dave1a" && item.Ip == "203.0.113.7").ToList();
	Check("an address noted without a visit counts on the address but is no visit of the friend's", seen.Count == 1 && seen[0].Hits == 3 && (await book.ProfileAsync("dave1a"))!.Visits == visitsBefore && seen[0].Device == "iPhone \u00b7 Safari", seen.Count == 1 ? seen[0].Hits + " " + seen[0].Device : "none");

	Check("nothing is blocked to begin with", !book.IsBlocked("dave1a", "203.0.113.7") && !book.IsBlocked("dave1a", ""));
	await book.SetKeysAsync([
		new GuestKey("dave1a", "Dave", hash, null, Blocked: ["203.0.113.7", "203.0.113.7", "junk", "2600:1700:abcd:1234:1:2:3:4"]),
		new GuestKey("erin2b", "Erin", hash, at.AddDays(30))
	]);
	Check("a blocked address is blocked for that friend only", book.IsBlocked("dave1a", "203.0.113.7") && !book.IsBlocked("erin2b", "203.0.113.7") && !book.IsBlocked("dave1a", "198.51.100.20"));
	Check("an IPv6 one is blocked by its /64, however it was written", book.IsBlocked("dave1a", GuestRules.NormalizeIp("2600:1700:abcd:1234:9:9:9:9")));
	Check("the blocked list of a key was cleaned on the way in", book.Keys.First(key => key.Id == "dave1a").Blocked!.SequenceEqual(["203.0.113.7", "2600:1700:abcd:1234::"]));
	Check("the addresses already listed stay when the list of keys is set again", (await book.SessionsAsync()).Count(item => item.Guest == "dave1a") == 2);

	if (makeOther is not null) {
		var elsewhere = makeOther(id => id == "taken1");
		await elsewhere.SyncAsync(DateTimeOffset.UtcNow);
		Check("another instance blocks it too", elsewhere.IsBlocked("dave1a", "203.0.113.7") && !elsewhere.IsBlocked("dave1a", "198.51.100.20"));
		Check("and lists the addresses the first one noted", (await elsewhere.SessionsAsync()).Count(item => item.Guest == "dave1a") == 2);
	}

	await book.SetKeysAsync([new GuestKey("dave1a", "Dave", hash, null), new GuestKey("erin2b", "Erin", hash, at.AddDays(30))]);
	Check("a block taken out of the list is lifted", !book.IsBlocked("dave1a", "203.0.113.7"));

	await book.SetKeysAsync([new GuestKey("dave1a", "Dave", hash, null), new GuestKey("erin2b", "Erin", hash, at.AddDays(30)), new GuestKey("zed9zz", "Zed", hash, null)]);
	await book.SeenAsync("zed9zz", at.AddHours(9), "192.0.2.200", "Linux", visit: false);
	Check("a throwaway friend's address is listed", (await book.SessionsAsync()).Count(item => item.Guest == "zed9zz") == 1);
	await book.SetKeysAsync([new GuestKey("dave1a", "Dave", hash, null), new GuestKey("erin2b", "Erin", hash, at.AddDays(30))]);
	await book.SetKeysAsync([new GuestKey("dave1a", "Dave", hash, null), new GuestKey("erin2b", "Erin", hash, at.AddDays(30)), new GuestKey("zed9zz", "Zed", hash, null)]);
	Check("a friend taken out of the list takes the addresses with them (added again, there are none)", (await book.SessionsAsync()).All(item => item.Guest != "zed9zz"));
	await book.SetKeysAsync([new GuestKey("dave1a", "Dave", hash, null), new GuestKey("erin2b", "Erin", hash, at.AddDays(30))]);

	var cap = Enumerable.Range(0, 25).ToList();

	foreach (var n in cap) {
		await book.SeenAsync("erin2b", at.AddHours(20 + n), "192.0.2." + (n + 1), "Linux", visit: false);
	}

	Check("at most 20 addresses are listed for a friend", (await book.SessionsAsync()).Count(item => item.Guest == "erin2b") == 20);
	Check("and they are the newest ones", (await book.SessionsAsync()).Where(item => item.Guest == "erin2b").All(item => item.Last >= at.AddHours(20 + 5).AddMilliseconds(-1)));

	var rate = new Dictionary<string, (DateTimeOffset Start, int Count)>();
	var allowed = Enumerable.Range(0, 20).Count(_ => GuestRules.NewAddressAllowed(rate, "dave1a", at));
	Check("a key from new addresses again and again gets 12 new rows an hour, and the next hour starts again", allowed == 12 && GuestRules.NewAddressAllowed(rate, "dave1a", at.AddHours(1)), allowed.ToString());

	if (makeOther is not null) {
		var other = makeOther(id => id == "taken1");
		Check("another instance has no list until it looks", other.Keys.Count == 0);
		await other.SyncAsync(DateTimeOffset.UtcNow);
		Check("it takes the list from the shared store", other.Keys.Select(key => key.Id).SequenceEqual(["dave1a", "erin2b"]));
		Check("it sees the name set on the first instance", (await other.ProfileAsync("dave1a"))?.Name == "Dave later");
		await other.SeenAsync("erin2b", DateTimeOffset.UtcNow);
		Check("and the first instance sees a visit that happened on the other", (await book.ProfileAsync("erin2b"))?.Visits == 1);

		await book.SetKeysAsync([new GuestKey("erin2b", "Erin", hash, null)]);
		await other.SyncAsync(DateTimeOffset.UtcNow);
		Check("a key taken out of the list is gone on the other instance too", other.Keys.Select(key => key.Id).SequenceEqual(["erin2b"]));
		Check("and its profile with it (a friend added again later starts clean)", (await book.ProfileAsync("dave1a")) is null);
		await book.SetKeysAsync([new GuestKey("erin2b", "Erin", hash, null), new GuestKey("dave1a", "Dave", hash, null)]);
		Check("a friend added again has no name yet", (await book.ProfileAsync("dave1a"))?.Name == "" && (await book.ProfileAsync("dave1a"))?.Visits == 0);
	}
	else {
		await book.SetKeysAsync([new GuestKey("erin2b", "Erin", hash, null)]);
		Check("a key taken out of the list takes its profile with it", await book.ProfileAsync("dave1a") is null && book.Keys.Count == 1);
		await book.SetKeysAsync([new GuestKey("erin2b", "Erin", hash, null), new GuestKey("dave1a", "Dave", hash, null)]);
		Check("a friend added again has no name yet", (await book.ProfileAsync("dave1a"))?.Name == "" && (await book.ProfileAsync("dave1a"))?.Visits == 0);
	}

	if (makeOther is not null) {
		var fresh = makeOther(null);
		await fresh.SyncAsync(DateTimeOffset.UtcNow);
		Check("an instance that starts later begins with the list", fresh.Keys.Count == 2);
	}

	// --- the page theme a friend picks, and the requests they write -------------------------------------------------------
	Console.WriteLine(" the theme a friend picks");
	var t0 = at.AddDays(10);
	Check("a theme id is taken and stored with the time", (await book.SetThemeAsync("dave1a", "candy", t0)) is ("candy", null) && (await book.ProfileAsync("dave1a")) is { Theme: "candy", ThemeAt: > 0 });
	Check("an id with a bad shape is refused", (await book.SetThemeAsync("dave1a", "../etc", t0)) is (null, "unknown theme") && (await book.SetThemeAsync("dave1a", "Candy", t0)) is (null, "unknown theme") && (await book.SetThemeAsync("dave1a", "", t0)) is (null, "unknown theme"));
	Check("a key that isn't there is refused", (await book.SetThemeAsync("nobody", "candy", t0)) is (null, "unknown key"));
	Check("the same theme again is taken, with the newer time, and uses up no allowance", (await book.SetThemeAsync("dave1a", "candy", t0.AddMinutes(1))) is ("candy", null) && (await book.ProfileAsync("dave1a"))!.ThemeAt == t0.AddMinutes(1).ToUnixTimeMilliseconds());
	var stamped = (await book.ProfileAsync("dave1a"))!.ThemeAt;
	var themeLimited = 0;

	for (var i = 0; i < 30; i++) {
		if ((await book.SetThemeAsync("dave1a", "t" + i, t0.AddMinutes(2 + i))).Theme is null) {
			themeLimited++;
		}
	}

	Check("theme changes are limited (20 an hour: candy and 19 more, then refused)", themeLimited == 11, themeLimited.ToString());
	Check("an hour later it takes a theme again", (await book.SetThemeAsync("dave1a", "plain", t0.AddHours(3))).Theme == "plain" && (await book.ProfileAsync("dave1a"))!.ThemeAt > stamped);
	Check("another friend's allowance is their own and nobody else's theme moves", (await book.SetThemeAsync("erin2b", "candy", t0.AddMinutes(3))).Theme == "candy" && (await book.ProfileAsync("dave1a"))!.Theme == "plain");

	var owner = new GuestKey("dave1a", "Dave", hash, null, "default", 1000);
	Check("the newer pick wins: the friend's own over the owner's older one", GuestRules.Effective(owner, new GuestProfile("dave1a", "", null, null, 0, "candy", 2000)) == "candy");
	Check("the newer pick wins: the owner's over the friend's older one", GuestRules.Effective(owner with { Theme = "plain", ThemeAt = 3000 }, new GuestProfile("dave1a", "", null, null, 0, "candy", 2000)) == "plain");
	Check("no profile, or no pick of the friend's: the owner's", GuestRules.Effective(owner, null) == "default" && GuestRules.Effective(owner, new GuestProfile("dave1a", "", null, null, 0)) == "default");
	Check("nobody picked: empty (the page then uses the default)", GuestRules.Effective(new GuestKey("dave1a", "Dave", hash, null), null) == "");

	await book.SetKeysAsync([new GuestKey("erin2b", "Erin", hash, null, "candy", 5), new GuestKey("dave1a", "Dave", hash, null, "Bad Theme!", 9)]);
	Check("the owner's pick is kept on the key, a bad id is dropped", book.Keys.First(key => key.Id == "erin2b") is { Theme: "candy", ThemeAt: 5 } && book.Keys.First(key => key.Id == "dave1a").Theme == "");

	Console.WriteLine(" requests");
	var r0 = at.AddDays(20);
	var (first, firstError) = await book.PostRequestAsync("dave1a", "theme", "  I want\r\n\r\n\r\na dark  theme\u0007\u202E ", r0);
	Check("a request is kept, tidied (control and bidi characters out, line breaks kept)", first is { Type: "theme", Guest: "dave1a", Text: "I want\n\na dark theme" } && firstError is null, first?.Text);
	var markedUp = (await book.PostRequestAsync("dave1a", "feature", "<img src=x onerror=alert(1)> & <b>bold</b>", r0.AddMinutes(1))).Request;
	Check("markup is kept as it is (every page and panel shows it as plain text)", markedUp?.Text == "<img src=x onerror=alert(1)> & <b>bold</b>");
	Check("a type that isn't one of the four is refused", (await book.PostRequestAsync("dave1a", "sudo", "x", r0.AddMinutes(2))) is (null, "unknown type"));
	Check("nothing written is refused", (await book.PostRequestAsync("dave1a", "other", " \u200B\n\t ", r0.AddMinutes(2))) is (null, "write something"));
	Check("a key that isn't there is refused", (await book.PostRequestAsync("nobody", "other", "hello", r0.AddMinutes(2))) is (null, "unknown key"));
	Check("the text is cut at 2000 characters", (await book.PostRequestAsync("dave1a", "other", new string('x', 2500), r0.AddMinutes(3))).Request?.Text.Length == 2000);
	var over = await book.PostRequestAsync("dave1a", "other", "one more", r0.AddMinutes(4));
	Check("requests are limited (3 an hour)", over.Request is null && over.Error is { } limit && limit.StartsWith("too many", StringComparison.Ordinal), over.Error);
	Check("another friend's allowance is their own", (await book.PostRequestAsync("erin2b", "problem", "it broke", r0.AddMinutes(4))).Request is not null);

	for (var hour = 2; hour <= 6; hour += 2) {
		for (var i = 0; i < 3; i++) {
			await book.PostRequestAsync("dave1a", "other", $"later {hour}/{i}", r0.AddHours(hour).AddMinutes(i));
		}
	}

	var waiting = await book.RequestsAsync(r0.AddHours(7));
	Check("at most 10 wait for one friend (the 11th is refused until the owner has fetched some)", waiting.Count(request => request.Guest == "dave1a") == 10 && (await book.PostRequestAsync("dave1a", "other", "eleven", r0.AddHours(8))) is (null, { } full) && full.Contains("waiting", StringComparison.Ordinal));
	Check("they come oldest first, each with a 12 character id", waiting.Select(request => request.At).SequenceEqual(waiting.Select(request => request.At).Order()) && waiting.All(request => GuestRules.ValidRequestId(request.Id)));
	var gone = waiting.Where(request => request.Guest == "dave1a").Take(3).Select(request => request.Id).ToList();
	Check("the PC saying it has them deletes them (and only them)", await book.AckRequestsAsync([.. gone, "ffffffffffff", "not an id"]) == 3 && (await book.RequestsAsync(r0.AddHours(8))).Count(request => request.Guest == "dave1a") == 7 && (await book.RequestsAsync(r0.AddHours(8))).Any(request => request.Guest == "erin2b"));
	Check("after that there is room again", (await book.PostRequestAsync("dave1a", "other", "room again", r0.AddHours(9))).Request is not null);

	if (makeOther is not null) {
		var elsewhere = makeOther(id => id == "taken1");
		await elsewhere.SyncAsync(DateTimeOffset.UtcNow);
		Check("another instance sees the same requests", (await elsewhere.RequestsAsync(r0.AddHours(9))).Count == (await book.RequestsAsync(r0.AddHours(9))).Count);
		var one = (await elsewhere.RequestsAsync(r0.AddHours(9))).First(request => request.Guest == "erin2b");
		Check("and deleting on it deletes for the first one too", await elsewhere.AckRequestsAsync([one.Id]) == 1 && (await book.RequestsAsync(r0.AddHours(9))).All(request => request.Id != one.Id));
	}

	await book.SetKeysAsync([new GuestKey("erin2b", "Erin", hash, null)]);
	Check("a friend taken out of the list takes the waiting requests with them", (await book.RequestsAsync(r0.AddHours(9))).All(request => request.Guest != "dave1a"));
	Check("requests nobody fetched go away after 30 days", (await book.PostRequestAsync("erin2b", "other", "old one", r0.AddHours(10))).Request is not null && (await book.RequestsAsync(r0.AddDays(60))).Count == 0);
	await book.SetKeysAsync([new GuestKey("erin2b", "Erin", hash, null), new GuestKey("dave1a", "Dave", hash, null)]);
}

// --- the themes a page can wear --------------------------------------------------------------------------------------------------
async Task Themes() {
	Console.WriteLine("\n== themes ==");
	var root = Path.Combine(Path.GetTempPath(), "alx-themes-" + Guid.NewGuid().ToString("N"));

	void Put(string folder, string file, string text) {
		Directory.CreateDirectory(Path.Combine(root, "themes", folder));
		File.WriteAllText(Path.Combine(root, "themes", folder, file), text);
	}

	try {
		var now = DateTimeOffset.UtcNow;
		Check("without a themes folder there is still the default", new ThemeRegistry(root).List(now) is [{ Id: "default" }]);
		Check("the default is always installed, an unknown id is not", new ThemeRegistry(root).Has("default", now) && !new ThemeRegistry(root).Has("candy", now) && new ThemeRegistry(root).Resolve("candy", now) == "default");

		Put("default", "theme.json", "{\"id\":\"default\",\"name\":\"Default\"}");
		Put("candy", "theme.json", "{\"id\":\"candy\",\"name\":\"Cand\\u0007y\",\"description\":\"Sweet\",\"css\":\"theme.css\",\"js\":\"theme.js\",\"icon\":\"icon.html\"}");
		Put("candy", "theme.css", "body{}");
		Put("candy", "theme.js", "1");
		Put("wrong", "theme.json", "{\"id\":\"other\",\"name\":\"Mismatch\"}");
		Put("Bad Name", "theme.json", "{\"id\":\"Bad Name\"}");
		Put("sneaky", "theme.json", "{\"id\":\"sneaky\",\"name\":\"S\",\"css\":\"../candy/theme.css\",\"js\":\"sub/x.js\",\"icon\":\"missing.html\"}");
		Put("broken", "theme.json", "{ not json");

		var registry = new ThemeRegistry(root, TimeSpan.Zero);
		var list = registry.List(now);
		Check("a folder with a good manifest is a theme, the default first", list.Select(theme => theme.Id).SequenceEqual(["default", "candy", "sneaky"]), string.Join(",", list.Select(theme => theme.Id)));
		Check("the manifest's name is cleaned and its files are only the ones that exist", list.First(theme => theme.Id == "candy") is { Name: "Candy", Css: "theme.css", Js: "theme.js", Icon: null });
		Check("a file name with a slash or dot-dot, or a file that isn't there, is dropped", list.First(theme => theme.Id == "sneaky") is { Css: null, Js: null, Icon: null });
		Check("a mismatched id, a bad folder name and broken JSON are not themes", list.All(theme => theme.Id is "default" or "candy" or "sneaky"));
		Check("a new folder is a new theme (one folder, nothing else to list)", registry.Has("candy", now) && !registry.Has("../candy", now) && registry.Resolve("nope", now) == "default" && registry.Resolve("candy", now) == "candy");

		Put("minty", "theme.json", "{\"id\":\"minty\",\"name\":\"Minty\"}");
		Check("it is found when the list is read again", registry.Has("minty", now));
	}
	finally {
		try { Directory.Delete(root, true); } catch (IOException) { }
	}
}

// --- run ---------------------------------------------------------------------------------------------------------------------
async Task Access() {
	Console.WriteLine("\n== access requests: a form for people with no link ==");
	string B64u(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
	string PubKey() { var b = new byte[65]; RandomNumberGenerator.Fill(b); b[0] = 4; return B64u(b); }
	string Secret() => B64u(RandomNumberGenerator.GetBytes(32));
	string Device() => Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant();
	string Bundle(string? epk = null) => "{\"epk\":\"" + (epk ?? PubKey()) + "\",\"n\":\"" + B64u(RandomNumberGenerator.GetBytes(12)) + "\",\"ct\":\"" + B64u(RandomNumberGenerator.GetBytes(300)) + "\"}";

	var table = new MemoryTable();
	var book = new AccessBook(table, TimeSpan.Zero);
	var other = new AccessBook(table, TimeSpan.Zero);
	var now = DateTimeOffset.UtcNow; // not a fixed date: Forget reads the real clock, so a fixed one made this fail as soon as it was a day old
	var (key, secret, device) = (PubKey(), Secret(), Device());
	const string address = "203.0.113.77";

	// closed until the owner switches it on
	var closed = await book.RequestAsync(AccessRules.ClientKey(address), device, "Dave", "hi", key, secret, now);
	Check("while the form is off the relay says closed (403) and stores nothing", closed is { Status: 403, Error: "closed" } && (await table.QueryAsync("a")).Count == 0 && (await table.QueryAsync("ai")).Count == 0);
	await book.SetOpenAsync(true);
	await other.SyncAsync(now);
	Check("the owner's switch reaches another instance over the shared table", other.Open);
	await book.SetOpenAsync(false);
	await other.SyncAsync(now.AddSeconds(5));
	Check("and so does switching it off", !other.Open);
	await book.SetOpenAsync(true);
	await other.SyncAsync(now.AddSeconds(10));

	// what is refused
	var bad = new[] {
		await book.RequestAsync("c1", device, "", "x", key, secret, now),
		await book.RequestAsync("c1", device, "   ", "x", key, secret, now),
		await book.RequestAsync("c1", "short", "Dave", "x", key, secret, now),
		await book.RequestAsync("c1", device, "Dave", "x", "not-a-key", secret, now),
		await book.RequestAsync("c1", device, "Dave", "x", PubKey()[..86], secret, now),
		await book.RequestAsync("c1", device, "Dave", "x", key, "tiny", now),
		await book.RequestAsync("c1", device, "Dave", "x", B64u(new byte[65]), secret, now)
	};
	Check("no name, a bad device id, a bad or short public key (or not 0x04 first), a bad poll secret: all 400, nothing stored", bad.All(result => result.Status == 400 && result.Request is null) && (await table.QueryAsync("a")).All(row => row.Sk == "cfg"));

	// a good one
	var ask = await book.RequestAsync(AccessRules.ClientKey(address), device, "  Da\u0007ve\u202E  Jones <b>x</b> ", "Please\r\n\r\n\r\nlet me in \u200B", key, secret, now);
	Check("a request is taken (201) with a 16-hex id", ask is { Status: 201, Request: { } } && AccessRules.ValidId(ask.Request!.Id));
	Check("the name and note are cleaned (control and direction characters out, markup kept as text, 40 / 300 characters)", ask.Request is { Name: "Dave Jones <b>x</b>" } r && r.Note == "Please\n\nlet me in");
	Check("a long name and note are cut", (await book.RequestAsync("c9", Device(), new string('n', 99), new string('t', 999), PubKey(), Secret(), now)) is { Request: { } cut } && cut.Name.Length == AccessRules.MaxName && cut.Note.Length == AccessRules.MaxNote);

	var everything = string.Join("\n", (await table.QueryAsync("a")).Concat(await table.QueryAsync("ai")).SelectMany(row => row.Values.Select(value => value.ToString())));
	Check("the stored rows hold no poll secret and no address (only their hashes)", !everything.Contains(secret) && !everything.Contains(address) && everything.Contains(AccessRules.Hash("poll", secret)));

	// one at a time for each device
	Check("a second request from the same device while one waits is refused (409)", (await book.RequestAsync("c2", device, "Dave", "again", PubKey(), Secret(), now)).Status == 409);

	// the poll
	var wrong = await book.PollAsync(ask.Request!.Id, Secret(), now);
	Check("a wrong poll secret, a wrong id and junk all look the same: unknown", wrong.State == "unknown" && (await book.PollAsync("0000000000000000", secret, now)).State == "unknown" && (await book.PollAsync("../x", secret, now)).State == "unknown" && (await book.PollAsync(ask.Request.Id, "", now)).State == "unknown");
	Check("the right secret sees it pending, from any instance", (await book.PollAsync(ask.Request.Id, secret, now)).State == "pending" && (await other.PollAsync(ask.Request.Id, secret, now)).State == "pending");

	// the PC's side
	var waiting = await other.PendingAsync(now);
	Check("the PC sees what is waiting: name, note, the public key", waiting.Any(w => w.Id == ask.Request.Id && w.Name == "Dave Jones <b>x</b>" && w.PublicKey == key));

	// approve
	var good = Bundle();
	Check("a bundle that isn't {epk, n, ct} is refused", !await book.ApproveAsync(ask.Request.Id, "{\"link\":\"alxg1.AAAA\"}", now) && !await book.ApproveAsync(ask.Request.Id, "nope", now) && !await book.ApproveAsync(ask.Request.Id, good.Replace("\"epk\":\"" + good.Split('"')[3] + "\"", "\"epk\":\"AAAA\""), now) && !await book.ApproveAsync(ask.Request.Id, new string('x', 3000), now) && (await book.PollAsync(ask.Request.Id, secret, now)).State == "pending");
	Check("approving an unknown request does nothing", !await book.ApproveAsync("ffffffffffffffff", good, now));
	var padded = good.TrimEnd('}') + ",\"key\":\"alxr_made_up_key\"}";
	Check("the PC approves; anything beyond epk / n / ct is dropped", await book.ApproveAsync(ask.Request.Id, padded, now) && (await book.PollAsync(ask.Request.Id, secret, now)) is { State: "approved", Bundle: { } stored } && !stored.Contains("alxr_made_up_key") && stored.Contains("\"ct\""));
	Check("it can't be approved twice, or denied after", !await book.ApproveAsync(ask.Request.Id, good, now) && !await book.DenyAsync(ask.Request.Id, false, now));
	Check("an approved request is no longer waiting for the PC", (await other.PendingAsync(now)).All(w => w.Id != ask.Request.Id));
	Check("the visitor can fetch it again (a lost answer) until they say they have it", (await other.PollAsync(ask.Request.Id, secret, now.AddHours(1))).State == "approved");
	Check("someone else can't throw it away; the right secret can", !await book.ForgetAsync(ask.Request.Id, Secret()) && await book.ForgetAsync(ask.Request.Id, secret) && (await book.PollAsync(ask.Request.Id, secret, now)).State == "unknown");
	Check("a decided one the visitor never fetched is gone after 24 hours", await Decided(true) && await Decided(false));

	async Task<bool> Decided(bool approve) {
		var d = Device();
		var s = Secret();
		var made = (await book.RequestAsync("c" + d, d, "Pat", "", PubKey(), s, now)).Request!;

		if (approve) { await book.ApproveAsync(made.Id, Bundle(), now); } else { await book.DenyAsync(made.Id, false, now); }

		return (await book.PollAsync(made.Id, s, now.AddHours(23))).State is "approved" or "declined" && (await book.PollAsync(made.Id, s, now.AddHours(25))).State == "unknown";
	}

	// deny, block
	var (d2, s2) = (Device(), Secret());
	var second = (await book.RequestAsync("c3", d2, "Sam", "", PubKey(), s2, now)).Request!;
	Check("a denied request says declined once, then is gone", await book.DenyAsync(second.Id, false, now) && (await book.PollAsync(second.Id, s2, now)).State == "declined" && (await book.PollAsync(second.Id, s2, now)).State == "unknown");
	Check("after a plain denial the same device may ask again", (await book.RequestAsync("c3", d2, "Sam", "", PubKey(), Secret(), now)).Status == 201);
	var (d3, s3) = (Device(), Secret());
	var third = (await book.RequestAsync("c4", d3, "Troll", "", PubKey(), s3, now)).Request!;
	Check("block: denied, and that device is turned away (429) for a while", await book.DenyAsync(third.Id, true, now) && (await book.RequestAsync("c4", d3, "Troll", "", PubKey(), Secret(), now.AddHours(1))).Status == 429);
	Check("not other devices, and not for ever (7 days)", (await book.RequestAsync("c5", Device(), "Kind", "", PubKey(), Secret(), now.AddHours(1))).Status == 201 && (await book.RequestAsync("c4", d3, "Troll", "", PubKey(), Secret(), now.AddDays(8))).Status == 201);

	// limits
	var limited = 0;
	var open0 = new AccessBook(new MemoryTable(), TimeSpan.Zero);
	await open0.SetOpenAsync(true);

	for (var i = 0; i < 8 && limited == 0; i++) {
		limited = (await open0.RequestAsync("same-client", Device(), "P" + i, "", PubKey(), Secret(), now)).Status == 429 ? i + 1 : 0;
	}

	Check($"one address may ask {AccessRules.PerClientPerHour} times an hour: the next is 429", limited == AccessRules.PerClientPerHour + 1, $"first refusal at {limited}");
	Check("another address is not held back, and an hour later the first one may ask again", (await open0.RequestAsync("other-client", Device(), "Q", "", PubKey(), Secret(), now)).Status == 201 && (await open0.RequestAsync("same-client", Device(), "R", "", PubKey(), Secret(), now.AddMinutes(61))).Status == 201);

	var crowd = new AccessBook(new MemoryTable(), TimeSpan.Zero);
	await crowd.SetOpenAsync(true);
	var made50 = 0;

	for (var i = 0; i < AccessRules.MaxPending; i++) {
		made50 += (await crowd.RequestAsync("client-" + i, Device(), "N" + i, "", PubKey(), Secret(), now)).Status == 201 ? 1 : 0;
	}

	Check($"{AccessRules.MaxPending} may wait; the next is turned away (503)", made50 == AccessRules.MaxPending && (await crowd.RequestAsync("client-new", Device(), "Late", "", PubKey(), Secret(), now)).Status == 503);
	Check("a pending request that nobody decided runs out after 7 days (the PC no longer sees it, the visitor is told to ask again)", (await crowd.PendingAsync(now.AddDays(8))).Count == 0 && (await crowd.PendingAsync(now.AddDays(6))).Count == AccessRules.MaxPending);

	// the bundle rules on their own
	Check("a bundle's shape: three fields, the right sizes", AccessRules.CleanBundle(Bundle()) is not null && AccessRules.CleanBundle("[]") is null && AccessRules.CleanBundle("{\"epk\":1,\"n\":2,\"ct\":3}") is null && AccessRules.CleanBundle(null) is null);
	Check("a public key must be a 65-byte point starting with 4", AccessRules.ValidPublicKey(PubKey()) && !AccessRules.ValidPublicKey(B64u(new byte[65])) && !AccessRules.ValidPublicKey(B64u(RandomNumberGenerator.GetBytes(33))) && !AccessRules.ValidPublicKey(null));

	// a table that is down: no request is taken, nothing throws out of the poll
	var down = new AccessBook(new Broken(), TimeSpan.Zero);
	await down.SyncAsync(now);
	Check("a table that can't be reached doesn't open the form or throw from a sync", !down.Open);
}

async Task FileStore() {
	Console.WriteLine("\n== the table on this PC's disk (a relay run at home) ==");
	var folder = Path.Combine(Path.GetTempPath(), "alx-filetable-" + Guid.NewGuid().ToString("N")[..8]);
	Directory.CreateDirectory(folder);
	var file = Path.Combine(folder, "relay-table.json");
	var notes = new List<string>();
	string B64u(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
	var future = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds();
	var past = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();

	try {
		// what is written, and what comes back
		using (var table = new FileTable(file, notes.Add)) {
			Check("a new table starts empty and makes no file yet", table.Loaded == 0 && !File.Exists(file));
			await table.PutAsync("g", "k:one", new Dictionary<string, object> { ["label"] = "Dave", ["hash"] = "abc", ["n"] = 3.5 }, future);
			await table.PutAsync("a", "r:1", new Dictionary<string, object> { ["name"] = "Sam", ["at"] = 1700000000123.0 });
			await table.AddAsync("u", "2026-12", new Dictionary<string, double> { ["rq"] = 40, ["bo"] = 1234567.5 });
			await table.AddAsync("u", "2026-12", new Dictionary<string, double> { ["rq"] = 2 });
			await table.UpdateAsync("m", "relay", new Dictionary<string, object> { ["rv"] = "k1,k2" });
			Check("PutIfAbsent still says no for a row that is there", !await table.PutIfAbsentAsync("a", "r:1", new Dictionary<string, object> { ["name"] = "Other" }) && (await table.GetAsync("a", "r:1"))!.S("name") == "Sam");
			await table.PutAsync("c", "cmd:1", new Dictionary<string, object> { ["body"] = "never written" });
			await table.PutAsync("s", "chan", new Dictionary<string, object> { ["v"] = "never written either" });
			await table.PutAsync("g", "k:gone", new Dictionary<string, object> { ["label"] = "Past" }, past);
			await table.DeleteAsync("g", "k:gone");
		}

		Check("closing writes the file, without a temporary one left behind", File.Exists(file) && !File.Exists(file + ".tmp"));
		var text = File.ReadAllText(file);
		Check("the short-lived partitions (commands, state) are not written", !text.Contains("never written") && !text.Contains("\"c\"") && !text.Contains("\"s\""));

		using (var again = new FileTable(file, notes.Add)) {
			var one = await again.GetAsync("g", "k:one");
			Check("a row comes back as it was: text, a number, its time to live", one is not null && one.S("label") == "Dave" && one.S("hash") == "abc" && one.D("n") == 3.5 && one.L("ttl") == future);
			Check("a big number and a sum come back exactly", (await again.GetAsync("a", "r:1"))!.L("at") == 1700000000123 && (await again.GetAsync("u", "2026-12"))!.D("rq") == 42 && (await again.GetAsync("u", "2026-12"))!.D("bo") == 1234567.5);
			Check("the relay's own notes come back", (await again.GetAsync("m", "relay"))!.S("rv") == "k1,k2");
			Check("what was never written is not there", await again.GetAsync("c", "cmd:1") is null && await again.GetAsync("s", "chan") is null && await again.GetAsync("g", "k:gone") is null);
			Check("a query still lists a partition, sort key ascending", (await again.QueryAsync("g")).Select(row => row.Sk).SequenceEqual(["k:one"]) && again.Loaded == 4);
			await again.AddAsync("u", "2026-12", new Dictionary<string, double> { ["rq"] = 8 });
		}

		using (var third = new FileTable(file, notes.Add)) {
			Check("a count goes on from where it was (42 + 8)", (await third.GetAsync("u", "2026-12"))!.D("rq") == 50);
		}

		// a row whose time has passed is not brought back
		await File.WriteAllTextAsync(file, "{\"v\":1,\"rows\":[{\"pk\":\"g\",\"sk\":\"k:old\",\"label\":\"Old\",\"ttl\":" + past + "},{\"pk\":\"g\",\"sk\":\"k:new\",\"label\":\"New\",\"ttl\":" + future + "},{\"pk\":\"zz\",\"sk\":\"x\",\"label\":\"Unknown partition\"},{\"sk\":\"no-pk\"}]}");

		using (var timed = new FileTable(file, notes.Add)) {
			Check("a row past its time, one in an unknown partition and one with no key are left out", await timed.GetAsync("g", "k:old") is null && await timed.GetAsync("zz", "x") is null && (await timed.GetAsync("g", "k:new"))!.S("label") == "New" && timed.Loaded == 1);
		}

		// it writes by itself a moment after a change, and when the relay stops
		File.Delete(file);
		File.Delete(file + ".bak");

		using (var live = new FileTable(file, notes.Add)) {
			await live.PutAsync("g", "k:two", new Dictionary<string, object> { ["label"] = "Erin" });
			Check("nothing is written the instant a row changes (a burst is one write)", !File.Exists(file));
			var waited = Stopwatch.StartNew();

			while (!File.Exists(file) && waited.Elapsed < TimeSpan.FromSeconds(8)) {
				await Task.Delay(100);
			}

			Check("a moment later (about two seconds) the file is there without the relay being closed", File.Exists(file) && waited.Elapsed < TimeSpan.FromSeconds(6), $"{waited.Elapsed.TotalSeconds:0.0} s");
			await live.PutAsync("g", "k:three", new Dictionary<string, object> { ["label"] = "Fay" });
			await live.PutAsync("c", "cmd:2", new Dictionary<string, object> { ["body"] = "x" });
		}

		Check("closing writes what was still waiting; the file before it is kept as .bak", File.ReadAllText(file).Contains("Fay") && File.Exists(file + ".bak") && File.ReadAllText(file + ".bak").Contains("Erin") && !File.ReadAllText(file + ".bak").Contains("Fay"));

		// a damaged file
		File.WriteAllText(file, "{ this is not json");

		using (var recovered = new FileTable(file, notes.Add)) {
			Check("a damaged file: the copy before it is used, and the damaged one is set aside", (await recovered.GetAsync("g", "k:two")) is not null && await recovered.GetAsync("g", "k:three") is null && Directory.GetFiles(folder, "relay-table.json.damaged-*").Length == 1 && notes.Any(note => note.Contains("damaged")));
		}

		File.WriteAllText(file, "[1,2,3]");
		File.WriteAllText(file + ".bak", "{\"v\":1}");

		using (var empty = new FileTable(file, notes.Add)) {
			Check("both files damaged (or not table files at all): it starts empty instead of failing, and keeps both for a look", empty.Loaded == 0 && (await empty.QueryAsync("g")).Count == 0 && Directory.GetFiles(folder, "relay-table.json*.damaged-*").Length >= 2);
			await empty.PutAsync("g", "k:fresh", new Dictionary<string, object> { ["label"] = "Gil" });
		}

		using (var fresh = new FileTable(file, notes.Add)) {
			Check("and then works as new", (await fresh.GetAsync("g", "k:fresh")) is not null);
		}

		// a place it can't write to
		var blocker = Path.Combine(folder, "blocker");
		File.WriteAllText(blocker, "a file where a folder should be");
		var stuck = new FileTable(Path.Combine(blocker, "relay-table.json"), notes.Add);
		await stuck.PutAsync("g", "k:x", new Dictionary<string, object> { ["label"] = "Held in memory" });
		stuck.Dispose();
		Check("a table file that can't be written never throws: the relay carries on from memory", (await stuck.GetAsync("g", "k:x"))!.S("label") == "Held in memory" && notes.Any(note => note.Contains("could not be written")));

		// the books over it: what a restart must not lose
		var bookFile = Path.Combine(folder, "books.json");
		var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
		var key = B64u(new byte[] { 4 }.Concat(RandomNumberGenerator.GetBytes(64)).ToArray());
		var poll = B64u(RandomNumberGenerator.GetBytes(32));
		var device = Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant();
		string asked;

		using (var table = new FileTable(bookFile, notes.Add)) {
			var guests = new SharedGuestBook(table, null, TimeSpan.Zero, TimeSpan.Zero);
			await guests.SetKeysAsync([new GuestKey("dave1a", "Dave", B64u(SHA256.HashData(RandomNumberGenerator.GetBytes(32))), null)]);
			await guests.SetNameAsync("dave1a", "Dave Jones", now);
			var posted = await guests.PostRequestAsync("dave1a", "other", "please add a candy", now);
			var access = new AccessBook(table, TimeSpan.Zero);
			await access.SetOpenAsync(true);
			var made = await access.RequestAsync(AccessRules.ClientKey("203.0.113.9"), device, "Sam", "from the next door", key, poll, now);
			asked = made.Request?.Id ?? "";
			Check("people, names, requests and an access request are taken", posted.Request is not null && asked.Length == 16);
		}

		var stored = File.ReadAllText(bookFile);
		Check("the file holds a hash of the poll secret, never the secret itself", !stored.Contains(poll) && stored.Contains(AccessRules.Hash("poll", poll)));

		using (var table = new FileTable(bookFile, notes.Add)) {
			var guests = new SharedGuestBook(table, null, TimeSpan.Zero, TimeSpan.Zero);
			await guests.SyncAsync(now);
			var access = new AccessBook(table, TimeSpan.Zero);
			await access.SyncAsync(now);
			Check("after a restart: the friend's key hash and name are still known", guests.Keys.Select(item => item.Id).SequenceEqual(["dave1a"]) && (await guests.ProfileAsync("dave1a"))?.Name == "Dave Jones");
			Check("after a restart: what the friend wrote is still waiting for the PC", (await guests.RequestsAsync(now)).Any(item => item.Text == "please add a candy"));
			Check("after a restart: the form is still switched on and the request still waits", access.Open && (await access.PendingAsync(now)).Any(item => item.Id == asked && item.Name == "Sam"));
			Check("after a restart: the person's poll secret still opens their request, a wrong one doesn't", (await access.PollAsync(asked, poll, now)).State == "pending" && (await access.PollAsync(asked, B64u(RandomNumberGenerator.GetBytes(32)), now)).State == "unknown");
		}
	}
	finally {
		try {
			Directory.Delete(folder, true);
		}
		catch (IOException) {
		}
	}
}

await Contract("in-memory stores", options => Task.FromResult(InMemory(options)), real: false);
await Contract("shared stores over a fake table (one instance)", options => Task.FromResult(OverTable(new MemoryTable(), options)), real: false);
await Instances("fake table", () => Task.FromResult<IRelayTable>(new MemoryTable()));
await Themes();
await Access();
await FileStore();
var fileFolders = new List<string>();
IRelayTable NewFileTable() {
	var folder = Path.Combine(Path.GetTempPath(), "alx-filetable-" + Guid.NewGuid().ToString("N")[..8]);
	fileFolders.Add(folder);
	return new FileTable(Path.Combine(folder, "relay-table.json"));
}

await Contract("shared stores over a table file on disk (one instance)", options => Task.FromResult(OverTable(NewFileTable(), options)), real: false);
await Instances("table file on disk", () => Task.FromResult(NewFileTable()));
await Guests("in-memory book", taken => new GuestBook(taken), null);
var guestTable = new MemoryTable();
await Guests("shared book over a fake table (two instances)", taken => new SharedGuestBook(guestTable, taken, TimeSpan.Zero, TimeSpan.Zero), taken => new SharedGuestBook(guestTable, taken, TimeSpan.Zero, TimeSpan.Zero));
var guestFile = NewFileTable();
await Guests("shared book over a table file on disk (two instances)", taken => new SharedGuestBook(guestFile, taken, TimeSpan.Zero, TimeSpan.Zero), taken => new SharedGuestBook(guestFile, taken, TimeSpan.Zero, TimeSpan.Zero));

foreach (var folder in fileFolders) {
	try {
		Directory.Delete(folder, true);
	}
	catch (IOException) {
	}
}

if (Environment.GetEnvironmentVariable("ALX_TEST_TABLE") is { Length: > 0 } name) {
	if (!name.EndsWith("-test", StringComparison.Ordinal)) {
		Console.WriteLine($"\nALX_TEST_TABLE={name}: refused - the test empties its table, and only a table whose name ends in \"-test\" may be emptied.");
		fail++;
	}
	else {
		var real = DynamoTable.Connect(name, Environment.GetEnvironmentVariable("ALX_TEST_REGION") ?? "");

		async Task<IRelayTable> Emptied() {
			await Emptier.Empty(name, Environment.GetEnvironmentVariable("ALX_TEST_REGION") ?? "");
			return real;
		}

		await Contract($"shared stores over the real DynamoDB table {name} (one instance)", async options => OverTable(await Emptied(), options), real: true);
		await Instances($"real DynamoDB table {name}", Emptied);
		var guestReal = await Emptied();
		await Guests($"real DynamoDB table {name}", taken => new SharedGuestBook(guestReal, taken, TimeSpan.Zero, TimeSpan.Zero), taken => new SharedGuestBook(guestReal, taken, TimeSpan.Zero, TimeSpan.Zero));
		await Emptier.Empty(name, Environment.GetEnvironmentVariable("ALX_TEST_REGION") ?? "");
	}
}
else {
	Console.WriteLine("\n(the real DynamoDB table was not tested: set ALX_TEST_TABLE=<name>-test and sign in with the AWS CLI to include it)");
}

Console.WriteLine($"\n{pass} passed, {fail} failed.");
return fail == 0 ? 0 : 1;

sealed record Node(IStateChannels State, ICommandQueue Commands, IRelayState Relay, SharedUsage? Usage, UsageMeter Meter);

// A table that is down.
sealed class Broken : IRelayTable {
	private static IOException Down() => new("the table can't be reached");

	public Task<Row?> GetAsync(string pk, string sk, bool consistent = false, CancellationToken token = default) => Task.FromException<Row?>(Down());

	public Task<IReadOnlyList<Row>> QueryAsync(string pk, bool consistent = true, CancellationToken token = default) => Task.FromException<IReadOnlyList<Row>>(Down());

	public Task PutAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0) => Task.FromException(Down());

	public Task<bool> PutIfAbsentAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0) => Task.FromException<bool>(Down());

	public Task<Row?> UpdateAsync(string pk, string sk, IReadOnlyDictionary<string, object> set, Condition? when = null, long ttlSeconds = 0) => Task.FromException<Row?>(Down());

	public Task<Row> AddAsync(string pk, string sk, IReadOnlyDictionary<string, double> add, long ttlSeconds = 0) => Task.FromException<Row>(Down());

	public Task DeleteAsync(string pk, string sk) => Task.FromException(Down());
}
