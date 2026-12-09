using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

using Alexander.ProxyServer;

using Microsoft.Extensions.FileProviders;

#if LAMBDA_HOST
using Amazon.Lambda.AspNetCoreServer.Hosting;
#endif

// Alexander.ProxyServer: the relay between Alexander on the PC and the phone app. See README.md.
//
//   PC (agent)  --PUT  /v1/state/{channel}-->   relay   <--GET  /v1/state/{channel}--   phone   state going up
//   PC (agent)  <--GET /v1/agent/next-------    relay   ---POST /v1/commands------->    phone   commands coming down
//   PC (agent)  --POST /v1/agent/result/{id}->  relay   <--GET  /v1/commands/{id}-----  phone   and their answers
//
// Everything is authenticated with an access key (Authorization: Bearer alxr_...); a request without one gets 401 and nothing
// else. The relay holds no truth of its own: the latest state and the queue of commands live in memory (one instance) or in a
// DynamoDB table every instance shares (Relay__Store, see Storage\), and the PC pushes again when the relay has lost them. It
// counts what it uses and says so (X-Alexander-Limit) so the PC and the phone can move to the next target before the host cuts
// this one off.
const string Version = "1.0.0";

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel => {
	kestrel.AddServerHeader = false;
	kestrel.Limits.MaxRequestBodySize = 300_000;
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);

if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port && Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is null) {
	builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

#if LAMBDA_HOST
// A Lambda Function URL delivers the API Gateway HTTP API payload format 2.0 (AWS docs, "Invoking Lambda function URLs"): HttpApi.
builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi);
#endif

var options = builder.Configuration.GetSection(RelayOptions.Section).Get<RelayOptions>() ?? new RelayOptions();
var keys = new ApiKeys(options.KeysJson, out var keyProblem);
var meter = new UsageMeter(options);
var log = new RequestLog(options);
var throttle = new Throttle();

// What the relay remembers: this process's memory, or a table every instance shares (Relay__Store). Past this line the program
// only knows the interfaces.
var stores = RelayStores.Create(options, meter, text => log.Event(text));
var state = stores.State;
var commands = stores.Commands;
var relay = stores.Relay;
var usageSync = stores.Usage;
var guestBook = stores.Guests;
var revokedSeen = 0L;
var guestsSeen = 0L;

var origins = RelayOptions.List(options.AllowedOrigins).Select(Http.Origin).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
var peers = RelayOptions.List(options.Peers).Select(Http.Origin).OfType<string>().ToArray();
var csp = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'" + string.Concat(origins.Select(origin => " " + origin))
	+ "; manifest-src 'self'; worker-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

var usageFile = options.DataDir.Length > 0 ? Path.Combine(options.DataDir, "usage.json") : null;
var webRoot = FindWebRoot(options.WebRoot);

if (usageFile is not null) {
	meter.Load(usageFile);
}

