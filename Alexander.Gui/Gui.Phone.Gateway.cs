using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.Gui;

// The phone gateway: what stands between the phone (through Tailscale Serve, which ends TLS and forwards to 127.0.0.1) and
// the hot panels that do the work. It decides, in this order, and refuses (fails closed) at the first no:
//   1. Host: only 127.0.0.1:<port> / localhost:<port> or the one tailnet name from settings.json;
//   2. Origin / Sec-Fetch-Site: a browser request from another site is refused, and every change needs the custom
//      header X-Alexander-Phone: 1 (a web page on another site can't send it without a CORS preflight, which is never answered);
//   3. who: "Authorization: Bearer alx_..." (an API key) or the session cookie; neither = anonymous;
//   4. the route: Classify() says what a route needs (public / a session / the owner / read / run / edit); an unknown
//      route is refused, never passed on;
//   5. rate limits per session or key (and for anonymous callers all together);
//   6. only then the work: sign-in, sessions, keys and the audit log are done here, everything else goes to the hot
//      panels (Backend) - which can't be reached any other way.
// Everything a change does is written to the audit log (who, what, which, how it ended; never a body or a key).
internal sealed class PhoneGateway {
	// (method, path, query, body, who, stepUp) -> (status, json). The hot panels' PhoneApi.
	public delegate Task<(int Status, string Json)> Backend(string method, string path, string query, string body, string who, bool stepUp, CancellationToken token);

	internal const string CookieName = "alx";
	internal const string ChangeHeader = "X-Alexander-Phone";

	internal const string Csp = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; manifest-src 'self'; worker-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

