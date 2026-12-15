using System.Globalization;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Services;

// Tabs fed by the page reader: a small Chrome extension (Alexander.UI.Browser\page-reader) that reads the page the user has open
// - the bank, a utility - keeps only a whitelist of fields and posts them to Alexander on 127.0.0.1. Alexander's side (Core,
// Services\Connections\Connections.PageData.cs) checks the token, cuts the post down to the whitelist again, keeps it encrypted for
// this Windows account until it expires, and answers pagedata.get / pagedata.status / pagedata.clear to these tabs. The user logs in
// by themselves; nothing here (or in the extension) sees a password, a code or a full account number, and everything is read-only.
internal static class PageReader {
	public static async Task<JsonObject?> StatusAsync(ServiceContext context, CancellationToken cancellationToken) {
		try {
			return await context.CallAsync("pagedata.status", null, cancellationToken);
		}
		catch (InvalidOperationException) {
			return null;
		}
	}

	// <repo>\Alexander.GUI\Alexander.UI.Browser\page-reader, found by walking up from where the GUI runs.
	public static string? ExtensionFolder() {
		for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent) {
			foreach (var candidate in new[] { Path.Combine(folder.FullName, "Alexander.UI.Browser", "page-reader"), Path.Combine(folder.FullName, "Alexander.GUI", "Alexander.UI.Browser", "page-reader") }) {
				if (File.Exists(Path.Combine(candidate, "manifest.json"))) {
					return candidate;
				}
			}
		}

		return null;
	}

	public static RowsBlock Section(JsonObject? status) {
		var rows = new List<Row>();

		if (status is null) {
			rows.Add(new Row("Receiver", "unknown: Alexander's Shell isn't answering", Tone.Warn));
		} else {
			var listening = ServiceText.Flag(status["listening"]);
			var tokenSet = ServiceText.Flag(status["tokenSet"]);
			var port = ServiceText.Num(status["port"]) ?? 0;

			rows.Add(new Row("Receiver", listening ? $"listening on 127.0.0.1:{port:0} (this PC only)" : tokenSet ? $"not listening{(ServiceText.Str(status["lastError"]) is { } error ? ": " + error : " yet")}" : "off until you make a token", listening ? Tone.Good : tokenSet ? Tone.Warn : null));
			rows.Add(new Row("Extension token", tokenSet ? $"made {ServiceText.Local(ServiceText.Time(status["tokenCreated"]) ?? DateTimeOffset.Now)} (it can't be shown again; a new one replaces it)" : "none yet"));

			if (!ServiceText.Flag(status["protected"])) {
				rows.Add(new Row("Stored data", "Windows' data protection isn't available, so nothing is kept", Tone.Bad));
			}

			if (ServiceText.Time(status["lastReceived"]) is { } last) {
				rows.Add(new Row("Last post received", ServiceText.Local(last)));
			}
		}

		return new RowsBlock("pagereader", "Page reader (Chrome extension)", rows, Fold: true, OpenByDefault: false);
	}

	// Make a token (Good while there is none), open the extension's folder to load it in Chrome.
	public static IReadOnlyList<ServiceAction> Setup(ServiceContext context, JsonObject? status) {
		var tokenSet = status is not null && ServiceText.Flag(status["tokenSet"]);
		var folder = ExtensionFolder();

		return [
			new ServiceAction(tokenSet ? "New extension token" : "Make extension token", tokenSet ? ButtonKind.Normal : ButtonKind.Good, () => MakeTokenAsync(context, tokenSet), "Makes the token you paste into the page reader's popup once; it is copied, never shown", status is not null),
			new ServiceAction("Open extension folder", ButtonKind.Normal, () => {
				context.Host.RevealInFileManager(folder!);
				return Task.CompletedTask;
			}, "Chrome: chrome://extensions, Developer mode, Load unpacked, pick this folder", folder is not null),
			new ServiceAction("Turn page reader off", ButtonKind.Normal, () => TurnOffAsync(context), "Forgets the extension token and stops listening: the extension can't post until you make a new token", tokenSet)
		];
	}

	private static async Task TurnOffAsync(ServiceContext context) {
		if (!await context.ConfirmAsync("Turn the page reader off?", "The extension token is forgotten and Alexander stops listening. Data already read stays until it expires (use \"Clear\" on a tab to remove it now).", "Turn off")) {
			return;
		}

		await context.CallAsync("pagedata.token.clear", null, CancellationToken.None);
		context.Report("Page reader off: no token, not listening.");
	}

	private static async Task MakeTokenAsync(ServiceContext context, bool replacing) {
		if (replacing && !await context.ConfirmAsync("Make a new extension token?", "The token already in the extension stops working. Paste the new one into the page reader's popup (Settings).", "Make it")) {
			return;
		}

		var made = await context.CallAsync("pagedata.token.new", null, CancellationToken.None);

		if (ServiceText.Str(made["token"]) is not { } token) {
			throw new InvalidOperationException("No token came back.");
		}

		context.Host.CopyText(token);
		context.Report("Extension token copied. Paste it into the page reader's popup (Settings), then clear the clipboard: it can't be shown again.");
	}
}

