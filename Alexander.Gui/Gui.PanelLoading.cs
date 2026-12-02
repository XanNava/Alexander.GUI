using Alexander.Gui.Panels;

using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui;

// What stops a panel from taking input, and why: its loads and holds. One per panel (a command
// window's terminal shares its window's), so the loading bar, the cover and the input pipe all
// follow the same state.
//
//   * a load (Begin) - something is loading: the bar shows in the middle of the panel with the
//     message, the contents are greyed out, and no input gets through;
//   * a hold (Hold) - input is held back for a moment, nothing shown (IPanelInput.Block).
//
// The GUI begins loads itself (restoring the layout, rebuilding the panels, a Shell starting);
// a panel's logic begins its own through IPanelHost.Loading, which ends them when the logic is
// replaced. UI thread only. The state dump shows the lists (loads, holds).
internal sealed class PanelGate {
	private readonly List<PanelGateLoad> loads = [];
	private readonly List<PanelGateHold> holds = [];

	// Loads or holds started, ended or changed.
	public event Action? Changed;

	public bool IsLoading => loads.Count > 0;

	// No input gets through: something is loading or held.
	public bool IsBlocked => loads.Count > 0 || holds.Count > 0;

	// What the bar shows: the latest load's message and how far it is (null: not known).
	public string Message => loads.Count > 0 ? loads[^1].Message : "";

	public double? Progress => loads.Count > 0 ? loads[^1].Progress : null;

	public PanelGateLoad Begin(string message, double? progress = null) {
		var load = new PanelGateLoad(this, message, progress);
		loads.Add(load);
		Raise();
		return load;
	}

	public PanelGateHold Hold() {
		var hold = new PanelGateHold(this);
		holds.Add(hold);
		Raise();
		return hold;
	}

	// "Stop waiting": ends everything open. What still holds a handle to one of them finds it
	// already ended, so disposing it later does nothing.
	public void Release() {
		if (loads.Count == 0 && holds.Count == 0) {
			return;
		}

		foreach (var load in loads) {
			load.Ended = true;
		}

		foreach (var hold in holds) {
			hold.Ended = true;
		}

		loads.Clear();
		holds.Clear();
		Raise();
	}

	internal void End(PanelGateLoad load) {
		if (loads.Remove(load)) {
			Raise();
		}
	}

	internal void End(PanelGateHold hold) {
		if (holds.Remove(hold)) {
			Raise();
		}
	}

	internal void Touched(PanelGateLoad load) {
		if (loads.Contains(load)) {
			Raise();
		}
	}

	private void Raise() {
		Changed?.Invoke();
	}
}

// One open load (IPanelLoad). Ends once: Dispose again, or after Release, does nothing.
internal sealed class PanelGateLoad : IPanelLoad {
	private readonly PanelGate gate;

	public PanelGateLoad(PanelGate gate, string message, double? progress) {
		this.gate = gate;
		Message = message;
		Progress = Clamp(progress);
	}

	public string Message { get; private set; }

	// 0 - 1, or null when it isn't known how far it is.
	public double? Progress { get; private set; }

	public bool Ended { get; internal set; }

	public void Report(string? message = null, double? progress = null) {
		if (Ended) {
			return;
		}

		if (message is not null) {
			Message = message;
		}

		if (progress is { } value && !double.IsNaN(value)) {
			Progress = Clamp(value);
		}

		gate.Touched(this);
	}

	public void Indeterminate(string? message = null) {
		if (Ended) {
			return;
		}

		if (message is not null) {
			Message = message;
		}

		Progress = null;
		gate.Touched(this);
	}

	public void Dispose() {
		if (Ended) {
			return;
		}

		Ended = true;
		gate.End(this);
	}

	private static double? Clamp(double? value) {
		return value is { } number && !double.IsNaN(number) ? Math.Clamp(number, 0, 1) : null;
	}
}

// One open hold (IPanelInput.Block).
internal sealed class PanelGateHold(PanelGate gate) : IDisposable {
	public bool Ended { get; internal set; }

	public void Dispose() {
		if (Ended) {
			return;
		}

		Ended = true;
		gate.End(this);
	}
}

