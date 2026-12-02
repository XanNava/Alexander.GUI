using System.Text.Json.Nodes;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Database;

// The References tab: how the tables are connected.
//   * The list is every reference - a column of one table that holds the ids of another table's rows
//     ("Orders.customer_id → Customers") - with how many rows use it. Add reference… makes a column
//     (a new one, or an integer column that's there) point at a table; Remove reference makes it a
//     plain number column again. A reference is checked: a row can't point at one that isn't there,
//     and a row that's pointed at can't be deleted without saying what happens to the pointers.
//   * Below, the connections: of the row selected in the Table tab - what it points at and which
//     rows point at it (click one to open it) - or, with no row selected, of the table.
public sealed partial class DatabasePanel {
	private Button addReference = null!;
	private Button removeReference = null!;
	private Button showInFan = null!;
	private TextBlock referencesNote = null!;
	private ListView relationList = null!;
	private TextBlock rowLinksTitle = null!;
	private StackPanel rowLinks = null!;
	private int linksVersion;

	private void AttachReferences() {
		addReference = Part<Button>("AddReference");
		removeReference = Part<Button>("RemoveReference");
		showInFan = Part<Button>("ShowInFan");
		referencesNote = Part<TextBlock>("ReferencesNote");
		relationList = Part<ListView>("RelationList");
		rowLinksTitle = Part<TextBlock>("RowLinksTitle");
		rowLinks = Part<StackPanel>("RowLinks");

		relationList.ItemContainerStyle = DatabaseGrid.RowStyle;
		addReference.Click += (_, _) => Do(AddReferenceAsync, "Adding the reference");
		removeReference.Click += (_, _) => Do(RemoveReferenceAsync, "Removing the reference");
		showInFan.Click += (_, _) => ShowRelationInFan();

		relationList.SelectionChanged += (_, _) => {
			var picked = relationList.SelectedItem is ListViewItem { Tag: RelationInfo };
			removeReference.IsEnabled = picked;
			showInFan.IsEnabled = picked;
		};

		relationList.DoubleTapped += (_, _) => {
			if (relationList.SelectedItem is ListViewItem { Tag: RelationInfo relation }) {
				Do(() => OpenRowAsync(relation.From, null), "Opening the table");
			}
		};
	}

	private IEnumerable<Control> ReferencesControlsList() => [addReference, removeReference, showInFan];

	private void StyleReferences() {
		referencesNote.Foreground = Host.Theme.Muted;
		rowLinksTitle.Foreground = Host.Theme.Text;
	}

	private async Task RenderReferencesAsync() {
		if (info is null) {
			return;
		}

		var theme = Host.Theme;
		var keep = (relationList.SelectedItem as ListViewItem)?.Tag as RelationInfo;
		relationList.Items.Clear();

		foreach (var relation in info.Relations) {
			var line = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 4, 10, 4) };
			line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