internal abstract class PageDataTab : IServiceTab {
	public abstract string Id { get; }

	public abstract string Title { get; }

	public abstract int Order { get; }

	// "the bank's page", "the electricity bill page": said when nothing has been read.
	protected abstract string Page { get; }

	public virtual TimeSpan Every(ServiceContext context) => TimeSpan.FromSeconds(5);

	// Draws what the page reader sent (already filtered by the extension and by Alexander) into blocks; says how it stands.
	protected abstract (Tone Tone, string Detail) Show(JsonObject data, List<Block> blocks);

	protected virtual string ClearLabel => "Clear data";

	public async Task<ServiceSnapshot> ReadAsync(ServiceContext context, CancellationToken cancellationToken) {
		JsonObject record;
		JsonObject? status = await PageReader.StatusAsync(context, cancellationToken);

		try {
			record = await context.CallAsync("pagedata.get", new JsonObject { ["profile"] = Id }, cancellationToken);
		}
		catch (InvalidOperationException exception) {
			return ServiceSnapshot.Problem(Title, $"Alexander's Shell isn't answering: {exception.Message}");
		}

		var blocks = new List<Block>();
		var has = ServiceText.Flag(record["hasData"]);
		var actions = new List<ServiceAction>();
		Tone tone;
		string title;
		string detail;

		if (!has || record["data"] is not JsonObject data) {
			tone = Tone.Off;
			title = $"{Title} - nothing read yet";
			detail = $"Nothing has been read from {Page}.";
			blocks.Add(new NoteBlock($"Log in yourself in Chrome and open {Page}, click the Alexander page reader, pick \"{Title}\" and press Send. Only a short whitelist of fields (not passwords, codes or full account numbers) is kept, encrypted for your Windows account, and it expires by itself. Set-up steps: Alexander.UI.Browser\\page-reader\\README.md."));
		} else {
			var readAt = ServiceText.Time(record["receivedAt"]) ?? DateTimeOffset.Now;
			var (shownTone, shownDetail) = Show(data, blocks);
			var stale = DateTimeOffset.Now - readAt > TimeSpan.FromHours(24);

			tone = stale && shownTone == Tone.Good ? Tone.Warn : shownTone;
			title = $"{Title} - read {ServiceText.Ago(readAt)}";
			var expires = ServiceText.Time(record["expiresAt"]);
			detail = $"{shownDetail}{(stale ? " This is more than a day old." : "")} Kept until {(expires is { } until ? ServiceText.Local(until) : "it expires")}.";
			actions.Add(new ServiceAction(ClearLabel, ButtonKind.Danger, async () => {
				if (await context.ConfirmAsync($"{ClearLabel}?", $"This deletes what the page reader sent for {Title} from this PC now. It can be read again from the page.", "Clear")) {
					await context.CallAsync("pagedata.clear", new JsonObject { ["profile"] = Id }, CancellationToken.None);
				}
			}, "Deletes what is kept for this tab from this PC"));
		}

		blocks.Add(PageReader.Section(status));
		actions.AddRange(PageReader.Setup(context, status));
		return new ServiceSnapshot(tone, title, detail, blocks, actions);
	}

	protected static string DateText(string? iso) {
		if (iso is null || !DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) {
			return iso ?? "unknown";
		}

		var days = (date.Date - DateTime.Today).Days;
		var when = days == 0 ? "today" : days == 1 ? "tomorrow" : days == -1 ? "yesterday" : days > 1 ? $"in {days} days" : $"{-days} days ago";
		return $"{date:ddd MMM d yyyy} ({when})";
	}

	protected static int? DaysUntil(string? iso) {
		return iso is not null && DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? (date.Date - DateTime.Today).Days : null;
	}
}

internal sealed class UmpquaTab : PageDataTab {
	public override string Id => "umpqua";

	public override string Title => "Umpqua Bank";

	public override int Order => 60;

	protected override string Page => "the bank's page";

	protected override string ClearLabel => "Clear bank data";

