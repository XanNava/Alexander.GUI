using System.Text.Json;
using System.Text.Json.Nodes;

using Alexander.Gui.Panels.Relay;
using Alexander.Gui.Panels.Workers;

namespace Alexander.Gui.Panels.Phone;

// The phone API's hot half. The GUI's phone gateway (Gui.Phone.*.cs, stable, in the host) has already done everything
// that needs trusting - TLS from Tailscale, the Host and Origin checks, sign-in, scopes, rate limits, the audit log -
// and forwards what is left to HandleAsync here, by name (reflection on this type, BCL and Abstractions types only), so
// this half reloads with the panels like any panel does and nothing in IPanelHost changed.
//
//   Attach(...)  after each panels load, with the three things the host gives a panel (a named Core call, one AI request,
//                the saved panel state) plus DPAPI for the push secrets and the phone folder (%AppData%\Alexander\Gui\phone)
//   Detach()     before the next load (or on shutdown): nothing here may stay referenced, or this load context
//                could never be unloaded
//   HandleAsync  one request: a status and a JSON body
//
// A run the phone started keeps going when the panels reload (it is just a task); the new generation lists it (the runs
// registry is WorkerRunner's) and can stop it, but it won't push for its end - the old generation's notifier is gone.
public static class PhoneApi {
	private static readonly object Gate = new();
	private static PhoneContext? current;

	public static void Attach(
		Func<string, string?, CancellationToken, Task<string?>> call,
		Func<string, string?, string?, CancellationToken, Task<AiAnswer>> ask,
		Func<string, CancellationToken, Task<string?>> readState,
		Func<byte[], byte[]> protect,
		Func<byte[], byte[]?> unprotect,
		string phoneFolder) {

		lock (Gate) {
			current?.Dispose();
			current = new PhoneContext(call, ask, readState, protect, unprotect, phoneFolder);
		}
	}

	public static void Detach() {
		lock (Gate) {
			current?.Dispose();
			current = null;
		}
	}

	// Whether the web app can find this worker: its folder is one of the projects the phone side lists (a Folders filter, or a folder a Workers list has an
	// order for). Null when the phone side isn't attached (nothing can be said). The Projects panel shows it beside each worker, since a worker the web app
	// can't find is never shown to anyone, whatever the project says.
	internal static async Task<bool?> KnowsWorkerAsync(string path, CancellationToken token) {
		PhoneContext? context;

		lock (Gate) {
			context = current;
		}

		if (context is null) {
			return null;
		}

		try {
			return await context.Projects.FindByPathAsync(path, token).ConfigureAwait(false) is not null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException) {
			return null;
		}
	}

	public static async Task<(int Status, string Json)> HandleAsync(string method, string path, string query, string body, string who, bool stepUp, CancellationToken token) {
		PhoneContext? context;

		lock (Gate) {
			context = current;
		}

		if (context is null) {
			return (503, PhoneJson.Error("the phone API is reloading - try again in a moment"));
		}

		try {
			var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

			// "/v1/..." - the version is the gateway's business; what is left is routed here.
			return segments.Length < 2 || segments[0] != "v1"
				? (404, PhoneJson.Error("not found"))
				: await new PhoneRouter(context).RouteAsync(method, segments[1..], query, body, who, stepUp, token).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or TimeoutException or System.Net.Http.HttpRequestException) {
			// No detail: it could name a path or a prompt, and the phone has no use for it. The panels' own report has the rest.
			return (500, PhoneJson.Error("that failed on the PC"));
		}
	}
}

// Everything a generation owns: the host's delegates and the parts built on them.
internal sealed class PhoneContext : IDisposable {
	private readonly Func<string, string?, string?, CancellationToken, Task<AiAnswer>> ask;
	private readonly Func<string, CancellationToken, Task<string?>> readState;

	public PhoneContext(
		Func<string, string?, CancellationToken, Task<string?>> call,
		Func<string, string?, string?, CancellationToken, Task<AiAnswer>> ask,
		Func<string, CancellationToken, Task<string?>> readState,
		Func<byte[], byte[]> protect,
		Func<byte[], byte[]?> unprotect,
		string folder) {

		Call = call;
		this.ask = ask;
		this.readState = readState;
		Protect = protect;
		Unprotect = unprotect;
		Folder = folder;
		Projects = new PhoneProjects(this);
		Runs = new PhoneRuns(this);
		Notify = new PhoneNotify(this);
		Friends = new PhoneFriends(this);

		// The relay agent (Relay\): dials out to the cloud relays, puts the lists there and fetches the phone's signed commands, which it hands to HandleAsync below.
		// Off until the user turns it on in the Relay panel. It restarts with every panels load, like everything here.
		RelayLink = new RelayAgent(Path.GetFullPath(Path.Combine(folder, "..", "relay")), (method, path, query, body, who, stepUp, token) => PhoneApi.HandleAsync(method, path, query, body, who, stepUp, token), protect, unprotect);
		RelayLink.Start();
	}

	public Func<string, string?, CancellationToken, Task<string?>> Call { get; }
	public Func<byte[], byte[]> Protect { get; }
	public Func<byte[], byte[]?> Unprotect { get; }
	public string Folder { get; }
	public PhoneProjects Projects { get; }
	public PhoneRuns Runs { get; }
	public PhoneNotify Notify { get; }
	public PhoneFriends Friends { get; }
	public RelayAgent RelayLink { get; }

	public Task<AiAnswer> AskAsync(string prompt, string? input, string folder, CancellationToken token) => ask(prompt, input, folder, token);

	// One panel-state section as the host saved it ("folders", "workers.order"), as JSON; null when there is none.
	public async Task<string?> ReadStateAsync(string key, CancellationToken token) {
		try {
			return await readState(key, token).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is InvalidOperationException or TimeoutException) {
			return null;
		}
	}

