using System.Globalization;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Services;

// Services - logic. One tab for each outside service Alexander uses (Claude, ChatGPT, AWS, Comcast, LocalRouter, Umpqua Bank,
// Electricity, Water, Garbage ...), each showing the few figures that matter, read from what Alexander already has or can get
// safely. The tabs are not written here: every IServiceTab in this assembly (Services\Tabs) is one, found by reflection, so a
// new service is one small class. This only draws a tab's ServiceSnapshot - a coloured header (green / amber / red / grey, like the
// Relay panel's), blocks and buttons - reads each tab again at the pace it asks (the showing tab quickly, the others slowly, for
// their dots) and keeps what was picked (the tab, a chart's mode, which sections are open) in state.json.
// See-through: no solid fill anywhere (ServicesPanel.xaml), the glass shows through like the Workers list. Networking and the stored
// secrets stay out of this panel: tabs call named Core calls (ai.usage, router.*, net.check, pagedata.*).
[Panel("services", "Services", Xaml = "Services/ServicesPanel.xaml", Icon = 0xE9D2, Group = PanelGroup.Automation)]
public sealed class ServicesPanel : PanelLogic {
	private const string StateKey = "services";
	private const string AutoUpdate = "autoUpdate";

	private IReadOnlyList<IServiceTab> tabs = [];
	private readonly Dictionary<string, ServiceSnapshot> snapshots = [];
	private readonly Dictionary<string, DateTimeOffset> readAt = [];
	private readonly HashSet<string> reading = [];
	private readonly Dictionary<string, TextBlock> dots = [];
	private readonly Dictionary<string, Border> underlines = [];
	private ServicesState state = new();
	private ServiceContext context = null!;
	private string selected = "";
	private string shown = "";
	private string lastBanner = "";
	private DispatcherTimer? timer;
	private readonly CancellationTokenSource cancel = new();

	private Border banner = null!;
	private TextBlock bannerTitle = null!;
	private TextBlock bannerDetail = null!;
	private StackPanel body = null!;
	private StackPanel buttons = null!;
	private StackPanel tabStrip = null!;

	protected override void OnAttached() {
		banner = Part<Border>("StatusBanner");
		bannerTitle = Part<TextBlock>("StatusTitle");
		bannerDetail = Part<TextBlock>("StatusDetail");
		body = Part<StackPanel>("Body");
		buttons = Part<StackPanel>("Buttons");
		tabStrip = Part<StackPanel>("TabStrip");

		state = Host.LoadState<ServicesState>(StateKey);
		context = new ServiceContext(Host, ReadSelectedNow, key => Setting(key));
		tabs = ServiceTabs.Discover();

		BuildTabStrip();
		Select(state.Selected is { } saved && tabs.Any(tab => tab.Id == saved) ? saved : tabs.FirstOrDefault()?.Id ?? "");

		timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
		timer.Tick += (_, _) => Tick();
		timer.Start();
		Tick();
	}

	public override void Dispose() {
		timer?.Stop();
		cancel.Cancel();
		base.Dispose();
	}

	// --- the tab bar's refresh and gear ---------------------------------------------------------------------------------

	public override bool CanRefresh => true;

	public override async Task RefreshAsync(CancellationToken cancellationToken) {
		if (tabs.FirstOrDefault(tab => tab.Id == selected) is not { } tab) {
			return;
		}

		try {
			await tab.RefreshAsync(context, cancellationToken);
		}
		catch (Exception exception) when (exception is InvalidOperationException or IOException) {
			Host.Report($"{tab.Title}: {exception.Message}", isError: true);
		}

		await ReadTabAsync(tab);
	}

	public override PanelSettingsPage? SettingsPage { get; } = new("Services settings", PanelIcon.Gear, [
		new PanelSetting(AutoUpdate, "Auto update", "off", [
			new PanelSettingChoice("off", "Off", "The Claude tab re-reads the spending every 3 seconds, and the Claude app's usage from its window when that reading is 5 minutes old."),
			new PanelSettingChoice("1", "1 sec", "Re-read the spending and the Claude app's usage every second."),
			new PanelSettingChoice("5", "5 sec", "Re-read everything every 5 seconds."),
			new PanelSettingChoice("15", "15 sec", "Re-read everything every 15 seconds.")
		], "How often the Claude tab updates by itself, reading the Claude app's usage from its window too.")
	]);

	// --- the tab strip ---------------------------------------------------------------------------------------------------

