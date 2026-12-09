using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Services;

// The Services panel is data-driven: one IServiceTab per outside service (Claude, ChatGPT, AWS, Comcast, LocalRouter, Umpqua
// Bank, Electricity, Water, Garbage ...). A tab only READS what it knows and answers with a ServiceSnapshot - a coloured
// header plus blocks (a big number, a meter, a chart, rows, a card, a note) and buttons; the panel draws it, the same for every
// service. To add a service: one small class in Services\Tabs that implements IServiceTab (a parameterless constructor), found by
// reflection - the panel isn't edited. Say plainly in the snapshot when something is unknown or not set up; never a made-up number.
internal enum Tone {
	Off,
	Good,
	Warn,
	Bad
}

internal enum ButtonKind {
	Normal,
	Good,
	Danger
}

internal abstract record Block;

// A headline figure: "$18.42" / "spent since 2026-11-03" / a small line under it.
internal sealed record BigBlock(string Value, string Caption, string? Small = null) : Block;

// A bar: Fraction null = nothing to fill. The fill is the accent while the tone is Good, amber for Warn, red for Bad.
internal sealed record MeterBlock(string Title, double? Fraction, string Text, string? Small = null, Tone Tone = Tone.Good) : Block;

internal sealed record ChartPoint(string Label, double Value, string Tip, bool Emphasis = false);

internal sealed record ChartMode(string Name, IReadOnlyList<ChartPoint> Points);

// Bars, with a drop-down to pick the mode (Daily / Hourly); the heading folds it. Key keeps what was picked.
internal sealed record ChartBlock(string Key, string Title, IReadOnlyList<ChartMode> Modes, Func<double, string> Scale) : Block;

internal sealed record Row(string Label, string Value, Tone? Tone = null);

// Label / value rows under a heading, optionally folded (▸ / ▾); Key keeps whether it was opened.
internal sealed record RowsBlock(string Key, string Title, IReadOnlyList<Row> Rows, bool Fold = false, bool OpenByDefault = true) : Block;

internal sealed record NoteBlock(string Text, Tone? Tone = null) : Block;

// A bordered card with its own status line, rows and buttons (one router, one relay server).
internal sealed record CardBlock(string Title, string Status, Tone Tone, IReadOnlyList<Row> Rows, IReadOnlyList<ServiceAction> Actions) : Block;

internal sealed record ServiceAction(string Label, ButtonKind Kind, Func<Task> Run, string? Tip = null, bool Enabled = true);

internal sealed record ServiceSnapshot(Tone Tone, string Title, string Detail, IReadOnlyList<Block> Blocks, IReadOnlyList<ServiceAction> Actions) {
	public static ServiceSnapshot Problem(string title, string detail, Tone tone = Tone.Warn) => new(tone, title, detail, [], []);

	// What the panel compares to know whether to draw again: the words and numbers, not the buttons' code.
	public string Fingerprint() {
		var text = new StringBuilder().Append(Tone).Append('|').Append(Title).Append('|').Append(Detail);

		static string Rows(IEnumerable<Row> rows) => string.Join(";", rows.Select(row => $"{row.Label}={row.Value}/{row.Tone}"));
		static string Buttons(IEnumerable<ServiceAction> actions) => string.Join(",", actions.Select(action => $"{action.Label}/{action.Kind}/{action.Enabled}"));

		foreach (var block in Blocks) {
			text.Append('\n').Append(block switch {
				BigBlock big => $"big {big.Value}|{big.Caption}|{big.Small}",
				MeterBlock meter => $"meter {meter.Title}|{meter.Fraction:0.####}|{meter.Text}|{meter.Small}|{meter.Tone}",
				ChartBlock chart => $"chart {chart.Key}|{chart.Title}|{string.Join(";", chart.Modes.Select(mode => mode.Name + ":" + string.Join(",", mode.Points.Select(point => $"{point.Label}={point.Value:0.######}"))))}",
				RowsBlock rows => $"rows {rows.Key}|{rows.Title}|{rows.Fold}|{Rows(rows.Rows)}",
				NoteBlock note => $"note {note.Text}|{note.Tone}",
				CardBlock card => $"card {card.Title}|{card.Status}|{card.Tone}|{Rows(card.Rows)}|{Buttons(card.Actions)}",
				_ => ""
			});
		}

		return text.Append('\n').Append(Buttons(Actions)).ToString();
	}
}

internal interface IServiceTab {
	string Id { get; }

	string Title { get; }

	// Left to right in the tab strip.
	int Order { get; }

	// How often the panel reads it again (while it is showing; a tab that isn't is read at most every 30 seconds, for its dot).
	TimeSpan Every(ServiceContext context);

	Task<ServiceSnapshot> ReadAsync(ServiceContext context, CancellationToken cancellationToken);