	private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase) {
		[".html"] = "text/html; charset=utf-8",
		[".js"] = "text/javascript; charset=utf-8",
		[".css"] = "text/css; charset=utf-8",
		[".svg"] = "image/svg+xml",
		[".png"] = "image/png",
		[".ico"] = "image/x-icon",
		[".webmanifest"] = "application/manifest+json",
		[".json"] = "application/json; charset=utf-8",
		[".txt"] = "text/plain; charset=utf-8"
	};

	private enum Need { Public, Any, Session, Owner, Read, Run, Edit, Unknown }

	private sealed record Principal(string Kind, string Id, string Who, string[] Scopes, PhoneSession? Session);

	private readonly PhoneStore store;
	private readonly string webRoot;
	private readonly Func<Backend?> backend;
	private readonly Func<int> port;

	public PhoneGateway(PhoneStore store, string webRoot, Func<Backend?> backend, Func<int> port) {
		this.store = store;
		this.webRoot = webRoot;
		this.backend = backend;
		this.port = port;
	}

	public async Task<PhoneResponse> HandleAsync(PhoneRequest request, CancellationToken token) {
		var tls = false;

		try {
			if (!HostAllowed(request.Header("host"), out tls)) {
				return Reply(403, new { error = "refused" }, tls);
			}

			if (!SameSite(request)) {
				return Reply(403, new { error = "refused" }, tls);
			}

			if (Segments(request.Path) is not { } segments) {
				return Reply(400, new { error = "bad path" }, tls);
			}

			if (segments.Length == 0 || segments[0] != "v1") {
				return request.Method == "GET" ? Static(segments, tls) : Reply(405, new { error = "GET only" }, tls);
			}

			return await ApiAsync(request, segments[1..], tls, token).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is not OperationCanceledException) {
			return Reply(500, new { error = "failed" }, tls);
		}
	}

	// --- the checks --------------------------------------------------------------

	// 127.0.0.1:<port> or localhost:<port> (this computer), or the tailnet name - which means TLS ended at Tailscale.
	private bool HostAllowed(string? host, out bool tls) {
		tls = false;

		if (string.IsNullOrWhiteSpace(host)) {
			return false;
		}

		var colon = host.LastIndexOf(':');
		var (name, number) = colon < 0 ? (host, "") : (host[..colon], host[(colon + 1)..]);

		if ((name == "127.0.0.1" || name.Equals("localhost", StringComparison.OrdinalIgnoreCase)) && number == port().ToString(System.Globalization.CultureInfo.InvariantCulture)) {
			return true;
		}

		if (store.Settings.Host is { Length: > 0 } tailnet && name.Equals(tailnet, StringComparison.OrdinalIgnoreCase) && number is "" or "443") {
			tls = true;
			return true;
		}

		return false;
	}

	// A request a browser made for another site is refused; so is any change without the custom header.
	private bool SameSite(PhoneRequest request) {
		if (request.Header("origin") is { } origin) {
			if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || !string.Equals(uri.Authority, request.Header("host"), StringComparison.OrdinalIgnoreCase)
				&& !(uri.IsDefaultPort && string.Equals(uri.Host, request.Header("host"), StringComparison.OrdinalIgnoreCase))) {

				return false;
			}
		}

		if (request.Header("sec-fetch-site") is { } site && site is not ("same-origin" or "none")) {
			return false;
		}

		return request.Method == "GET" || request.Header(ChangeHeader) == "1";
	}

	// The path as decoded segments, or null when anything in it could be used to walk out of the route.
	internal static string[]? Segments(string path) {
		if (path.Length == 0 || path[0] != '/' || path.Contains('\\') || path.Contains("//", StringComparison.Ordinal)) {
			return null;
		}

		var parts = path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

		if (parts.Length > 8) {
			return null;
		}

		var decoded = new string[parts.Length];

		for (var index = 0; index < parts.Length; index++) {
			string segment;

			try {
				segment = Uri.UnescapeDataString(parts[index]);
			}
			catch (UriFormatException) {
				return null;
			}

			if (segment.Length == 0 || segment.Length > 300 || segment is "." or ".." || segment.Any(character => char.IsControl(character) || character is '/' or '\\')) {
				return null;
			}

			decoded[index] = segment;
		}

		return decoded;
	}

	// What a route needs. Anything not listed is Unknown and is refused.
	private static Need Classify(string method, string[] seg) {
		if (seg.Length == 0) {
			return Need.Unknown;
		}

		switch (seg[0]) {
			case "auth":
				return seg.Length != 2 ? Need.Unknown : (method, seg[1]) switch {
					("GET", "state") or ("POST", "login") or ("POST", "pair") => Need.Public,
					("POST", "logout") or ("POST", "stepup") => Need.Session,
					_ => Need.Unknown
				};

			case "me":
				return method == "GET" ? Need.Any : Need.Unknown;

			case "admin":
				return method is "GET" or "POST" or "DELETE" or "PUT" ? Need.Owner : Need.Unknown;

			case "runs":
				return method == "GET" ? Need.Read : method == "POST" ? Need.Run : Need.Unknown;

			case "workers":
				if (method == "POST" && seg.Length == 3 && seg[2] is "answers" or "continue") {
					return Need.Run;
				}

				return method switch {
					"GET" => Need.Read,
					"PUT" or "PATCH" or "DELETE" or "POST" => Need.Edit,
					_ => Need.Unknown
				};

			case "projects" or "usage":
				return method == "GET" ? Need.Read : Need.Unknown;

			default:
				return Need.Unknown;
		}
	}

	private Principal? Identify(PhoneRequest request, out bool presented) {
		presented = false;

		if (request.Header("authorization") is { } header) {
			presented = true;
			const string scheme = "Bearer ";

			if (!header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) {
				return null;
			}

			return store.FindKey(header[scheme.Length..].Trim()) is { } key
				? new Principal("key", key.Id, $"key:{key.Label}", key.Scopes, null)
				: null;
		}

		if (CookieValue(request.Header("cookie"), CookieName) is { } cookie) {
			presented = true;

			return store.FindSession(cookie) is { } session
				? new Principal("session", session.Id, $"owner:{session.Id}", PhoneStore.AllScopes, session)
				: null;
		}

		return null;
	}

	// "Chrome on Android" rather than the whole User-Agent: it is only a label for the list of signed-in devices.
	internal static string DeviceName(string? userAgent) {
		var ua = userAgent ?? "";

		bool Has(string part) => ua.Contains(part, StringComparison.OrdinalIgnoreCase);

		var system = Has("Android") ? "Android" : Has("iPhone") || Has("iPad") ? "iOS" : Has("Windows") ? "Windows" : Has("Mac OS") ? "Mac" : Has("Linux") ? "Linux" : "";
		var browser = Has("Edg/") ? "Edge" : Has("Firefox/") ? "Firefox" : Has("SamsungBrowser") ? "Samsung Internet" : Has("Chrome/") || Has("CriOS") ? "Chrome" : Has("Safari/") ? "Safari" : "";

		return (browser, system) switch {
			("", "") => "a device",
			("", _) => system,
			(_, "") => browser,
			_ => $"{browser} on {system}"
		};
	}

	internal static string? CookieValue(string? header, string name) {
		if (header is null) {
			return null;
		}

		foreach (var part in header.Split(';')) {
			var pair = part.Trim();

			if (pair.StartsWith(name + "=", StringComparison.Ordinal)) {
				return pair[(name.Length + 1)..];
			}
		}

		return null;
	}

	// --- the API ---------------------------------------------------------------------

	private async Task<PhoneResponse> ApiAsync(PhoneRequest request, string[] seg, bool tls, CancellationToken token) {
		var need = Classify(request.Method, seg);
		var principal = Identify(request, out var presented);
		var route = $"{request.Method} /v1/{string.Join('/', seg.Select(part => part.Length > 40 ? part[..40] + "..." : part))}";

		// Anonymous callers share one limit; a signed-in one has its own.
		if (!store.Allow(principal is null ? "anonymous" : "p:" + principal.Id, principal is null ? 60 : 240, TimeSpan.FromMinutes(1))) {
			Note(principal, route, "429 rate limit", presented);
			return Reply(429, new { error = "slow down" }, tls, retryAfter: 30);
		}

		if (need == Need.Unknown) {
			Note(principal, route, "404 no such route", presented);
			return principal is null ? Reply(401, new { error = "sign in" }, tls) : Reply(404, new { error = "no such call" }, tls);
		}

		if (need == Need.Public) {
			return await PublicAsync(request, seg, tls).ConfigureAwait(false);
		}

		if (principal is null) {
			Note(null, route, "401", presented);
			return Reply(401, new { error = "sign in" }, tls);
		}

		var allowed = need switch {
			Need.Any => true,
			Need.Session or Need.Owner => principal.Kind == "session",
			Need.Read => principal.Scopes.Contains("read"),
			Need.Run => principal.Scopes.Contains("run"),
			Need.Edit => principal.Scopes.Contains("edit"),
			_ => false
		};

		if (!allowed) {
			Note(principal, route, "403 scope", true);
			return Reply(403, new { error = "this key or session isn't allowed that" }, tls);
		}

		// Run starts and edits have their own, tighter limits.
		if (request.Method != "GET") {
			var costly = need == Need.Run && !(seg.Length == 3 && seg[2] == "stop") && !(seg.Length == 3 && seg[2] == "answers");

			if (costly && !store.Allow("run:" + principal.Id, 10, TimeSpan.FromHours(1))
				|| need == Need.Edit && !store.Allow("edit:" + principal.Id, 20, TimeSpan.FromHours(1))) {

				Note(principal, route, "429 limit", true);
				return Reply(429, new { error = "too many of those this hour" }, tls, retryAfter: 600);
			}
		}

		switch (seg[0], request.Method) {
			case ("me", _):
				return Reply(200, new {
					user = store.Username,
					kind = principal.Kind,
					scopes = principal.Scopes,
					stepUp = principal.Session is { } own && store.HasStepUp(own),
					tailnet = tls
				}, tls);

			case ("auth", _):
				return Auth(request, seg, principal, tls);

			case ("admin", _) when HostAdmin(seg):
				return await AdminAsync(request, seg, principal, route, tls).ConfigureAwait(false);
		}

		return await ForwardAsync(request, seg, route, principal, tls, token).ConfigureAwait(false);
	}

	private async Task<PhoneResponse> ForwardAsync(PhoneRequest request, string[] seg, string route, Principal principal, bool tls, CancellationToken token) {
		if (backend() is not { } hot) {
			return Reply(503, new { error = "the panels are reloading - try again in a moment" }, tls, retryAfter: 3);
		}

		var stepUp = principal.Session is { } session && store.HasStepUp(session);

		// The decoded segments (none holds a "/", ".." or a control character: Segments saw to that), joined again.
		var path = "/v1/" + string.Join('/', seg);

		try {
			var (status, json) = await hot(request.Method, path, request.Query, Encoding.UTF8.GetString(request.Body), principal.Who, stepUp, token).ConfigureAwait(false);

			if (request.Method != "GET") {
				Note(principal, route + AuditHint(json), status.ToString(System.Globalization.CultureInfo.InvariantCulture), true);
			}

			return new PhoneResponse(status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), Secure(tls, api: true));
		}
		catch (Exception exception) when (exception is not OperationCanceledException) {
			Note(principal, route, "500", true);
			return Reply(500, new { error = "failed" }, tls);
		}
	}

	// The hot side may name what a change was about ("audit": "Make game") for the log.
	private static string AuditHint(string json) {
		try {
			using var document = JsonDocument.Parse(json);

			return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("audit", out var hint) && hint.ValueKind == JsonValueKind.String
				? " [" + PhoneStore.Clean(hint.GetString(), 80) + "]"
				: "";
		}
		catch (JsonException) {
			return "";
		}
	}

	private void Note(Principal? principal, string action, string result, bool presented) {
		if (principal is null && !presented) {
			return;
		}

		store.Audit(principal?.Who ?? "unknown", action, "", result);
	}

	// --- sign in ---------------------------------------------------------------------

	private async Task<PhoneResponse> PublicAsync(PhoneRequest request, string[] seg, bool tls) {
		if (seg[1] == "state") {
			var current = CookieValue(request.Header("cookie"), CookieName) is { } cookie ? store.FindSession(cookie) : null;
			return Reply(200, new { configured = store.HasAccount, signedIn = current is not null, user = current is null ? null : store.Username }, tls);
		}

		// Sign-in and pairing from anyone: a limit of their own on top of the lock-out.
		if (!store.Allow("anonymous-auth", 12, TimeSpan.FromMinutes(1))) {
			return Reply(429, new { error = "slow down" }, tls, retryAfter: 60);
		}

		JsonObject? body;

		try {
			body = JsonNode.Parse(Encoding.UTF8.GetString(request.Body)) as JsonObject;
		}
		catch (JsonException) {
			body = null;
		}

		if (body is null) {
			return Reply(400, new { error = "a JSON body is needed" }, tls);
		}

		string? Text(string name) => body[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

		var device = DeviceName(request.Header("user-agent"));

		// The password work is slow on purpose: not on the server's own thread.
		return await Task.Run(() => {
			if (seg[1] == "pair") {
				var (result, sessionToken) = store.CreateAccount(Text("code") ?? "", Text("username") ?? "", Text("password") ?? "", device);
				store.Audit("anonymous", "POST /v1/auth/pair", "", result.ToString());

				return result switch {
					PhonePairing.Ok => Signed(sessionToken!, tls, created: true),
					PhonePairing.AccountExists => Reply(409, new { error = "there is an account already - sign in, or reset it on the PC" }, tls),
					PhonePairing.WeakPassword => Reply(400, new { error = $"the password needs at least {PhoneStore.MinPasswordLength} characters" }, tls),
					PhonePairing.BadName => Reply(400, new { error = "the user name is 1-40 letters, digits, . _ -" }, tls),
					_ => Reply(403, new { error = "that code isn't right, or it has run out - ask the PC for a new one" }, tls)
				};
			}

			var (outcome, token, wait) = store.SignIn(Text("username") ?? "", Text("password") ?? "", device);
			store.Audit("anonymous", "POST /v1/auth/login", "", outcome.ToString());

			return outcome switch {
				PhoneSignIn.Ok => Signed(token!, tls, created: false),
				PhoneSignIn.Locked => Reply(423, new { error = "too many wrong passwords - locked for a while", retryAfter = (int)Math.Ceiling(wait.TotalSeconds) }, tls, retryAfter: (int)Math.Ceiling(wait.TotalSeconds)),
				PhoneSignIn.NoAccount => Reply(409, new { error = "no account yet - pair this phone with the code the PC shows" }, tls),
				_ => Reply(401, new { error = "wrong user name or password" }, tls)
			};
		}).ConfigureAwait(false);
	}

	private PhoneResponse Signed(string sessionToken, bool tls, bool created) {
		var cookie = $"{CookieName}={sessionToken}; Path=/; HttpOnly; SameSite=Strict; Max-Age={(int)PhoneStore.SessionLife.TotalSeconds}{(tls ? "; Secure" : "")}";

		return Reply(created ? 201 : 200, new { ok = true, user = store.Username, scopes = PhoneStore.AllScopes }, tls, cookie: cookie);
	}

	private PhoneResponse Auth(PhoneRequest request, string[] seg, Principal principal, bool tls) {
		var session = principal.Session!;

		if (seg[1] == "logout") {
			store.RevokeSession(session.Id);
			store.Audit(principal.Who, "POST /v1/auth/logout", "", "200");
			return Reply(200, new { ok = true }, tls, cookie: $"{CookieName}=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0{(tls ? "; Secure" : "")}");
		}

		// stepup
		string? password = null;

		try {
			password = (JsonNode.Parse(Encoding.UTF8.GetString(request.Body)) as JsonObject)?["password"]?.GetValue<string>();
		}
		catch (Exception exception) when (exception is JsonException or InvalidOperationException) {
		}

		var (ok, wait) = store.VerifyPassword(password ?? "");
		store.Audit(principal.Who, "POST /v1/auth/stepup", "", ok ? "200" : wait > TimeSpan.Zero ? "423" : "401");

		if (ok) {
			store.StepUp(session.Id);
			return Reply(200, new { ok = true, seconds = (int)PhoneStore.StepUpFor.TotalSeconds }, tls);
		}

		return wait > TimeSpan.Zero
			? Reply(423, new { error = "too many wrong passwords - locked for a while" }, tls, retryAfter: (int)Math.Ceiling(wait.TotalSeconds))
			: Reply(401, new { error = "wrong password" }, tls);
	}

	// --- admin: sessions, keys, audit (here), push settings (the hot panels) -----------

	private static bool HostAdmin(string[] seg) {
		return seg.Length >= 2 && seg[1] is "sessions" or "signout-all" or "keys" or "audit";
	}

	private Task<PhoneResponse> AdminAsync(PhoneRequest request, string[] seg, Principal principal, string route, bool tls) {
		var session = principal.Session!;
		var stepUp = store.HasStepUp(session);

		PhoneResponse NeedStepUp() => Reply(403, new { error = "enter your password again first", stepUp = true }, tls);

		PhoneResponse Done(string result, PhoneResponse response) {
			store.Audit(principal.Who, route, "", result);
			return response;
		}

		switch (seg[1], request.Method) {
			case ("sessions", "GET"):
				return Task.FromResult(Reply(200, new {
					sessions = store.Sessions().Select(have => new { have.Id, have.Device, have.Created, have.LastSeen, current = have.Id == session.Id })
				}, tls));

			case ("sessions", "DELETE") when seg.Length == 3:
				var gone = store.RevokeSession(seg[2]);

				return Task.FromResult(Done(gone ? "200" : "404", gone
					? Reply(200, new { ok = true }, tls, cookie: seg[2] == session.Id ? $"{CookieName}=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0{(tls ? "; Secure" : "")}" : null)
					: Reply(404, new { error = "no such session" }, tls)));

			case ("signout-all", "POST"):
				if (!stepUp) {
					return Task.FromResult(NeedStepUp());
				}

				var count = store.RevokeAllSessions();
				return Task.FromResult(Done("200", Reply(200, new { revoked = count }, tls, cookie: $"{CookieName}=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0{(tls ? "; Secure" : "")}")));

			case ("keys", "GET"):
				return Task.FromResult(Reply(200, new {
					keys = store.Keys().Select(key => new { key.Id, key.Label, key.Scopes, key.Created, key.Expires, key.LastUsed })
				}, tls));

			case ("keys", "POST"):
				if (!stepUp) {
					return Task.FromResult(NeedStepUp());
				}

				JsonObject? body = null;

				try {
					body = JsonNode.Parse(Encoding.UTF8.GetString(request.Body)) as JsonObject;
				}
				catch (JsonException) {
				}

				var scopes = (body?["scopes"] as JsonArray)?.Select(item => item?.GetValue<string>() ?? "").ToArray() ?? [];
				var label = body?["label"] is JsonValue labelValue && labelValue.TryGetValue<string>(out var text) ? text : "";
				int? days = body?["days"] is JsonValue dayValue && dayValue.TryGetValue<int>(out var number) ? number : null;

				if (store.CreateKey(label, scopes, days, out var problem) is not { } made) {
					return Task.FromResult(Done("400", Reply(400, new { error = problem }, tls)));
				}

				// The key is in this answer and nowhere else: not in the audit log, not on disk (only its hash).
				return Task.FromResult(Done("201", Reply(201, new { id = made.Key.Id, label = made.Key.Label, scopes = made.Key.Scopes, expires = made.Key.Expires, key = made.Plain }, tls)));

			case ("keys", "DELETE") when seg.Length == 3:
				var revoked = store.RevokeKey(seg[2]);
				return Task.FromResult(Done(revoked ? "200" : "404", revoked ? Reply(200, new { ok = true }, tls) : Reply(404, new { error = "no such key" }, tls)));

			case ("audit", "GET"):
				var tail = int.TryParse(QueryValue(request.Query, "tail"), out var asked) ? asked : 100;
				return Task.FromResult(Reply(200, new { lines = store.AuditTail(tail) }, tls));
		}

		return Task.FromResult(Reply(404, new { error = "no such call" }, tls));
	}

	private static string? QueryValue(string query, string name) {
		foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries)) {
			var equals = part.IndexOf('=');

			if (equals > 0 && part[..equals] == name) {
				return Uri.UnescapeDataString(part[(equals + 1)..]);
			}
		}

		return null;
	}

	// --- answers ----------------------------------------------------------------------

	private static List<(string Name, string Value)> Secure(bool tls, bool api, string? cookie = null, int? retryAfter = null) {
		var headers = new List<(string, string)> {
			("Cache-Control", api ? "no-store" : "no-cache"),
			("X-Content-Type-Options", "nosniff"),
			("Referrer-Policy", "no-referrer"),
			("X-Frame-Options", "DENY"),
			("Content-Security-Policy", Csp),
			("Permissions-Policy", "camera=(), microphone=(), geolocation=()")
		};

		if (tls) {
			headers.Add(("Strict-Transport-Security", "max-age=31536000"));
		}

		if (cookie is not null) {
			headers.Add(("Set-Cookie", cookie));
		}

		if (retryAfter is { } seconds) {
			headers.Add(("Retry-After", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)));
		}

		return headers;
	}

	private static PhoneResponse Reply(int status, object body, bool tls, string? cookie = null, int? retryAfter = null) {
		return new PhoneResponse(status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(body, Json), Secure(tls, api: true, cookie, retryAfter));
	}

	// The web app: files from the phone\web folder, read from disk each time (so a saved change shows on the next load).
	private PhoneResponse Static(string[] segments, bool tls) {
		try {
			var root = Path.GetFullPath(webRoot);
			var relative = segments.Length == 0 ? "index.html" : Path.Combine(segments);
			var file = Path.GetFullPath(Path.Combine(root, relative));
			var extension = Path.GetExtension(file);

			if (!file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !ContentTypes.TryGetValue(extension, out var type) || !File.Exists(file)) {
				return Reply(404, new { error = Directory.Exists(root) ? "not found" : "the phone web app isn't installed" }, tls);
			}

			return new PhoneResponse(200, type, File.ReadAllBytes(file), Secure(tls, api: false));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
			return Reply(404, new { error = "not found" }, tls);
		}
	}
}