var app = builder.Build();
using var saver = usageFile is null ? null : new Timer(_ => meter.SaveIfChanged(usageFile), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
app.Lifetime.ApplicationStopping.Register(() => {
	if (usageFile is not null) {
		meter.SaveIfChanged(usageFile);
	}
});

log.Event($"start {Version} name={options.Name} keys={keys.Count} period={options.Period} web={(webRoot is null ? "none" : "yes")} maxWait={options.MaxWaitSeconds}s store={(relay.Shared ? "dynamodb:" + options.Table : "memory")}");

if (keyProblem.Length > 0) {
	log.Event(keyProblem);
}

if (options.StopPercent <= options.NearPercent) {
	log.Event("StopPercent should be larger than NearPercent");
}

// --- the gate: security headers, CORS, the limit check, the meter and the log ------------------------------------------

app.Use(async (context, next) => {
	var path = context.Request.Path.Value ?? "/";

	// The host's health probe: no key, no meter, no log line (it would be most of the log).
	if (path == "/healthz") {
		context.Response.Headers.CacheControl = "no-store";
		context.Response.ContentType = "text/plain";
		await context.Response.WriteAsync("ok");
		return;
	}

	var start = meter.Now;
	var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
	var ip = Http.ClientIp(context, options.TrustProxy);
	string? note = null;

	try {
		var headers = context.Response.Headers;
		headers["X-Content-Type-Options"] = "nosniff";
		headers["Referrer-Policy"] = "no-referrer";
		headers["Content-Security-Policy"] = csp;
		headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";

		if (Http.IsHttps(context, options.TrustProxy)) {
			headers["Strict-Transport-Security"] = "max-age=31536000";
		}

		if (path.StartsWith("/v1/", StringComparison.Ordinal) || path == "/relay.json") {
			headers.CacheControl = "no-store";
		}

		if (HandleCors(context)) {
			return;
		}

		// A shared store: take in what the other instances counted, saw and decided (each is a visit at most every few seconds).
		if (usageSync is not null) {
			await usageSync.SyncAsync(start, TimeSpan.FromSeconds(10));
		}

		await relay.SyncAsync(start);
		await guestBook.SyncAsync(start);
		ApplyRevoked();
		ApplyGuests();

		var usage = meter.Snapshot();
		headers["X-Alexander-Limit"] = usage.Level;
		headers["X-Alexander-Reset"] = Http.Iso(usage.ResetAt);

		if (usage.Level != UsageMeter.Ok && peers.Length > 0) {
			headers["X-Alexander-Next"] = string.Join(',', peers);
		}

		if (usage.Level == UsageMeter.Over && !StillAnswered(path)) {
			note = "over limit: " + usage.Worst;
			headers.RetryAfter = Math.Max(60, (int)(usage.ResetAt - meter.Now).TotalSeconds).ToString();
			await Http.Reply(context, 429, new { error = "this relay is at its limit", limit = usage.Level, meter = usage.Worst, resetAt = usage.ResetAt, next = peers });
			return;
		}

		await next(context);
	}
	catch (OperationCanceledException) {
		note = "aborted";
	}
	catch (BadHttpRequestException exception) {
		note = "bad request";

		if (!context.Response.HasStarted) {
			await Http.Reply(context, exception.StatusCode, new { error = "bad request" });
		}
	}
	catch (Exception exception) {
		note = "error " + exception.GetType().Name;

		if (!context.Response.HasStarted) {
			context.Response.Headers.Remove("Content-Length");
			await Http.Reply(context, 500, new { error = "server error" });
		}
	}
	finally {
		var end = meter.Now;
		var sent = context.Items.TryGetValue("out", out var counted) && counted is long bytes ? bytes : context.Response.ContentLength ?? 0;
		meter.Record(start, end, context.Request.ContentLength ?? 0, sent);

		// Tell a shared store who was just seen (it only writes when that is news; it never throws).
		await relay.SyncAsync(end);

		if (context.Items.TryGetValue("note", out var said) && said is string text) {
			note = note is null ? text : note + "; " + text;
		}

		log.Add(new LogEntry(end, id, context.Request.Method, Http.Route(path), context.Response.StatusCode, (int)(end - start).TotalMilliseconds,
			context.Items.TryGetValue("key", out var key) && key is string keyId ? keyId : "-", RequestLog.Mask(ip), context.Request.ContentLength ?? 0, sent, note));
	}
});

if (webRoot is not null) {
	app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = new PhysicalFileProvider(webRoot) });
	app.UseStaticFiles(new StaticFileOptions {
		FileProvider = new PhysicalFileProvider(webRoot),
		ServeUnknownFileTypes = false,
		OnPrepareResponse = response => response.Context.Response.Headers.CacheControl = "no-cache"
	});
}

// Routing after the files: with routing first, "/" would already belong to the catch-all route below and the files would be skipped.
app.UseRouting();

// --- open: what a phone asks before it has a key ----------------------------------------------------------------------

app.MapGet("/relay.json", context => Http.Reply(context, 200, new { relay = true, name = options.Name, version = Version }));

// The page a friend opens (the link the owner gives them is /friend#<code>: the code stays in the fragment, so it never reaches this server or its log).
// Its script, friend.js, is served with the other files; nothing here knows who is asking.
app.MapGet("/friend", async context => {
	var file = webRoot is null ? null : Path.Combine(webRoot, "friend.html");

	if (file is null || !File.Exists(file)) {
		await Http.NoContent(context, 404);
		return;
	}

	context.Response.ContentType = "text/html; charset=utf-8";
	context.Response.Headers.CacheControl = "no-cache";
	await context.Response.SendFileAsync(file);
});

