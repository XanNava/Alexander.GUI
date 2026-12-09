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
}

// --- run ---------------------------------------------------------------------------------------------------------------------
await Contract("in-memory stores", options => Task.FromResult(InMemory(options)), real: false);
await Contract("shared stores over a fake table (one instance)", options => Task.FromResult(OverTable(new MemoryTable(), options)), real: false);
await Instances("fake table", () => Task.FromResult<IRelayTable>(new MemoryTable()));
await Guests("in-memory book", taken => new GuestBook(taken), null);
var guestTable = new MemoryTable();
await Guests("shared book over a fake table (two instances)", taken => new SharedGuestBook(guestTable, taken, TimeSpan.Zero, TimeSpan.Zero), taken => new SharedGuestBook(guestTable, taken, TimeSpan.Zero, TimeSpan.Zero));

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
