using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using Alexander.Gui.Panels;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;

using G = Alexander.Graphics;

namespace Alexander.Gui;

// A panel that has an output pane in it (every kind of panel does): its tab bar's output button
// shows and hides it (IPanelTools.ToggleOutput), what it holds is the panel's output log.
internal interface IOutputPanel {
	PanelOutputPane OutputPane { get; }
}

// One panel's output log: its text, kept for as long as the panel is open (a hot reload of the
// panel's logic doesn't lose it - the HotPanel owns it, not the logic). Any thread may write.
internal sealed class PanelOutputLog {
	public const int MaxCharacters = 300_000;

	private readonly object gate = new();
	private readonly StringBuilder text = new();

	// The text changed (on whichever thread changed it).
	public event Action? Changed;

	// The user pressed the pane's Clear (after the log was emptied).
	public event Action? Cleared;

	public string Text {
		get {
			lock (gate) {
				return text.ToString();
			}
		}
	}

	public void Write(string value) {
		if (value.Length == 0) {
			return;
		}

		lock (gate) {
			text.Append(value);
			Trim();
		}

		Changed?.Invoke();
	}

	public void WriteLine(string line, bool timestamp) {
		Write((timestamp ? $"[{DateTime.Now:HH:mm:ss}] " : "") + line + "\n");
	}

	public void Replace(string value) {
		lock (gate) {
			text.Clear();
			text.Append(value);
			Trim();
		}

		Changed?.Invoke();
	}

	public void Clear(bool byUser) {
		lock (gate) {
			text.Clear();
		}

		Changed?.Invoke();

		if (byUser) {
			Cleared?.Invoke();
		}
	}

	private void Trim() {
		if (text.Length > MaxCharacters) {
			text.Remove(0, text.Length - MaxCharacters);
		}
	}
}

// The pane itself: a bar on top to drag (taller / shorter), a header - Output, Copy, Clear, then
// whatever buttons the panel added - and the log below, which follows its end unless you've scrolled
// up to read. Whether it's open and how tall is kept for each kind of panel (its scope, in
// view-settings.json). A panel puts Element where the pane goes, or has Wrap do it.
internal sealed class PanelOutputPane {
	private const double MinHeight = 60;
	private const double DefaultHeight = 180;

	// Only the end of a long log is drawn (a TextBlock of 300 000 characters is slow); Copy has all of it.
	private const int ShownCharacters = 60_000;

