using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Alexander.Gui.Panels.Relay;

// Drives the real RelayAgent (staged copy of Panels\Relay) against two real relays (Alexander.ProxyServer) on loopback, with a fake
// phone API behind the agent and made-up keys. No cloud, no real key, no AI.
var outDir = args[0];
var pass = 0;
var fail = 0;

void Check(string name, bool ok, string detail = "") {
	if (ok) { pass++; Console.WriteLine("  ok   " + name); }
	else { fail++; Console.WriteLine("  FAIL " + name + "  " + detail); }
}

async Task<bool> WaitFor(Func<Task<bool>> test, int seconds) {
	var end = DateTime.UtcNow.AddSeconds(seconds);
	while (DateTime.UtcNow < end) {
		try { if (await test()) { return true; } } catch (Exception) { }
		await Task.Delay(300);
	}
	return false;
}

static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
static string Hash(string key) => B64(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

(string Id, string Key, string Hash, string[] Scopes, string Label) NewKey(string label, params string[] scopes) {
	const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
	var id = new string(Enumerable.Range(0, 8).Select(_ => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]).ToArray());
	var key = $"alxr_{id}_{B64(RandomNumberGenerator.GetBytes(32))}";
	return (id, key, Hash(key), scopes, label);
}

// The same fake "DPAPI" the agent is given.
byte[] Protect(byte[] bytes) => bytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
byte[]? Unprotect(byte[] bytes) => bytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
string P(string text) => Convert.ToBase64String(Protect(Encoding.UTF8.GetBytes(text)));

var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };

// --- relays ----------------------------------------------------------------------------------------------------------------
Process? Launch(int port, string keysJson, string name, long requests, string peers) {
	var start = new ProcessStartInfo("dotnet", $"\"{Path.Combine(outDir, "Alexander.ProxyServer.dll")}\"") {
		UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
	};
	start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
	start.Environment["Relay__KeysJson"] = keysJson;
	start.Environment["Relay__Name"] = name;
	start.Environment["Relay__MaxWaitSeconds"] = "4";
	start.Environment["Relay__IdlePollSeconds"] = "2";
	start.Environment["Relay__PresenceSeconds"] = "5";
	start.Environment["Relay__Peers"] = peers;
	start.Environment["Relay__Limits__RequestsPerPeriod"] = requests.ToString();
	start.Environment["Relay__LogToConsole"] = "false";
	var process = Process.Start(start)!;
	process.OutputDataReceived += (_, _) => { };
	process.BeginOutputReadLine();
	process.ErrorDataReceived += (_, _) => { };
	process.BeginErrorReadLine();
	return process;
}

async Task<bool> Healthy(int port) {
	try { return (await http.GetStringAsync($"http://127.0.0.1:{port}/healthz")) == "ok"; } catch { return false; }
}

const int PortA = 47941, PortB = 47942;
string UrlA = $"http://127.0.0.1:{PortA}", UrlB = $"http://127.0.0.1:{PortB}";

var agentA = NewKey("A agent", "agent"); var adminA = NewKey("A admin", "admin"); var phoneA = NewKey("A phone", "read", "command");
var agentB = NewKey("B agent", "agent"); var adminB = NewKey("B admin", "admin"); var phoneB = NewKey("B phone", "read", "command");
var widgetA = NewKey("A widget", "read"); var widgetB = NewKey("B widget", "read");

string KeysJson(params (string Id, string Key, string Hash, string[] Scopes, string Label)[] keys) =>
	JsonSerializer.Serialize(keys.Select(k => new { id = k.Id, label = k.Label, scopes = k.Scopes, hash = k.Hash }));

var procA = Launch(PortA, KeysJson(agentA, adminA, phoneA, widgetA), "A", 300, UrlB);
var procB = Launch(PortB, KeysJson(agentB, adminB, phoneB, widgetB), "B", 100000, UrlA);