// IPanelHost.Loading for one logic: what it begins is the panel's (the same gate the GUI's own
// loads use), and ends when the logic is replaced - a reload can't leave a panel greyed out.
internal sealed class PanelLoadingApi(PanelGate gate) : IPanelLoading, IDisposable {
	private readonly List<PanelGateLoad> open = [];
	private bool disposed;

	public bool IsLoading => gate.IsLoading;

	public IPanelLoad Begin(string message, double? progress = null) {
		if (disposed) {
			return NoLoad.Instance;
		}

		open.RemoveAll(load => load.Ended);
		var started = gate.Begin(message, progress);
		open.Add(started);
		return started;
	}

	public void Dispose() {
		disposed = true;

		foreach (var load in open.ToList()) {
			load.Dispose();
		}

		open.Clear();
	}

	// What a replaced logic gets: nothing shows, nothing blocks.
	private sealed class NoLoad : IPanelLoad {
		public static readonly NoLoad Instance = new();

		public void Report(string? message = null, double? progress = null) { }

		public void Indeterminate(string? message = null) { }

		public void Dispose() { }
	}
}

// A panel that holds its own gate, for the panels inside it to share (a command window's terminal
// is a hot panel inside it: one bar, not two).
internal interface IGatedPanel {
	PanelGate Gate { get; }
}

// The loading bar over a panel - the one look for every panel and every kind of loading (it replaced
// the little "Rebuilding…" pill). While the gate is blocked it covers the panel and takes every
// pointer input, so nothing reaches what's under it; while something is *loading* it also greys the
// panel out (after a moment: a load that is over at once doesn't flash) and shows the message with a
// bar in the middle - moving when it isn't known how far, filled when it is. `gated` (the control
// holding the panel's contents) is disabled for as long as the gate is blocked, which takes away
// keyboard input and focus as well. Put the layer after the contents in one Grid, over all of it.
//
// A load that never ends would lock the panel, so after 30 s a "Stop waiting" button shows, which
// ends every load and hold (PanelGate.Release).
internal sealed class PanelLoadingLayer : Grid {
	private static readonly TimeSpan ShowAfter = TimeSpan.FromMilliseconds(150);
	private static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(30);

	private readonly PanelGate gate;
	private readonly Control? gated;
	private readonly Border scrim = new();
	private readonly Border card = new();
	private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
	private readonly ProgressBar bar = new() { Minimum = 0, Maximum = 1, Width = 240, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Center };
	private readonly TextBlock detail = new() { HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center };
	private readonly Button stop = new() { Content = "Stop waiting", HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed, Height = 24, MinHeight = 0, FontSize = 11, Padding = new Thickness(10, 0, 10, 1) };
	private readonly DispatcherTimer showTimer = new();
	private readonly DispatcherTimer stuckTimer = new();
	private Brush tint = new SolidColorBrush(ColorHelper.FromArgb(150, 128, 128, 128));
	private readonly Brush clear = new SolidColorBrush(Colors.Transparent);
	private WeakReference<DependencyObject>? focusBefore;
	private bool wasBlocked;
	private bool wasLoading;
	private bool shown;
	private bool stuck;
	private bool disposed;

	public PanelLoadingLayer(PanelGate gate, Control? gated) {
		this.gate = gate;
		this.gated = gated;

		Visibility = Visibility.Collapsed;
		HorizontalAlignment = HorizontalAlignment.Stretch;
		VerticalAlignment = VerticalAlignment.Stretch;
		Canvas.SetZIndex(this, 100);

		// A brush that paints nothing still takes the pointer: nothing under it is reached.
		scrim.Background = clear;
		Children.Add(scrim);

		card.HorizontalAlignment = HorizontalAlignment.Center;
		card.VerticalAlignment = VerticalAlignment.Center;
		card.Padding = new Thickness(20, 16, 20, 16);
		card.CornerRadius = new CornerRadius(8);
		card.BorderThickness = new Thickness(1);
		card.MaxWidth = 360;
		card.Visibility = Visibility.Collapsed;

		card.Child = new StackPanel {
			Spacing = 10,
			Children = { message, bar, detail, stop }
		};

		Children.Add(card);

		stop.Click += (_, _) => gate.Release();
		KeyDown += (_, e) => e.Handled = true;

		showTimer.Interval = ShowAfter;
		showTimer.Tick += (_, _) => {
			showTimer.Stop();
			shown = true;
			Refresh();
		};

		stuckTimer.Interval = StuckAfter;
		stuckTimer.Tick += (_, _) => {
			stuckTimer.Stop();
			stuck = true;
			Refresh();
		};

		gate.Changed += OnChanged;
	}

