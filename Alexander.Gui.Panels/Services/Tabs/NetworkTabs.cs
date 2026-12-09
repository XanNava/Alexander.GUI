using System.Globalization;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Services;

// Comcast: is the internet up, measured from this PC (the Core call net.check pings the gateway, then the internet - no login, no
// account data), with a warning when the gateway answers but the internet doesn't (most likely a Comcast outage). Checked every
// two minutes while the panel is loaded; a change is written to the panel's output log and the status bar. Comcast's own outage page
// can add its status text through the page reader (profile "comcast"). The bill and the data cap are not known: said, not guessed.
internal sealed class ComcastTab : IServiceTab {
	private string lastState = "";

	public string Id => "comcast";

	public string Title => "Comcast";

	public int Order => 40;

	public TimeSpan Every(ServiceContext context) => TimeSpan.FromMinutes(2);

	public async Task<ServiceSnapshot> ReadAsync(ServiceContext context, CancellationToken cancellationToken) {
		JsonObject net;

		try {
			net = await context.CallAsync("net.check", null, cancellationToken);
		}
		catch (InvalidOperationException exception) {
			return ServiceSnapshot.Problem("Comcast", $"The connection check runs in Alexander's Shell, which isn't answering: {exception.Message}");
		}

		var state = ServiceText.Str(net["state"]) ?? "ok";
		var headline = ServiceText.Str(net["headline"]) ?? "";
		Announce(context, state, headline);

		var gateway = ServiceText.Str(net["gateway"]);
		var gatewayMs = ServiceText.Num(net["gatewayMs"]);
		var internetMs = ServiceText.Num(net["internetMs"]);
		var rows = new List<Row> {
			new("Gateway", gateway is null ? "none found (no connection)" : gatewayMs is { } ms ? $"{gateway} - answers in {ms:0} ms" : $"{gateway} - no answer", gateway is not null && gatewayMs is null ? Tone.Bad : null),
			new("Internet", internetMs is null ? "no answer" : internetMs == 0 ? "answers (no echo time: pings are blocked, a connection works)" : $"answers in {internetMs:0} ms", internetMs is null ? Tone.Bad : internetMs > 150 ? Tone.Warn : null)
		};

		if (ServiceText.Num(net["uptime24h"]) is { } uptime) {
			rows.Add(new Row("Up in the last 24 h", $"{uptime:0.#}% of {ServiceText.Plural((int)(ServiceText.Num(net["samples24h"]) ?? 0), "check", "checks")}", uptime < 99 ? Tone.Warn : null));
		}

		if (ServiceText.Time(net["outageSince"]) is { } since) {
			rows.Add(new Row("Outage now", $"since {ServiceText.Local(since)} ({Math.Max(1, (int)(DateTimeOffset.Now - since).TotalMinutes)} min so far)", Tone.Bad));
		}

		if (ServiceText.Time(net["lastOutageFrom"]) is { } from) {
			var minutes = ServiceText.Num(net["lastOutageMinutes"]);
			rows.Add(new Row("Last outage", $"{ServiceText.Local(from)}{(minutes is { } length ? $", about {length:0} min" : "")}"));
		}

		if (ServiceText.Time(net["checkedAt"]) is { } checkedAt) {
			rows.Add(new Row("Checked", $"{ServiceText.Local(checkedAt)} (about every 2 minutes while this panel is loaded)"));
		}

		var blocks = new List<Block> { new RowsBlock("net", "Connection", rows, Fold: false) };
		var status = await PageReader.StatusAsync(context, cancellationToken);
		var actions = new List<ServiceAction> { new("Check now", ButtonKind.Normal, () => {
			context.ReadAgain();
			return Task.CompletedTask;
		}, "Pings the gateway and the internet again") };

		JsonObject? page = null;

		try {
			page = await context.CallAsync("pagedata.get", new JsonObject { ["profile"] = "comcast" }, cancellationToken);
		}
		catch (InvalidOperationException) {
			// The page reader part is optional.
		}

		if (page is not null && ServiceText.Flag(page["hasData"]) && page["data"] is JsonObject data) {
			var readAt = ServiceText.Time(page["receivedAt"]) ?? DateTimeOffset.Now;
			var outageRows = new List<Row>();

			if (ServiceText.Str(data["status"]) is { } text) {
				outageRows.Add(new Row("Status", text));
			}

			foreach (var message in (data["messages"] as JsonArray ?? []).Select(item => ServiceText.Str(item)).Where(item => item is not null)) {
				outageRows.Add(new Row("Says", message!));
			}

			blocks.Add(new RowsBlock("outage", $"Comcast's outage page (read {ServiceText.Ago(readAt)})", outageRows, Fold: false));
			actions.Add(new ServiceAction("Clear page data", ButtonKind.Danger, async () => {
				await context.CallAsync("pagedata.clear", new JsonObject { ["profile"] = "comcast" }, CancellationToken.None);
			}, "Deletes what the page reader sent from Comcast's page"));
		} else {
			blocks.Add(new NoteBlock("Comcast's own outage page hasn't been read. To add it: log in yourself in Chrome, open Comcast's outage status page, click the Alexander page reader, pick \"Comcast outage page\" and press Send."));
		}

		blocks.Add(new NoteBlock("Comcast's bill and data usage aren't read: nothing in Alexander has them, and the page reader only takes the outage status."));
		blocks.Add(PageReader.Section(status));
		actions.AddRange(PageReader.Setup(context, status));

		var tone = state switch {
			"ok" => Tone.Good,
			"slow" => Tone.Warn,
			_ => Tone.Bad
		};

		var title = state switch {
			"ok" => "Comcast - the internet is up",
			"slow" => "Comcast - the internet is slow",
			"outage" => "Comcast - likely an outage",
			"gateway-down" => "Comcast - the gateway doesn't answer",
			_ => "Comcast - no connection"
		};

		return new ServiceSnapshot(tone, title, headline, blocks, actions);
	}

