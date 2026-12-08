using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Alexander.Gui.Panels.Relay;

// Two real relays (the first serves the real phone app files) and the real RelayAgent over a fake phone API, left running for a
// browser test. args: relayOut webRoot outFile stopFile
var relayOut = args[0];
var webRoot = args[1];
var outFile = args[2];
var stopFile = args[3];

static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
static string Hash(string key) => B64(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

(string Id, string Key, string Hash, string[] Scopes, string Label) NewKey(string label, params string[] scopes) {
	const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
	var id = new string(Enumerable.Range(0, 8).Select(_ => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]).ToArray());
	var key = $"alxr_{id}_{B64(RandomNumberGenerator.GetBytes(32))}";
	return (id, key, Hash(key), scopes, label);
}

byte[] Protect(byte[] bytes) => bytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
byte[]? Unprotect(byte[] bytes) => bytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
string P(string text) => Convert.ToBase64String(Protect(Encoding.UTF8.GetBytes(text)));

string KeysJson(params (string Id, string Key, string Hash, string[] Scopes, string Label)[] keys) =>
	JsonSerializer.Serialize(keys.Select(k => new { id = k.Id, label = k.Label, scopes = k.Scopes, hash = k.Hash }));

Process Launch(int port, string keysJson, string name, string peers, string web) {
	var start = new ProcessStartInfo("dotnet", $"\"{Path.Combine(relayOut, "Alexander.ProxyServer.dll")}\"") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
	start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
	start.Environment["Relay__KeysJson"] = keysJson;
	start.Environment["Relay__Name"] = name;
	start.Environment["Relay__MaxWaitSeconds"] = "8";
	start.Environment["Relay__IdlePollSeconds"] = Environment.GetEnvironmentVariable("RIG_IDLE") ?? "40";
	start.Environment["Relay__Peers"] = peers;
	start.Environment["Relay__AllowedOrigins"] = peers;
	start.Environment["Relay__LogToConsole"] = "false";
	start.Environment["Relay__WebRoot"] = web;
	var process = Process.Start(start)!;
	process.OutputDataReceived += (_, _) => { };
	process.BeginOutputReadLine();
	process.ErrorDataReceived += (_, _) => { };
	process.BeginErrorReadLine();
	return process;
}

const int PortA = 47951, PortB = 47952;
string UrlA = $"http://127.0.0.1:{PortA}", UrlB = $"http://127.0.0.1:{PortB}";
var agentA = NewKey("A agent", "agent"); var adminA = NewKey("A admin", "admin"); var phoneA = NewKey("A phone", "read", "command");
var agentB = NewKey("B agent", "agent"); var adminB = NewKey("B admin", "admin"); var phoneB = NewKey("B phone", "read", "command");
var procA = Launch(PortA, KeysJson(agentA, adminA, phoneA), "relay-a", UrlB, webRoot);
var procB = Launch(PortB, KeysJson(agentB, adminB, phoneB), "relay-b", UrlA, webRoot);

