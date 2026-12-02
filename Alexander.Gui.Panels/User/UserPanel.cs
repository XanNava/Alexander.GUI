using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Alexander.Gui.Panels.User;

// User - logic. Who's using Alexander and how much:
//   * Client ID - set here, kept in %AppData%\Alexander\user.json;
//   * usage time - how long Alexander has been open while not in sleep mode
//     (usage.json, written by the GUI every minute; sleep.json), today, the
//     last 7 days and in all, and this session;
//   * the account (Windows user, computer) and the active folder;
//   * sleep mode, and AI: the default client and model (clients.json - never
//     its key), spent today and in all (ai-spend.json).
// Refreshes itself every 30 seconds; ⟳ refreshes now.
[Panel("user", "User", Xaml = "User/UserPanel.xaml", Icon = 0xE77B, Group = PanelGroup.System)]
public sealed class UserPanel : PanelLogic {
	private static string AppData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander");
	private static string UserFile => Path.Combine(AppData, "user.json");

	private TextBox clientId = null!;
	private TextBlock clientNote = null!;
	private StackPanel sections = null!;
	private DispatcherTimer? timer;

	protected override void OnAttached() {
		clientId = Part<TextBox>("ClientId");
		clientNote = Part<TextBlock>("ClientIdNote");
		sections = Part<StackPanel>("Sections");

		clientId.Text = ReadUser()["clientId"]?.GetValue<string>() ?? "";
		ShowClientNote(saved: false);

		Part<Button>("SaveClientId").Click += (_, _) => SaveClientId();
		clientId.KeyDown += (_, e) => {
			if (e.Key == Windows.System.VirtualKey.Enter) {
				SaveClientId();
				e.Handled = true;
			}
		};

		Host.Changed += Show;
		Host.Shared.Posted += key => {
			if (key == SleepLog.SharedKey) {
				Show();
			}
		};

		timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
		timer.Tick += (_, _) => Show();
		timer.Start();

		Show();
	}

	public override void Dispose() {
		timer?.Stop();
		base.Dispose();
	}

	public override bool CanRefresh => true;

	public override Task RefreshAsync(CancellationToken cancellationToken) {
		Show();
		return Task.CompletedTask;
	}

	// --- client ID ------------------------------------------------------------------

	private void SaveClientId() {
		var user = ReadUser();
		var value = clientId.Text.Trim();

		if (value.Length == 0) {
			user.Remove("clientId");
		} else {
			user["clientId"] = value;
		}

		user["clientIdSet"] = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture);

		try {
			Directory.CreateDirectory(AppData);
			File.WriteAllText(UserFile, user.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
			ShowClientNote(saved: true);
			Host.Report(value.Length == 0 ? "Client ID cleared." : $"Client ID saved: {value}", isError: false);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't save the client ID: {exception.Message}", isError: true);
		}
	}

