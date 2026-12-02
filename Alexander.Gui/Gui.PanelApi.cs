using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.Gui;

// The panel API (part of the Link, Gui.Link.cs): a program with a link key looks at a hot panel and
// clicks in it with the real mouse. Panels answer through PanelTrace (Panels\Shared\PanelTrace.cs),
// which the host can't reference (it lives in the reloadable panels), so this talks to it through the
// files beside the settings - the panel being open and traced is all it needs:
//
//   GET  /v1/panels/<name>/rows                 where the panel's rows are (DIPs from the window's top
//                                               left), their text / path and whether each is expanded
//   GET  /v1/panels/<name>/events?since=HH:mm:ss.fff&tail=200
//                                               the panel's live events (pointer, tapped, item invoked,
//                                               expanding...), newest last
//   POST /v1/panels/<name>/click?row=<text or part of path>[&double=1][&x=110]
//                                               brings Alexander to the front, clicks the row with the
//                                               REAL mouse (cursor put back after), waits 1.5 s and
//                                               says what the panel saw and whether the row toggled
//
// <name> is the name the panel gave PanelTrace ("folders" for the Folders / Storage tree). Asking
// switches the panel's tracing on (panel-trace-on, kept for 20 minutes after the last call).
// A click only ever lands inside Alexander's own window, on a row the panel reported, and only
// while Alexander is the front window - otherwise nothing is clicked.
internal static class PanelApi {
	private static readonly Regex Segment = new("^[a-z0-9][a-z0-9-]{0,29}$", RegexOptions.CultureInvariant);
	private static readonly SemaphoreSlim OneAtATime = new(1, 1);

	private static string TraceOn => Path.Combine(GuiStore.Folder, "panel-trace-on");
	private static string RequestFile => Path.Combine(GuiStore.Folder, "panel-trace-request");
	private static string RowsFile => Path.Combine(GuiStore.Folder, "panel-trace-rows.json");
	private static string LogFile => Path.Combine(GuiStore.Folder, "panel-trace.log");

	// /v1/panels/<name>/<action>
	public static bool TryParse(string path, out string name, out string action) {
		name = action = "";
		var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

		if (parts.Length != 4 || parts[0] != "v1" || parts[1] != "panels" || !Segment.IsMatch(parts[2]) || !Segment.IsMatch(parts[3])) {
			return false;
		}

		name = parts[2];
		action = parts[3];
		return true;
	}

	public static async Task<(int Status, object Body)> HandleAsync(string method, string name, string action, NameValueCollection query) {
		await OneAtATime.WaitAsync().ConfigureAwait(false);

		try {
			switch (method, action) {
				case ("GET", "rows"):
					return await RowsAsync(name).ConfigureAwait(false) is { } rows
						? (200, rows)
						: (504, new { error = $"the panel '{name}' didn't answer: is it open (and a traced panel)?" });

				case ("GET", "events"):
					return (200, new { events = Events(query["since"], int.TryParse(query["tail"], out var tail) ? Math.Clamp(tail, 1, 2000) : 200) });

				case ("POST", "click"):
					return await ClickAsync(name, query).ConfigureAwait(false);

				default:
					return (404, new { error = "no such panel call" });
			}
		}
		finally {
			OneAtATime.Release();
		}
	}