var folder = Path.Combine(Path.GetTempPath(), "alx-relay-serve-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(folder);
new RelayStore(folder).Save(new RelayConfigFile {
	Enabled = true,
	Targets = [
		new RelayTargetConfig { Name = "relay-a", Kind = "ibm", Url = UrlA, AgentKeyId = agentA.Id, AgentKey = P(agentA.Key), AdminKeyId = adminA.Id, AdminKey = P(adminA.Key), PhoneKeyId = phoneA.Id, PhoneKey = P(phoneA.Key) },
		new RelayTargetConfig { Name = "relay-b", Kind = "azure", Url = UrlB, AgentKeyId = agentB.Id, AgentKey = P(agentB.Key), AdminKeyId = adminB.Id, AdminKey = P(adminB.Key), PhoneKeyId = phoneB.Id, PhoneKey = P(phoneB.Key) }
	]
});

var runningUntil = DateTimeOffset.MinValue;
var asked = new List<string>();

Task<(int, string)> Fake(string method, string path, string query, string body, string who, bool stepUp, CancellationToken token) {
	lock (asked) { asked.Add($"{method} {path} {who}"); }
	var running = DateTimeOffset.UtcNow < runningUntil;
	var worker = (running ? "running" : "ok");

	(int, string) answer = (method, path) switch {
		("GET", "/v1/projects") => (200, $"{{\"projects\":[{{\"id\":\"p1\",\"name\":\"Sys0\",\"workers\":3,\"running\":{(running ? 1 : 0)},\"waiting\":1,\"failed\":0}},{{\"id\":\"p2\",\"name\":\"Notes\",\"workers\":1}}]}}"),
		("GET", "/v1/usage") => (200, "{\"capPercent\":80,\"gameRunning\":false,\"budget\":{\"spent\":3,\"max\":10}}"),
		("GET", "/v1/runs") => (200, "{\"running\":[],\"recent\":[]}"),
		("GET", "/v1/projects/p1/workers") => (200, $"{{\"project\":{{\"id\":\"p1\",\"name\":\"Sys0\"}},\"workers\":[{{\"id\":\"w1\",\"name\":\"Build\",\"state\":\"{worker}\",\"folder\":\"Tools\",\"questions\":0,\"lastRun\":\"{DateTimeOffset.UtcNow.AddMinutes(-5):O}\",\"risky\":false}},{{\"id\":\"w2\",\"name\":\"Nightly\",\"state\":\"waiting\",\"folder\":\"Tools\",\"questions\":2,\"risky\":true}}]}}"),
		("GET", "/v1/workers/w1") => (200, $"{{\"id\":\"w1\",\"name\":\"Build\",\"state\":\"{worker}\",\"lastRun\":\"{DateTimeOffset.UtcNow.AddMinutes(-5):O}\",\"project\":{{\"id\":\"p1\"}},\"risks\":[],\"permissions\":\"read files\",\"disabled\":false,\"paused\":false,\"commands\":[{{\"index\":0,\"kind\":\"command\",\"text\":\"dotnet build\",\"ran\":\"{DateTimeOffset.UtcNow.AddMinutes(-5):O}\",\"exit\":0,\"output\":\"Build succeeded.\",\"questions\":[],\"todos\":[]}}]}}"),
		("GET", "/v1/runs/w1") => (200, $"{{\"state\":\"{(running ? "running" : "done")}\",\"tail\":\"compiling...\\nstep 2\"}}"),
		("POST", "/v1/runs") => StartRun(body),
		("POST", "/v1/runs/w1/stop") => (200, "{\"stopping\":true}"),
		_ => (404, "{\"error\":\"not found\"}")
	};

	return Task.FromResult(answer);
}

(int, string) StartRun(string body) {
	if (!body.Contains("\"confirm\"")) { return (428, "{\"error\":\"type the name\",\"confirm\":\"Build\",\"reasons\":[\"it runs commands\"]}"); }
	runningUntil = DateTimeOffset.UtcNow.AddSeconds(25);
	return (202, "{\"started\":true}");
}

var agent = new RelayAgent(folder, Fake, Protect, Unprotect);
agent.Start();
string? code = null;

for (var i = 0; i < 60 && code is null; i++) {
	code = agent.PairingText(out _);

	if (code is null) { await Task.Delay(500); }
}

File.WriteAllText(outFile, JsonSerializer.Serialize(new { a = UrlA, b = UrlB, code, pidA = procA.Id, pidB = procB.Id, folder }));
Console.WriteLine("ready");

while (!File.Exists(stopFile) && DateTime.UtcNow < DateTime.UtcNow.AddHours(1)) {
	await Task.Delay(1000);

	if (procA.HasExited && procB.HasExited) { break; }
}

agent.Dispose();
try { procA.Kill(true); } catch { }
try { procB.Kill(true); } catch { }
lock (asked) { File.WriteAllLines(outFile + ".calls", asked); }