	public void Dispose() {
		Notify.Dispose();
		RelayLink.Dispose();
	}
}

// The routes. Segments are what follows /v1/ (the gateway has already decoded them and refused any with "/", ".." or controls).
internal sealed class PhoneRouter(PhoneContext context) {
	// Who the relay agent says a friend's command is from (RelayAgentFriends.cs).
	private const string FriendWho = "relay:friend";

	private static (int, string) Denied() => (403, PhoneJson.Error("not for this caller"));

	public async Task<(int Status, string Json)> RouteAsync(string method, string[] seg, string query, string body, string who, bool stepUp, CancellationToken token) {
		switch (seg[0], seg.Length, method) {
			case ("projects", 1, "GET"):
				return await context.Projects.ListJsonAsync(token).ConfigureAwait(false);

			case ("projects", 3, "GET") when seg[2] == "workers":
				return await context.Projects.WorkersJsonAsync(seg[1], token).ConfigureAwait(false);

			case ("workers", 2, "GET"):
				return await context.Projects.DetailJsonAsync(seg[1], token).ConfigureAwait(false);

			case ("workers", 2, "PATCH"):
				return await context.Runs.EditAsync(seg[1], PhoneJson.Body(body), token).ConfigureAwait(false);

			case ("workers", 3, "POST") when seg[2] == "answers":
				return await context.Runs.AnswerAsync(seg[1], PhoneJson.Body(body), token).ConfigureAwait(false);

			case ("workers", 3, "POST") when seg[2] == "continue":
				return await context.Runs.StartAsync(seg[1], "continue", PhoneJson.Body(body), who, token).ConfigureAwait(false);

			case ("runs", 1, "GET"):
				return await context.Runs.ListJsonAsync(token).ConfigureAwait(false);

			case ("runs", 1, "POST"): {
				var start = PhoneJson.Body(body);
				return await context.Runs.StartAsync(PhoneJson.Str(start, "worker") ?? "", PhoneJson.Str(start, "mode") ?? "run", start, who, token).ConfigureAwait(false);
			}

			case ("runs", 2, "GET"):
				return await context.Runs.StateJsonAsync(seg[1], token).ConfigureAwait(false);

			case ("runs", 3, "POST") when seg[2] == "stop":
				return await context.Runs.StopAsync(seg[1], token).ConfigureAwait(false);

			case ("usage", 1, "GET"):
				return await context.Runs.UsageJsonAsync(token).ConfigureAwait(false);

			case ("widget", 1, "GET"):
				return await context.Projects.WidgetJsonAsync(token).ConfigureAwait(false);

			// Friends (PhoneFriends.cs). A friend's own commands arrive as who == "relay:friend" and reach ONLY the answers and continue routes below;
			// the owner's routes refuse that caller outright, whatever the relay or the guard in front did or didn't catch.
			case ("friends", 1, "GET"):
				return who == FriendWho ? Denied() : context.Friends.ListJson();

			case ("shares", 1, "POST"):
				return who == FriendWho ? Denied() : await context.Friends.ShareAsync(PhoneJson.Body(body), token).ConfigureAwait(false);

			case ("friends", 3, "GET") when seg[2] == "share":
				return who is "relay:snapshot" or "pc" ? await context.Friends.ShareJsonAsync(seg[1], token).ConfigureAwait(false) : Denied();

			case ("friends", 3, "POST") when seg[2] == "answers":
				return who == FriendWho ? await context.Friends.AnswerAsync(seg[1], PhoneJson.Body(body), token).ConfigureAwait(false) : Denied();

			case ("friends", 3, "POST") when seg[2] == "continue":
				return who == FriendWho ? await context.Friends.ContinueAsync(seg[1], PhoneJson.Body(body), token).ConfigureAwait(false) : Denied();

			case ("admin", 2, "GET") when seg[1] == "push":
				return (200, context.Notify.StatusJson().ToJsonString());

			case ("admin", 2, "PUT") when seg[1] == "push":
				// Where the notifications go is the PC's to say (a phone session that could change it could send them anywhere).
				return who == "pc" ? context.Notify.Configure(PhoneJson.Body(body)) : (403, PhoneJson.Error("the push service is set up from the PC (Tools\\Phone.ps1 push-init)"));

			case ("admin", 3, "POST") when seg[1] == "push" && seg[2] == "test":
				return await context.Notify.TestAsync(token).ConfigureAwait(false);

			default:
				return (404, PhoneJson.Error("not found"));
		}
	}
}

internal static class PhoneJson {
	public static string Error(string message) => new JsonObject { ["error"] = message }.ToJsonString();

	public static (int, string) Reply(int status, JsonNode node) => (status, node.ToJsonString());

	public static JsonObject? Body(string body) {
		if (string.IsNullOrWhiteSpace(body)) {
			return new JsonObject();
		}

		try {
			return JsonNode.Parse(body) as JsonObject;
		}
		catch (JsonException) {
			return null;
		}
	}

	public static string? Str(JsonObject? obj, string name) => obj is not null && obj.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

	public static int? Int(JsonObject? obj, string name) => obj is not null && obj.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

	public static bool? Bool(JsonObject? obj, string name) => obj is not null && obj.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

	// A property of an object, whatever its case (the host saves panel state in its own naming).
	public static JsonElement? Prop(JsonElement element, string name) {
		if (element.ValueKind != JsonValueKind.Object) {
			return null;
		}

		foreach (var property in element.EnumerateObject()) {
			if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) {
				return property.Value;
			}
		}

		return null;
	}

	public static string Clip(string? text, int max) {
		text ??= "";
		return text.Length <= max ? text : text[^max..];
	}

	public static string Time(DateTimeOffset? at) => at is { } value ? value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) : "";
}
