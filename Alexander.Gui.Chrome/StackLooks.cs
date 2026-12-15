using System.Globalization;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.UI;

namespace Alexander.Gui.Chrome;

// What a group of tabs (a TabStack - the folder tab; right-click it > Icon and colour…) can look
// like. The icon is a glyph of Segoe MDL2 Assets kept as its hex code point ("E735"), the colour
// as "#RRGGBB" (or "#RRGGBBAA"); null is the dock's own - the folder, and the theme's System blue
// (TabTheme.SystemTone) for the icon and its accent for the trim of an open group.
internal static class StackLooks {
	// One choice in the popup; a null Code / Hex is the default one, and comes first.
	public readonly record struct IconChoice(string? Code, string Name);

	public readonly record struct ColorChoice(string? Hex, string Name);

	// Segoe MDL2 Assets: Folder, FolderOpen - a group's icon until it has one of its own.
	public static readonly string FolderClosed = ((char)0xE8B7).ToString();
	public static readonly string FolderOpen = ((char)0xE838).ToString();

	// Six to a row in the popup.
	public static readonly IconChoice[] Icons = [
		new(null, "Folder"),
		new("E735", "Star"),
		new("EB52", "Heart"),
		new("E80F", "Home"),
		new("E821", "Work"),
		new("E825", "Bank"),
		new("E8C7", "Card"),
		new("E719", "Shopping bag"),
		new("E7BF", "Cart"),
		new("E716", "People"),
		new("E77B", "Person"),
		new("E715", "Mail"),
		new("E90A", "Chat"),
		new("E787", "Calendar"),
		new("E774", "Globe"),
		new("E753", "Cloud"),
		new("E943", "Code"),
		new("E756", "Terminal"),
		new("E90F", "Tools"),
		new("E945", "Lightning"),
		new("E7FC", "Games"),
		new("E8D6", "Music"),
		new("E714", "Video"),
		new("E722", "Camera"),
		new("E7F4", "Screen"),
		new("E8F1", "Library"),
		new("E7C3", "Page"),
		new("E8EC", "Tag"),
		new("E7B8", "Package"),
		new("EA80", "Idea"),
		new("E7C1", "Flag"),
		new("E8D7", "Key"),
		new("E72E", "Lock"),
		new("EB42", "Drop"),
		new("E709", "Airplane"),
		new("E7EC", "Car")
	];

	// Mid tones, so they read on the dark theme and the light one.
	public static readonly ColorChoice[] Colors = [
		new(null, "Default"),
		new("#E5534B", "Red"),
		new("#E8923A", "Orange"),
		new("#D9B93E", "Yellow"),
		new("#4CAF6A", "Green"),
		new("#2FB5A8", "Teal"),
		new("#A070E0", "Purple"),
		new("#E05A9C", "Pink"),
		new("#8C96A3", "Grey")
	];

	// The glyph a stored code point stands for; null when there is none or it isn't a glyph's
	// (the private-use area, where the icon fonts keep theirs).
	public static string? Glyph(string? code) {
		return int.TryParse(code, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var point) && point is >= 0xE000 and <= 0xF8FF
			? ((char)point).ToString()
			: null;
	}

	// A stored colour; false for none, or one that isn't #RRGGBB / #RRGGBBAA (a hand-edited layout).
	public static bool TryColor(string? hex, out Color color) {
		color = default;
		var text = hex?.Trim().TrimStart('#');

		if (text is not { Length: 6 or 8 } || !uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)) {
			return false;
		}

		color = text.Length == 6
			? Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value)
			: Color.FromArgb((byte)value, (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8));

		return true;
	}

	// The stored colour as a brush, else the fallback.
	public static Brush Tint(string? hex, Brush fallback) {
		return TryColor(hex, out var color) ? new SolidColorBrush(color) : fallback;
	}

	// The same colour washed out - what fills an open group's tab (the theme's AccentWash is the same for the accent).
	public static Brush Wash(string? hex, Brush fallback) {
		return TryColor(hex, out var color) ? new SolidColorBrush(Color.FromArgb(70, color.R, color.G, color.B)) : fallback;
	}
}

// The popup for a group's icon and colour: a grid of icons and a row of colours, the first of each
// the default. A pick takes effect at once (the tab changes under the open popup); clicking away
// closes it.
internal static class StackLookFlyout {
	private const string IconFont = "Segoe MDL2 Assets";
	private const int Columns = 6;
	private const double CellWidth = 40;
	private const double CellHeight = 34;
	private const double Gap = 4;