	private readonly IWorkbench workbench;
	private readonly string scope;
	private readonly Grid pane = new() { Margin = new Thickness(4, 0, 4, 4) };
	private readonly Border grip = new() { Height = 8 };
	private readonly Border bar = new() { Width = 48, Height = 3, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
	private readonly TextBlock title = new() { Text = "Output", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
	private readonly StackPanel buttons = new() { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
	private readonly Button copy;
	private readonly Border body = new() { CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 2, 4, 2), BorderThickness = new Thickness(1) };
	private readonly ScrollViewer scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
	private readonly TextBlock text = new() { FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12, IsTextSelectionEnabled = true };
	private bool open;
	private double height;
	private int scheduled;

	public PanelOutputPane(IWorkbench workbench, string scope) {
		this.workbench = workbench;
		this.scope = scope;

		open = G.ViewSettingsStore.Get(scope, "open") == "1";
		height = double.TryParse(G.ViewSettingsStore.Get(scope, "height"), NumberStyles.Float, CultureInfo.InvariantCulture, out var kept)
			? Math.Max(MinHeight, kept)
			: DefaultHeight;

		grip.Child = bar;
		ToolTipService.SetToolTip(grip, "Drag to make the output taller or shorter");

		copy = MakeButton("Copy", "Copy the whole output to the clipboard");
		var clear = MakeButton("Clear", "Empty the output");
		copy.Click += async (_, _) => {
			var all = Log.Text;

			if (all.Length == 0) {
				copy.Content = "Nothing to copy";
			} else {
				var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
				package.SetText(all);
				Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
				copy.Content = "Copied ✓";
			}

			await Task.Delay(1500);
			copy.Content = "Copy";
		};

		clear.Click += (_, _) => Log.Clear(byUser: true);
		buttons.Children.Add(copy);
		buttons.Children.Add(clear);

		var header = new Grid();
		header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(buttons, 1);
		header.Children.Add(title);
		header.Children.Add(buttons);

		scroll.Content = text;
		body.Child = scroll;

		pane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		pane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		pane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		Grid.SetRow(header, 1);
		Grid.SetRow(body, 2);
		pane.Children.Add(grip);
		pane.Children.Add(header);
		pane.Children.Add(body);

		WireGrip();
		Log.Changed += Schedule;
		ApplyTheme();
		Apply();

		if (open) {
			Refresh();
		}
	}

	public PanelOutputLog Log { get; } = new();

	// The pane, to put in the panel (above its status line).
	public FrameworkElement Element => pane;

	public bool IsOpen => open;

	// Shown or hidden (the tab bar's output button follows this).
	public event Action? OpenChanged;

	public void SetOpen(bool value) {
		if (open == value) {
			return;
		}

		open = value;
		Apply();
		G.ViewSettingsStore.Set(scope, "open", open ? "1" : "0");
		OpenChanged?.Invoke();

		if (open) {
			Refresh();
		}
	}

	public void Toggle() => SetOpen(!open);

	// content with the pane under it, for a panel that has no layout of its own to put it in.
	public Grid Wrap(FrameworkElement content) {
		var wrapper = new Grid();
		wrapper.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		wrapper.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Grid.SetRow(pane, 1);
		wrapper.Children.Add(content);
		wrapper.Children.Add(pane);
		return wrapper;
	}

	public void ApplyTheme() {
		var theme = workbench.Theme;
		grip.Background = theme.Transparent;
		bar.Background = theme.Muted;
		bar.Opacity = 0.5;
		body.Background = theme.OutputBackground;
		body.BorderBrush = theme.Border;
		title.Foreground = theme.Text;
		text.Foreground = theme.Text;
		text.FontSize = Math.Max(11, theme.Style.SmallFontSize);

		foreach (var button in buttons.Children.OfType<Button>()) {
			button.FontSize = 12;
		}
	}

	// A button in the header after Copy and Clear; dispose it to take it away.
	public IDisposable AddButton(string label, string? tooltip, Action click) {
		var button = MakeButton(label, tooltip);

		button.Click += (_, _) => {
			try {
				click();
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				Log.WriteLine($"! {label}: {exception.Message}", timestamp: true);
			}
		};

		buttons.Children.Add(button);
		return new Removal(() => buttons.Children.Remove(button));
	}

	private sealed class Removal(Action remove) : IDisposable {
		private Action? remove = remove;

		public void Dispose() {
			remove?.Invoke();
			remove = null;
		}
	}

	private static Button MakeButton(string label, string? tooltip) {
		var button = new Button {
			Content = label,
			FontSize = 12,
			Height = 24,
			MinHeight = 0,
			MinWidth = 0,
			Padding = new Thickness(8, 0, 8, 0),
			VerticalAlignment = VerticalAlignment.Center
		};

		if (tooltip is not null) {
			ToolTipService.SetToolTip(button, tooltip);
		}

		return button;
	}

	private void Apply() {
		pane.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
		pane.Height = height;
	}

	private void Remember() {
		G.ViewSettingsStore.Set(scope, "height", height.ToString("0", CultureInfo.InvariantCulture));
	}

	// Dragging the bar above the pane: up makes it taller.
	private void WireGrip() {
		double? startY = null;
		var startHeight = 0.0;

		grip.PointerPressed += (_, e) => {
			if (pane.Parent is UIElement parent) {
				startY = e.GetCurrentPoint(parent).Position.Y;
				startHeight = pane.ActualHeight > 0 ? pane.ActualHeight : height;
				grip.CapturePointer(e.Pointer);
				e.Handled = true;
			}
		};

		grip.PointerMoved += (_, e) => {
			if (startY is not { } from || pane.Parent is not FrameworkElement parent) {
				return;
			}

			var most = Math.Max(MinHeight, parent.ActualHeight - 140);
			height = Math.Clamp(startHeight - (e.GetCurrentPoint(parent).Position.Y - from), MinHeight, most);
			pane.Height = height;
			e.Handled = true;
		};

		grip.PointerReleased += (_, e) => {
			if (startY is not null) {
				startY = null;
				grip.ReleasePointerCapture(e.Pointer);
				Remember();
			}
		};

		grip.PointerCaptureLost += (_, _) => {
			if (startY is not null) {
				startY = null;
				Remember();
			}
		};
	}

	// A change of the text redraws once, soon, however many lines came in meanwhile.
	private void Schedule() {
		if (Interlocked.Exchange(ref scheduled, 1) == 1) {
			return;
		}

		if (!pane.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Refresh)) {
			Interlocked.Exchange(ref scheduled, 0);
		}
	}

	// Draws the log: the end of it, with the files it mentions as links; stays at the end if it was.
	private void Refresh() {
		Interlocked.Exchange(ref scheduled, 0);

		// Hidden: nothing to draw now - showing it draws the text as it is then (SetOpen).
		if (!open) {
			return;
		}

		var all = Log.Text;

		if (all.Length == 0) {
			text.Inlines.Clear();
			text.Text = "Nothing here yet: this panel's messages and logs show up here.";
			text.Opacity = 0.6;
			return;
		}

		text.Opacity = 1;
		var shown = all.Length > ShownCharacters ? "(earlier lines: Copy has them all)\n" + all[^ShownCharacters..] : all;
		var atEnd = scroll.VerticalOffset >= scroll.ScrollableHeight - 4;
		OutputLinks.Show(text, shown, path => workbench.OpenDocument(path));

		if (atEnd) {
			scroll.UpdateLayout();
			scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
		}
	}
}

// The files a text mentions as links: a full path to a file that exists (C:\..., \\server\... or
// %AppData%\... style) opens in the Text editor; everything else stays plain.
internal static partial class OutputLinks {
	private const int MaxScanned = 200_000;