// --- both: where this relay stands ------------------------------------------------------------------------------------

app.MapGet("/v1/status", async context => {
	if (await Authorize(context, Scopes.All) is not { } who) {
		return;
	}

	var now = meter.Now;
	NotePhone(who, now);

	// The numbers shown here are the whole relay's: look at the shared total again if it is older than a few seconds.
	if (usageSync is not null) {
		await usageSync.SyncAsync(now, TimeSpan.FromSeconds(5));
	}

	var usage = meter.Snapshot();
	var last = relay.LastAgent;
	var (pending, taken) = await commands.CountsAsync();

	// A friend sees where the relay stands and its own channel - not the other friends' channels (their ids), nor the queue.
	var channels = await state.VersionsAsync();

	if (who.IsGuestOnly()) {
		channels = channels.Where(pair => pair.Key == "share-" + who.Id).ToDictionary(pair => pair.Key, pair => pair.Value);
	}

	await Http.Reply(context, 200, new {
		name = options.Name,
		version = Version,
		now = Http.Iso(now),
		uptimeS = (int)(now - relay.Started).TotalSeconds,
		agent = new { online = relay.AgentOnline(now), lastSeen = last is { } at ? Http.Iso(at) : null, ageS = last is { } seen ? (int?)(now - seen).TotalSeconds : null },
		limit = new { level = usage.Level, worst = usage.Worst, period = usage.Period, resetAt = Http.Iso(usage.ResetAt), meters = usage.Meters },
		next = peers,
		handoff = relay.Handoff,
		maxWaitS = options.MaxWaitSeconds,
		pollHintMs = relay.PollHintMs(now),
		// How often the PC looks for commands while nobody is using the app: what a phone's first command may have to wait for.
		idlePollS = options.IdlePollSeconds,
		channels,
		queue = who.IsGuestOnly() ? null : new { pending, taken },
		// Where the relay keeps its state: "memory" (this instance) or "dynamodb" (shared by every instance).
		store = relay.Shared ? "dynamodb" : "memory"
	});
});

// --- the phone: state ---------------------------------------------------------------------------------------------------

// GET /v1/state/{channel}[?since=<version>&wait=<seconds>] - the newest state; with `since`, only if newer (204 = nothing new).
app.MapGet("/v1/state/{channel}", async context => {
	if (await Authorize(context, Scopes.Read, Scopes.Agent, Scopes.Admin, Scopes.Guest) is not { } who) {
		return;
	}

	var name = (string?)context.Request.RouteValues["channel"] ?? "";

	if (!StateRules.ValidName(name)) {
		await Http.Reply(context, 400, new { error = "bad channel name" });
		return;
	}

	// A friend reads one channel: the one the PC fills with what was shared with them. Every other channel (and every other friend's) is not theirs.
	if (who.IsGuestOnly() && name != "share-" + who.Id) {
		context.Items["note"] = "not a friend's channel";
		await Http.Reply(context, 403, new { error = "this key can't read that" });
		return;
	}

	NotePhone(who, meter.Now);
	var since = long.TryParse(context.Request.Query["since"], out var version) ? version : 0;
	var wait = Http.Wait(context, options.MaxWaitSeconds);
	var entry = wait > TimeSpan.Zero ? await state.WaitAsync(name, since, wait, context.RequestAborted) : await state.GetAsync(name, since);

	if (entry is null) {
		await (wait > TimeSpan.Zero ? Http.NoContent(context) : Http.Reply(context, 404, new { error = "the PC hasn't sent this yet" }));
		return;
	}

	if (since > 0 && entry.Version <= since) {
		await Http.NoContent(context);
		return;
	}

	await Http.Raw(context, 200, $"{{\"version\":{entry.Version},\"at\":\"{Http.Iso(entry.At)}\",\"data\":{entry.Json}}}");
});

// --- the phone: commands ------------------------------------------------------------------------------------------------

