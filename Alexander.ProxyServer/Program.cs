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

new RelayApp(args).Run();

// The relay as a class, so that its parts can live in several files (Program.cs: the setup, the gate, the files, the friend page, access requests, status,
// the phone's state; Relay.App.Routes.Commands.cs: commands, friends, the PC's routes, the admin routes, the helpers). It used to be top-level statements whose
// lambdas closed over the locals below: they are fields now with the same names, and every route and helper is the same code, in the same order.
internal sealed partial class RelayApp {
	const string Version = "1.0.0";

	readonly RelayOptions options;
	readonly ApiKeys keys;
	readonly UsageMeter meter;
	readonly RequestLog log;
	readonly Throttle throttle;
	readonly RelayStores stores;
	readonly IStateChannels state;
	readonly ICommandQueue commands;
	readonly IRelayState relay;
	readonly SharedUsage? usageSync;
	readonly IGuestBook guestBook;
	readonly IAccessBook accessBook;
	readonly HashSet<string> origins;
	readonly string[] peers;
	readonly string csp;
	readonly string? webRoot;
	readonly ThemeRegistry themes;
	readonly WebApplication app;
	readonly Timer? saver;
	readonly string storeName;
	long revokedSeen;
	long guestsSeen;

	public RelayApp(string[] args) {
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

		options = builder.Configuration.GetSection(RelayOptions.Section).Get<RelayOptions>() ?? new RelayOptions();
		keys = new ApiKeys(options.KeysJson, out var keyProblem);
		meter = new UsageMeter(options);
		log = new RequestLog(options);
		throttle = new Throttle();

		// What the relay remembers: this process's memory, or a table every instance shares (Relay__Store). Past this line the program
		// only knows the interfaces.
		stores = RelayStores.Create(options, meter, text => log.Event(text));
		state = stores.State;
		commands = stores.Commands;
		relay = stores.Relay;
		usageSync = stores.Usage;
		guestBook = stores.Guests;
		accessBook = stores.Access;
		revokedSeen = 0L;
		guestsSeen = 0L;

		origins = RelayOptions.List(options.AllowedOrigins).Select(Http.Origin).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
		peers = RelayOptions.List(options.Peers).Select(Http.Origin).OfType<string>().ToArray();
		csp = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'" + string.Concat(origins.Select(origin => " " + origin))
			+ "; manifest-src 'self'; worker-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

		var usageFile = options.DataDir.Length > 0 ? Path.Combine(options.DataDir, "usage.json") : null;
		webRoot = FindWebRoot(options.WebRoot);
		themes = new ThemeRegistry(webRoot);

		if (usageFile is not null) {
			meter.Load(usageFile);
		}

		app = builder.Build();
		saver = usageFile is null ? null : new Timer(_ => meter.SaveIfChanged(usageFile), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
		app.Lifetime.ApplicationStopping.Register(() => {
			if (usageFile is not null) {
				meter.SaveIfChanged(usageFile);
			}

			// A table on this PC's disk writes what it still holds (the last couple of seconds).
			stores.Owned?.Dispose();
		});

		// "memory" (this instance), "dynamodb" (shared by every instance) or "file" (this PC's disk).
		storeName = relay.Shared ? options.Store.Trim().ToLowerInvariant() : "memory";

		log.Event($"start {Version} name={options.Name} keys={keys.Count} period={options.Period} web={(webRoot is null ? "none" : "yes")} maxWait={options.MaxWaitSeconds}s store={(storeName == "dynamodb" ? "dynamodb:" + options.Table : storeName)}");

		if (keyProblem.Length > 0) {
			log.Event(keyProblem);
		}

		if (options.StopPercent <= options.NearPercent) {
			log.Event("StopPercent should be larger than NearPercent");
		}
	}

	// Everything the program did after its setup, in the same order: the gate, the files, the routes, and the run.
	public void Run() {
		UseGate();
		UseFiles();
		MapFriendPage();
		MapAccess();
		MapStatus();
		MapState();
		MapCommands();
		MapGuests();
		MapAgent();
		MapAdmin();

		try {
			app.Run();
		}
		finally {
			saver?.Dispose();
		}
	}

	// --- the gate: security headers, CORS, the limit check, the meter and the log ------------------------------------------
	void UseGate() {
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
				await accessBook.SyncAsync(start);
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
	}

	void UseFiles() {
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
	}

	// --- open: what a phone asks before it has a key ----------------------------------------------------------------------
	void MapFriendPage() {
		// "links": the kinds of friend link the page here reads: "p" = /f/<token> (the link the PC makes now), "k" = /friend?k=<code>; one deployed before 2026-12-11
		// reads only /friend#<code> and says neither. "link": "k" is what a PC from before "links" looked for.
		app.MapGet("/relay.json", context => Http.Reply(context, 200, new { relay = true, name = options.Name, version = Version, link = "k", links = new[] { "p", "k" } }));

		// The page a friend opens. The link the owner gives them is /friend?k=<code> (links made before: /friend#<code>, whose code never leaves the browser).
		// With ?k= the code DOES reach this server in the request line, so: the request log never holds a query string (RequestLog.cs), the log level is Warning
		// (no "request starting" lines), nothing here reads the query, the response is never cached when it has one (below), and every response carries
		// Referrer-Policy: no-referrer. Its script, friend.js, is served with the other files; nothing here knows who is asking.
		app.MapGet("/access", async context => {
			await ServeFriendPage(context);
		});

		app.MapGet("/friend", async context => {
			await ServeFriendPage(context);
		});

		// A friend's link: /f/<id>.<key>.<signing secret>, like a shared document's: whoever opens it is in. The page reads the token from the address; it reaches
		// this server in the request line like ?k= does, so the same care (ServeFriendPage). HEAD too, for a chat app that asks before it fetches.
		app.MapMethods("/f/{token}", ["GET", "HEAD"], async context => {
			await ServeFriendPage(context);
		});
	}

	async Task ServeFriendPage(HttpContext context) {
		var file = webRoot is null ? null : Path.Combine(webRoot, "friend.html");

		if (file is null || !File.Exists(file)) {
			await Http.NoContent(context, 404);
			return;
		}

		context.Response.ContentType = "text/html; charset=utf-8";

		// A link with its key in the address (a query, or /f/<token>) is not stored by the browser or a proxy under that address: no-store. Never indexed either.
		context.Response.Headers.CacheControl = context.Request.QueryString.HasValue || context.Request.Path.StartsWithSegments("/f") ? "no-store" : "no-cache";
		context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
		await context.Response.SendFileAsync(file);
	}

	// --- access requests (a public form: nobody has a key yet) ----------------------------------------------------------------
	// GET  /v1/access/status        -> {"open": bool}: is the owner taking requests (the page shows the form, or says it is closed)
	// POST /v1/access/request       {name, note, key (ECDH P-256 public, base64url), device, poll (43-char secret)} -> 201 {id}. 1 KB at most. Rate-limited per
	//                                address (5 an hour), 50 waiting, one waiting per device; 403 "closed" while the owner has it off. Nothing here is logged but "access request".
	// GET  /v1/access/{id}          header X-Access-Poll: the poll secret -> {state: pending|approved|declined, bundle?}; 404 for anything else
	// DELETE /v1/access/{id}        same header: the visitor has it, the relay lets go
	// The PC side (agent key): GET /v1/agent/access, PUT /v1/agent/access/{id} (the ciphertext), POST /v1/agent/access/{id}/deny {"block": bool}.
	void MapAccess() {
		app.MapGet("/v1/access/status", async context => {
			await Http.Reply(context, 200, new { open = accessBook.Open });
		});

		app.MapPost("/v1/access/request", async context => {
			var now = meter.Now;
			var ip = Http.ClientIp(context, options.TrustProxy);

			// A first line of defence in this instance's memory; the book counts the same per address across instances.
			if (!throttle.Allow("acc:" + ip, 20, TimeSpan.FromMinutes(10), now)) {
				context.Items["note"] = "access: too many";
				context.Response.Headers.RetryAfter = throttle.RetryAfter("acc:" + ip, TimeSpan.FromMinutes(10), now).ToString();
				await Http.Reply(context, 429, new { error = "too many requests lately: try again in a while" });
				return;
			}

			if (!accessBook.Open) {
				context.Items["note"] = "access: closed";
				await Http.Reply(context, 403, new { error = "closed" });
				return;
			}

			string? Field(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

			try {
				var text = await Http.Body(context, AccessRules.MaxBody);

				if (text is null) {
					context.Items["note"] = "access: too big";
					await Http.Reply(context, 413, new { error = "too big" });
					return;
				}

				using var document = JsonDocument.Parse(text);
				var root = document.RootElement;
				var asked = await accessBook.RequestAsync(AccessRules.ClientKey(ip), Field(root, "device") ?? "", Field(root, "name") ?? "", Field(root, "note") ?? "", Field(root, "key") ?? "", Field(root, "poll") ?? "", now);
				context.Items["note"] = asked.Request is null ? "access refused" : "access request";

				if (asked.Status == 429) {
					context.Response.Headers.RetryAfter = "600";
				}

				await Http.Reply(context, asked.Status, asked.Request is { } made ? new { ok = true, id = made.Id } : new { error = asked.Error });
			}
			catch (JsonException) {
				await Http.Reply(context, 400, new { error = "not JSON" });
			}
		});

		app.MapGet("/v1/access/{id}", async context => {
			var id = context.Request.RouteValues["id"]?.ToString() ?? "";
			var now = meter.Now;

			if (!throttle.Allow("accp:" + id, 40, TimeSpan.FromMinutes(1), now)) {
				context.Response.Headers.RetryAfter = "30";
				await Http.Reply(context, 429, new { error = "slow down" });
				return;
			}

			var poll = await accessBook.PollAsync(id, context.Request.Headers["X-Access-Poll"].ToString(), now);

			if (poll.State == "unknown") {
				await Http.Reply(context, 404, new { error = "unknown or run out: ask again" });
				return;
			}

			await Http.Reply(context, 200, poll.Bundle is { } bundle ? new { state = poll.State, bundle = JsonSerializer.Deserialize<JsonElement>(bundle) } : new { state = poll.State });
		});

		app.MapDelete("/v1/access/{id}", async context => {
			var done = await accessBook.ForgetAsync(context.Request.RouteValues["id"]?.ToString() ?? "", context.Request.Headers["X-Access-Poll"].ToString());
			await Http.Reply(context, done ? 200 : 404, done ? new { ok = true } : new { error = "unknown" });
		});

		app.MapGet("/v1/agent/access", async context => {
			if (await Authorize(context, Scopes.Agent) is not { }) {
				return;
			}

			relay.AgentSeen(meter.Now);
			var waiting = await accessBook.PendingAsync(meter.Now);
			await Http.Reply(context, 200, new { open = accessBook.Open, requests = waiting.Select(request => new { request.Id, request.Name, request.Note, key = request.PublicKey, at = Http.Iso(request.At) }) });
		});

		app.MapPut("/v1/agent/access/{id}", async context => {
			if (await Authorize(context, Scopes.Agent) is not { }) {
				return;
			}

			relay.AgentSeen(meter.Now);
			var done = await accessBook.ApproveAsync(context.Request.RouteValues["id"]?.ToString() ?? "", await Http.Body(context, AccessRules.MaxBundle + 100) ?? "", meter.Now);
			context.Items["note"] = done ? "access approved" : "access: not approved";
			await Http.Reply(context, done ? 200 : 404, done ? new { ok = true } : new { error = "not waiting any more, or not a ciphertext bundle" });
		});

		app.MapPost("/v1/agent/access/{id}/deny", async context => {
			if (await Authorize(context, Scopes.Agent) is not { }) {
				return;
			}

			relay.AgentSeen(meter.Now);
			var block = false;

			try {
				using var document = JsonDocument.Parse(await Http.Body(context, 200) ?? "{}");
				block = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("block", out var flag) && flag.ValueKind == JsonValueKind.True;
			}
			catch (JsonException) {
				block = false;
			}

			var done = await accessBook.DenyAsync(context.Request.RouteValues["id"]?.ToString() ?? "", block, meter.Now);
			context.Items["note"] = done ? (block ? "access blocked" : "access denied") : "access: not denied";
			await Http.Reply(context, done ? 200 : 404, done ? new { ok = true } : new { error = "not waiting any more" });
		});
	}

	// --- both: where this relay stands ------------------------------------------------------------------------------------
	void MapStatus() {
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
				store = storeName
			});
		});
	}

	// --- the phone: state ---------------------------------------------------------------------------------------------------
	void MapState() {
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
	}
}