	protected override (Tone Tone, string Detail) Show(JsonObject data, List<Block> blocks) {
		var accounts = (data["accounts"] as JsonArray ?? []).OfType<JsonObject>().ToList();
		var transactions = (data["transactions"] as JsonArray ?? []).OfType<JsonObject>().ToList();

		if (accounts.Count > 0) {
			blocks.Add(new RowsBlock("accounts", "Balances", [.. accounts.Select(account => {
				var name = ServiceText.Str(account["name"]) ?? "Account";
				var mask = ServiceText.Str(account["mask"]);
				var balance = ServiceText.Num(account["balance"]);
				var available = ServiceText.Num(account["available"]);
				var value = balance is { } amount ? ServiceText.Money(amount) : available is { } free ? $"{ServiceText.Money(free)} available" : "no balance on the page";

				if (balance is not null && available is { } also && Math.Abs(also - balance.Value) > 0.004) {
					value += $" ({ServiceText.Money(also)} available)";
				}

				return new Row(mask is not null && !name.Contains(mask, StringComparison.Ordinal) ? $"{name} {mask}" : name, value, balance < 0 ? Tone.Warn : null);
			})], Fold: false));
		} else {
			blocks.Add(new NoteBlock("No balances were on the page that was read."));
		}

		if (transactions.Count > 0) {
			blocks.Add(new RowsBlock("transactions", $"Recent transactions ({transactions.Count})", [.. transactions.Take(40).Select(item => {
				var amount = ServiceText.Num(item["amount"]) ?? 0;
				return new Row($"{ServiceText.Str(item["date"]) ?? "?"}   {ServiceText.Str(item["description"]) ?? ""}", ServiceText.Signed(amount), amount > 0 ? Tone.Good : null);
			})], Fold: true, OpenByDefault: true));
		} else {
			blocks.Add(new NoteBlock("No transactions were on the page that was read."));
		}

		return (Tone.Good, $"{ServiceText.Plural(accounts.Count, "account", "accounts")}, {ServiceText.Plural(transactions.Count, "transaction", "transactions")}. Read-only: nothing is ever clicked, sent or paid for you.");
	}
}

// Electricity and water read the same way: the bill's page gives an amount due, a due date, usage.
internal abstract class BillTab : PageDataTab {
	protected abstract string Unit { get; }

	protected override (Tone Tone, string Detail) Show(JsonObject data, List<Block> blocks) {
		var rows = new List<Row>();
		var due = ServiceText.Num(data["amountDue"]);
		var dueDate = ServiceText.Str(data["dueDate"]);

		rows.Add(new Row("Amount due", due is { } amount ? ServiceText.Money(amount) : "not on the page"));
		rows.Add(new Row("Due date", dueDate is null ? "not on the page" : DateText(dueDate), DaysUntil(dueDate) is < 0 ? Tone.Bad : DaysUntil(dueDate) is <= 3 ? Tone.Warn : null));

		if (ServiceText.Num(data["lastBill"]) is { } last) {
			rows.Add(new Row("Last bill", ServiceText.Money(last)));
		}

		if (data["usage"] is JsonObject usage && ServiceText.Num(usage["value"]) is { } used) {
			rows.Add(new Row("Usage", $"{used.ToString("0.##", CultureInfo.InvariantCulture)} {ServiceText.Str(usage["unit"]) ?? Unit}".Trim()));
		}

		if (ServiceText.Str(data["statementDate"]) is { } statement) {
			rows.Add(new Row("Statement date", DateText(statement)));
		}

		blocks.Add(new RowsBlock("bill", Title, rows, Fold: false));
		var days = DaysUntil(dueDate);

		return (days is < 0 ? Tone.Bad : days is <= 3 ? Tone.Warn : Tone.Good, due is { } owed && days is not null ? $"{ServiceText.Money(owed)} due {(days < 0 ? "- overdue" : $"in {days} day(s)")}." : "From the bill page.");
	}
}

internal sealed class ElectricityTab : BillTab {
	public override string Id => "electricity";

	public override string Title => "Electricity";

	public override int Order => 70;

	protected override string Page => "the electricity account's bill page";

	protected override string Unit => "kWh";
}

internal sealed class WaterTab : BillTab {
	public override string Id => "water";

	public override string Title => "Water";

	public override int Order => 80;

	protected override string Page => "the water account's bill page";

	protected override string Unit => "";
}

internal sealed class GarbageTab : PageDataTab {
	public override string Id => "garbage";

	public override string Title => "Garbage";

	public override int Order => 90;

	protected override string Page => "the garbage service's schedule page";

	protected override (Tone Tone, string Detail) Show(JsonObject data, List<Block> blocks) {
		var rows = new List<Row>();
		var next = ServiceText.Str(data["nextPickup"]);
		var days = DaysUntil(next);

		rows.Add(new Row("Next pickup", next is null ? "not on the page" : DateText(next), days is >= 0 and <= 1 ? Tone.Warn : null));

		if (ServiceText.Str(data["serviceDay"]) is { } day) {
			rows.Add(new Row("Service day", day));
		}

		if (data["items"] is JsonArray items && items.Count > 0) {
			rows.Add(new Row("Collected", string.Join(", ", items.Select(item => ServiceText.Str(item) ?? "").Where(text => text.Length > 0))));
		}

		if (ServiceText.Str(data["note"]) is { } note) {
			rows.Add(new Row("Note", note));
		}

		blocks.Add(new RowsBlock("pickup", "Pickup", rows, Fold: false));
		return (days is >= 0 and <= 1 ? Tone.Warn : Tone.Good, days is 0 ? "Pickup is today: bins out." : days is 1 ? "Pickup is tomorrow: bins out tonight." : days is { } ahead and > 1 ? $"Next pickup in {ahead} days." : "From the schedule page.");
	}
}