app.MapPost("/v1/commands", async context => {
	if (await Authorize(context, Scopes.Command, Scopes.Guest) is not { } who) {
		return;
	}

	var now = meter.Now;
	NotePhone(who, now);
	var text = await Http.Body(context, CommandLimits.MaxBodyChars + 2000);
	JsonElement body;

	try {
		body = default;

		if (text is not null) {
			using var document = JsonDocument.Parse(text);
			body = document.RootElement.Clone();
		}
	}
	catch (JsonException) {
		body = default;
	}

	if (body.ValueKind != JsonValueKind.Object) {
		await Http.Reply(context, 400, new { error = "send a JSON object" });
		return;
	}

	string Text(string name) => body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

	var method = Text("method").ToUpperInvariant();
	var path = Text("path");
	var query = Text("query");
	var commandBody = Text("body");
	var nonce = Text("nonce");
	var sig = Text("sig");
	var ts = body.TryGetProperty("ts", out var stamp) && stamp.ValueKind == JsonValueKind.Number && stamp.TryGetInt64(out var seconds) ? seconds : 0;

	var problem =
		method is not ("GET" or "POST" or "PATCH" or "PUT" or "DELETE") ? "bad method"
		: !Regex.IsMatch(path, @"^/v1/[A-Za-z0-9._~/%-]{1,420}$") || path.Contains("..", StringComparison.Ordinal) ? "bad path"
		: !Regex.IsMatch(query, @"^[A-Za-z0-9._~%&=+-]{0,300}$") ? "bad query"
		: commandBody.Length > CommandLimits.MaxBodyChars ? "body too big"
		: !Regex.IsMatch(nonce, @"^[A-Za-z0-9_-]{8,64}$") ? "bad nonce"
		: !Regex.IsMatch(sig, @"^[A-Za-z0-9_-]{20,128}$") ? "bad signature shape"
		: Math.Abs(ts - now.ToUnixTimeSeconds()) > 86_400 ? "bad time"
		: null;

	if (problem is not null) {
		context.Items["note"] = problem;
		await Http.Reply(context, 400, new { error = problem });
		return;
	}

	// A friend can queue only what is addressed to the friends' door on the PC (/v1/guest/...). The PC checks the signature (the friend's own
	// secret) and what was shared before it does anything, but the relay doesn't even carry anything else for them.
	if (who.IsGuestOnly() && (method != "POST" || !path.StartsWith("/v1/guest/", StringComparison.Ordinal))) {
		context.Items["note"] = "friend command outside /v1/guest/";
		await Http.Reply(context, 403, new { error = "this key can't do that" });
		return;
	}

	var (command, duplicate, error) = await commands.EnqueueAsync(who.Id, method, path, query, commandBody, nonce, ts, sig, now);

	// A friend who sends something wants the PC's answer soon: that is "someone looking" like a phone (the queue holds at most MaxPerKey commands
	// per key, and the PC's guest limits refuse what comes too often, so this is no way to keep the PC awake for nothing).
	if (who.IsGuestOnly() && command is not null) {
		relay.PhoneSeen(now);
	}

	if (command is null) {
		context.Items["note"] = "queue full";
		context.Response.Headers.RetryAfter = "15";
		await Http.Reply(context, 429, new { error });
		return;
	}

	await Http.Reply(context, duplicate ? 200 : 202, new { id = command.Id, expiresAt = Http.Iso(command.Expires), duplicate });
});

app.MapGet("/v1/commands/{id}", async context => {
	if (await Authorize(context, Scopes.Command, Scopes.Read, Scopes.Admin, Scopes.Guest) is not { } who) {
		return;
	}

	NotePhone(who, meter.Now);
	var wait = Http.Wait(context, options.MaxWaitSeconds);

	// (A key that isn't the admin's reads only the commands it queued itself: GetAsync is given who.Id. That is what keeps one friend out of another's answers.)
	var status = await commands.GetAsync((string?)context.Request.RouteValues["id"] ?? "", who.Id, who.Has(Scopes.Admin), wait, context.RequestAborted);

	if (status is null) {
		await Http.Reply(context, 404, new { error = "no such command (it may have expired and been forgotten)" });
		return;
	}

	var result = status.ResultJson is { } json ? $",\"status\":{status.HttpStatus},\"result\":{json}" : "";
	await Http.Raw(context, 200, $"{{\"id\":\"{status.Id}\",\"state\":\"{status.State}\",\"expiresAt\":\"{Http.Iso(status.Expires)}\"{result}}}");
});