	private void BuildTabStrip() {
		tabStrip.Children.Clear();
		dots.Clear();
		underlines.Clear();

		foreach (var tab in tabs) {
			var id = tab.Id;
			var dot = new TextBlock { Text = "●", FontSize = 9, VerticalAlignment = VerticalAlignment.Center, Foreground = ServiceStyle.Brush(Host.Theme, Tone.Off) };
			var label = new TextBlock { Text = tab.Title, VerticalAlignment = VerticalAlignment.Center };
			var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
			content.Children.Add(dot);
			content.Children.Add(label);

			var button = new Button {
				Content = content,
				Background = Host.Theme.Transparent,
				BorderThickness = new Thickness(0),
				Padding = new Thickness(10, 6, 10, 6),
				MinHeight = 0,
				CornerRadius = new CornerRadius(0)
			};

			button.Click += (_, _) => Select(id);

			var underline = new Border { Height = 2, VerticalAlignment = VerticalAlignment.Bottom, Background = Host.Theme.Transparent, Margin = new Thickness(6, 0, 6, 0), IsHitTestVisible = false };
			var cell = new Grid();
			cell.Children.Add(button);
			cell.Children.Add(underline);
			tabStrip.Children.Add(cell);

			dots[id] = dot;
			underlines[id] = underline;
		}
	}

	private void Select(string id) {
		selected = id;
		state.Selected = id;
		Host.SaveState(StateKey, state);

		foreach (var (key, underline) in underlines) {
			underline.Background = key == id ? Host.Theme.Accent : Host.Theme.Transparent;
		}

		shown = "";

		if (snapshots.TryGetValue(id, out var cached)) {
			Show(cached, force: true);
		} else {
			ShowBanner(Tone.Off, tabs.FirstOrDefault(tab => tab.Id == id)?.Title ?? "Services", "Reading…");
			body.Children.Clear();
			buttons.Children.Clear();
		}

		if (tabs.FirstOrDefault(tab => tab.Id == id) is { } tab) {
			_ = ReadTabAsync(tab);
		}
	}

	private void ReadSelectedNow() {
		if (tabs.FirstOrDefault(tab => tab.Id == selected) is { } tab) {
			_ = ReadTabAsync(tab);
		}
	}

	// --- reading ---------------------------------------------------------------------------------------------------------

	private void Tick() {
		foreach (var tab in tabs) {
			if (reading.Contains(tab.Id)) {
				continue;
			}

			var every = tab.Every(context);

			if (tab.Id != selected && every < TimeSpan.FromSeconds(30)) {
				every = TimeSpan.FromSeconds(30);
			}

			if (!readAt.TryGetValue(tab.Id, out var last) || DateTimeOffset.Now - last >= every) {
				_ = ReadTabAsync(tab);
			}
		}
	}

