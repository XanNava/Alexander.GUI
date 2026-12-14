using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

using Alexander.ProxyServer;

using Microsoft.Extensions.FileProviders;


// The relay (see Program.cs): commands, friends, the PC's routes, the admin routes, and the helpers the routes call.
internal sealed partial class RelayApp {
	// --- the phone: commands ------------------------------------------------------------------------------------------------
	void MapCommands() {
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
	}

	// --- a friend: who am I, and my name ------------------------------------------------------------------------------------
	// (A friend's other doors: GET /v1/state/share-<own id>, GET /v1/status, and POST /v1/commands for /v1/guest/... - see above.)
	void MapGuests() {
		app.MapGet("/v1/guest/me", async context => {
			if (await Authorize(context, Scopes.Guest) is not { } who) {
				return;
			}

			var now = meter.Now;
			var profile = await guestBook.ProfileAsync(who.Id);
			await Http.Reply(context, 200, new { id = who.Id, label = who.Label, name = profile?.Name ?? "", channel = "share-" + who.Id, theme = ThemeOf(who.Id, profile, now), themes = ThemeList(now) });
		});

		// PUT /v1/guest/me  {"name": "Dave", "theme": "candy"} - either or both. The name is free text from a stranger: cleaned (control and format
		// characters out, 24 characters), rate-limited (5 changes an hour), kept as a label for the owner's list; it is never what lets anyone in: the
		// key is. The theme must be one of the installed themes (GET /v1/themes), else 400; 20 changes an hour.
		app.MapPut("/v1/guest/me", async context => {
			if (await Authorize(context, Scopes.Guest) is not { } who) {
				return;
			}

			string? given = null;
			string? chosen = null;

			try {
				using var document = JsonDocument.Parse(await Http.Body(context, 600) ?? "");
				given = document.RootElement.TryGetProperty("name", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null;
				chosen = document.RootElement.TryGetProperty("theme", out var themed) && themed.ValueKind == JsonValueKind.String ? themed.GetString() : null;
			}
			catch (JsonException) {
				given = chosen = null;
			}

			var now = meter.Now;

			if (given is null && chosen is null) {
				context.Items["note"] = "nothing to set";
				await Http.Reply(context, 400, new { error = "give a name or a theme" });
				return;
			}

			if (chosen is not null) {
				if (!GuestRules.ValidTheme(chosen) || !themes.Has(chosen, now)) {
					context.Items["note"] = "theme refused";
					await Http.Reply(context, 400, new { error = "unknown theme" });
					return;
				}

				var (picked, themeError) = await guestBook.SetThemeAsync(who.Id, chosen, now);

				if (picked is null) {
					var tooOften = themeError is not null && themeError.StartsWith("too many", StringComparison.Ordinal);
					context.Items["note"] = "theme refused";

					if (tooOften) {
						context.Response.Headers.RetryAfter = "600";
					}

					await Http.Reply(context, tooOften ? 429 : 400, new { error = themeError });
					return;
				}
			}

			if (given is not null) {
				var (name, error) = await guestBook.SetNameAsync(who.Id, given, now);

				if (name is null) {
					var tooMany = error is not null && error.StartsWith("too many", StringComparison.Ordinal);
					context.Items["note"] = "name refused";

					if (tooMany) {
						context.Response.Headers.RetryAfter = "600";
					}

					await Http.Reply(context, tooMany ? 429 : 400, new { error });
					return;
				}
			}

			var profile = await guestBook.ProfileAsync(who.Id);
			await Http.Reply(context, 200, new { name = profile?.Name ?? "", theme = ThemeOf(who.Id, profile, now) });
		});

		// POST /v1/guest/requests  {"type": "theme|feature|problem|other", "text": "..."} - a friend writes to the owner. The only thing a friend can WRITE
		// here: it goes into a small box (10 waiting per friend, 3 an hour, 2000 characters, kept 30 days) that the PC empties. It is free text from a
		// stranger: kept as plain text, and nothing here or on the PC ever feeds it to an AI, a worker or a command.
		app.MapPost("/v1/guest/requests", async context => {
			if (await Authorize(context, Scopes.Guest) is not { } who) {
				return;
			}

			string? type = null;
			string? text = null;

			try {
				using var document = JsonDocument.Parse(await Http.Body(context, 16_000) ?? "");
				type = document.RootElement.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
				text = document.RootElement.TryGetProperty("text", out var written) && written.ValueKind == JsonValueKind.String ? written.GetString() : null;
			}
			catch (JsonException) {
				type = text = null;
			}

			if (type is null || text is null) {
				await Http.Reply(context, 400, new { error = "give a type and a text" });
				return;
			}

			if (text.Length > GuestRules.MaxRequestChars) {
				context.Items["note"] = "request too long";
				await Http.Reply(context, 413, new { error = $"too long: {GuestRules.MaxRequestChars} characters at most" });
				return;
			}

			var (request, error) = await guestBook.PostRequestAsync(who.Id, type, text, meter.Now);

			if (request is null) {
				var tooMany = error is not null && error.StartsWith("too many", StringComparison.Ordinal);
				context.Items["note"] = "request refused";

				if (tooMany) {
					context.Response.Headers.RetryAfter = "600";
				}

				await Http.Reply(context, tooMany ? 429 : 400, new { error });
				return;
			}

			// Only that one arrived is logged: never what it says.
			context.Items["note"] = "request posted";
			await Http.Reply(context, 201, new { ok = true, id = request.Id });
		});

		// GET /v1/themes - the installed themes (static files shipped with the page), for a friend's menu and for the PC's choice per friend.
		app.MapGet("/v1/themes", async context => {
			if (await Authorize(context, Scopes.All) is not { }) {
				return;
			}

			await Http.Reply(context, 200, new { themes = ThemeList(meter.Now) });
		});
	}

	// --- the PC: state up, commands down ------------------------------------------------------------------------------------
	void MapAgent() {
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
				using var document = JsonDocument.Parse(await Http.Body(context, 100_000) ?? "");
				var list = new List<GuestKey>();

				if (document.RootElement.TryGetProperty("keys", out var array) && array.ValueKind == JsonValueKind.Array) {
					foreach (var item in array.EnumerateArray().Take(GuestRules.MaxKeys)) {
						string Text(string field) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

						DateTimeOffset? expires = DateTimeOffset.TryParse(Text("expires"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when) ? when : null;
						var themeAt = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("themeAt", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var stamp) ? stamp : 0;
						var blocked = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("blocked", out var addresses) && addresses.ValueKind == JsonValueKind.Array
							? addresses.EnumerateArray().Take(GuestRules.MaxBlocked * 2).Where(entry => entry.ValueKind == JsonValueKind.String).Select(entry => entry.GetString() ?? "").ToList()
							: null;
						list.Add(new GuestKey(Text("id"), Text("label"), Text("hash"), expires, Text("theme"), themeAt, blocked));
					}
				}

				await guestBook.SetKeysAsync(list);

				// "access": the owner's switch for the request form (absent: an older PC, the setting stays as it was).
				if (document.RootElement.TryGetProperty("access", out var access) && access.ValueKind is JsonValueKind.True or JsonValueKind.False) {
					await accessBook.SetOpenAsync(access.ValueKind == JsonValueKind.True);
				}

				ApplyGuests();
				context.Items["note"] = $"friend keys: {guestBook.Keys.Count}";
				await Http.Reply(context, 200, new { ok = true, count = guestBook.Keys.Count });
			}
			catch (JsonException) {
				await Http.Reply(context, 400, new { error = "not JSON" });
			}
		});