// --- a friend: who am I, and my name ------------------------------------------------------------------------------------
// (A friend's other doors: GET /v1/state/share-<own id>, GET /v1/status, and POST /v1/commands for /v1/guest/... - see above.)

app.MapGet("/v1/guest/me", async context => {
	if (await Authorize(context, Scopes.Guest) is not { } who) {
		return;
	}

	var profile = await guestBook.ProfileAsync(who.Id);
	await Http.Reply(context, 200, new { id = who.Id, label = who.Label, name = profile?.Name ?? "", channel = "share-" + who.Id });
});

// PUT /v1/guest/me  {"name": "Dave"} - free text from a stranger: cleaned (control and format characters out, 24 characters), rate-limited
// (5 changes an hour), kept as a label for the owner's list. It is never what lets anyone in: the key is.
app.MapPut("/v1/guest/me", async context => {
	if (await Authorize(context, Scopes.Guest) is not { } who) {
		return;
	}

	string? given = null;

	try {
		using var document = JsonDocument.Parse(await Http.Body(context, 600) ?? "");
		given = document.RootElement.TryGetProperty("name", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null;
	}
	catch (JsonException) {
		given = null;
	}

	var (name, error) = await guestBook.SetNameAsync(who.Id, given ?? "", meter.Now);

	if (name is null) {
		var tooMany = error is not null && error.StartsWith("too many", StringComparison.Ordinal);
		context.Items["note"] = "name refused";

		if (tooMany) {
			context.Response.Headers.RetryAfter = "600";
		}

		await Http.Reply(context, tooMany ? 429 : 400, new { error });
		return;
	}

	await Http.Reply(context, 200, new { name });
});

// --- the PC: state up, commands down ------------------------------------------------------------------------------------

app.MapPut("/v1/state/{channel}", async context => {
	if (await Authorize(context, Scopes.Agent) is not { } who) {
		return;
	}

	var now = meter.Now;
	relay.AgentSeen(now);
	var name = (string?)context.Request.RouteValues["channel"] ?? "";
	var text = await Http.Body(context, StateRules.MaxBytes);

	if (text is null) {
		await Http.Reply(context, 413, new { error = "too big" });
		return;
	}

	var (put, error) = await state.PutAsync(name, text, now);

	if (put is null) {
		context.Items["note"] = error;
		await Http.Reply(context, 400, new { error });
		return;
	}

	await Http.Reply(context, 200, new { version = put.Version, changed = put.Changed });
});

// GET /v1/agent/next[?wait=<seconds>&max=<n>] - the commands waiting for the PC, handed over once.
app.MapGet("/v1/agent/next", async context => {
	if (await Authorize(context, Scopes.Agent) is not { } who) {
		return;
	}

	relay.AgentSeen(meter.Now);
	var max = Math.Clamp(int.TryParse(context.Request.Query["max"], out var count) ? count : 5, 1, 10);
	var taken = await commands.TakeAsync(max, Http.Wait(context, options.MaxWaitSeconds), context.RequestAborted);
	var now = meter.Now;
	relay.AgentSeen(now);

	await Http.Reply(context, 200, new {
		commands = taken.Select(command => new { command.Id, command.By, command.Method, command.Path, command.Query, command.Body, command.Nonce, command.Ts, command.Sig }),
		pollHintMs = relay.PollHintMs(now),
		now = Http.Iso(now),
		// What the relay holds, so the PC sees at once when it has been restarted and lost its state. (With a shared store
		// nothing is lost when an instance is recycled, so the uptime is the store's, and only a wiped store moves it back.)
		uptimeS = (int)(now - relay.Started).TotalSeconds,
		channels = await state.VersionsAsync()
	});
});

// POST /v1/agent/result/{id}  {"status": 200, "result": {...}}
app.MapPost("/v1/agent/result/{id}", async context => {
	if (await Authorize(context, Scopes.Agent) is not { } who) {
		return;
	}

	relay.AgentSeen(meter.Now);
	var text = await Http.Body(context, CommandLimits.MaxResultChars + 100);
	int status;
	string result;

	try {
		using var document = JsonDocument.Parse(text ?? "");
		status = document.RootElement.TryGetProperty("status", out var code) && code.TryGetInt32(out var number) ? number : 200;
		result = document.RootElement.TryGetProperty("result", out var found) ? found.GetRawText() : "{}";
	}
	catch (JsonException) {
		await Http.Reply(context, 400, new { error = "not JSON" });
		return;
	}

	await (await commands.CompleteAsync((string?)context.Request.RouteValues["id"] ?? "", status, result, meter.Now)
		? Http.NoContent(context)
		: Http.Reply(context, 404, new { error = "no such command waiting for an answer" }));
});

// PUT /v1/agent/handoff  {"to": ["https://next-target"], "reason": "near limit"}  ([] clears it)
app.MapPut("/v1/agent/handoff", async context => {
	if (await Authorize(context, Scopes.Agent) is not { } who) {
		return;
	}

	var now = meter.Now;
	relay.AgentSeen(now);

	try {
		using var document = JsonDocument.Parse(await Http.Body(context, 4000) ?? "");
		var to = document.RootElement.TryGetProperty("to", out var list) && list.ValueKind == JsonValueKind.Array
			? list.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? Http.Origin(item.GetString() ?? "") : null).OfType<string>().Take(4).ToArray()
			: [];
		var reason = document.RootElement.TryGetProperty("reason", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null;

		await relay.SetHandoffAsync(to.Length == 0 ? null : new Handoff(to, now, reason is { Length: > 200 } ? reason[..200] : reason));
		await Http.Reply(context, 200, new { ok = true, to });
	}
	catch (JsonException) {
		await Http.Reply(context, 400, new { error = "not JSON" });
	}
});

// PUT /v1/agent/revoked  {"ids": ["k1abc2"]} - the keys that must stop working; the PC says so every time it connects.
app.MapPut("/v1/agent/revoked", async context => {
	if (await Authorize(context, Scopes.Agent) is not { } who) {
		return;
	}

	relay.AgentSeen(meter.Now);

	try {
		using var document = JsonDocument.Parse(await Http.Body(context, 8000) ?? "");
		var ids = document.RootElement.TryGetProperty("ids", out var list) && list.ValueKind == JsonValueKind.Array
			? list.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : "").Where(text => text.Length > 0).Take(100).ToArray()
			: [];

		await relay.SetRevokedAsync(ids);
		ApplyRevoked();
		context.Items["note"] = $"revoked list: {ids.Length}";
		await Http.Reply(context, 200, new { ok = true, count = ids.Length });
	}
	catch (JsonException) {
		await Http.Reply(context, 400, new { error = "not JSON" });
	}
});

