using Alexander.Gui.Panels;

using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

using G = Alexander.Graphics;

namespace Alexander.Gui;

// Brushes built from the shared graphics palette, so the GUI's own panels
// and every service view use the same colors - plus theme.json's sizes and
// color overrides.
internal sealed class GuiTheme {
	private GuiTheme(G.ViewTheme view, bool isDark, GuiStyle style, double opacity = 100) {
		View = view;
		IsDark = isDark;
		Style = style;

		// See-through: the backgrounds' alpha follows the Opacity setting (only
		// with a backdrop behind them - see From).
		// The backgrounds stack (window, tab group, panel, ...: about three deep), so each
		// layer gets the alpha that makes the stack come out at the chosen opacity.
		var layer = opacity >= 100 ? 1.0 : 1 - Math.Pow(1 - opacity / 100.0, 1.0 / 3);
		G.Color Solid(G.Color color) => opacity >= 100 ? color : color.WithAlpha((byte)Math.Max(1, Math.Round(color.A * layer)));

		Background = Brush(Solid(view.Background));
		Surface = Brush(Solid(view.Surface));
		Border = Brush(view.Border);

		// The bars between panels: over glass the border colour disappears, so they get
		// a lighter line there.
		Splitter = opacity < 100 ? Brush(view.MutedText.WithAlpha(130)) : Border;
		Text = Brush(view.Text);
		Muted = Brush(view.MutedText);
		Accent = Brush(view.Accent);
		Danger = Brush(view.Danger);
		Success = Brush(view.Success);
		Transparent = new SolidColorBrush(Colors.Transparent);
		AccentWash = Brush(view.Accent.WithAlpha(70));

		// The panel groups' icon colours: theme.json's, else blue (the accent), grey (the muted
		// text) and purple (the Workers' purple, lighter on a dark theme to read on it).
		var overrides = (isDark ? style.Dark : style.Light) ?? new ColorOverrides();
		SystemTone = Brush(ColorOverrides.Pick(overrides.PanelSystem, view.Accent));
		ApplicationTone = Brush(ColorOverrides.Pick(overrides.PanelApplication, view.MutedText));
		AutomationTone = Brush(ColorOverrides.Pick(overrides.PanelAutomation, G.Color.FromHex(isDark ? "#B084F5" : "#6A3FA0")));

		// The output pane: a solid colour (not the glass-following Surface), darker than the panel looks over glass.
		OutputBackground = Brush(ColorOverrides.Pick(overrides.OutputBackground, G.Color.FromHex(isDark ? "#2D2D30" : "#E4E4E8")));
	}

	public G.ViewTheme View { get; }
	public bool IsDark { get; }
	public GuiStyle Style { get; }

	// For the built-in controls (TextBox, MenuBar, ...).
	public ElementTheme ElementTheme => IsDark ? ElementTheme.Dark : ElementTheme.Light;

	public Brush Background { get; }
	public Brush Surface { get; }
	public Brush Border { get; }
	public Brush Splitter { get; }
	public Brush Text { get; }
	public Brush Muted { get; }
	public Brush Accent { get; }
	public Brush Danger { get; }
	public Brush Success { get; }
	public Brush Transparent { get; }

	// Drop-target highlight while dragging a tab.
	public Brush AccentWash { get; }

	// The tab icon colour of each panel group: System, Application, Automation.
	public Brush SystemTone { get; }
	public Brush ApplicationTone { get; }
	public Brush AutomationTone { get; }

	// The background of every panel's output pane (theme.json "dark" / "light": "outputBackground").
	public Brush OutputBackground { get; }

	public Brush GroupBrush(PanelGroup group) {
		return group switch {
			PanelGroup.System => SystemTone,
			PanelGroup.Automation => AutomationTone,
			_ => ApplicationTone
		};
	}

	public static GuiTheme From(GuiSettings settings, GuiStyle style) {
		var opacity = settings.Backdrop == "none" ? 100 : settings.Opacity;

		return settings.Theme == "light"
			? new GuiTheme(style.Light.Apply(G.ViewTheme.Light), isDark: false, style, opacity)
			: new GuiTheme(style.Dark.Apply(G.ViewTheme.Dark), isDark: true, style, opacity);
	}

	public static SolidColorBrush Brush(G.Color color) {
		return new SolidColorBrush(ColorHelper.FromArgb(color.A, color.R, color.G, color.B));
	}
}