		// GET /v1/agent/guests - who the friends are as far as the relay knows: the name each told it, the theme each picked, when it first and last came, how often.
		app.MapGet("/v1/agent/guests", async context => {
			if (await Authorize(context, Scopes.Agent) is not { } who) {
				return;
			}

			relay.AgentSeen(meter.Now);
			var profiles = await guestBook.ProfilesAsync();
			var addresses = await guestBook.SessionsAsync();
			await Http.Reply(context, 200, new {
				guests = profiles.Select(profile => new {
					profile.Id, profile.Name, firstSeen = profile.FirstSeen is { } first ? Http.Iso(first) : null, lastSeen = profile.LastSeen is { } last ? Http.Iso(last) : null, profile.Visits, profile.Theme, profile.ThemeAt,
					sessions = addresses.Where(item => item.Guest == profile.Id).Select(item => new { ip = item.Ip, device = item.Device, firstSeen = Http.Iso(item.First), lastSeen = Http.Iso(item.Last), hits = item.Hits })
				})
			});
		});

		// GET /v1/agent/guest-requests - what the friends wrote that the PC hasn't fetched yet. POST /v1/agent/guest-requests/ack {"ids": [...]} - the PC
		// has them now (it keeps its own copy): they are deleted here. Agent key only.
		app.MapGet("/v1/agent/guest-requests", async context => {
			if (await Authorize(context, Scopes.Agent) is not { }) {
				return;
			}

			relay.AgentSeen(meter.Now);
			var waiting = await guestBook.RequestsAsync(meter.Now);
			await Http.Reply(context, 200, new { requests = waiting.Select(request => new { request.Id, request.Guest, request.Type, request.Text, at = Http.Iso(request.At) }) });
		});