	public void ApplyTheme(GuiTheme theme) {
		// The panel's own background, faded: what's under shows through, greyed.
		tint = GuiTheme.Brush(theme.View.Background.WithAlpha(165));

		// Solid, whatever the window's see-through setting: it has to stay readable.
		card.Background = GuiTheme.Brush(theme.View.Surface);
		card.BorderBrush = theme.Border;
		message.Foreground = theme.Text;
		message.FontSize = theme.Style.FontSize;
		detail.Foreground = theme.Muted;
		detail.FontSize = theme.Style.SmallFontSize;
		bar.Foreground = theme.Accent;
		bar.Background = theme.Border;
		Refresh();
	}

	// The panel is going: stop listening, and give the contents back their input.
	public void Detach() {
		if (disposed) {
			return;
		}

		disposed = true;
		gate.Changed -= OnChanged;
		showTimer.Stop();
		stuckTimer.Stop();

		if (gated is { IsEnabled: false }) {
			gated.IsEnabled = true;
		}
	}

	private void OnChanged() {
		if (disposed) {
			return;
		}

		var loading = gate.IsLoading;

		if (loading && !wasLoading) {
			shown = false;
			stuck = false;
			showTimer.Stop();
			showTimer.Start();
			stuckTimer.Stop();
			stuckTimer.Start();
		} else if (!loading) {
			shown = false;
			stuck = false;
			showTimer.Stop();
			stuckTimer.Stop();
		}

		wasLoading = loading;
		Refresh();
	}

	// Disabling the contents takes the keyboard focus with it: what had it gets it back when the
	// panel is enabled again (if it's still there - a reload replaces the visuals, and that panel's
	// logic focuses what it wants by itself: IPanelInput.BlockedChanged).
	private void RememberFocus() {
		focusBefore = null;

		if (gated is not null && XamlRoot is not null
			&& FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused && IsInside(focused, gated)) {

			focusBefore = new WeakReference<DependencyObject>(focused);
		}
	}

	private void RestoreFocus() {
		if (focusBefore is null || !focusBefore.TryGetTarget(out var target)) {
			focusBefore = null;
			return;
		}

		focusBefore = null;

		if (gated is null || target is not UIElement element) {
			return;
		}

		DispatcherQueue?.TryEnqueue(() => {
			if (!disposed && !gate.IsBlocked && IsInside(element, gated)) {
				element.Focus(FocusState.Programmatic);
			}
		});
	}

	private static bool IsInside(DependencyObject element, DependencyObject ancestor) {
		for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current)) {
			if (ReferenceEquals(current, ancestor)) {
				return true;
			}
		}

		return false;
	}

	private void Refresh() {
		var blocked = gate.IsBlocked;

		if (blocked && !wasBlocked) {
			RememberFocus();
		}

		if (gated is not null && gated.IsEnabled == blocked) {
			gated.IsEnabled = !blocked;
		}

		if (!blocked && wasBlocked) {
			RestoreFocus();
		}

		wasBlocked = blocked;
		Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;

		// Blocked but not loading (a hold) or too soon to show: covers, shows nothing.
		var dim = blocked && gate.IsLoading && shown;
		scrim.Background = dim ? tint : clear;
		card.Visibility = dim ? Visibility.Visible : Visibility.Collapsed;
		stop.Visibility = dim && stuck ? Visibility.Visible : Visibility.Collapsed;

		if (!dim) {
			return;
		}

		message.Text = gate.Message;

		if (gate.Progress is { } progress) {
			bar.IsIndeterminate = false;
			bar.Value = progress;
			detail.Text = $"{Math.Round(progress * 100)}%";
			detail.Visibility = Visibility.Visible;
		} else {
			bar.IsIndeterminate = true;
			detail.Text = stuck ? "Taking longer than usual." : "";
			detail.Visibility = stuck ? Visibility.Visible : Visibility.Collapsed;
		}
	}
}