try {
	Check("both relays start", await WaitFor(async () => await Healthy(PortA) && await Healthy(PortB), 20));

	// --- the PC's folder -------------------------------------------------------------------------------------------------
	var folder = Path.Combine(Path.GetTempPath(), "alx-relay-harness-" + Guid.NewGuid().ToString("N")[..8]);
	Directory.CreateDirectory(folder);
	var signSecret = B64(RandomNumberGenerator.GetBytes(32));
	File.WriteAllText(Path.Combine(folder, "sign.bin"), P(signSecret));

	var store = new RelayStore(folder);
	store.Save(new RelayConfigFile {
		Enabled = false,
		Targets = [
			new RelayTargetConfig { Name = "relay-a", Kind = "ibm", Url = UrlA, AgentKeyId = agentA.Id, AgentKey = P(agentA.Key), AdminKeyId = adminA.Id, AdminKey = P(adminA.Key), PhoneKeyId = phoneA.Id, PhoneKey = P(phoneA.Key), WidgetKeyId = widgetA.Id, WidgetKey = P(widgetA.Key) },
			new RelayTargetConfig { Name = "relay-b", Kind = "azure", Url = UrlB, AgentKeyId = agentB.Id, AgentKey = P(agentB.Key), AdminKeyId = adminB.Id, AdminKey = P(adminB.Key), PhoneKeyId = phoneB.Id, PhoneKey = P(phoneB.Key), WidgetKeyId = widgetB.Id, WidgetKey = P(widgetB.Key) }
		]
	});

	// --- the fake phone API behind the agent -------------------------------------------------------------------------------
	var calls = new ConcurrentQueue<string>();
	var projectsJson = "{\"projects\":[{\"id\":\"p1\",\"name\":\"One\",\"workers\":2}]}";
	var widgetJson = "{\"projects\":1,\"workers\":2,\"running\":1,\"waiting\":0,\"failed\":0,\"runningNames\":[\"Build\"],\"waitingNames\":[]}";

	Task<(int, string)> Fake(string method, string path, string query, string body, string who, bool stepUp, CancellationToken token) {
		calls.Enqueue($"{method} {path} {who}");
		return Task.FromResult<(int, string)>((method, path) switch {
			("GET", "/v1/projects") => (200, projectsJson),
			("GET", "/v1/runs") => (200, "{\"running\":[],\"recent\":[]}"),
			("GET", "/v1/usage") => (200, "{\"capPercent\":80}"),
			("GET", "/v1/widget") => (200, widgetJson),
			("GET", var p) when p.StartsWith("/v1/projects/") => (200, "{\"workers\":[{\"id\":\"w1\",\"name\":\"Build\"}]}"),
			("POST", "/v1/runs") => (202, "{\"started\":true,\"echo\":" + JsonSerializer.Serialize(body) + "}"),
			_ => (404, "{\"error\":\"not found\"}")
		});
	}

	// --- the guard on its own --------------------------------------------------------------------------------------------
	Console.WriteLine("\n== the command guard ==");
	var secretBytes = RelayCommandGuard.FromBase64Url(signSecret)!;
	RelayCommand Make(string method, string path, string query = "", string body = "", string? nonce = null, long? ts = null, byte[]? key = null) {
		nonce ??= B64(RandomNumberGenerator.GetBytes(12));
		var stamp = ts ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
		var sig = RelayCommandGuard.Sign(key ?? secretBytes, RelayCommandGuard.Message(stamp, nonce, method, path, query, body));
		return new RelayCommand("0123456789abcdef", "phone", method, path, query, body, nonce, stamp, sig);
	}

	var guard = new RelayCommandGuard(secretBytes);
	var now = DateTimeOffset.UtcNow;
	Check("a signed command passes", guard.Check(Make("GET", "/v1/projects"), now) is null);
	var replay = Make("GET", "/v1/usage");
	Check("a fresh nonce passes once", guard.Check(replay, now) is null);
	Check("the same command again is refused (409)", guard.Check(replay, now) is { Status: 409 });
	Check("a wrong secret is refused (403)", guard.Check(Make("GET", "/v1/projects", key: RandomNumberGenerator.GetBytes(32)), now) is { Status: 403 });
	Check("a changed body is refused (403)", guard.Check(Make("POST", "/v1/runs", body: "{\"worker\":\"a\"}") with { Body = "{\"worker\":\"b\"}" }, now) is { Status: 403 });
	Check("a changed path is refused (403)", guard.Check(Make("GET", "/v1/projects") with { Path = "/v1/usage" }, now) is { Status: 403 });
	Check("a command from ten minutes ago is refused (403)", guard.Check(Make("GET", "/v1/projects", ts: now.ToUnixTimeSeconds() - 600), now) is { Status: 403 });
	Check("a route the phone doesn't use is refused (404)", guard.Check(Make("PUT", "/v1/admin/push"), now) is { Status: 404 });
	Check("the push settings are not reachable (404)", guard.Check(Make("GET", "/v1/admin/push"), now) is { Status: 404 });
	Check("a path with .. is refused (404)", guard.Check(Make("GET", "/v1/workers/../admin/push"), now) is { Status: 404 });
	Check("a body over 64000 characters is refused (413)", guard.Check(Make("POST", "/v1/runs", body: new string('x', 64_001)), now) is { Status: 413 });

	var runGuard = new RelayCommandGuard(secretBytes);
	var refusedRuns = Enumerable.Range(0, 12).Select(_ => runGuard.Check(Make("POST", "/v1/runs", body: "{}"), now)).ToList();
	Check("ten runs an hour, the eleventh is refused (429)", refusedRuns.Take(10).All(r => r is null) && refusedRuns[10] is { Status: 429 });

	// A published test vector, so the phone app's WebCrypto code can be checked against this.
	var vector = RelayCommandGuard.Message(1700000000, "nonce-vector-0001", "POST", "/v1/runs", "", "{\"worker\":\"w\"}");
	Console.WriteLine("  test vector message: " + vector.Replace("\n", "\\n"));
	Console.WriteLine("  test vector signature (secret = 32 bytes of 0x01): " + RelayCommandGuard.Sign(Enumerable.Repeat((byte)1, 32).ToArray(), vector));

	// --- the agent ---------------------------------------------------------------------------------------------------------
	Console.WriteLine("\n== the agent: off, on, state up ==");
	var agent = new RelayAgent(folder, Fake, Protect, Unprotect);
	agent.Start();

	async Task<JsonObject?> StatusOf(string url, string key) {
		using var request = new HttpRequestMessage(HttpMethod.Get, url + "/v1/status");
		request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
		using var response = await http.SendAsync(request);
		return JsonNode.Parse(await response.Content.ReadAsStringAsync()) as JsonObject;
	}

	async Task<(int Status, string Body, HttpResponseMessage Raw)> Get(string url, string path, string key) {
		using var request = new HttpRequestMessage(HttpMethod.Get, url + path);
		request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
		var response = await http.SendAsync(request);
		return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(), response);
	}

	await Task.Delay(3500);
	Check("turned off: the agent never called the relay", (await StatusOf(UrlA, phoneA.Key))?["agent"]?["online"]?.GetValue<bool>() == false && calls.IsEmpty);
	Check("status says off, not running", agent.Status() is { Enabled: false, Running: false });

	agent.SetEnabled(true);
	Check("turned on: connects to the first target", await WaitFor(async () => agent.Status().Active == "relay-a", 25), JsonSerializer.Serialize(agent.Status().Targets.Select(t => new { t.Name, t.State, t.Error })));
	Check("the relay sees the agent online", await WaitFor(async () => (await StatusOf(UrlA, phoneA.Key))?["agent"]?["online"]?.GetValue<bool>() == true, 10));
	Check("projects, runs and usage were pushed", await WaitFor(async () => (await StatusOf(UrlA, phoneA.Key))?["channels"] is JsonObject c && c.ContainsKey("projects") && c.ContainsKey("runs") && c.ContainsKey("usage"), 15));
	var state = await Get(UrlA, "/v1/state/projects", phoneA.Key);
	Check("the phone reads the PC's projects from the relay", state.Status == 200 && state.Body.Contains("\"name\":\"One\""));
	Check("the standby target got nothing (the agent only works through one)", (await StatusOf(UrlB, phoneB.Key))?["agent"]?["online"]?.GetValue<bool>() == false);
	Check("the standby was only looked at", agent.Status().Targets.First(t => t.Name == "relay-b").State == "standby");

	// the phone looks: the agent goes fast, a changed list arrives quickly
	projectsJson = "{\"projects\":[{\"id\":\"p1\",\"name\":\"One\",\"workers\":3},{\"id\":\"p2\",\"name\":\"Two\",\"workers\":1}]}";
	var arrived = await WaitFor(async () => {
		await StatusOf(UrlA, phoneA.Key); // a phone looking keeps the agent in fast mode
		return (await Get(UrlA, "/v1/state/projects", phoneA.Key)).Body.Contains("\"name\":\"Two\"");
	}, 25);
	Check("while a phone looks, a changed list reaches the relay within seconds", arrived);

	// --- the widget channel ----------------------------------------------------------------------------------------------
	Console.WriteLine("\n== the home-screen widget: a channel the agent pushes, a key that can only look ==");
	Check("the agent pushed the widget channel", await WaitFor(async () => (await StatusOf(UrlA, phoneA.Key))?["channels"] is JsonObject c && c.ContainsKey("widget"), 15));
	var widgetState = await Get(UrlA, "/v1/state/widget", widgetA.Key);
	Check("the widget key reads it (running 1, a worker name)", widgetState.Status == 200 && widgetState.Body.Contains("\"running\":1") && widgetState.Body.Contains("Build"), widgetState.Body);
	Check("the widget key reads the status too", (await Get(UrlA, "/v1/status", widgetA.Key)).Status == 200);
	Check("the phone API was asked for /v1/widget by the agent itself", calls.Any(c => c.StartsWith("GET /v1/widget ")));

	async Task<int> Send(string url, string method, string path, string key, string? body = null) {
		using var request = new HttpRequestMessage(new HttpMethod(method), url + path);
		request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);

		if (body is not null) {
			request.Content = new StringContent(body, Encoding.UTF8, "application/json");
		}

		using var response = await http.SendAsync(request);
		return (int)response.StatusCode;
	}

	var widgetSigned = Make("POST", "/v1/runs", body: "{\"worker\":\"w1\"}");
	var widgetSend = JsonSerializer.Serialize(new { method = widgetSigned.Method, path = widgetSigned.Path, query = widgetSigned.Query, body = widgetSigned.Body, nonce = widgetSigned.Nonce, ts = widgetSigned.Ts, sig = widgetSigned.Sig });
	Check("the widget key can't send a command (403), even a correctly signed one", await Send(UrlA, "POST", "/v1/commands", widgetA.Key, widgetSend) == 403);
	Check("the widget key can't pull the PC's work (403)", await Send(UrlA, "GET", "/v1/agent/next?wait=0", widgetA.Key) == 403);
	Check("the widget key can't overwrite the state (403)", await Send(UrlA, "PUT", "/v1/state/widget", widgetA.Key, "{\"running\":99}") == 403);
	Check("the widget key can't read the server's log (403)", await Send(UrlA, "GET", "/v1/logs?n=5", widgetA.Key) == 403);
	Check("nothing the widget key tried reached the phone API", calls.Count(c => c.StartsWith("POST /v1/runs")) == 0);
	Check("and the state is as the agent left it", (await Get(UrlA, "/v1/state/widget", widgetA.Key)).Body.Contains("\"running\":1"));

	// the PC's numbers change: the widget channel follows (slowly is fine: it is only a glance)
	widgetJson = "{\"projects\":1,\"workers\":2,\"running\":0,\"waiting\":2,\"failed\":0,\"runningNames\":[],\"waitingNames\":[\"Review\",\"Deploy\"]}";
	Check("a change on the PC reaches the widget channel", await WaitFor(async () => {
		await StatusOf(UrlA, phoneA.Key); // a phone looking keeps the agent in fast mode, so this doesn't wait for the slow rhythm
		return (await Get(UrlA, "/v1/state/widget", widgetA.Key)).Body.Contains("Deploy");
	}, 40));

	// --- commands --------------------------------------------------------------------------------------------------------
	Console.WriteLine("\n== commands through the relay ==");

	async Task<(int Status, string Json)> Phone(string url, string key, string method, string path, string query = "", string body = "", RelayCommand? signed = null) {
		var c = signed ?? Make(method, path, query, body);
		var payload = JsonSerializer.Serialize(new { method = c.Method, path = c.Path, query = c.Query, body = c.Body, nonce = c.Nonce, ts = c.Ts, sig = c.Sig });
		using var post = new HttpRequestMessage(HttpMethod.Post, url + "/v1/commands") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
		post.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
		using var queued = await http.SendAsync(post);

		if ((int)queued.StatusCode is not (200 or 202)) {
			return ((int)queued.StatusCode, await queued.Content.ReadAsStringAsync());
		}

		var id = JsonNode.Parse(await queued.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

		for (var i = 0; i < 12; i++) {
			var (status, text, _) = await Get(url, $"/v1/commands/{id}?wait=4", key);
			var node = JsonNode.Parse(text) as JsonObject;

			if (status == 200 && node?["state"]?.GetValue<string>() == "done") {
				return (node["status"]!.GetValue<int>(), node["result"]!.ToJsonString());
			}

			if (node?["state"]?.GetValue<string>() == "expired") {
				return (-1, "expired");
			}
		}

		return (-2, "no answer");
	}

	var read = await Phone(UrlA, phoneA.Key, "GET", "/v1/projects/p1/workers");
	Check("a signed read goes through the agent to the phone API", read.Status == 200 && read.Json.Contains("Build"), $"{read}");
	var run = await Phone(UrlA, phoneA.Key, "POST", "/v1/runs", body: "{\"worker\":\"w1\"}");
	Check("a signed run starts (202, body passed on untouched)", run.Status == 202 && run.Json.Contains("started") && run.Json.Contains("worker"), $"{run}");
	Check("the phone API was called as relay:<key id>", calls.Contains($"POST /v1/runs relay:{phoneA.Id}"));

	var forged = Make("POST", "/v1/runs", body: "{}") with { Sig = B64(RandomNumberGenerator.GetBytes(32)) };
	var bad = await Phone(UrlA, phoneA.Key, "POST", "/v1/runs", signed: forged);
	Check("a command the relay made up (bad signature) is refused by the PC (403)", bad.Status == 403, $"{bad}");
	Check("and never reached the phone API", calls.Count(c => c.StartsWith("POST /v1/runs")) == 1);
	var notRoute = await Phone(UrlA, phoneA.Key, "GET", "/v1/admin/push");
	Check("a signed command for a route the phone doesn't use is refused (404)", notRoute.Status == 404, $"{notRoute}");
	Check("refusals are counted", agent.Status().CommandsRefused >= 2 && agent.Status().CommandsDone >= 2);

	// --- failover --------------------------------------------------------------------------------------------------------
	Console.WriteLine("\n== failover: near, handoff, over ==");
	string? lastLimit = null;
	for (var i = 0; i < 400 && lastLimit != "near"; i++) {
		var r = await Get(UrlA, "/v1/status", phoneA.Key);
		lastLimit = r.Raw.Headers.TryGetValues("X-Alexander-Limit", out var v) ? v.First() : null;
	}
	Check("relay A reaches 'near' (its limit is 300 requests)", lastLimit == "near", $"last level seen: {lastLimit}");

	Check("the agent moves to the next target by itself", await WaitFor(async () => agent.Status().Active == "relay-b", 30), JsonSerializer.Serialize(agent.Status().Targets.Select(t => new { t.Name, t.State, t.Level })));
	Check("B has the state", await WaitFor(async () => (await StatusOf(UrlB, phoneB.Key))?["channels"] is JsonObject c && c.ContainsKey("projects"), 20));
	Check("B sees the agent online", (await StatusOf(UrlB, phoneB.Key))?["agent"]?["online"]?.GetValue<bool>() == true);
	JsonNode? handoff = null;
	Check("A now says where the PC went", await WaitFor(async () => { handoff = (await StatusOf(UrlA, phoneA.Key))?["handoff"]; return handoff?["to"]?[0]?.GetValue<string>() == UrlB; }, 15), handoff?.ToJsonString());
	Check("B says nobody is redirected from it", (await StatusOf(UrlB, phoneB.Key))?["handoff"] is null);

	var onB = await Phone(UrlB, phoneB.Key, "GET", "/v1/projects/p1/workers");
	Check("commands now go through B", onB.Status == 200 && onB.Json.Contains("Build"), $"{onB}");

	string? overLimit = null;
	for (var i = 0; i < 200 && overLimit != "over"; i++) {
		var r = await Get(UrlA, "/v1/status", phoneA.Key);
		overLimit = r.Raw.Headers.TryGetValues("X-Alexander-Limit", out var v) ? v.First() : null;
	}
	Check("A goes over its limit", overLimit == "over");
	await Task.Delay(2500);
	Check("the agent stays on B", agent.Status().Active == "relay-b");
	Check("the panel's view of A is near/over, B active", agent.Status().Targets.First(t => t.Name == "relay-a").Level is "over" or "near" && agent.Status().Targets.First(t => t.Name == "relay-b").State == "active");

	// --- B restarts and loses its memory --------------------------------------------------------------------------------
	Console.WriteLine("\n== B restarts: the PC pushes again ==");
	procB!.Kill(true); procB.WaitForExit();
	Check("with A over and B gone there is nothing to work through", await WaitFor(async () => agent.Status().Active is null, 30));
	Check("and the panel says so", agent.Status().Problem is not null);
	procB = Launch(PortB, KeysJson(agentB, adminB, phoneB, widgetB), "B", 100000, UrlA);
	Check("B is back", await WaitFor(async () => await Healthy(PortB), 20));
	Check("the agent comes back to B and pushes the state again (new relay, empty memory)", await WaitFor(async () => agent.Status().Active == "relay-b" && (await StatusOf(UrlB, phoneB.Key))?["channels"] is JsonObject c && c.ContainsKey("projects") && c.ContainsKey("runs"), 150));
	Check("the widget channel is pushed to the new relay too, and its widget key reads it", await WaitFor(async () => (await Get(UrlB, "/v1/state/widget", widgetB.Key)) is { Status: 200 } w && w.Body.Contains("Deploy"), 40));

	// --- revoking a phone key --------------------------------------------------------------------------------------------
	Console.WriteLine("\n== revoking, pairing, secrets ==");
	Check("before: the phone key works on B", (await Get(UrlB, "/v1/status", phoneB.Key)).Status == 200);
	agent.Revoke(phoneB.Id);
	Check("revoked key stops working on B within seconds", await WaitFor(async () => (await Get(UrlB, "/v1/status", phoneB.Key)).Status == 401, 12));

	var pairing = agent.PairingText(out var why);
	Check("a pairing code is made", pairing is not null && pairing.StartsWith("alxp1."), why);
	var bundle = JsonNode.Parse(Encoding.UTF8.GetString(RelayCommandGuard.FromBase64Url(pairing![6..])!))!;
	Check("it holds both targets, their phone keys and the signing secret", bundle["targets"]!.AsArray().Count == 2 && bundle["targets"]![0]!["key"]!.GetValue<string>() == phoneA.Key && bundle["sign"]!.GetValue<string>() == signSecret);
	Check("it holds no agent or admin key", !pairing.Contains(agentA.Key) && !Encoding.UTF8.GetString(RelayCommandGuard.FromBase64Url(pairing[6..])!).Contains(agentA.Key) && !Encoding.UTF8.GetString(RelayCommandGuard.FromBase64Url(pairing[6..])!).Contains(adminA.Key));

	// the widget's code: read-only keys, no signing secret, no phone/agent/admin key
	var widgetCode = agent.WidgetPairingText(out var widgetWhy);
	Check("a widget code is made (alxw1.)", widgetCode is not null && widgetCode.StartsWith("alxw1."), widgetWhy);
	var widgetText = Encoding.UTF8.GetString(RelayCommandGuard.FromBase64Url(widgetCode![6..])!);
	var widgetBundle = JsonNode.Parse(widgetText)!;
	Check("it holds both servers with their widget keys", widgetBundle["v"]!.GetValue<int>() == 1 && widgetBundle["targets"]!.AsArray().Count == 2 && widgetBundle["targets"]![0]!["key"]!.GetValue<string>() == widgetA.Key && widgetBundle["targets"]![1]!["key"]!.GetValue<string>() == widgetB.Key && widgetBundle["targets"]![1]!["url"]!.GetValue<string>() == UrlB);
	Check("it holds no signing secret, no phone, agent or admin key", !widgetText.Contains(signSecret) && !widgetText.Contains("\"sign\"") && new[] { agentA, adminA, phoneA, agentB, adminB, phoneB }.All(k => !widgetText.Contains(k.Key)));
	Check("a pairing code for the phone is not a widget code and the other way round", pairing.StartsWith("alxp1.") && !pairing.Contains("alxw1.") && widgetCode.StartsWith("alxw1.") && !widgetCode.Contains("alxp1."));

	agent.Revoke(widgetB.Id);
	Check("a revoked widget key stops on B within seconds, the phone and widget key of A don't", await WaitFor(async () => (await Get(UrlB, "/v1/status", widgetB.Key)).Status == 401, 12) && (await Get(UrlA, "/v1/status", widgetA.Key)).Status != 401);

	var logText = string.Join("\n", agent.LogLines()) + "\n" + File.ReadAllText(Path.Combine(folder, "agent.log"));
	var statusText = File.Exists(Path.Combine(folder, "status.json")) ? File.ReadAllText(Path.Combine(folder, "status.json")) : "";
	var configText = File.ReadAllText(Path.Combine(folder, "targets.json"));
	var allKeys = new[] { agentA, adminA, phoneA, agentB, adminB, phoneB, widgetA, widgetB }.Select(k => k.Key).ToList();
	Check("no key in the agent's log", allKeys.All(k => !logText.Contains(k)));
	Check("no key in status.json", statusText.Length > 0 && allKeys.All(k => !statusText.Contains(k)));
	Check("no key in targets.json (only the protected form)", allKeys.All(k => !configText.Contains(k)));
	Check("no signing secret in the log", !logText.Contains(signSecret) && !statusText.Contains(signSecret));
	Check("the log has no worker path or body text", !logText.Contains("worker\":\"w1"));
	Console.WriteLine("  agent log (last 14 lines):");
	foreach (var line in agent.LogLines().TakeLast(14)) { Console.WriteLine("    " + line); }

	var serverLog = await agent.ServerLogAsync("relay-b", CancellationToken.None);
	Check("the admin key reads the server's log", serverLog.Contains("/v1/agent/handoff") && serverLog.Contains("/v1/state/:id") && allKeys.All(k => !serverLog.Contains(k)), serverLog[^Math.Min(900, serverLog.Length)..]);

	agent.Dispose();

	// --- the inbox -------------------------------------------------------------------------------------------------------
	Console.WriteLine("\n== inbox import ==");
	var folder2 = Path.Combine(Path.GetTempPath(), "alx-relay-harness-" + Guid.NewGuid().ToString("N")[..8]);
	Directory.CreateDirectory(Path.Combine(folder2, "inbox"));
	File.WriteAllText(Path.Combine(folder2, "inbox", "new.json"), JsonSerializer.Serialize(new { version = 1, name = "ibm-1", kind = "ibm", url = "https://relay.example.com/", agentKeyId = "aaaa1111", agentKey = P("alxr_aaaa1111_x"), adminKeyId = "bbbb2222", adminKey = P("y"), phoneKeyId = "cccc3333", phoneKey = P("z") }));
	File.WriteAllText(Path.Combine(folder2, "inbox", "bad-http.json"), JsonSerializer.Serialize(new { version = 1, name = "plain", kind = "other", url = "http://relay.example.com", agentKey = P("a"), phoneKey = P("b") }));
	File.WriteAllText(Path.Combine(folder2, "inbox", "bad-name.json"), JsonSerializer.Serialize(new { version = 1, name = "../x", kind = "other", url = "https://a.example", agentKey = P("a"), phoneKey = P("b") }));
	File.WriteAllText(Path.Combine(folder2, "inbox", "future.json"), JsonSerializer.Serialize(new { version = 9, name = "future", url = "https://a.example", agentKey = P("a"), phoneKey = P("b") }));
	var store2 = new RelayStore(folder2);
	var done = store2.ImportInbox();
	var imported = store2.Load();
	Check("a good inbox file is imported and deleted", imported.Targets.Count == 1 && imported.Targets[0].Name == "ibm-1" && imported.Targets[0].Url == "https://relay.example.com" && !File.Exists(Path.Combine(folder2, "inbox", "new.json")));
	Check("plain http to a server is refused and left alone", File.Exists(Path.Combine(folder2, "inbox", "bad-http.json")) && imported.Targets.All(t => t.Name != "plain"));
	Check("a bad name is refused and left alone", File.Exists(Path.Combine(folder2, "inbox", "bad-name.json")));
	Check("a newer format is left alone", File.Exists(Path.Combine(folder2, "inbox", "future.json")));
	Check("the import says what it did", done.Count == 4 && done.Any(line => line.StartsWith("ibm-1: added")));
	Check("the import wrote no key in plain text", !File.ReadAllText(store2.ConfigPath).Contains("alxr_aaaa1111_x"));

	// what Deploy-Aws.ps1 -Update leaves: a widget key for a server that is already here, and nothing else
	File.WriteAllText(Path.Combine(folder2, "inbox", "widget-only.json"), JsonSerializer.Serialize(new { version = 1, name = "ibm-1", widgetKeyId = "dddd4444", widgetKey = P("alxr_dddd4444_w") }));
	File.WriteAllText(Path.Combine(folder2, "inbox", "widget-stranger.json"), JsonSerializer.Serialize(new { version = 1, name = "nobody", widgetKeyId = "eeee5555", widgetKey = P("alxr_eeee5555_w") }));
	var widgetDone = store2.ImportInbox();
	var withWidget = store2.Load();
	var ibm = withWidget.Targets.First(t => t.Name == "ibm-1");
	Check("a widget-only file adds the key to the server that is already here", ibm.WidgetKeyId == "dddd4444" && ibm.WidgetKey == P("alxr_dddd4444_w") && !File.Exists(Path.Combine(folder2, "inbox", "widget-only.json")));
	Check("and keeps that server's other keys as they were", ibm.AgentKeyId == "aaaa1111" && ibm.PhoneKeyId == "cccc3333" && ibm.AdminKeyId == "bbbb2222" && ibm.Url == "https://relay.example.com");
	Check("a widget key for a server this PC doesn't have is left alone", File.Exists(Path.Combine(folder2, "inbox", "widget-stranger.json")) && withWidget.Targets.All(t => t.Name != "nobody") && widgetDone.Any(line => line.Contains("doesn't have")));
	Check("no widget key in plain text in targets.json", !File.ReadAllText(store2.ConfigPath).Contains("alxr_dddd4444_w"));

	Directory.Delete(folder, true);
	Directory.Delete(folder2, true);
}
finally {
	try { procA?.Kill(true); } catch { }
	try { procB?.Kill(true); } catch { }
}

Console.WriteLine($"\n{pass} passed, {fail} failed.");
return fail == 0 ? 0 : 1;
