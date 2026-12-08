using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels.Workers;

// "Stop at N% Claude usage" (AiPermissions.StopAtPercent): whether a worker's sub-workers should
// go on, asked before a plan is made and before each sub-worker runs (WorkerRunner.UsageStop).
// It says no - with the reason in words - when either
//   * the Claude app's own usage, as its window words it ("Usage: 59% of 5-hour limit..."), is at
//     N% or more (read from the window when the reading is more than a few minutes old; an hour-old
//     reading says nothing about now - the limit resets), or
//   * the AI budget is N% spent, or today's spending is N% of the daily limit (the Core call
//     "ai.budget": the same limits the Claude usage window shows).
// A limit that isn't set, or a usage that was never read, stops nothing. The same three limits
// the game-events module (Nightreign UsageGuard) stops at.
internal static class WorkerUsage {
	private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan TooOld = TimeSpan.FromHours(1);

	// What the Claude app's window said: its words, the first percentage in them, and when it was read.
	internal readonly record struct Reading(string Text, double? Percent, DateTimeOffset At) {
		public TimeSpan Age => DateTimeOffset.Now - At;
	}

	// Why to stop (in words), or null: go on. call: the Core call channel (IPanelHost.CallAsync).
	// refreshApp: false never drives the Claude app's window to read its usage (a phone-started run while a game runs): only a reading
	// less than an hour old counts then.
	public static async Task<string?> WhyStopAsync(int stopAtPercent, Func<string, string?, CancellationToken, Task<string?>>? call, CancellationToken token, bool refreshApp = true) {
		var share = Math.Clamp(stopAtPercent, 1, 100) / 100m;

		if (call is not null) {
			try {
				if (await call("ai.budget", null, token) is { Length: > 0 } json) {
					using var document = JsonDocument.Parse(json);
					var budget = document.RootElement;

					decimal Number(string name) => budget.ValueKind == JsonValueKind.Object
						&& budget.TryGetProperty(name, out var value)
						&& value.ValueKind == JsonValueKind.Number
						&& value.TryGetDecimal(out var number) ? number : 0m;

					var (max, spent, today, perDay) = (Number("max"), Number("spent"), Number("today"), Number("maxPerDay"));

					if (max > 0 && spent >= max * share) {
						return $"the AI budget is {spent / max:P0} spent";
					}

					if (perDay > 0 && today >= perDay * share) {
						return $"today's AI spending is at {today / perDay:P0} of the daily limit";
					}
				}
			}
			catch (Exception exception) when (exception is InvalidOperationException or JsonException) {
				// Unreadable now: the AI client's own limits still stand.
			}
		}

		var reading = ReadApp();

		if (refreshApp && (reading is null || reading.Value.Age > Fresh)) {
			await ClaudeApp.RefreshUsageAsync(token);
			reading = ReadApp();
		}

		if (reading is { Percent: { } percent } now && now.Age < TooOld && percent >= stopAtPercent) {
			return $"the Claude app's usage is at {percent:0}% ({now.Text})";
		}

		return null;
	}

	// The saved reading (ClaudeApp.UsagePath); null when there is none.
	internal static Reading? ReadApp() {
		try {
			if (!File.Exists(ClaudeApp.UsagePath)) {
				return null;
			}

			using var saved = JsonDocument.Parse(File.ReadAllText(ClaudeApp.UsagePath));
			var root = saved.RootElement;

			if (root.ValueKind != JsonValueKind.Object
				|| !root.TryGetProperty("text", out var said)
				|| said.ValueKind != JsonValueKind.String
				|| said.GetString() is not { Length: > 0 } text) {

				return null;
			}

			var at = root.TryGetProperty("at", out var when) && when.ValueKind == JsonValueKind.String
				&& DateTimeOffset.TryParse(when.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var read)
					? read
					: DateTimeOffset.MinValue;

			var (words, percent) = Parse(text);
			return new Reading(words, percent, at);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return null;
		}
	}

	// "Usage: 59% of 5-hour limit, Resets at 10:00 AM" -> its words without "Usage:", and 59.
	internal static (string Text, double? Percent) Parse(string text) {
		text = text.Trim();

		if (text.StartsWith("Usage:", StringComparison.OrdinalIgnoreCase)) {
			text = text["Usage:".Length..].Trim();
		}

		var match = Regex.Match(text, @"(\d+(?:\.\d+)?)\s*%");

		double? percent = match.Success
			&& double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
				? value
				: null;

		return (text, percent);
	}
}
