using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels.Services;

// The Claude and ChatGPT tabs: what the AI has cost against the budget, from the records Alexander already keeps (the Core call
// ai.usage: ai-spend.json's days, hours and per-model spending, the budget, the clients - never a key). Claude keeps everything
// the old "Claude API usage" window showed: the total and today, the 14-day / hourly chart, the Claude app's usage bar (read from
// the app's window), the Details and Print. ChatGPT shows the OpenAI models' spending and says plainly what it can't know.
internal abstract class AiUsageTab : IServiceTab {
	public abstract string Id { get; }

	public abstract string Title { get; }

	public abstract int Order { get; }

	// "Claude" / "ChatGPT": what the tab calls this provider.
	protected abstract string Name { get; }

	// The provider names clients carry ("claude", "openai") and which model ids are this provider's.
	protected abstract bool OwnClient(string provider);

	protected abstract bool OwnModel(string model);

	public virtual TimeSpan Every(ServiceContext context) => TimeSpan.FromSeconds(3);

	protected JsonObject? Last;

	public abstract Task<ServiceSnapshot> ReadAsync(ServiceContext context, CancellationToken cancellationToken);

	public virtual Task RefreshAsync(ServiceContext context, CancellationToken cancellationToken) => Task.CompletedTask;

	protected static Dictionary<string, double> Map(JsonNode? node) {
		var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

		if (node is JsonObject obj) {
			foreach (var (key, value) in obj) {
				if (ServiceText.Num(value) is { } number) {
					map[key] = number;
				}
			}
		}

		return map;
	}

	// The 14 days ending today, and the 24 hours ending now - the chart's two modes.
	protected static ChartBlock Chart(Dictionary<string, double> days, Dictionary<string, double> hours, string title) {
		var today = DateTime.Today;
		var daily = new List<ChartPoint>();

		for (var back = 13; back >= 0; back--) {
			var date = today.AddDays(-back);
			var value = days.GetValueOrDefault(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
			daily.Add(new ChartPoint(date.Day.ToString(CultureInfo.InvariantCulture), value, $"{date:ddd yyyy-MM-dd}: {ServiceText.Money(value)}", back == 0));
		}

		var now = DateTime.Now;
		var hourly = new List<ChartPoint>();

		for (var back = 23; back >= 0; back--) {
			var hour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0).AddHours(-back);
			var value = hours.GetValueOrDefault(hour.ToString("yyyy-MM-dd HH", CultureInfo.InvariantCulture));
			hourly.Add(new ChartPoint(hour.Hour.ToString(CultureInfo.InvariantCulture), value, $"{hour:ddd yyyy-MM-dd HH}:00: {ServiceText.Money(value)}", back == 0));
		}

		return new ChartBlock("chart", title, [new ChartMode("Daily", daily), new ChartMode("Hourly", hourly)], ServiceText.Money);
	}

	protected IReadOnlyList<Row> ModelRows(Dictionary<string, double> models, out double ownTotal, out double otherTotal) {
		var mine = models.Where(pair => OwnModel(pair.Key)).OrderByDescending(pair => pair.Value).ToList();
		ownTotal = mine.Sum(pair => pair.Value);
		otherTotal = models.Where(pair => !OwnModel(pair.Key)).Sum(pair => pair.Value);

		var rows = mine.Select(pair => new Row(pair.Key, ServiceText.Money(pair.Value))).ToList();

		if (rows.Count > 0) {
			rows.Add(new Row($"{Name} total", ServiceText.Money(ownTotal)));
		}

		return rows;
	}
}

internal sealed class ClaudeTab : AiUsageTab {
	private DateTimeOffset appReadStarted = DateTimeOffset.MinValue;

	public override string Id => "claude";

	public override string Title => "Claude";

	public override int Order => 10;

	protected override string Name => "Claude";

	protected override bool OwnClient(string provider) => provider.Equals("claude", StringComparison.OrdinalIgnoreCase);

	protected override bool OwnModel(string model) => model.StartsWith("claude", StringComparison.OrdinalIgnoreCase);

