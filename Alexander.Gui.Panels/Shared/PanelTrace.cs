using System.Text.Json;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels;

// Live events of a panel, written where a test tool can read them. Off unless the flag file
// %AppData%\Alexander\Gui\panel-trace-on exists (so normally it only checks for that file):
//   panel-trace.log          one line per event: pointer pressed / released, tapped, double-tapped,
//                            right-tapped (with where, in DIPs from the window's top left, and what
//                            was under it), plus whatever the panel passes to Log.
//   panel-trace-request      write anything to it: the panel replies in panel-trace-rows.json with
//                            where its rows are (screen layout for a tool that clicks) and deletes it.
// Tools\Test-PanelClick.ps1 uses it. To trace another panel: new PanelTrace(element, "name", rows)
// where rows gives the objects to write (x, y, w, h in DIPs, plus anything useful), and Dispose it
// with the panel.
internal sealed class PanelTrace : IDisposable {
	private const long MaxLogBytes = 2_000_000;

	private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "Gui");

	public static string OnFile => Path.Combine(Folder, "panel-trace-on");
	public static string LogFile => Path.Combine(Folder, "panel-trace.log");
	public static string RequestFile => Path.Combine(Folder, "panel-trace-request");
	public static string RowsFile => Path.Combine(Folder, "panel-trace-rows.json");

	private readonly string panel;
	private readonly FrameworkElement element;
	private readonly Func<List<object>> rows;
	private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };

	public PanelTrace(FrameworkElement element, string panel, Func<List<object>> rows) {
		this.element = element;
		this.panel = panel;
		this.rows = rows;

		// handledEventsToo: the controls handle most of these themselves.
		element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) => Pointer("PointerPressed", e)), true);
		element.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) => Pointer("PointerReleased", e)), true);
		element.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, e) => Tapped("Tapped", e.OriginalSource, e.GetPosition(null))), true);
		element.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, e) => Tapped("DoubleTapped", e.OriginalSource, e.GetPosition(null))), true);
		element.AddHandler(UIElement.RightTappedEvent, new RightTappedEventHandler((_, e) => Tapped("RightTapped", e.OriginalSource, e.GetPosition(null))), true);

		timer.Tick += (_, _) => Answer();
		timer.Start();
	}

	// On while the flag file exists and was written in the last 20 minutes (the API and the test
	// script write it each time they ask, so a forgotten flag doesn't leave tracing on).
	public static bool Enabled {
		get {
			try {
				return File.Exists(OnFile) && DateTime.UtcNow - File.GetLastWriteTimeUtc(OnFile) < TimeSpan.FromMinutes(20);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				return false;
			}
		}
	}

	public void Dispose() => timer.Stop();

	public void Log(string text) {
		if (!Enabled) {
			return;
		}

		try {
			Directory.CreateDirectory(Folder);

			if (File.Exists(LogFile) && new FileInfo(LogFile).Length > MaxLogBytes) {
				File.Delete(LogFile);
			}

			File.AppendAllText(LogFile, $"{DateTime.Now:HH:mm:ss.fff} [{panel}] {text}{Environment.NewLine}");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	private void Pointer(string name, PointerRoutedEventArgs e) {
		if (!Enabled) {
			return;
		}

		var point = e.GetCurrentPoint(null);
		Log($"{name} at ({point.Position.X:0},{point.Position.Y:0}) {(point.Properties.IsLeftButtonPressed ? "left down" : "")} on {Describe(e.OriginalSource)}");
	}

	private void Tapped(string name, object source, Windows.Foundation.Point position) {
		if (Enabled) {
			Log($"{name} at ({position.X:0},{position.Y:0}) on {Describe(source)}");
		}
	}

	// What's under the pointer: the element, and the row (tree item) it's in.
	public static string Describe(object? source) {
		if (source is not DependencyObject start) {
			return source?.ToString() ?? "nothing";
		}

		var text = start.GetType().Name + (start is FrameworkElement { Name.Length: > 0 } named ? $"#{named.Name}" : "");

		for (var node = start; node is not null; node = VisualTreeHelper.GetParent(node)) {
			if (node is TreeViewItem item) {
				var content = (item.DataContext as TreeViewNode)?.Content ?? item.DataContext;
				return $"{text} in row '{content}'";
			}
		}

		return text;
	}

	private void Answer() {
		if (!Enabled || !File.Exists(RequestFile)) {
			return;
		}

		try {
			// The request names the panel ("rows" or "*": any) - another panel's isn't ours to answer.
			var wanted = File.ReadAllText(RequestFile).Trim();

			if (wanted.Length > 0 && wanted is not ("rows" or "*") && !wanted.Equals(panel, StringComparison.OrdinalIgnoreCase)) {
				return;
			}

			File.Delete(RequestFile);
			var scale = element.XamlRoot?.RasterizationScale ?? 1.0;
			var json = JsonSerializer.Serialize(new { panel, at = DateTime.Now, scale, rows = rows() }, new JsonSerializerOptions { WriteIndented = true });
			File.WriteAllText(RowsFile, json);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}
}