			var names = new TextBlock { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
			names.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = $"{relation.From}.{relation.Column}", FontWeight = FontWeights.SemiBold });
			names.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "  →  " });
			names.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = relation.To, FontWeight = FontWeights.SemiBold });

			var counts = new TextBlock {
				Text = relation.Dangling > 0 ? $"{relation.Links:N0} rows linked, {relation.Dangling:N0} point at nothing" : $"{relation.Links:N0} rows linked",
				FontSize = 12,
				Foreground = relation.Dangling > 0 ? theme.Danger : theme.Muted,
				VerticalAlignment = VerticalAlignment.Center
			};

			Grid.SetColumn(counts, 1);
			line.Children.Add(names);
			line.Children.Add(counts);
			var item = DatabaseGrid.Item(line, relation);
			relationList.Items.Add(item);

			if (keep is not null && keep.From == relation.From && keep.Column == relation.Column) {
				relationList.SelectedItem = item;
			}
		}

		if (info.Relations.Count == 0) {
			var none = DatabaseGrid.Item(new TextBlock { Text = "No table points at another yet. Add reference… makes one column point at the rows of a table.", Margin = new Thickness(10, 6, 10, 6), Foreground = theme.Muted, TextWrapping = TextWrapping.Wrap });
			none.IsHitTestVisible = false;
			relationList.Items.Add(none);
		}

		var linked = info.Relations.SelectMany(relation => new[] { relation.From, relation.To }).Distinct(StringComparer.OrdinalIgnoreCase).Count();
		var alone = info.Tables.Where(table => !info.Relations.Any(relation => relation.From.Equals(table.Name, StringComparison.OrdinalIgnoreCase) || relation.To.Equals(table.Name, StringComparison.OrdinalIgnoreCase))).Select(table => table.Name).ToList();
		referencesNote.Text = $"{info.Relations.Count} reference(s) connect {linked} of {info.Tables.Count} tables." + (alone.Count > 0 && info.Relations.Count > 0 ? $" Not connected: {string.Join(", ", alone)}." : "");
		removeReference.IsEnabled = relationList.SelectedItem is ListViewItem { Tag: RelationInfo };
		showInFan.IsEnabled = removeReference.IsEnabled;
		addReference.IsEnabled = info.Tables.Count > 0;

		await RenderRowLinksAsync();
	}

	// What the selected row is connected to - or, with none selected, what the table is.
	private async Task RenderRowLinksAsync() {
		var table = CurrentTable;
		var version = ++linksVersion;
		var theme = Host.Theme;
		rowLinks.Children.Clear();

		if (table is null || info is null) {
			rowLinksTitle.Text = "";
			return;
		}

		if (selectedIds.Count == 0) {
			rowLinksTitle.Text = $"Connections of the table {table.Name}  (select a row in the Table tab to see a row's)";

			var outgoing = table.Columns.Where(column => column.References is not null).ToList();
			var incoming = info.Relations.Where(relation => relation.To.Equals(table.Name, StringComparison.OrdinalIgnoreCase)).ToList();

			rowLinks.Children.Add(Section("Points at"));
			rowLinks.Children.Add(outgoing.Count == 0 ? Muted("Nothing: none of its columns is a reference.") : Links(outgoing.Select(column => ($"{column.Name}  →  {column.References}", (Action)(() => Do(() => OpenRowAsync(column.References!, null), "Opening the table")))).ToList()));
			rowLinks.Children.Add(Section("Pointed at by"));
			rowLinks.Children.Add(incoming.Count == 0 ? Muted("Nothing: no other table points at it.") : Links(incoming.Select(relation => ($"{relation.From}.{relation.Column}  →  {table.Name}   ({relation.Links:N0} rows)", (Action)(() => Do(() => OpenRowAsync(relation.From, null), "Opening the table")))).ToList()));
			return;
		}

		var id = selectedIds[0];
		var result = await CallAsync("db.links", new JsonObject { ["table"] = table.Name, ["id"] = id });

		if (version != linksVersion) {
			return;
		}

		var outs = (result["out"] as JsonArray ?? []).OfType<JsonObject>().ToList();
		var ins = (result["in"] as JsonArray ?? []).OfType<JsonObject>().ToList();
		rowLinksTitle.Text = $"Connections of {table.Name} row {id}{(selectedIds.Count > 1 ? $"  (first of {selectedIds.Count} selected)" : "")}";
		rowLinks.Children.Clear();

		rowLinks.Children.Add(Section("Points at"));

		rowLinks.Children.Add(outs.Count == 0
			? Muted("Nothing: it has no reference filled in.")
			: Links(outs.Select(link => {
				var target = (string?)link["table"] ?? "";
				var targetId = (long?)link["id"] ?? 0;
				var missing = (bool?)link["missing"] ?? false;
				return ($"{(string?)link["column"]}  →  {target} #{targetId}  “{(string?)link["label"]}”{(missing ? "   (no such row)" : "")}", (Action)(() => Do(() => OpenRowAsync(target, targetId), "Opening the row")));
			}).ToList()));

		rowLinks.Children.Add(Section("Pointed at by"));

		if (ins.Count == 0) {
			rowLinks.Children.Add(Muted("Nothing: no row of another table points at it."));
		}

		foreach (var link in ins) {
			var from = (string?)link["table"] ?? "";
			var count = (int?)link["count"] ?? 0;
			var rows = (link["rows"] as JsonArray ?? []).OfType<JsonObject>().ToList();
			var entries = rows.Select(row => {
				var rowId = (long?)row["id"] ?? 0;
				return ($"{from} #{rowId}  “{(string?)row["label"]}”", (Action)(() => Do(() => OpenRowAsync(from, rowId), "Opening the row")));
			}).ToList();

			rowLinks.Children.Add(new TextBlock { Text = $"{from}.{(string?)link["column"]}  —  {count:N0} row(s){(count > rows.Count ? $", the first {rows.Count} here" : "")}", FontSize = 12, Foreground = theme.Muted, Margin = new Thickness(0, 4, 0, 0) });
			rowLinks.Children.Add(Links(entries));
		}
	}

	private TextBlock Section(string text) {
		return new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) };
	}

	private TextBlock Muted(string text) {
		return new TextBlock { Text = text, FontSize = 12, Foreground = Host.Theme.Muted, TextWrapping = TextWrapping.Wrap };
	}

	// A wrapped run of clickable chips.
	private FrameworkElement Links(List<(string Text, Action Open)> entries) {
		var panel = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };

		foreach (var (text, open) in entries) {
			var chip = Chip(text, accent: false);
			ToolTipService.SetToolTip(chip, "Open it");
			chip.Tapped += (_, _) => open();
			panel.Children.Add(chip);
		}

		return panel;
	}

	// --- changing the references -----------------------------------------------------------------------------

	private async Task AddReferenceAsync() {
		if (info is null || info.Tables.Count == 0) {
			return;
		}

		const string NewColumn = "(a new column)";
		var theme = Host.Theme;
		var names = info.Tables.Select(table => table.Name).ToList();
		var from = new ComboBox { ItemsSource = names, SelectedItem = currentTable ?? names[0], HorizontalAlignment = HorizontalAlignment.Stretch };
		var column = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
		var newName = new TextBox { PlaceholderText = "name of the new column, e.g. customer_id" };
		var to = new ComboBox { ItemsSource = names, HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "the table it points at" };
		var error = new TextBlock { Foreground = theme.Danger, TextWrapping = TextWrapping.Wrap, FontSize = 12 };

		void Columns() {
			var table = info.Table(from.SelectedItem as string);
			var choices = new List<string> { NewColumn };
			choices.AddRange((table?.Columns ?? []).Where(candidate => candidate.Type == "integer" && candidate.References is null).Select(candidate => candidate.Name));
			column.ItemsSource = choices;
			column.SelectedItem = NewColumn;
		}

		from.SelectionChanged += (_, _) => Columns();
		column.SelectionChanged += (_, _) => newName.IsEnabled = column.SelectedItem as string == NewColumn;
		Columns();

		var content = new StackPanel { Spacing = 6, Width = 420 };
		content.Children.Add(new TextBlock { Text = "The table that holds the pointers", FontSize = 12, Foreground = theme.Muted });
		content.Children.Add(from);
		content.Children.Add(new TextBlock { Text = "The column that points (an existing whole-number column, or a new one)", FontSize = 12, Foreground = theme.Muted });
		content.Children.Add(column);
		content.Children.Add(newName);
		content.Children.Add(new TextBlock { Text = "The table it points at (its rows' ids go in the column)", FontSize = 12, Foreground = theme.Muted });
		content.Children.Add(to);
		content.Children.Add(error);

		var dialog = new ContentDialog { Title = "Add reference", Content = content, PrimaryButtonText = "Add", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };

		dialog.PrimaryButtonClick += async (_, args) => {
			var deferral = args.GetDeferral();

			try {
				var table = from.SelectedItem as string;
				var target = to.SelectedItem as string;

				if (table is null || target is null) {
					args.Cancel = true;
					error.Text = "Pick both tables.";
					return;
				}

				if (column.SelectedItem as string == NewColumn) {
					var name = newName.Text.Trim();

					if (name.Length == 0) {
						args.Cancel = true;
						error.Text = "Give the new column a name.";
						return;
					}

					await CallAsync("db.column.add", new JsonObject { ["table"] = table, ["column"] = new JsonObject { ["name"] = name, ["type"] = "integer", ["references"] = target } });
				}
				else {
					await CallAsync("db.column.alter", new JsonObject { ["table"] = table, ["name"] = column.SelectedItem as string, ["references"] = target });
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

		if (await Host.ShowDialogAsync(dialog) == ContentDialogResult.Primary) {
			await ChangedAsync();
			Say("Added the reference.");
		}
	}

	private async Task RemoveReferenceAsync() {
		if (relationList.SelectedItem is not ListViewItem { Tag: RelationInfo relation }) {
			return;
		}

		if (!await ConfirmAsync("Remove reference", $"{relation.From}.{relation.Column} stops pointing at {relation.To}. The column and its numbers stay; they're just numbers again.", "Remove")) {
			return;
		}

		await CallAsync("db.column.alter", new JsonObject { ["table"] = relation.From, ["name"] = relation.Column, ["references"] = null });
		await ChangedAsync();
		Say($"{relation.From}.{relation.Column} no longer points at {relation.To}.");
	}

	private void ShowRelationInFan() {
		if (relationList.SelectedItem is ListViewItem { Tag: RelationInfo relation }) {
			RevealRelationInFan(relation.From, relation.To);
		}
	}
}