	// icon / color: what the group has now (null: the default); changed: told both after every pick.
	public static Flyout Build(TabTheme theme, string name, string? icon, string? color, Action<string?, string?> changed) {
		var shownIcon = icon;
		var shownColor = color;
		var iconCells = new List<(Border Cell, TextBlock Glyph, string? Code)>();
		var colorCells = new List<(Border Cell, string? Hex)>();

		// The chosen icon and colour marked, the icons drawn in the colour chosen.
		void Paint() {
			var tint = StackLooks.Tint(shownColor, theme.Text);

			foreach (var (cell, glyph, code) in iconCells) {
				var chosen = string.Equals(code, shownIcon, StringComparison.OrdinalIgnoreCase);
				cell.Background = chosen ? theme.AccentWash : theme.Transparent;
				cell.BorderBrush = chosen ? theme.Accent : theme.Transparent;
				glyph.Foreground = tint;
			}

			foreach (var (cell, hex) in colorCells) {
				cell.BorderBrush = string.Equals(hex, shownColor, StringComparison.OrdinalIgnoreCase) ? theme.Text : theme.Transparent;
			}
		}

		var iconGrid = new Grid { ColumnSpacing = Gap, RowSpacing = Gap };

		for (var column = 0; column < Columns; column++) {
			iconGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CellWidth) });
		}

		for (var row = 0; row < (StackLooks.Icons.Length + Columns - 1) / Columns; row++) {
			iconGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		}

		for (var index = 0; index < StackLooks.Icons.Length; index++) {
			var choice = StackLooks.Icons[index];
			var code = choice.Code;

			var glyph = new TextBlock {
				Text = StackLooks.Glyph(code) ?? StackLooks.FolderClosed,
				FontFamily = new FontFamily(IconFont),
				FontSize = 18,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center
			};

			// A border, not a button: a button's own hover colour would cover the swatch and the marking.
			var cell = new Border {
				Width = CellWidth,
				Height = CellHeight,
				CornerRadius = new CornerRadius(4),
				BorderThickness = new Thickness(1),
				Background = theme.Transparent,
				BorderBrush = theme.Transparent,
				Child = glyph
			};

			cell.Tapped += (_, _) => {
				shownIcon = code;
				changed(shownIcon, shownColor);
				Paint();
			};

			cell.PointerEntered += (_, _) => cell.BorderBrush = theme.Muted;
			cell.PointerExited += (_, _) => Paint();
			ToolTipService.SetToolTip(cell, choice.Name);

			Grid.SetRow(cell, index / Columns);
			Grid.SetColumn(cell, index % Columns);
			iconGrid.Children.Add(cell);
			iconCells.Add((cell, glyph, code));
		}

		var colorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

		foreach (var choice in StackLooks.Colors) {
			var hex = choice.Hex;

			// The default one is drawn in what the default is: the theme's System blue.
			var swatch = new Border {
				Width = 24,
				Height = 24,
				CornerRadius = new CornerRadius(12),
				BorderThickness = new Thickness(2),
				Background = StackLooks.Tint(hex, theme.SystemTone),
				BorderBrush = theme.Transparent
			};

			swatch.Tapped += (_, _) => {
				shownColor = hex;
				changed(shownIcon, shownColor);
				Paint();
			};

			swatch.PointerEntered += (_, _) => swatch.BorderBrush = theme.Muted;
			swatch.PointerExited += (_, _) => Paint();
			ToolTipService.SetToolTip(swatch, choice.Name);

			colorRow.Children.Add(swatch);
			colorCells.Add((swatch, hex));
		}

		TextBlock Label(string text) {
			return new TextBlock { Text = text, Foreground = theme.Muted, FontSize = 11 };
		}

		var root = new StackPanel {
			Spacing = 8,
			Width = Columns * CellWidth + (Columns - 1) * Gap,
			RequestedTheme = theme.ElementTheme
		};

		root.Children.Add(new TextBlock {
			Text = name,
			FontWeight = FontWeights.SemiBold,
			TextTrimming = TextTrimming.CharacterEllipsis
		});

		root.Children.Add(Label("Icon"));
		root.Children.Add(iconGrid);
		root.Children.Add(Label("Colour"));
		root.Children.Add(colorRow);

		Paint();
		return new Flyout { Content = root };
	}
}