	private async Task ReadTabAsync(IServiceTab tab) {
		if (!reading.Add(tab.Id)) {
			return;
		}

		readAt[tab.Id] = DateTimeOffset.Now;
		ServiceSnapshot snapshot;

		try {
			snapshot = await tab.ReadAsync(context, cancel.Token);
		}
		catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
			return;
		}
		catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or HttpRequestException) {
			snapshot = ServiceSnapshot.Problem(tab.Title, $"Couldn't read it: {exception.Message}");
		}
		finally {
			reading.Remove(tab.Id);
		}

		snapshots[tab.Id] = snapshot;

		if (dots.TryGetValue(tab.Id, out var dot)) {
			dot.Foreground = ServiceStyle.Brush(Host.Theme, snapshot.Tone);
		}

		if (tab.Id == selected) {
			Show(snapshot, force: false);
		}
	}

	// --- drawing ---------------------------------------------------------------------------------------------------------

	private void Show(ServiceSnapshot snapshot, bool force) {
		var fingerprint = snapshot.Fingerprint();

		// Drawn again only when something that shows changed: rebuilding under the pointer would eat a click.
		if (!force && fingerprint == shown) {
			return;
		}

		shown = fingerprint;
		ShowBanner(snapshot.Tone, snapshot.Title, snapshot.Detail);

		body.Children.Clear();

		foreach (var block in snapshot.Blocks) {
			body.Children.Add(Render(block, snapshot));
		}

		buttons.Children.Clear();

		foreach (var action in snapshot.Actions) {
			buttons.Children.Add(MakeButton(action));
		}
	}

	private void ShowBanner(Tone tone, string title, string detail) {
		var key = $"{tone}|{title}|{detail}";

		if (key == lastBanner) {
			return;
		}

		lastBanner = key;
		banner.Background = ServiceStyle.Brush(Host.Theme, tone, 0x2E);
		banner.BorderBrush = ServiceStyle.Brush(Host.Theme, tone);
		bannerTitle.Text = $"● {title}";
		bannerTitle.Foreground = ServiceStyle.Brush(Host.Theme, tone);
		bannerDetail.Text = detail;
		bannerDetail.Visibility = detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
	}

	private UIElement Render(Block block, ServiceSnapshot snapshot) {
		return block switch {
			BigBlock big => RenderBig(big),
			MeterBlock meter => RenderMeter(meter),
			ChartBlock chart => RenderChart(chart, snapshot),
			RowsBlock rows => RenderRows(rows, snapshot),
			NoteBlock note => RenderNote(note),
			CardBlock card => RenderCard(card),
			_ => new TextBlock()
		};
	}

	private static TextBlock Muted(string text, double size = 12, double opacity = 0.75) {
		return new TextBlock { Text = text, FontSize = size, Opacity = opacity, TextWrapping = TextWrapping.Wrap };
	}

	private UIElement RenderBig(BigBlock big) {
		var grid = new Grid { ColumnSpacing = 10 };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

		var value = new TextBlock { Text = big.Value, FontSize = 28, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
		var side = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
		side.Children.Add(new TextBlock { Text = big.Caption, FontSize = 13, TextWrapping = TextWrapping.Wrap, Opacity = 0.9 });

		if (big.Small is { Length: > 0 } small) {
			side.Children.Add(Muted(small, 11, 0.65));
		}

		Grid.SetColumn(side, 1);
		grid.Children.Add(value);
		grid.Children.Add(side);
		return grid;
	}

	private UIElement RenderMeter(MeterBlock meter) {
		var panel = new StackPanel { Spacing = 3 };
		panel.Children.Add(new TextBlock { Text = meter.Title, FontWeight = FontWeights.SemiBold });

		if (meter.Fraction is { } fraction) {
			var clamped = Math.Clamp(fraction, 0, 1);
			var fill = meter.Tone == Tone.Good ? Host.Theme.Accent : ServiceStyle.Brush(Host.Theme, meter.Tone);
			var bar = new Grid { Height = 12 };
			bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(clamped, 0.0001), GridUnitType.Star) });
			bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1 - clamped, 0.0001), GridUnitType.Star) });
			bar.Children.Add(new Border { Background = fill, CornerRadius = new CornerRadius(4), Visibility = clamped > 0 ? Visibility.Visible : Visibility.Collapsed });
			var shell = new Border { Child = bar, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = ServiceStyle.Faint, Height = 14, Padding = new Thickness(0) };
			panel.Children.Add(shell);
		}

		panel.Children.Add(new TextBlock { Text = meter.Text, FontSize = 13, TextWrapping = TextWrapping.Wrap });

		if (meter.Small is { Length: > 0 } small) {
			panel.Children.Add(Muted(small, 11, 0.6));
		}

		return panel;
	}

	private UIElement RenderNote(NoteBlock note) {
		var text = Muted(note.Text, 12, 0.8);

		if (note.Tone is { } tone && tone != Tone.Off) {
			text.Foreground = ServiceStyle.Brush(Host.Theme, tone);
			text.Opacity = 1;
		}

		return text;
	}

	private UIElement RenderRows(RowsBlock block, ServiceSnapshot snapshot) {
		var open = !block.Fold || (state.Open.TryGetValue(block.Key, out var kept) ? kept : block.OpenByDefault);
		var panel = new StackPanel { Spacing = 3 };

		if (block.Title.Length > 0) {
			if (block.Fold) {
				var head = new Button {
					Content = new TextBlock { Text = (open ? "▾ " : "▸ ") + block.Title, FontWeight = FontWeights.SemiBold },
					Background = Host.Theme.Transparent,
					BorderThickness = new Thickness(0),
					Padding = new Thickness(0, 2, 8, 2),
					MinHeight = 0
				};

				head.Click += (_, _) => {
					state.Open[block.Key] = !open;
					Host.SaveState(StateKey, state);
					Show(snapshot, force: true);
				};

				panel.Children.Add(head);
			} else {
				panel.Children.Add(new TextBlock { Text = block.Title, FontWeight = FontWeights.SemiBold });
			}
		}

		if (open) {
			panel.Children.Add(RowList(block.Rows));
		}

		return panel;
	}

	private UIElement RowList(IReadOnlyList<Row> rows) {
		var list = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 0) };

		if (rows.Count == 0) {
			list.Children.Add(Muted("Nothing yet.", 12, 0.6));
			return list;
		}

		foreach (var row in rows) {
			var grid = new Grid { ColumnSpacing = 12 };
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

			var label = new TextBlock { Text = row.Label, FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
			var value = new TextBlock { Text = row.Value, FontSize = 12, TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap, MaxWidth = 340, IsTextSelectionEnabled = true };

			if (row.Tone is { } tone && tone != Tone.Off) {
				value.Foreground = ServiceStyle.Brush(Host.Theme, tone);
			}

			Grid.SetColumn(value, 1);
			grid.Children.Add(label);
			grid.Children.Add(value);
			list.Children.Add(grid);
		}

		return list;
	}

	private UIElement RenderCard(CardBlock card) {
		var panel = new StackPanel { Spacing = 3 };
		var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		head.Children.Add(new TextBlock { Text = card.Title, FontWeight = FontWeights.SemiBold });
		head.Children.Add(new TextBlock { Text = card.Status, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = ServiceStyle.Brush(Host.Theme, card.Tone), VerticalAlignment = VerticalAlignment.Center });
		panel.Children.Add(head);

		if (card.Rows.Count > 0) {
			panel.Children.Add(RowList(card.Rows));
		}

		if (card.Actions.Count > 0) {
			var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };

			foreach (var action in card.Actions) {
				row.Children.Add(MakeButton(action));
			}

			panel.Children.Add(row);
		}

		return new Border {
			Child = panel,
			Padding = new Thickness(10, 8, 10, 8),
			CornerRadius = new CornerRadius(4),
			BorderThickness = new Thickness(1),
			BorderBrush = ServiceStyle.Faint
		};
	}

	// A chart: the heading folds it, the drop-down at its right picks the mode (Daily / Hourly), bars as tall as their value, the
	// scale's top at the left, a label under each bar and the exact figure as the bar's hover.
	private UIElement RenderChart(ChartBlock chart, ServiceSnapshot snapshot) {
		var folded = state.ChartFolded.TryGetValue(chart.Key, out var kept) && kept;
		var panel = new StackPanel { Spacing = 4 };

		var head = new Grid();
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.ColumnSpacing = 8;

		var fold = new Button {
			Content = new TextBlock { Text = (folded ? "▸ " : "▾ ") + chart.Title, FontWeight = FontWeights.SemiBold },
			Background = Host.Theme.Transparent,
			BorderThickness = new Thickness(0),
			Padding = new Thickness(0, 2, 8, 2),
			MinHeight = 0
		};

		fold.Click += (_, _) => {
			state.ChartFolded[chart.Key] = !folded;
			Host.SaveState(StateKey, state);
			Show(snapshot, force: true);
		};

		head.Children.Add(fold);

		var modeName = state.ChartModes.TryGetValue(chart.Key, out var picked) && chart.Modes.Any(item => item.Name == picked) ? picked : chart.Modes[0].Name;
		var mode = chart.Modes.First(item => item.Name == modeName);

		if (chart.Modes.Count > 1) {
			var combo = new ComboBox { FontSize = 12, MinHeight = 0, Padding = new Thickness(8, 2, 8, 2) };

			foreach (var item in chart.Modes) {
				combo.Items.Add(item.Name);
			}

			combo.SelectedItem = modeName;

			combo.SelectionChanged += (_, _) => {
				if (combo.SelectedItem is string name && name != modeName) {
					state.ChartModes[chart.Key] = name;
					Host.SaveState(StateKey, state);
					Show(snapshot, force: true);
				}
			};

			Grid.SetColumn(combo, 1);
			head.Children.Add(combo);
		}

		panel.Children.Add(head);

		if (folded || mode.Points.Count == 0) {
			return panel;
		}

		var max = Math.Max(mode.Points.Max(point => point.Value), 0);
		panel.Children.Add(Muted(chart.Scale(max), 11, 0.6));

		const double Height = 80;
		var bars = new Grid { Height = Height };
		var labels = new Grid();

		for (var index = 0; index < mode.Points.Count; index++) {
			bars.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			labels.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			var point = mode.Points[index];

			// A cell with a background (even a transparent one) takes the pointer over its whole height, so the hover works on empty bars too.
			var cell = new Grid { Background = Host.Theme.Transparent };
			var height = max > 0 && point.Value > 0 ? Math.Max(2, Height * point.Value / max) : 0;
			cell.Children.Add(new Border { Height = height, Background = Host.Theme.Accent, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(2, 0, 2, 0), CornerRadius = new CornerRadius(2, 2, 0, 0) });
			ToolTipService.SetToolTip(cell, point.Tip);
			Grid.SetColumn(cell, index);
			bars.Children.Add(cell);

			var label = new TextBlock { Text = point.Label, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Opacity = point.Emphasis ? 1 : 0.65, FontWeight = point.Emphasis ? FontWeights.Bold : FontWeights.Normal };
			Grid.SetColumn(label, index);
			labels.Children.Add(label);
		}

		panel.Children.Add(new Border { Child = bars, BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = ServiceStyle.Faint });
		panel.Children.Add(labels);
		return panel;
	}

	// --- buttons ---------------------------------------------------------------------------------------------------------

	private Button MakeButton(ServiceAction action) {
		var button = new Button { Content = action.Label, Height = 28, MinHeight = 0, Padding = new Thickness(12, 0, 12, 0), FontSize = 12, IsEnabled = action.Enabled };

		if (action.Tip is { Length: > 0 } tip) {
			ToolTipService.SetToolTip(button, tip);
		}

		if (action.Kind != ButtonKind.Normal) {
			ServiceStyle.Colour(button, action.Kind == ButtonKind.Good);
		}

		button.Click += async (_, _) => {
			try {
				await action.Run();
			}
			catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException) {
				Host.Report($"{action.Label}: {exception.Message}", isError: true);
			}

			ReadSelectedNow();
		};

		return button;
	}
}