	[GeneratedRegex(@"(?:[A-Za-z]:\\|\\\\|%[A-Za-z_]+%\\)[^\r\n""<>|*?]*?\.[A-Za-z0-9]{1,8}(?=$|[\s""'),;\]]|\.(?:\s|$))", RegexOptions.Multiline)]
	private static partial Regex PathPattern();

	private static readonly Dictionary<string, (bool Exists, DateTime Checked)> Seen = new(StringComparer.OrdinalIgnoreCase);
	private static readonly TimeSpan Remember = TimeSpan.FromSeconds(5);

	public static void Show(TextBlock block, string value, Func<string, bool> open) {
		block.Inlines.Clear();

		if (value.Length > MaxScanned) {
			block.Text = value;
			return;
		}

		var at = 0;
		var any = false;

		foreach (Match match in PathPattern().Matches(value)) {
			var path = Environment.ExpandEnvironmentVariables(match.Value);

			if (!Exists(path)) {
				continue;
			}

			any = true;

			if (match.Index > at) {
				block.Inlines.Add(new Run { Text = value[at..match.Index] });
			}

			var link = new Hyperlink();
			link.Inlines.Add(new Run { Text = match.Value });
			ToolTipService.SetToolTip(link, $"Open {path} in the Text editor");
			link.Click += (_, _) => open(path);
			block.Inlines.Add(link);
			at = match.Index + match.Length;
		}

		if (!any) {
			block.Text = value;
			return;
		}

		if (at < value.Length) {
			block.Inlines.Add(new Run { Text = value[at..] });
		}
	}

	private static bool Exists(string path) {
		var now = DateTime.UtcNow;

		if (Seen.TryGetValue(path, out var known) && now - known.Checked < Remember) {
			return known.Exists;
		}

		bool exists;

		try {
			exists = File.Exists(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
			exists = false;
		}

		if (Seen.Count > 500) {
			Seen.Clear();
		}

		Seen[path] = (exists, now);
		return exists;
	}
}

// What a panel's logic gets as IPanelHost.Output: the panel's pane, with what the logic added to it
// (buttons, a Cleared handler) taken away when the logic is replaced.
internal sealed class PanelOutputApi : IPanelOutput, IDisposable {
	private readonly PanelOutputPane pane;
	private readonly List<IDisposable> buttons = [];
	private bool disposed;

	public PanelOutputApi(PanelOutputPane pane) {
		this.pane = pane;
		pane.Log.Cleared += OnCleared;
	}

	public event Action? Cleared;

	private void OnCleared() {
		if (!disposed) {
			Cleared?.Invoke();
		}
	}

	public string Text => pane.Log.Text;

	public void Write(string text) {
		if (!disposed) {
			pane.Log.Write(text);
		}
	}

	public void WriteLine(string line = "", bool timestamp = false) {
		if (!disposed) {
			pane.Log.WriteLine(line, timestamp);
		}
	}

	public void Replace(string text) {
		if (!disposed) {
			pane.Log.Replace(text);
		}
	}

	public void Clear() {
		if (!disposed) {
			pane.Log.Clear(byUser: false);
		}
	}

	public bool IsOpen {
		get => pane.IsOpen;
		set {
			if (!disposed) {
				pane.SetOpen(value);
			}
		}
	}

	public void Show() {
		IsOpen = true;
	}

	public IDisposable AddButton(string label, string? tooltip, Action click) {
		if (disposed) {
			return new NoButton();
		}

		var button = pane.AddButton(label, tooltip, click);
		buttons.Add(button);
		return button;
	}

	public void Dispose() {
		disposed = true;
		pane.Log.Cleared -= OnCleared;

		foreach (var button in buttons) {
			button.Dispose();
		}

		buttons.Clear();
	}

	private sealed class NoButton : IDisposable {
		public void Dispose() {
		}
	}
}

// For a panel that has no pane to write to: every call does nothing.
internal sealed class NoPanelOutput : IPanelOutput {
	public static readonly NoPanelOutput Instance = new();

	public string Text => "";

	public bool IsOpen {
		get => false;
		set {
		}
	}

	public event Action? Cleared {
		add {
		}
		remove {
		}
	}

	public void Write(string text) {
	}

	public void WriteLine(string line = "", bool timestamp = false) {
	}

	public void Replace(string text) {
	}

	public void Clear() {
	}

	public void Show() {
	}

	public IDisposable AddButton(string label, string? tooltip, Action click) => new Nothing();

	private sealed class Nothing : IDisposable {
		public void Dispose() {
		}
	}
}