	// A change of state is told once: in the panel's output log and, for trouble, the status bar.
	private void Announce(ServiceContext context, string state, string headline) {
		if (state == lastState) {
			return;
		}

		var first = lastState.Length == 0;
		lastState = state;

		if (state is "outage" or "gateway-down" or "offline") {
			context.Log($"WARNING: {headline}");
			context.Report($"Comcast: {headline}", isError: true);
		} else if (!first) {
			context.Log($"Back to normal: {headline}");
		}
	}
}

// LocalRouter: the facade over the boxes on the local network (a local LLM gateway, the home router, the Comcast gateway). Each has
// its own saved address and access token - the token goes to Core (router.connect), is kept encrypted for this Windows account and
// is never shown, logged or put in a file the repositories see. "Clear access" removes it (and with it any session): the card then
// reads signed out. Which box answers how is Core's adapter (Services\Connections\Connections.Router.cs); this only shows it.
internal sealed class LocalRouterTab : IServiceTab {
	public string Id => "localrouter";

	public string Title => "LocalRouter";

	public int Order => 50;

	public TimeSpan Every(ServiceContext context) => TimeSpan.FromSeconds(10);

	public async Task<ServiceSnapshot> ReadAsync(ServiceContext context, CancellationToken cancellationToken) {
		JsonObject answer;

		try {
			answer = await context.CallAsync("router.list", null, cancellationToken);
		}
		catch (InvalidOperationException exception) {
			return ServiceSnapshot.Problem("LocalRouter", $"The routers are reached from Alexander's Shell, which isn't answering: {exception.Message}");
		}

		var routers = (answer["routers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
		var blocks = new List<Block>();
		var worst = Tone.Off;
		var signedIn = 0;

		foreach (var router in routers) {
			var id = ServiceText.Str(router["id"]) ?? "";
			var label = ServiceText.Str(router["label"]) ?? id;
			var state = ServiceText.Str(router["state"]) ?? "";
			var address = ServiceText.Str(router["address"]);
			var isIn = ServiceText.Flag(router["signedIn"]);
			signedIn += isIn ? 1 : 0;

			var (tone, text) = state switch {
				"ok" => (Tone.Good, "● answering"),
				"unreachable" => (Tone.Bad, "✕ can't be reached"),
				"rejected" => (Tone.Bad, "✕ token refused"),
				"signed-out" => (Tone.Off, "○ signed out"),
				_ => (Tone.Off, "○ not set up")
			};

			worst = tone == Tone.Bad ? Tone.Bad : worst == Tone.Bad ? worst : tone == Tone.Good ? Tone.Good : worst;

			var rows = new List<Row> { new("Status", ServiceText.Str(router["headline"]) ?? "") };

			if (address is not null) {
				rows.Add(new Row("Address", address));
			}

			foreach (var fact in (router["facts"] as JsonArray ?? []).OfType<JsonObject>()) {
				rows.Add(new Row(ServiceText.Str(fact["label"]) ?? "", ServiceText.Str(fact["value"]) ?? ""));
			}

			var actions = new List<ServiceAction> {
				new(isIn ? "Update token…" : "Sign in…", isIn ? ButtonKind.Normal : ButtonKind.Good, () => SignInAsync(context, id, label, address), "Asks for the address and a token; the token is saved encrypted for your Windows account only")
			};

			if (isIn) {
				actions.Add(new ServiceAction("Clear access", ButtonKind.Danger, () => ClearAsync(context, id, label), "Removes the saved token and the session: the card reads signed out"));
			}

			blocks.Add(new CardBlock($"{label}  ·  {ServiceText.Str(router["kind"])}", text, tone, rows, actions));
		}

		blocks.Add(new NoteBlock("Each box talks through one adapter behind the same interface (Services\\Connections\\Connections.Router.cs), so another router is swapped in by one class. Only local addresses are accepted. The home router and the Comcast gateway show only what their admin page answers without a login until their product-specific adapter is added."));

		var tone2 = routers.Count == 0 ? Tone.Off : worst;
		return new ServiceSnapshot(tone2, "LocalRouter", $"{signedIn} of {routers.Count} signed in.", blocks, []);
	}

	private static async Task SignInAsync(ServiceContext context, string id, string label, string? address) {
		if (await context.AskAccessAsync($"Sign in to {label}", address) is not { } access) {
			return;
		}

		var status = await context.CallAsync("router.connect", new JsonObject { ["id"] = id, ["address"] = access.Address, ["token"] = access.Token }, CancellationToken.None);
		context.Report($"{label}: {ServiceText.Str(status["headline"])}", isError: ServiceText.Str(status["state"]) is "rejected" or "unreachable");
	}

	private static async Task ClearAsync(ServiceContext context, string id, string label) {
		if (!await context.ConfirmAsync($"Clear access to {label}?", "The saved token is removed from this PC and nothing more is sent to it. You can sign in again with a token.", "Clear access")) {
			return;
		}

		await context.CallAsync("router.clear", new JsonObject { ["id"] = id }, CancellationToken.None);
		context.Report($"{label}: access cleared.");
	}
}