		app.MapPost("/v1/agent/guest-requests/ack", async context => {
			if (await Authorize(context, Scopes.Agent) is not { }) {
				return;
			}

			relay.AgentSeen(meter.Now);

			try {
				using var document = JsonDocument.Parse(await Http.Body(context, 4_000) ?? "");
				var ids = document.RootElement.TryGetProperty("ids", out var array) && array.ValueKind == JsonValueKind.Array
					? array.EnumerateArray().Take(50).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString() ?? "").Where(id => GuestRules.ValidRequestId(id)).ToArray()
					: [];
				await Http.Reply(context, 200, new { ok = true, removed = await guestBook.AckRequestsAsync(ids) });
			}
			catch (JsonException) {
				await Http.Reply(context, 400, new { error = "not JSON" });
			}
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
	}

	// --- admin ----------------------------------------------------------------------------------------------------------------
	void MapAdmin() {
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
	}

	// --- helpers (they use the fields of the class) ---------------------------------------------------------------------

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

		// A friend was here (for the owner's list: name, first and last time, and the address and kind of device). A shared store writes it at most every few
		// seconds per friend. An address the owner blocked is turned away (403 "blocked") and noted as an address only: it is no visit of the friend's.
		if (who.IsGuestOnly()) {
			var address = GuestRules.NormalizeIp(ip);
			var blocked = guestBook.IsBlocked(who.Id, address);
			await guestBook.SeenAsync(who.Id, now, address, GuestRules.Device(context.Request.Headers.UserAgent.ToString()), visit: !blocked);

			if (blocked) {
				context.Items["note"] = "blocked address";
				await Http.Reply(context, 403, new { error = "blocked" });
				return null;
			}
		}

		return who;
	}

	// The theme a friend's page wears: the newer of the owner's pick and their own, if it is installed; else the default.
	string ThemeOf(string id, GuestProfile? profile, DateTimeOffset now) =>
		guestBook.Keys.FirstOrDefault(key => key.Id == id) is { } key ? themes.Resolve(GuestRules.Effective(key, profile), now) : ThemeRegistry.Default;

	object[] ThemeList(DateTimeOffset now) =>
		[.. themes.List(now).Select(theme => (object)new { theme.Id, theme.Name, theme.Description, theme.Css, theme.Js, theme.Icon, path = "/themes/" + theme.Id + "/" })];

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
}
