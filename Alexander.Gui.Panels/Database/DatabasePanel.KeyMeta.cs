using System.Globalization;
using System.Text.Json.Nodes;

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;

using UiColor = Windows.UI.Color;

namespace Alexander.Gui.Panels.Database;

// What one row of the Meta table says: the name (Title) and the colour of a key - a column that points at another table
// (Table, Column) - or, with no Column, the colour of the table's bubble. Id is the row's id in the Meta table.
internal sealed record MetaRow(long Id, string Table, string Column, string Title, string Color);

// The Visualizer's look, kept in the database itself: a Meta table (table, column, title, color) - in the Alexander
// databases it also has a `key` column pointing at the Keys row of the table each row is about, so it hangs from the
// tables table - made the first time a name or a colour is set in any other database.
//   * A key's line label shows its title, else its column's name; right-click it to name the key or colour it (the leader
//     fades from the line's colour into the key's colour, and the underline and the name are the key's colour).
//   * A table's ring is its colour (right-click the bubble), else the muted one. The selected ring takes the usual selected
//     colour - unless the table's colour is the same or close, when it takes a second selected colour instead, so a
//     selected table always stands out from the colour it already has (SelectedBrush).
// The Alexander databases are rebuilt from the app's state; AlexanderStateDb carries their Meta rows over, so colours and
// names set here stay.
public sealed partial class DatabasePanel {
	private const string MetaTable = AlexanderStateDb.MetaTable;

	// Colours to pick from (the right-click menus), then Other colour… for any hex value.
	private static readonly (string Name, string Hex)[] ColourChoices = [
		("Blue", "#4DA3FF"), ("Teal", "#2DBAA6"), ("Green", "#3FB950"), ("Yellow", "#E3B341"),
		("Orange", "#F0883E"), ("Red", "#E5534B"), ("Pink", "#F778BA"), ("Purple", "#A371F7"), ("Grey", "#8B949E")
	];

	// How near two colours may be (the "redmean" distance, 0 to 765) before they count as the same colour.
	private const double CloseColours = 140;

	private List<MetaRow> meta = [];

	// --- reading ---------------------------------------------------------------------------------------------

	// The Meta table of the open database (none: nothing is named or coloured). Called whenever the database is read again.
	private async Task LoadMetaAsync() {
		meta = [];

		if (info?.Exists != true || !MetaUsable()) {
			return;
		}

		try {
			var reply = await CallAsync("db.rows", new JsonObject { ["table"] = MetaTable, ["limit"] = 2000 });

			foreach (var node in reply["rows"] as JsonArray ?? []) {
				if (node is JsonObject row) {
					var data = RowData.From(row, null);
					meta.Add(new MetaRow(data.Id, data.Text("table"), data.Text("column"), data.Text("title"), data.Text("color")));
				}
			}
		}
		catch (InvalidOperationException) {
			meta = [];
		}
	}

	// Whether the database has a Meta table of the shape this uses (a table of the user's own with that name may not).
	private bool MetaUsable() {
		return info?.Table(MetaTable) is { } table && new[] { "table", "column", "title", "color" }.All(name => table.Column(name) is not null);
	}

	private MetaRow? MetaOf(string table, string column) {
		return meta.FirstOrDefault(row => row.Table.Equals(table, StringComparison.OrdinalIgnoreCase) && row.Column.Equals(column, StringComparison.OrdinalIgnoreCase));
	}

	// What a key is called on its line: the title set for its column, else the column's own name.
	private string KeyTitle(RelationInfo relation) => MetaOf(relation.From, relation.Column) is { Title.Length: > 0 } row ? row.Title : relation.Column;

	private UiColor? KeyColor(RelationInfo relation) => ParseColour(MetaOf(relation.From, relation.Column)?.Color);

	private string? TableMetaColor(string table) => MetaOf(table, "") is { Color.Length: > 0 } row ? row.Color : null;

	// A table's ring when it isn't picked: its colour, else the muted one.
	private Brush TableBrush(string table) => ParseColour(TableMetaColor(table)) is { } colour ? new SolidColorBrush(colour) : Host.Theme.Muted;