	public override TimeSpan Every(ServiceContext context) {
		return int.TryParse(context.Setting("autoUpdate"), out var seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(3);
	}

	// The refresh button reads the Claude app's usage from its window now.
	public override Task RefreshAsync(ServiceContext context, CancellationToken cancellationToken) {
		return ClaudeApp.RefreshUsageAsync(cancellationToken);
	}

	public override async Task<ServiceSnapshot> ReadAsync(ServiceContext context, CancellationToken cancellationToken) {
		// The app's usage only changes in the file when the GUI made an AI request: read it from the window again once the
		// reading is 5 minutes old (or as often as Auto update says) - one read at a time, quietly nothing if the app isn't open.
		var interval = int.TryParse(context.Setting("autoUpdate"), out var seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromMinutes(5);
		var appUsage = ReadAppUsage();

		if ((appUsage is null || DateTimeOffset.Now - appUsage.Value.At > interval) && DateTimeOffset.Now - appReadStarted > interval) {
			appReadStarted = DateTimeOffset.Now;
			_ = ClaudeApp.RefreshUsageAsync(CancellationToken.None);
		}

		JsonObject usage;

		try {
			usage = await context.CallAsync("ai.usage", null, cancellationToken);
		}
		catch (InvalidOperationException exception) {
			// No ready Shell (or Core isn't updated yet): the app's usage is still readable, the spending is not.
			var blocks = new List<Block>();
			AppUsageBlock(appUsage, blocks);
			blocks.Add(new NoteBlock($"The spending couldn't be read: {exception.Message}", Tone.Warn));
			return new ServiceSnapshot(Tone.Warn, "Claude API usage", "The AI spending comes from Alexander's Shell, which isn't answering yet.", blocks, []);
		}

		Last = usage;
		var budget = usage["budget"] as JsonObject ?? [];
		var spent = ServiceText.Num(budget["spent"]) ?? 0;
		var today = ServiceText.Num(budget["today"]) ?? 0;
		var since = ServiceText.Str(budget["since"]) ?? "the start";
		var max = ServiceText.Num(budget["max"]);
		var perDay = ServiceText.Num(budget["maxPerDay"]);
		var models = Map(usage["models"]);
		var clients = (usage["clients"] as JsonArray ?? []).OfType<JsonObject>().ToList();
		var mine = clients.Where(client => OwnClient(ServiceText.Str(client["provider"]) ?? "")).ToList();
		var defaultClient = clients.FirstOrDefault(client => ServiceText.Flag(client["isDefault"]));

		var small = $"today {ServiceText.Money(today)}" + (perDay is { } day ? $" of {ServiceText.Money(day)} a day" : "");
		var blocksList = new List<Block> { new BigBlock(ServiceText.Money(spent), $"spent since {since}", small) };
		blocksList.Add(Chart(Map(usage["days"]), Map(usage["hours"]), "All AI spend, last 14 days"));
		AppUsageBlock(appUsage, blocksList);

		var details = new List<Row> {
			new("Default AI client", defaultClient is null ? "none set up (/ai set, /ai use)" : $"{ServiceText.Str(defaultClient["id"])} - {ServiceText.Str(defaultClient["model"])} ({ServiceText.Str(defaultClient["provider"])})"),
			new("Budget", ServiceText.Str(budget["text"]) ?? "")
		};

		var rows = ModelRows(models, out var ownTotal, out var otherTotal);
		var split = models.Values.Sum();
		var earlier = spent - split;

		if (rows.Count == 0) {
			details.Add(new Row("Claude spend by model", "nothing yet"));
		} else {
			details.AddRange(rows);
		}

		if (otherTotal > 0) {
			details.Add(new Row("Other providers' models", ServiceText.Money(otherTotal)));
		}

		if (earlier > 0.00005) {
			details.Add(new Row("Earlier spending, not split by model", ServiceText.Money(earlier)));
		}

		blocksList.Add(new RowsBlock("details", "Details", details, Fold: true, OpenByDefault: false));

		var tone = ServiceText.Flag(budget["exhausted"]) ? Tone.Bad
			: perDay is { } cap && cap > 0 && today >= 0.8 * cap ? Tone.Warn
			: max is { } limit && limit > 0 && spent >= 0.8 * limit ? Tone.Warn
			: mine.Count == 0 ? Tone.Off
			: Tone.Good;

		var detail = ServiceText.Flag(budget["exhausted"]) ? "The AI budget is used up: AI requests are refused."
			: mine.Count == 0 ? "No Claude client is set up yet (/ai set --provider claude). Spending below is all AI spending."
			: max is { } budgetMax ? $"{ServiceText.Money(Math.Max(0, budgetMax - spent))} left of the {ServiceText.Money(budgetMax)} budget."
			: "No budget set (/ai budget --set 5).";

		return new ServiceSnapshot(tone, "Claude API usage", detail, blocksList, [new ServiceAction("Print", ButtonKind.Normal, () => PrintAsync(context), "Opens a plain page of these figures in your browser, with its print dialog up")]);
	}

	// The Claude app's own usage (the percentage its usage button shows), as the GUI last read it from the app's window.
	private static void AppUsageBlock((string Text, double? Percent, DateTimeOffset At)? app, List<Block> blocks) {
		if (app is not { } reading) {
			blocks.Add(new NoteBlock("Claude app usage: not read yet. It is read from the Claude app's window while that is open (after each AI request, and about every 5 minutes); the refresh button reads it now."));
			return;
		}

		var local = reading.At.LocalDateTime;

		var when = reading.At == DateTimeOffset.MinValue ? "Read from the Claude app's window"
			: local.Date == DateTime.Today ? $"Read from the Claude app's window at {local:HH:mm}"
			: $"Read from the Claude app's window on {local:yyyy-MM-dd HH:mm}";

		var tone = reading.Percent >= 90 ? Tone.Bad : reading.Percent >= 75 ? Tone.Warn : Tone.Good;
		blocks.Add(new MeterBlock("Claude app usage", reading.Percent is { } percent ? percent / 100 : null, reading.Text, when + " - after each AI request while it's open", tone));
	}

	private static (string Text, double? Percent, DateTimeOffset At)? ReadAppUsage() {
		try {
			if (!File.Exists(ClaudeApp.UsagePath)) {
				return null;
			}

			using var stream = new FileStream(ClaudeApp.UsagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

			if (JsonNode.Parse(stream) is not JsonObject file || ServiceText.Str(file["text"]) is not { } text) {
				return null;
			}

			var match = Regex.Match(text, @"(\d+(?:\.\d+)?)\s*%");
			var percent = match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : (double?)null;
			var shown = Regex.Replace(text, @"^\s*Usage:\s*", "", RegexOptions.IgnoreCase);

			return (shown, percent, ServiceText.Time(file["at"]) ?? DateTimeOffset.MinValue);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return null;
		}
	}

	// A plain page (light, whatever the theme) with the same figures, opened in the default browser with its print dialog up. Alexander's
	// windows are kept out of screen captures, so this is how the usage gets onto paper or into a PDF. Nothing is sent anywhere.
	private Task PrintAsync(ServiceContext context) {
		if (Last is not { } usage) {
			context.Report("Nothing to print yet.", isError: true);
			return Task.CompletedTask;
		}

		static string E(string? text) => WebUtility.HtmlEncode(text ?? "");
		var budget = usage["budget"] as JsonObject ?? [];
		var days = Map(usage["days"]);
		var models = Map(usage["models"]);
		var page = new StringBuilder();

		page.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>Claude API usage - ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append("</title><style>")
			.Append("body{font:13px/1.45 'Segoe UI',system-ui,sans-serif;color:#111;background:#fff;margin:32px auto;max-width:720px;padding:0 16px}h1{font-size:20px;margin:0}")
			.Append("h2{font-size:14px;margin:22px 0 6px;border-bottom:1px solid #bbb;padding-bottom:3px}.muted{color:#555}.big{font-size:28px;font-weight:700}")
			.Append("table{border-collapse:collapse;width:100%}td,th{padding:3px 0;text-align:left;border-bottom:1px solid #e4e4e4;font-weight:normal}th{color:#555}.n{text-align:right}@media print{body{margin:0;max-width:none}}")
			.Append("</style></head><body><h1>Claude API usage</h1><p class=\"muted\">Printed from Alexander on ").Append(E(DateTime.Now.ToString("ddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))).Append("</p>");

		page.Append("<h2>Budget</h2><p><span class=\"big\">").Append(E(ServiceText.Money(ServiceText.Num(budget["spent"]) ?? 0))).Append("</span> spent since ").Append(E(ServiceText.Str(budget["since"])))
			.Append("</p><p>").Append(E(ServiceText.Str(budget["text"]))).Append("</p>");

		page.Append("<h2>Claude spend by model</h2><table><tr><th>Model</th><th class=\"n\">Cost</th></tr>");

		foreach (var (model, cost) in models.Where(pair => OwnModel(pair.Key)).OrderByDescending(pair => pair.Value)) {
			page.Append("<tr><td>").Append(E(model)).Append("</td><td class=\"n\">").Append(E(ServiceText.Money(cost))).Append("</td></tr>");
		}

		page.Append("</table><h2>All AI spend, last 14 days</h2><table><tr><th>Day</th><th class=\"n\">Cost</th></tr>");

		for (var back = 0; back < 14; back++) {
			var date = DateTime.Today.AddDays(-back);
			page.Append("<tr><td>").Append(date.ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("</td><td class=\"n\">").Append(E(ServiceText.Money(days.GetValueOrDefault(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))).Append("</td></tr>");
		}

		page.Append("</table><script>window.onload=function(){window.print()}</script></body></html>");

		var folder = Path.Combine(Path.GetTempPath(), "Alexander", "print");
		Directory.CreateDirectory(folder);

		foreach (var old in Directory.EnumerateFiles(folder, "*.html")) {
			if (File.GetLastWriteTime(old) < DateTime.Now.AddDays(-1)) {
				File.Delete(old);
			}
		}

		var path = Path.Combine(folder, $"ai-claude-usage-{DateTime.Now:yyyyMMdd-HHmmss}.html");
		File.WriteAllText(path, page.ToString(), new UTF8Encoding(true));
		context.Host.OpenPath(path);
		context.Report("Opened in your browser to print.");
		return Task.CompletedTask;
	}
}

internal sealed class ChatGptTab : AiUsageTab {
	public override string Id => "chatgpt";

	public override string Title => "ChatGPT";

	public override int Order => 20;

	protected override string Name => "ChatGPT";

	protected override bool OwnClient(string provider) => provider.Equals("openai", StringComparison.OrdinalIgnoreCase);

	protected override bool OwnModel(string model) => Regex.IsMatch(model, @"^(gpt|chatgpt|o\d|codex)", RegexOptions.IgnoreCase);

	public override TimeSpan Every(ServiceContext context) => TimeSpan.FromSeconds(10);

	public override async Task<ServiceSnapshot> ReadAsync(ServiceContext context, CancellationToken cancellationToken) {
		JsonObject usage;

		try {
			usage = await context.CallAsync("ai.usage", null, cancellationToken);
		}
		catch (InvalidOperationException exception) {
			return ServiceSnapshot.Problem("ChatGPT", $"The AI spending comes from Alexander's Shell, which isn't answering: {exception.Message}");
		}

		var budget = usage["budget"] as JsonObject ?? [];
		var models = Map(usage["models"]);
		var clients = (usage["clients"] as JsonArray ?? []).OfType<JsonObject>().ToList();
		var mine = clients.Where(client => OwnClient(ServiceText.Str(client["provider"]) ?? "")).ToList();
		var rows = ModelRows(models, out var ownTotal, out _);
		var blocks = new List<Block>();

		if (mine.Count == 0 && ownTotal <= 0) {
			blocks.Add(new NoteBlock("No OpenAI client is set up, and no OpenAI model has cost anything: add one with /ai set --provider openai and /ai use."));
			blocks.Add(new NoteBlock("The ChatGPT app's own usage limit isn't read: Alexander only has a reader for the Claude app's window."));
			return new ServiceSnapshot(Tone.Off, "ChatGPT", "Not set up yet.", blocks, []);
		}

		blocks.Add(new BigBlock(ServiceText.Money(ownTotal), $"spent on OpenAI models since {ServiceText.Str(usage["modelsSince"]) ?? "recording began"}", $"all AI today {ServiceText.Money(ServiceText.Num(budget["today"]) ?? 0)}"));

		if (mine.Count > 0) {
			blocks.Add(new RowsBlock("clients", "OpenAI clients", [.. mine.Select(client => new Row(ServiceText.Str(client["id"]) ?? "", $"{ServiceText.Str(client["model"])}{(ServiceText.Flag(client["isDefault"]) ? " (default)" : "")}"))], Fold: false));
		}

		blocks.Add(new RowsBlock("models", "Spend by model", rows, Fold: false));
		blocks.Add(new NoteBlock("The budget and the daily limit are shared by all AI providers (see the Claude tab's chart). Spending per model is recorded from the day it began; earlier spending isn't split by model."));
		blocks.Add(new NoteBlock("The ChatGPT app's own usage limit isn't read: Alexander only has a reader for the Claude app's window."));

		var exhausted = ServiceText.Flag(budget["exhausted"]);
		return new ServiceSnapshot(exhausted ? Tone.Bad : mine.Count == 0 ? Tone.Warn : Tone.Good, "ChatGPT (OpenAI API)", exhausted ? "The AI budget is used up: AI requests are refused." : mine.Count == 0 ? "No OpenAI client is set up now; this is what was spent before." : $"{mine.Count} OpenAI client(s) set up.", blocks, []);
	}
}
