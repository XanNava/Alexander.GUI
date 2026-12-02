using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Command;

// One application with a window on the desktop, as the Shell's
// "desktop.apps" call (Services\Desktop) describes it - a facade over its
// process and windows: what it's called, its main window's title, whether
// it's in front / minimized / open, how much memory it holds, and anything
// another module says about it (a note: e.g. that a game is being watched).
internal sealed record DesktopAppInfo(
	string Name,
	string Process,
	int ProcessId,
	string Title,
	string State,
	int Windows,
	double MemoryMb,
	string? Note) {

	// One row an application, kept by this between refreshes.
	public string Key => $"{Process}|{Name}".ToLowerInvariant();
}

internal static class DesktopFeed {
	// The applications with a window now; null when the Shell can't say (not
	// ready, a Core from before the call, or not Windows).
	public static async Task<List<DesktopAppInfo>?> FetchAsync(IPanelHost host, CancellationToken cancellationToken) {
		string? answer;

		try {
			answer = await host.CallAsync("desktop.apps", null, cancellationToken);
		}
		catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or OperationCanceledException) {
			return null;
		}

		if (string.IsNullOrWhiteSpace(answer)) {
			return null;
		}

		try {
			if (JsonNode.Parse(answer) is not JsonObject { } root || root["apps"] is not JsonArray apps) {
				return null;
			}

			var found = new List<DesktopAppInfo>();

			foreach (var node in apps.OfType<JsonObject>()) {
				string Text(string key) => node[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
				int Number(string key) => node[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

				var name = Text("name");

				if (name.Length == 0) {
					continue;
				}

				found.Add(new DesktopAppInfo(
					name,
					Text("process"),
					Number("pid"),
					Text("title"),
					Text("state"),
					Math.Max(1, Number("windows")),
					node["memoryMb"] is JsonValue memory && memory.TryGetValue<double>(out var megabytes) ? megabytes : 0,
					Text("note") is { Length: > 0 } note ? note : null));
			}

			return found;
		}
		catch (JsonException) {
			return null;
		}
	}

	// Whether Alexander's own window is the one in front. While it isn't (you
	// are in a game, say), the terminal doesn't ask the Shell about the desktop at all.
	public static bool AlexanderIsInFront() {
		if (!OperatingSystem.IsWindows()) {
			return true;
		}

		try {
			var window = GetForegroundWindow();

			if (window == IntPtr.Zero) {
				return false;
			}

			GetWindowThreadProcessId(window, out var processId);
			return processId == (uint)Environment.ProcessId;
		}
		catch (DllNotFoundException) {
			return true;
		}
	}

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