	private static UiColor? ParseColour(string? text) {
		var hex = (text ?? "").Trim().TrimStart('#');

		if (hex.Length is 6 or 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) {
			return hex.Length == 8
				? UiColor.FromArgb((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value)
				: UiColor.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
		}

		return null;
	}

	private static string ColourText(UiColor colour) => $"#{colour.R:X2}{colour.G:X2}{colour.B:X2}";

	// --- the selected colour, pushed away from the table's own ----------------------------------------------------

	// The ring of a picked table: the usual selected colour, unless the table's colour is the same or close to it - then the
	// second selected colour (the selected colour's opposite on the colour wheel), or whichever of the two is further from the
	// table's colour if both are near it.
	private Brush SelectedBrush(Brush own) {
		var theme = Host.Theme;

		if (theme.Accent is not SolidColorBrush accent || own is not SolidColorBrush mine || Apart(accent.Color, mine.Color) >= CloseColours) {
			return theme.Accent;
		}

		var second = Opposite(accent.Color);
		return Apart(second, mine.Color) > Apart(accent.Color, mine.Color) ? new SolidColorBrush(second) : theme.Accent;
	}

	// How far apart two colours look: the "redmean" distance (0 for the same, 765 for black and white).
	private static double Apart(UiColor a, UiColor b) {
		double red = (a.R + b.R) / 2.0, dr = a.R - b.R, dg = a.G - b.G, db = a.B - b.B;
		return Math.Sqrt((2 + red / 256) * dr * dr + 4 * dg * dg + (2 + (255 - red) / 256) * db * db);
	}

	// The colour opposite this one on the colour wheel (same lightness and strength).
	private static UiColor Opposite(UiColor colour) {
		double r = colour.R / 255.0, g = colour.G / 255.0, b = colour.B / 255.0;
		double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), delta = max - min;
		double hue = delta < 1e-9 ? 0 : max == r ? 60 * (((g - b) / delta) % 6) : max == g ? 60 * ((b - r) / delta + 2) : 60 * ((r - g) / delta + 4);
		var saturation = max < 1e-9 ? 0 : delta / max;
		hue = (hue + 180 + 360) % 360;

		var chroma = max * saturation;
		var x = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
		var m = max - chroma;

		var (nr, ng, nb) = hue switch {
			< 60 => (chroma, x, 0.0),
			< 120 => (x, chroma, 0.0),
			< 180 => (0.0, chroma, x),
			< 240 => (0.0, x, chroma),
			< 300 => (x, 0.0, chroma),
			_ => (chroma, 0.0, x)
		};

		return UiColor.FromArgb(255, (byte)Math.Round((nr + m) * 255), (byte)Math.Round((ng + m) * 255), (byte)Math.Round((nb + m) * 255));
	}

	// --- solid bubbles -----------------------------------------------------------------------------------------

	// The theme's surface colour made solid (over its background, over the plain panel colour): a bubble that is see-through
	// lets the lines behind it show, and they are meant to be hidden by it.
	private SolidColorBrush BubbleFill() {
		var theme = Host.Theme;
		var floor = theme.IsDark ? UiColor.FromArgb(255, 30, 30, 34) : UiColor.FromArgb(255, 250, 250, 252);
		return new SolidColorBrush(Over(theme.Surface as SolidColorBrush, Over(theme.Background as SolidColorBrush, floor)));
	}

	private static UiColor Over(SolidColorBrush? top, UiColor under) {
		if (top is null) {
			return under;
		}

		var amount = Math.Clamp(top.Color.A / 255.0 * top.Opacity, 0, 1);
		byte Mix(byte over, byte below) => (byte)Math.Round(over * amount + below * (1 - amount));
		return UiColor.FromArgb(255, Mix(top.Color.R, under.R), Mix(top.Color.G, under.G), Mix(top.Color.B, under.B));
	}

	// --- the menus -------------------------------------------------------------------------------------------

	// Right-click on a key's name on its line.
	private MenuFlyout KeyMenu(RelationInfo relation) {
		var menu = new MenuFlyout();
		var row = MetaOf(relation.From, relation.Column);
		menu.Items.Add(MenuItem($"Name of the key {relation.From}.{relation.Column}…", () => Do(() => RenameKeyAsync(relation), "Naming the key")));

		if (row is { Title.Length: > 0 }) {
			menu.Items.Add(MenuItem($"Default name ({relation.Column})", () => Do(() => SetMetaAsync(relation.From, relation.Column, null, row.Color), "Naming the key")));
		}

		menu.Items.Add(ColorMenu("Colour of the key", row is { Color.Length: > 0 } ? row.Color : null, color => SetMetaAsync(relation.From, relation.Column, row?.Title, color)));
		return menu;
	}