	private static void Touch() {
		try {
			Directory.CreateDirectory(GuiStore.Folder);
			File.WriteAllText(TraceOn, "api");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	// Asks the panel where its rows are; null when it doesn't answer in ~4.5 s.
	private static async Task<JsonElement?> RowsAsync(string name) {
		Touch();

		try {
			File.Delete(RowsFile);
			File.WriteAllText(RequestFile, name);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return null;
		}

		for (var attempt = 0; attempt < 30; attempt++) {
			await Task.Delay(150).ConfigureAwait(false);

			try {
				if (File.Exists(RowsFile)) {
					using var document = JsonDocument.Parse(File.ReadAllText(RowsFile));

					if (document.RootElement.TryGetProperty("panel", out var panel) && panel.GetString() == name) {
						return document.RootElement.Clone();
					}
				}
			}
			catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) {
				// Still being written: try again.
			}
		}

		return null;
	}

	// The log's lines after "since" (a HH:mm:ss.fff - they sort as text), the last tail of them.
	private static List<string> Events(string? since, int tail) {
		try {
			if (!File.Exists(LogFile)) {
				return [];
			}

			using var stream = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var reader = new StreamReader(stream);
			var lines = new List<string>();

			while (reader.ReadLine() is { } line) {
				if (since is null || string.CompareOrdinal(line.Length >= 12 ? line[..12] : line, since) > 0) {
					lines.Add(line);
				}
			}

			return lines.Count > tail ? lines[^tail..] : lines;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return [];
		}
	}

	private static async Task<(int Status, object Body)> ClickAsync(string name, NameValueCollection query) {
		if (!OperatingSystem.IsWindows()) {
			return (501, new { error = "clicking is only done on Windows" });
		}

		var wanted = query["row"] ?? "";

		if (wanted.Length == 0) {
			return (400, new { error = "row=<text or part of the path> is needed" });
		}

		var window = Process.GetCurrentProcess().MainWindowHandle;

		if (window == IntPtr.Zero) {
			return (409, new { error = "Alexander has no window to click in" });
		}

		if (await RowsAsync(name).ConfigureAwait(false) is not { } before) {
			return (504, new { error = $"the panel '{name}' didn't answer: is it open (and a traced panel)?" });
		}

		var scale = before.TryGetProperty("scale", out var scaleValue) ? scaleValue.GetDouble() : 1.0;
		var rows = before.GetProperty("rows").EnumerateArray().ToList();

		var target = rows.Cast<JsonElement?>().FirstOrDefault(row =>
			row!.Value.TryGetProperty("text", out var text) && string.Equals(text.GetString(), wanted, StringComparison.OrdinalIgnoreCase))
			?? rows.Cast<JsonElement?>().FirstOrDefault(row =>
				row!.Value.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
				&& path.GetString()!.Contains(wanted, StringComparison.OrdinalIgnoreCase));

		if (target is not { } chosen) {
			return (404, new { error = $"no row '{wanted}' on screen", rows = rows.Select(row => row.TryGetProperty("text", out var text) ? text.GetString() : null) });
		}

		var left = chosen.GetProperty("x").GetDouble();
		var top = chosen.GetProperty("y").GetDouble();
		var width = chosen.GetProperty("w").GetDouble();
		var height = chosen.GetProperty("h").GetDouble();
		var offset = int.TryParse(query["x"], out var given) ? given : 110;
		var dipX = left + Math.Clamp(offset, 10, Math.Max(10, width - 40));
		var dipY = top + height / 2;
		var twice = query["double"] is "1" or "true";

		var origin = new NativePoint();

		if (!ClientToScreen(window, ref origin) || !GetClientRect(window, out var client)) {
			return (409, new { error = "couldn't find Alexander's window" });
		}

		var pixelX = dipX * scale;
		var pixelY = dipY * scale;

		// Only ever inside Alexander's own window.
		if (pixelX < 0 || pixelY < 0 || pixelX >= client.Right || pixelY >= client.Bottom) {
			return (400, new { error = "that row isn't inside Alexander's window" });
		}

		var screenX = (int)(origin.X + pixelX);
		var screenY = (int)(origin.Y + pixelY);

		ShowWindow(window, 9);
		SetForegroundWindow(window);
		await Task.Delay(300).ConfigureAwait(false);

		if (GetForegroundWindow() != window) {
			return (409, new { error = "Alexander isn't the front window (another program holds the focus); nothing was clicked" });
		}

		var started = DateTime.Now.ToString("HH:mm:ss.fff");
		GetCursorPos(out var saved);

		try {
			SetCursorPos(screenX, screenY);
			await Task.Delay(200).ConfigureAwait(false);
			Click();

			if (twice) {
				await Task.Delay(90).ConfigureAwait(false);
				Click();
			}

			await Task.Delay(1500).ConfigureAwait(false);
		}
		finally {
			SetCursorPos(saved.X, saved.Y);
		}

		var after = await RowsAsync(name).ConfigureAwait(false);
		var text = chosen.TryGetProperty("text", out var label) ? label.GetString() : null;
		var path = chosen.TryGetProperty("path", out var folder) && folder.ValueKind == JsonValueKind.String ? folder.GetString() : null;
		var expandedBefore = chosen.TryGetProperty("expanded", out var was) && was.GetBoolean();
		bool? expandedAfter = null;

		if (after is { } later) {
			foreach (var row in later.GetProperty("rows").EnumerateArray()) {
				if (row.TryGetProperty("text", out var rowText) && rowText.GetString() == text
					&& (path is null || (row.TryGetProperty("path", out var rowPath) && rowPath.GetString() == path))) {

					expandedAfter = row.TryGetProperty("expanded", out var now) && now.GetBoolean();
					break;
				}
			}
		}

		return (200, new {
			clicked = new { text, path, expandedBefore, isDouble = twice, screen = new { x = screenX, y = screenY }, window = new { x = dipX, y = dipY } },
			expandedAfter,
			toggled = expandedAfter is { } value && value != expandedBefore,
			events = Events(SubtractMilliseconds(started), 300)
		});
	}

	// Events from just before the click (the clock of the log has millisecond resolution).
	private static string SubtractMilliseconds(string time) {
		return TimeSpan.TryParse(time, out var parsed) ? (parsed - TimeSpan.FromMilliseconds(50)).ToString(@"hh\:mm\:ss\.fff") : time;
	}

	private static void Click() {
		mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);   // left down
		Thread.Sleep(40);
		mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);   // left up
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativePoint {
		public int X;
		public int Y;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeRect {
		public int Left;
		public int Top;
		public int Right;
		public int Bottom;
	}

	[DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
	[DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
	[DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
	[DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
	[DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
	[DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
	[DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
	[DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out NativeRect rect);
}
