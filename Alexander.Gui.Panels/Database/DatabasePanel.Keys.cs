using System.Text.Json.Nodes;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Database;

// Key tags. Right-click any field - a column's name, or any cell under it - and Match with another
// table… puts a key on it: pick a table and the field of it that holds the same kind of value, and
// rows whose two fields are equal belong together, either way round (an email in two tables, a code,
// a name). Fields with a key wear a "key" tag in their header; Stop matching takes one off. A reference
// column is such a match already (it needs no key). What matches is what an open row attaches
// (DatabasePanel.Attach.cs); the keys live in the database file (db.key.*).
public sealed partial class DatabasePanel {
	private IEnumerable<KeyLinkInfo> KeysOn(string table, string field) {
		return (info?.Keys ?? []).Where(key =>
			(key.Table.Equals(table, StringComparison.OrdinalIgnoreCase) && key.Field.Equals(field, StringComparison.OrdinalIgnoreCase))
			|| (key.Target.Equals(table, StringComparison.OrdinalIgnoreCase) && key.TargetField.Equals(field, StringComparison.OrdinalIgnoreCase)));
	}

	// The other end of a key, seen from (table, field).
	private static (string Table, string Field) Far(KeyLinkInfo key, string table, string field) {
		return key.Table.Equals(table, StringComparison.OrdinalIgnoreCase) && key.Field.Equals(field, StringComparison.OrdinalIgnoreCase)
			? (key.Target, key.TargetField)
			: (key.Table, key.Field);
	}

	// What the "key" tag on a field's header says (null: the field has no key, so no tag).
	private string? KeyTip(TableInfo table, string field) {
		var keys = KeysOn(table.Name, field).ToList();

		if (keys.Count == 0) {
			return null;
		}

		return "Key: rows match where this field equals " + string.Join(", ", keys.Select(key => {
			var far = Far(key, table.Name, field);
			return $"{far.Table}.{far.Field}";
		})) + ". Right-click the field to stop.";
	}

	// The right-click menu of a field.
	private MenuFlyout FieldMenu(TableInfo table, string field) {
		var menu = new MenuFlyout();
		menu.Items.Add(MenuItem($"Match {table.Name}.{field} with another table…", () => Do(() => MatchFieldAsync(table.Name, field), "Matching")));
		var keys = KeysOn(table.Name, field).ToList();

		if (keys.Count > 0) {
			menu.Items.Add(new MenuFlyoutSeparator());
		}

		foreach (var key in keys) {
			var far = Far(key, table.Name, field);
			menu.Items.Add(MenuItem($"Stop matching with {far.Table}.{far.Field}", () => Do(() => RemoveKeyAsync(key), "Removing the key")));
		}

		return menu;
	}

	private async Task MatchFieldAsync(string table, string field) {
		if (await MatchDialogAsync(table, field) is not { } link) {
			return;
		}

		Say($"{link.Table}.{link.Field} and {link.Target}.{link.TargetField} are matched: rows with the same value belong together. Open a row (the arrow in front) to attach the other table to it.");
		await ChangedAsync();
	}

	private async Task RemoveKeyAsync(KeyLinkInfo key) {
		await CallAsync("db.key.remove", new JsonObject { ["table"] = key.Table, ["field"] = key.Field, ["target"] = key.Target, ["targetField"] = key.TargetField });
		Say($"{key.Table}.{key.Field} is no longer matched with {key.Target}.{key.TargetField} (tables attached through it were detached).");
		await ChangedAsync();
	}

	// Which field of which table goes with a field of this one. Null when cancelled; else the key that was made.
	private async Task<KeyLinkInfo?> MatchDialogAsync(string tableName, string? field) {
		var database = info;

		if (database is null || database.Table(tableName) is not { } table) {
			return null;
		}

		var theme = Host.Theme;
		var tables = database.Tables.Select(candidate => candidate.Name).ToList();
		var fields = table.Fields;

		var mine = new ComboBox { ItemsSource = fields, SelectedItem = fields.FirstOrDefault(name => name.Equals(field, StringComparison.OrdinalIgnoreCase)) ?? fields[0], HorizontalAlignment = HorizontalAlignment.Stretch };
		var target = new ComboBox { ItemsSource = tables, SelectedItem = tables.FirstOrDefault(name => !name.Equals(table.Name, StringComparison.OrdinalIgnoreCase)) ?? table.Name, HorizontalAlignment = HorizontalAlignment.Stretch };
		var theirs = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };

		// Their field: the one named like mine (if there is one and it isn't the id), else the first that isn't the id.
		void FillTheirs() {
			var chosen = database.Table(target.SelectedItem as string);
			var others = chosen?.Fields ?? [];
			var want = mine.SelectedItem as string;
			theirs.ItemsSource = others;
			theirs.SelectedItem = others.FirstOrDefault(name => want is not null && name.Equals(want, StringComparison.OrdinalIgnoreCase) && !name.Equals("id", StringComparison.OrdinalIgnoreCase))
				?? others.FirstOrDefault(name => !name.Equals("id", StringComparison.OrdinalIgnoreCase))
				?? others.FirstOrDefault();
		}

		target.SelectionChanged += (_, _) => FillTheirs();
		FillTheirs();

		TextBlock Label(string text) => new() { Text = text, FontSize = 12, Foreground = theme.Muted, Margin = new Thickness(0, 4, 0, 0) };
		var error = new TextBlock { Foreground = theme.Danger, TextWrapping = TextWrapping.Wrap, FontSize = 12 };

		var content = new StackPanel { Spacing = 4, Width = 440 };
		content.Children.Add(new TextBlock {
			Text = "Where the two fields hold the same value, the rows belong together - either way round. Open a row (the arrow in front of it) and its + attaches the other table's matching rows under it.",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 12,
			Foreground = theme.Muted
		});

		content.Children.Add(Label($"A field of {table.Name}"));
		content.Children.Add(mine);
		content.Children.Add(Label("is matched with a field of the table"));
		content.Children.Add(target);
		content.Children.Add(Label("its field"));
		content.Children.Add(theirs);
		content.Children.Add(error);

		KeyLinkInfo? made = null;

		var dialog = new ContentDialog {
			Title = $"Match {table.Name} with another table",
			Content = content,
			PrimaryButtonText = "Match",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		dialog.PrimaryButtonClick += async (_, args) => {
			var deferral = args.GetDeferral();

			try {
				var from = mine.SelectedItem as string ?? "";
				var to = theirs.SelectedItem as string ?? "";
				var other = target.SelectedItem as string ?? "";
				await CallAsync("db.key.add", new JsonObject { ["table"] = table.Name, ["field"] = from, ["target"] = other, ["targetField"] = to });
				made = new KeyLinkInfo(table.Name, from, other, to);
			}
			catch (InvalidOperationException exception) {
				args.Cancel = true;
				error.Text = exception.Message;
			}
			finally {
				deferral.Complete();
			}
		};

		return await Host.ShowDialogAsync(dialog) == ContentDialogResult.Primary ? made : null;
	}
}