	private async Task RenameKeyAsync(RelationInfo relation) {
		var row = MetaOf(relation.From, relation.Column);
		var typed = await AskTextAsync("Name of the key", $"What to call the key {relation.From}.{relation.Column} on its line:", KeyTitle(relation), "Rename");

		if (typed is not null) {
			await SetMetaAsync(relation.From, relation.Column, typed, row?.Color);
		}
	}

	// A submenu of colours: the choices, any hex value, or none (the default).
	private MenuFlyoutSubItem ColorMenu(string text, string? current, Func<string?, Task> set) {
		var sub = new MenuFlyoutSubItem { Text = text };

		foreach (var (name, hex) in ColourChoices) {
			var chosen = hex;
			var item = MenuItem(name, () => Do(() => set(chosen), "Setting the colour"));
			item.Icon = new PathIcon { Data = new EllipseGeometry { Center = new Point(8, 8), RadiusX = 6, RadiusY = 6 }, Foreground = new SolidColorBrush(ParseColour(hex)!.Value) };
			sub.Items.Add(item);
		}

		sub.Items.Add(new MenuFlyoutSeparator());

		sub.Items.Add(MenuItem("Other colour…", () => Do(async () => {
			var typed = await AskTextAsync("Colour", "A colour as hex, like #3FB950:", current, "Set");

			if (typed is null) {
				return;
			}

			if (ParseColour(typed) is not { } colour) {
				Fail($"“{typed}” isn't a colour: use hex, like #3FB950.");
				return;
			}

			await set(ColourText(colour));
		}, "Setting the colour")));

		sub.Items.Add(MenuItem("Default colour", () => Do(() => set(null), "Setting the colour")));
		return sub;
	}

	// --- writing ---------------------------------------------------------------------------------------------

	// Names and colours a key (a column; or a table, with no column): saved in the database's Meta table, made if there is none.
	// Nothing to say (no title, no colour) takes its row out again.
	private async Task SetMetaAsync(string table, string column, string? title, string? color) {
		title = title?.Trim() ?? "";
		color = color?.Trim() ?? "";
		var existing = MetaOf(table, column);

		if (info?.Table(MetaTable) is not null && !MetaUsable()) {
			Fail($"This database has a table called {MetaTable} that isn't the one for names and colours (it needs the columns table, column, title and color).");
			return;
		}

		if (title.Length == 0 && color.Length == 0) {
			if (existing is not null) {
				await CallAsync("db.row.delete", new JsonObject { ["table"] = MetaTable, ["ids"] = new JsonArray(JsonValue.Create(existing.Id)) });
			}
		}
		else if (existing is not null) {
			await CallAsync("db.row.update", new JsonObject { ["table"] = MetaTable, ["id"] = existing.Id, ["values"] = new JsonObject { ["title"] = title, ["color"] = color } });
		}
		else {
			if (info?.Table(MetaTable) is null) {
				JsonObject Text(string name) => new() { ["name"] = name, ["type"] = "text" };
				await CallAsync("db.table.create", new JsonObject { ["name"] = MetaTable, ["display"] = "table", ["columns"] = new JsonArray(Text("table"), Text("column"), Text("title"), Text("color")) });
			}

			var values = new JsonObject { ["table"] = table, ["column"] = column, ["title"] = title, ["color"] = color };

			// The Alexander databases' Meta rows hang from the tables table: the Keys row of the table they are about.
			if (info?.Table(MetaTable)?.Column("key") is not null && await KeysRowAsync(table) is { } keysRow) {
				values["key"] = keysRow;
			}

			await CallAsync("db.row.add", new JsonObject { ["table"] = MetaTable, ["values"] = values });
		}

		await ChangedAsync();
	}

	// The id of a table's row in the Keys table (the tables table of the Alexander databases).
	private async Task<long?> KeysRowAsync(string table) {
		if (info?.Table(AlexanderStateDb.KeysTable) is null) {
			return null;
		}

		var reply = await CallAsync("db.rows", new JsonObject { ["table"] = AlexanderStateDb.KeysTable, ["filter"] = table, ["limit"] = 2000 });

		foreach (var node in reply["rows"] as JsonArray ?? []) {
			if (node is JsonObject row && RowData.From(row, null) is { } data && data.Text("table").Equals(table, StringComparison.OrdinalIgnoreCase)) {
				return data.Id;
			}
		}

		return null;
	}
}
