using System.Text.Json.Nodes;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Database;

// + Row and Edit row: one dialog with a field for every column - a box for text, numbers and
// dates, a true / false / empty choice for a boolean, and for a reference a pick from the rows of
// the table it points at (by name). The dialog stays open with the reason when the database
// refuses the row (a required column left empty, a value that isn't unique...).
public sealed partial class DatabasePanel {
	private sealed record Choice(long? Id, string Text) {
		public override string ToString() => Text;
	}

	// hint: something to say on the form when it opens (why an empty row wasn't enough).
	// tableOverride: a row of another table than the one shown (a table attached under a row); preset: values
	// a new row starts with ({column: text}), e.g. the one that makes it match the row it's attached to.
	private async Task RowFormAsync(long? rowId, string? hint = null, TableInfo? tableOverride = null, IReadOnlyDictionary<string, string>? preset = null) {
		var table = tableOverride ?? CurrentTable;

		if (table is null) {
			return;
		}

		RowData? existing = null;

		if (rowId is { } wanted) {
			var found = await CallAsync("db.rows", new JsonObject { ["table"] = table.Name, ["focus"] = wanted, ["limit"] = 1 });
			var labels = found["labels"] as JsonObject;
			existing = (found["rows"] as JsonArray ?? []).OfType<JsonObject>().Where(row => (long?)row["id"] == wanted).Select(row => RowData.From(row, labels)).FirstOrDefault();

			if (existing is null) {
				throw new InvalidOperationException($"Row {wanted} isn't in {table.Name} any more.");
			}
		}

		var fields = new List<(ColumnInfo Column, Func<JsonNode?> Read)>();
		var form = new StackPanel { Spacing = 8, Width = 440 };
		var theme = Host.Theme;

		foreach (var column in table.Columns) {
			var notes = $"{column.Type}{(column.Required ? " · required" : "")}{(column.Unique ? " · unique" : "")}";
			var label = new TextBlock { Text = $"{column.Name}   {notes}", FontSize = 12, Foreground = theme.Muted };
			var current = existing?.Text(column.Name) ?? (preset is not null && preset.TryGetValue(column.Name, out var given) ? given : "");
			FrameworkElement control;
			Func<JsonNode?> read;

			if (column.References is { } target) {
				var choices = new List<Choice> { new(null, "(none)") };
				var picked = current.Length > 0 && long.TryParse(current, out var id) ? id : (long?)null;
				var listing = await CallAsync("db.labels", new JsonObject { ["table"] = target, ["limit"] = 500 });

				foreach (var item in (listing["items"] as JsonArray ?? []).OfType<JsonObject>()) {
					choices.Add(new Choice((long?)item["id"], $"{(string?)item["label"]}  #{(long?)item["id"]}"));
				}

				if (picked is { } missing && choices.All(choice => choice.Id != missing)) {
					choices.Add(new Choice(missing, $"{existing?.LabelOf(column.Name) ?? "?"}  #{missing}"));
				}

				var box = new ComboBox { ItemsSource = choices, HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = $"a row of {target}" };
				box.SelectedItem = choices.FirstOrDefault(choice => choice.Id == picked) ?? choices[0];
				control = box;
				read = () => (box.SelectedItem as Choice)?.Id is { } chosen ? JsonValue.Create(chosen) : null;
			}
			else if (column.Type == "boolean") {
				var box = new ComboBox { ItemsSource = new[] { "", "true", "false" }, HorizontalAlignment = HorizontalAlignment.Stretch };
				box.SelectedItem = current is "true" or "false" ? current : "";
				control = box;
				read = () => box.SelectedItem is string flag && flag.Length > 0 ? JsonValue.Create(flag == "true") : null;
			}
			else {
				var box = new TextBox {
					Text = current,
					PlaceholderText = column.Type == "date" ? "yyyy-mm-dd, or yyyy-mm-dd hh:mm" : "",
					AcceptsReturn = column.Type == "text",
					TextWrapping = column.Type == "text" ? TextWrapping.Wrap : TextWrapping.NoWrap,
					MaxHeight = 110
				};

				control = box;
				read = () => box.Text.Length > 0 ? JsonValue.Create(box.Text) : null;
			}

			form.Children.Add(label);
			form.Children.Add(control);
			fields.Add((column, read));
		}

		if (table.Columns.Count == 0) {
			form.Children.Add(new TextBlock { Text = "This table has no columns yet: use Columns… to add some. (A row is just its id until then.)", TextWrapping = TextWrapping.Wrap });
		}

		var error = new TextBlock { Text = hint ?? "", Foreground = theme.Danger, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
		form.Children.Add(error);
		long? savedId = rowId;

		var dialog = new ContentDialog {
			Title = rowId is null ? $"New row in {table.Name}" : $"Row {rowId} of {table.Name}",
			Content = new ScrollViewer { Content = form, MaxHeight = 480, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
			PrimaryButtonText = rowId is null ? "Add" : "Save",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		dialog.PrimaryButtonClick += async (_, args) => {
			var deferral = args.GetDeferral();

			try {
				var values = new JsonObject();

				foreach (var (column, read) in fields) {
					values[column.Name] = read();
				}

				if (rowId is null) {
					var added = await CallAsync("db.row.add", new JsonObject { ["table"] = table.Name, ["values"] = values });
					savedId = (long?)added["id"];
				}
				else {
					await CallAsync("db.row.update", new JsonObject { ["table"] = table.Name, ["id"] = rowId, ["values"] = values });
				}
			}
			catch (InvalidOperationException exception) {
				args.Cancel = true;
				error.Text = exception.Message;
			}
			finally {
				deferral.Complete();
			}
		};

		if (await Host.ShowDialogAsync(dialog) != ContentDialogResult.Primary || savedId is not { } saved) {
			return;
		}

		// A row of an attached table doesn't touch what the shown table's grid has selected, filtered or sorted.
		if (tableOverride is null) {
			if (rowId is null) {
				rowFilterText = "";
				sortColumn = null;
				sortDescending = false;
			}

			selectedIds.Clear();
			selectedIds.Add(saved);
			focusId = saved;
		}

		await ChangedAsync();
		Say(rowId is null ? $"Added row {saved} to {table.Name}." : $"Saved row {saved} of {table.Name}.");
	}
}