// Colours shared by the Services panel's drawing: the status tones (like the Relay panel's header) and the green / red buttons.
internal static class ServiceStyle {
	public static readonly SolidColorBrush Faint = new(Windows.UI.Color.FromArgb(60, 128, 128, 128));

	public static Windows.UI.Color Color(PanelTheme theme, Tone tone) => tone switch {
		Tone.Good => Of(theme.Success, 0x3F, 0xB9, 0x50),
		Tone.Bad => Of(theme.Danger, 0xF8, 0x51, 0x49),
		Tone.Warn => Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xA5, 0x3B),
		_ => Windows.UI.Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)
	};

	private static Windows.UI.Color Of(Brush brush, byte red, byte green, byte blue) =>
		brush is SolidColorBrush solid ? solid.Color : Windows.UI.Color.FromArgb(0xFF, red, green, blue);

	public static SolidColorBrush Brush(PanelTheme theme, Tone tone, byte alpha = 0xFF) {
		var color = Color(theme, tone);
		return new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, color.R, color.G, color.B));
	}

	private static readonly SolidColorBrush OnNormal = Solid(0x2E, 0xA0, 0x43), OnHover = Solid(0x3F, 0xB9, 0x50), OnPressed = Solid(0x23, 0x86, 0x36);
	private static readonly SolidColorBrush OffNormal = Solid(0xDA, 0x36, 0x33), OffHover = Solid(0xF8, 0x51, 0x49), OffPressed = Solid(0xB6, 0x23, 0x24);
	private static readonly SolidColorBrush White = Solid(0xFF, 0xFF, 0xFF);

	private static SolidColorBrush Solid(byte red, byte green, byte blue) => new(Windows.UI.Color.FromArgb(0xFF, red, green, blue));

	// Green for what turns something on / signs in, red for what removes or clears. Set as the template's own colour resources too:
	// the button template swaps in its theme colours for hover and pressed and would turn a plain Background grey.
	public static void Colour(Button button, bool green) {
		var (normal, hover, pressed) = green ? (OnNormal, OnHover, OnPressed) : (OffNormal, OffHover, OffPressed);

		button.Background = normal;
		button.BorderBrush = normal;
		button.Foreground = White;

		var resources = button.Resources;
		resources["ButtonBackground"] = normal;
		resources["ButtonBackgroundPointerOver"] = hover;
		resources["ButtonBackgroundPressed"] = pressed;
		resources["ButtonBorderBrush"] = normal;
		resources["ButtonBorderBrushPointerOver"] = hover;
		resources["ButtonBorderBrushPressed"] = pressed;
		resources["ButtonForeground"] = White;
		resources["ButtonForegroundPointerOver"] = White;
		resources["ButtonForegroundPressed"] = White;
	}
}