	private void ShowClientNote(bool saved) {
		var user = ReadUser();
		var set = user["clientIdSet"]?.GetValue<string>() is { } when && DateTimeOffset.TryParse(when, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
			? $" - set {at.LocalDateTime:yyyy-MM-dd HH:mm}"
			: "";

		clientNote.Text = user["clientId"] is null
			? "None set. Kept in %AppData%\\Alexander\\user.json."
			: $"{(saved ? "Saved" : "Kept")} in %AppData%\\Alexander\\user.json{set}.";
	}

	private static JsonObject ReadUser() {
		try {
			return File.Exists(UserFile) && JsonNode.Parse(File.ReadAllText(UserFile)) is JsonObject user ? user : new JsonObject();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return new JsonObject();
		}
	}

	// --- the rest ---------------------------------------------------------------------

	private void Show() {
		sections.Children.Clear();

		// Usage time: open, not asleep.
		var sessions = Sessions();
		var now = DateTimeOffset.Now;
		var today = new DateTimeOffset(now.Date, now.Offset);
		var current = sessions.LastOrDefault();

		TimeSpan Awake(DateTimeOffset from) => sessions.Aggregate(TimeSpan.Zero, (sum, session) =>
			sum + SleepLog.Awake(session.Start > from ? session.Start : from, session.End));

		Section("Usage time", "How long Alexander has been open while not in sleep mode.", [
			("Today", WorkTime.Format(Awake(today))),
			("Last 7 days", WorkTime.Format(Awake(today.AddDays(-6)))),
			("In all", WorkTime.Format(Awake(DateTimeOffset.MinValue))),
			("This session", current is null ? "-" : $"{WorkTime.Format(SleepLog.Awake(current.Start, current.End))} (since {current.Start.LocalDateTime:yyyy-MM-dd HH:mm})"),
			("Counted since", sessions.Count == 0 ? "now (the GUI writes it every minute)" : sessions[0].Start.LocalDateTime.ToString("yyyy-MM-dd HH:mm"))
		]);

		Section("Sleep mode", null, [
			("Now", SleepLog.Sleeping ? "Sleeping - time isn't counted" : "Awake"),
			("Turn it on or off", "☾ at the top right of the window")
		]);

		Section("Account", null, [
			("User", Environment.UserName),
			("Computer", Environment.MachineName),
			("Active folder", Host.ActiveFolder ?? "(no command window)")
		]);

		var (client, model, provider) = DefaultAiClient();
		var spend = Spend();

		Section("AI", null, [
			("Default client", client is null ? "(none set - /ai use)" : $"{client}{(provider is null ? "" : $" ({provider})")}"),
			("Model", model ?? "-"),
			("Spent today", spend.Today),
			("Spent in all", spend.Total)
		]);
	}

	private void Section(string title, string? about, IEnumerable<(string Label, string Value)> rows) {
		var panel = new StackPanel { Spacing = 2 };
		panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });

		if (about is not null) {
			panel.Children.Add(new TextBlock { Text = about, FontSize = 11, Opacity = 0.6, TextWrapping = TextWrapping.Wrap });
		}

		foreach (var (label, value) in rows) {
			var row = new Grid { ColumnSpacing = 8 };
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			row.Children.Add(new TextBlock { Text = label, Opacity = 0.7, FontSize = 12 });

			var shown = new TextBlock { Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
			Grid.SetColumn(shown, 1);
			row.Children.Add(shown);
			panel.Children.Add(row);
		}

		sections.Children.Add(panel);
	}

	// The GUI's runs (usage.json), oldest first.
	private sealed record Session(DateTimeOffset Start, DateTimeOffset End);

	private static List<Session> Sessions() {
		try {
			var path = Path.Combine(AppData, "usage.json");

			if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path))?["sessions"] is not JsonArray list) {
				return [];
			}

			return list.OfType<JsonObject>()
				.Select(item => (Start: Time(item["start"]), End: Time(item["end"])))
				.Where(item => item.Start is not null && item.End is not null)
				.Select(item => new Session(item.Start!.Value, item.End!.Value))
				.OrderBy(session => session.Start)
				.ToList();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return [];
		}
	}

	private static DateTimeOffset? Time(JsonNode? node) {
		return node?.GetValue<string>() is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
	}

	// The default AI client: its id, model and provider - read from
	// clients.json without its key, which is never shown.
	private static (string? Client, string? Model, string? Provider) DefaultAiClient() {
		try {
			var state = JsonNode.Parse(File.ReadAllText(Path.Combine(AppData, "state", "state.json")));
			var id = state?["defaultAiClientId"]?.GetValue<string>();

			if (id is null) {
				return (null, null, null);
			}

			var clients = JsonNode.Parse(File.ReadAllText(Path.Combine(AppData, "clients.json")))?["clients"] as JsonArray;
			var profile = clients?.OfType<JsonObject>().FirstOrDefault(item => string.Equals(item["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));
			return (id, profile?["model"]?.GetValue<string>(), profile?["provider"]?.GetValue<string>());
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) {
			return (null, null, null);
		}
	}

	// What the AI cost today and in all (ai-spend.json).
	private static (string Today, string Total) Spend() {
		try {
			var spend = JsonNode.Parse(File.ReadAllText(Path.Combine(AppData, "ai-spend.json")));
			var day = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
			var today = spend?["days"]?[day]?.GetValue<decimal>() ?? 0;
			var total = spend?["total"]?.GetValue<decimal>() ?? 0;
			var since = spend?["since"]?.GetValue<string>();
			return (AiCost.Money(today), $"{AiCost.Money(total)}{(since is null ? "" : $" (since {since})")}");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) {
			return ("-", "-");
		}
	}
}