	// The tab bar's refresh button: read the slow things now too (the default is just a read).
	Task RefreshAsync(ServiceContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

// What a tab may use: the host (named Core calls - the only way to the network and the stored secrets), dialogs, the output log.
internal sealed class ServiceContext(IPanelHost host, Action readAgain, Func<string, string> setting) {
	public IPanelHost Host { get; } = host;

	// Read this tab again now (after a button changed something).
	public void ReadAgain() => readAgain();

	// One of the panel's settings (the gear), its value or its default.
	public string Setting(string key) => setting(key);

	public static string AppData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander");

	// A named Core call with a JSON object in and out; a refusal or no ready Shell is an InvalidOperationException with the reason.
	public async Task<JsonObject> CallAsync(string name, JsonObject? payload, CancellationToken cancellationToken) {
		var answer = await Host.CallAsync(name, payload?.ToJsonString(), cancellationToken);
		return string.IsNullOrWhiteSpace(answer) ? [] : JsonNode.Parse(answer) as JsonObject ?? [];
	}

	public void Log(string line) => Host.Output.WriteLine(line, timestamp: true);

	public void Report(string message, bool isError = false) => Host.Report(message, isError);

	public async Task<bool> ConfirmAsync(string title, string text, string ok) {
		var dialog = new ContentDialog {
			Title = title,
			Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
			PrimaryButtonText = ok,
			CloseButtonText = "Cancel"
		};

		try {
			return await Host.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			return false;
		}
	}

	// An address and an access token in a box that hides the token. The token goes straight to the Core call (which keeps it
	// encrypted for this Windows account); it is not shown, logged or kept here. Null when cancelled.
	public async Task<(string Address, string Token)?> AskAccessAsync(string title, string? address) {
		var addressBox = new TextBox { Header = "Address on your network", PlaceholderText = "http://192.168.0.1", Text = address ?? "", HorizontalAlignment = HorizontalAlignment.Stretch };
		var tokenBox = new PasswordBox { Header = "Access token", PlaceholderText = "Paste the token", HorizontalAlignment = HorizontalAlignment.Stretch };

		var panel = new StackPanel { Spacing = 10, MinWidth = 400 };
		panel.Children.Add(addressBox);
		panel.Children.Add(tokenBox);
		panel.Children.Add(new TextBlock {
			Text = "The token is saved encrypted for your Windows account (never in a repository file, a worker or a log), sent only to this address, and never shown again. \"Clear access\" removes it.",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 11,
			Opacity = 0.65
		});

		var dialog = new ContentDialog { Title = title, Content = panel, PrimaryButtonText = "Sign in", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };

		try {
			var answer = await Host.ShowDialogAsync(dialog);
			var token = tokenBox.Password;
			tokenBox.Password = "";

			return answer == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(token) ? (addressBox.Text.Trim(), token) : null;
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			tokenBox.Password = "";
			return null;
		}
	}
}

// Finds every IServiceTab in this assembly (a hot reload makes a new set, with fresh state).
internal static class ServiceTabs {
	public static IReadOnlyList<IServiceTab> Discover() {
		var tabs = new List<IServiceTab>();

		foreach (var type in typeof(ServiceTabs).Assembly.GetTypes()) {
			if (type.IsAbstract || !typeof(IServiceTab).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is null) {
				continue;
			}

			if (Activator.CreateInstance(type) is IServiceTab tab) {
				tabs.Add(tab);
			}
		}

		return [.. tabs.OrderBy(tab => tab.Order).ThenBy(tab => tab.Title, StringComparer.CurrentCultureIgnoreCase)];
	}
}

// Small shared helpers for tabs.
internal static class ServiceText {
	// $18.42, and four decimals under a cent: the same as the AI budget everywhere else (AiPricing.Money).
	public static string Money(double value) => value < 0.01 && value > -0.01 ? "$" + value.ToString("0.0000", CultureInfo.InvariantCulture) : "$" + value.ToString("0.00", CultureInfo.InvariantCulture);

	public static string Money(decimal value) => Money((double)value);

	public static string Signed(double value) => (value < 0 ? "-" : "+") + Money(Math.Abs(value));

	public static string Ago(DateTimeOffset at) {
		var span = DateTimeOffset.Now - at;

		return span.TotalSeconds < 60 ? "just now"
			: span.TotalMinutes < 60 ? $"{(int)span.TotalMinutes} min ago"
			: span.TotalHours < 24 ? $"{(int)span.TotalHours} h {span.Minutes} min ago"
			: $"{(int)span.TotalDays} days ago";
	}

	public static string Local(DateTimeOffset at) {
		var local = at.ToLocalTime();
		return local.Date == DateTime.Today ? local.ToString("HH:mm", CultureInfo.CurrentCulture) : local.ToString("MMM d HH:mm", CultureInfo.CurrentCulture);
	}

	public static DateTimeOffset? Time(JsonNode? node) {
		return node is JsonValue value && value.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
	}

	public static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

	public static double? Num(JsonNode? node) {
		if (node is not JsonValue value) {
			return null;
		}

		return value.TryGetValue<double>(out var real) ? real
			: value.TryGetValue<decimal>(out var exact) ? (double)exact
			: value.TryGetValue<long>(out var whole) ? whole
			: value.TryGetValue<int>(out var small) ? small
			: null;
	}

	public static bool Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

	public static string Plural(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count.ToString(CultureInfo.InvariantCulture)} {many}";
}

// What the panel remembers between runs (state.json key "services").
public sealed class ServicesState {
	public string? Selected { get; set; }

	// Which mode of each chart (key -> name), and the rows blocks the user opened or folded (key -> open).
	public Dictionary<string, string> ChartModes { get; set; } = [];

	public Dictionary<string, bool> Open { get; set; } = [];

	public Dictionary<string, bool> ChartFolded { get; set; } = [];
}