// PUT /v1/agent/guests  {"keys": [{"id","label","hash","expires"}]} - the friends' keys (hashes only), replacing the list before. The PC says so every time
// it connects and whenever a token is made or revoked; a key missing from the list stops working at once (every instance, within a few seconds).
app.MapPut("/v1/agent/guests", async context => {
	if (await Authorize(context, Scopes.Agent) is not { } who) {
		return;
	}

	relay.AgentSeen(meter.Now);

	try {
		using var document = JsonDocument.Parse(await Http.Body(context, 30_000) ?? "");
		var list = new List<GuestKey>();

		if (document.RootElement.TryGetProperty("keys", out var array) && array.ValueKind == JsonValueKind.Array) {
			foreach (var item in array.EnumerateArray().Take(GuestRules.MaxKeys)) {
				string Text(string field) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

				DateTimeOffset? expires = DateTimeOffset.TryParse(Text("expires"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when) ? when : null;
				list.Add(new GuestKey(Text("id"), Text("label"), Text("hash"), expires));
			}
		}

		await guestBook.SetKeysAsync(list);
		ApplyGuests();
		context.Items["note"] = $"friend keys: {guestBook.Keys.Count}";
		await Http.Reply(context, 200, new { ok = true, count = guestBook.Keys.Count });
	}
	catch (JsonException) {
		await Http.Reply(context, 400, new { error = "not JSON" });
	}
});

// GET /v1/agent/guests - who the friends are as far as the relay knows: the name each told it, when it first and last came, how often.
app.MapGet("/v1/agent/guests", async context => {
	if (await Authorize(context, Scopes.Agent) is not { } who) {
		return;
	}

	relay.AgentSeen(meter.Now);
	var profiles = await guestBook.ProfilesAsync();
	await Http.Reply(context, 200, new { guests = profiles.Select(profile => new { profile.Id, profile.Name, firstSeen = profile.FirstSeen is { } first ? Http.Iso(first) : null, lastSeen = profile.LastSeen is { } last ? Http.Iso(last) : null, profile.Visits }) });
});

// POST /v1/agent/seed  {"period":"2026-12","requests":..,"bytesOut":..,"cpuSeconds":..,"awakeSeconds":..} - after a restart that lost the counts.
app.MapPost("/v1/agent/seed", async context => {
	if (await Authorize(context, Scopes.Agent) is not { } who) {
		return;
	}

	relay.AgentSeen(meter.Now);

	try {
		using var document = JsonDocument.Parse(await Http.Body(context, 2000) ?? "");
		var root = document.RootElement;
		var period = root.TryGetProperty("period", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() ?? "" : "";
		var values = new Dictionary<string, double>();

		foreach (var name in new[] { "requests", "bytesIn", "bytesOut", "cpuSeconds", "awakeSeconds" }) {
			if (root.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetDouble(out var value)) {
				values[name] = value;
			}
		}

		// With a shared store the counts survive an instance being recycled, and giving back what one instance last read would only
		// add what the others have already counted: nothing to give back.
		var applied = usageSync is null && meter.Seed(period, values);
		context.Items["note"] = applied ? "usage seeded" : usageSync is not null ? "usage seed ignored (the shared store keeps the counts)" : "usage seed ignored (other period)";
		await Http.Reply(context, 200, new { applied });
	}
	catch (JsonException) {
		await Http.Reply(context, 400, new { error = "not JSON" });
	}
});

// --- admin ----------------------------------------------------------------------------------------------------------------

app.MapGet("/v1/logs", async context => {
	if (await Authorize(context, Scopes.Admin) is not { } who) {
		return;
	}

	var count = Math.Clamp(int.TryParse(context.Request.Query["n"], out var asked) ? asked : 200, 1, 500);
	DateTimeOffset? after = DateTimeOffset.TryParse(context.Request.Query["after"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when) ? when : null;
	await Http.Reply(context, 200, new { total = log.Total, entries = log.Tail(count, after) });
});

app.MapGet("/v1/keys", async context => {
	if (await Authorize(context, Scopes.Admin) is not { } who) {
		return;
	}

	await Http.Reply(context, 200, new { keys = keys.List() });
});

app.MapFallback(context => context.Request.Path.StartsWithSegments("/v1")
	? Http.Reply(context, 404, new { error = "not found" })
	: Http.NoContent(context, 404));

app.Run();
return;

// --- helpers (they close over the services above) ---------------------------------------------------------------------

// Checks the key and its scope. Writes the refusal and returns null when it fails.
async Task<Principal?> Authorize(HttpContext context, params string[] anyOf) {
	var now = meter.Now;
	var ip = Http.ClientIp(context, options.TrustProxy);
	var window = TimeSpan.FromMinutes(10);

	if (throttle.Count("bad:" + ip, window, now) >= options.BadKeysPer10Min) {
		context.Items["note"] = "locked out";
		context.Response.Headers.RetryAfter = throttle.RetryAfter("bad:" + ip, window, now).ToString();
		await Http.Reply(context, 429, new { error = "too many wrong keys from this address: wait a while" });
		return null;
	}

	var header = context.Request.Headers.Authorization.ToString();
	var who = keys.Check(header.Length == 0 ? null : header, now, out var why);

	if (who is null) {
		throttle.Hit("bad:" + ip, window, now);
		context.Items["note"] = why;
		context.Response.Headers.WWWAuthenticate = "Bearer";
		await Http.Reply(context, 401, new { error = "unauthorized" });
		return null;
	}

	context.Items["key"] = who.Id;

	if (!anyOf.Any(who.Has)) {
		context.Items["note"] = "scope";
		await Http.Reply(context, 403, new { error = "this key can't do that" });
		return null;
	}

	if (!throttle.Allow("key:" + who.Id, options.KeyPerMinute, TimeSpan.FromMinutes(1), now)) {
		context.Items["note"] = "key rate limit";
		context.Response.Headers.RetryAfter = throttle.RetryAfter("key:" + who.Id, TimeSpan.FromMinutes(1), now).ToString();
		await Http.Reply(context, 429, new { error = "too many requests from this key" });
		return null;
	}

	// A friend was here (for the owner's list: name, first and last time). A shared store writes it at most every few seconds per friend.
	if (who.IsGuestOnly()) {
		await guestBook.SeenAsync(who.Id, now);
	}

	return who;
}

// The friends' keys the PC registered (here or, with a shared store, on another instance): handed to the key check when the list changed.
void ApplyGuests() {
	var stamp = guestBook.KeysStamp;

	if (stamp != guestsSeen) {
		guestsSeen = stamp;
		keys.SetGuests(guestBook.Keys);
	}
}

// The keys the PC said must stop working (here or, with a shared store, on another instance): handed to the key check when the
// list changed.
void ApplyRevoked() {
	var stamp = relay.RevokedStamp;

	if (stamp != revokedSeen) {
		revokedSeen = stamp;
		keys.SetRevoked(relay.Revoked);
	}
}

// A phone looking is what makes the PC wait for commands instead of looking now and then. Only a key that can SEND commands counts: the agent and
// admin keys are the PC's own, and a read-only key (the home-screen widget, polling every quarter hour) is not someone about to send one.
void NotePhone(Principal who, DateTimeOffset now) {
	if (who.Has(Scopes.Command) && !who.Has(Scopes.Agent) && !who.Has(Scopes.Admin)) {
		relay.PhoneSeen(now);
	}
}

// A page of another target calling this API: allowed only for the origins in AllowedOrigins. Returns true when the request was
// a preflight and has been answered.
bool HandleCors(HttpContext context) {
	var origin = context.Request.Headers.Origin.ToString();

	if (origin.Length == 0) {
		return false;
	}

	var sameHost = Uri.TryCreate(origin, UriKind.Absolute, out var uri) && string.Equals(uri.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
	var allowed = sameHost || Http.Origin(origin) is { } normal && origins.Contains(normal);

	if (allowed && !sameHost) {
		var headers = context.Response.Headers;
		headers["Access-Control-Allow-Origin"] = origin;
		headers["Vary"] = "Origin";
		headers["Access-Control-Expose-Headers"] = "X-Alexander-Limit, X-Alexander-Reset, X-Alexander-Next, Retry-After";
	}

	if (!HttpMethods.IsOptions(context.Request.Method)) {
		return false;
	}

	if (allowed && !sameHost) {
		context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, OPTIONS";
		context.Response.Headers["Access-Control-Allow-Headers"] = "authorization, content-type";
		context.Response.Headers["Access-Control-Max-Age"] = "7200";
	}

	context.Response.StatusCode = allowed ? 204 : 403;
	context.Items["out"] = 0L;
	return true;
}

// What is still answered when the relay is over its limit: where it stands, and what the PC needs to say where to go.
static bool StillAnswered(string path) =>
	path is "/relay.json" or "/v1/status" or "/v1/agent/handoff" or "/v1/agent/seed" or "/v1/agent/revoked" or "/v1/agent/guests" or "/v1/logs" or "/v1/keys";

static string? FindWebRoot(string configured) {
	if (configured.Length > 0 && Directory.Exists(configured)) {
		return Path.GetFullPath(configured);
	}

	var beside = Path.Combine(AppContext.BaseDirectory, "wwwroot");

	if (Directory.Exists(beside)) {
		return beside;
	}

	for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent) {
		var mobile = Path.Combine(folder.FullName, "Alexander.UI.Mobile", "web");

		if (Directory.Exists(mobile)) {
			return mobile;
		}
	}

	return null;
}
