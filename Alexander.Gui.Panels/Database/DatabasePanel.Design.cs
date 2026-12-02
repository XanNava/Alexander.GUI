using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Database;

// + Table and Columns…: one dialog for a table's shape - its name, and a line for each column
// (name, type, which table it points at, required, unique). A new table is made from the lines; for
// an existing one the dialog works out what changed (renamed, retyped, added, removed columns) and
// does just that. Drop table asks first, and says what still points at the table.
public sealed partial class DatabasePanel {
	private static readonly string[] ColumnTypes = ["text", "integer", "number", "boolean", "date"];
	private static readonly Regex NamePattern = new("^[A-Za-z_][A-Za-z0-9_]{0,63}$");

	private sealed class ColumnLine {
		public ColumnInfo? Before;
		public TextBox Name = null!;
		public ComboBox Type = null!;
		public ComboBox Points = null!;
		public CheckBox Required = null!;
		public CheckBox Unique = null!;
		public Grid Row = null!;
		public bool Removed;
	}

	// attachTo: a new table made from a bubble's + in the Visualizer. The dialog starts with a name and a
	// column pointing at that (parent) table, and the new table joins the fan hanging from it.
	private async Task DesignTableAsync(TableInfo? existing, string? attachTo = null) {
		if (info is null) {
			return;
		}

		if (existing is null && attachTo is not null) {
			attachTo = info.Table(attachTo)?.Name;
		}

		var theme = Host.Theme;
		var tables = info.Tables.Select(table => table.Name).ToList();
		var lines = new List<ColumnLine>();
		var list = new StackPanel { Spacing = 4 };
		var note = new TextBlock { Foreground = theme.Danger, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
		var removedNote = new TextBlock { Foreground = theme.Danger, TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed };

		var tableName = new TextBox { Text = existing?.Name ?? (attachTo is null ? "" : FreeTableName("NewTable")), PlaceholderText = "table name, e.g. Customers" };
		var display = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
		var displayChoices = new List<string> { "(automatic: the first text column)" };

		if (existing is not null) {
			displayChoices.AddRange(existing.Columns.Select(column => column.Name));
			display.ItemsSource = displayChoices;
			display.SelectedItem = existing.Display is { } shown && existing.Column(shown) is not null ? shown : displayChoices[0];
		}

		void AddLine(ColumnInfo? before, string? presetName = null, string? presetType = null, string? presetPoints = null) {
			var line = new ColumnLine { Before = before };
			line.Name = new TextBox { Text = before?.Name ?? presetName ?? "", PlaceholderText = "column name", Width = 130 };
			line.Type = new ComboBox { ItemsSource = ColumnTypes, SelectedItem = before?.Type ?? presetType ?? "text", Width = 100 };
			line.Points = new ComboBox { ItemsSource = new[] { "(none)" }.Concat(tables).ToList(), SelectedItem = before?.References ?? presetPoints ?? "(none)", Width = 130 };
			line.Required = new CheckBox { IsChecked = before?.Required ?? false, MinWidth = 0, Content = "" };
			line.Unique = new CheckBox { IsChecked = before?.Unique ?? false, MinWidth = 0, Content = "" };
			var remove = new Button { Content = "✕", Padding = new Thickness(8, 2, 8, 2), MinHeight = 0 };
			ToolTipService.SetToolTip(remove, "Remove this column (its values go too)");

			line.Row = new Grid { ColumnSpacing = 6 };

			foreach (var width in new[] { 130, 100, 130, 32, 32, 36 }) {
				line.Row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
			}

			var parts = new FrameworkElement[] { line.Name, line.Type, line.Points, line.Required, line.Unique, remove };

			for (var i = 0; i < parts.Length; i++) {
				Grid.SetColumn(parts[i], i);
				line.Row.Children.Add(parts[i]);
			}

			// A column that points at a table is a whole number: its type follows.
			line.Points.SelectionChanged += (_, _) => {
				if (line.Points.SelectedItem is string target && target != "(none)") {
					line.Type.SelectedItem = "integer";
				}
			};

			remove.Click += (_, _) => {
				if (line.Before is null) {
					lines.Remove(line);
					list.Children.Remove(line.Row);
				}
				else {
					line.Removed = true;
					line.Row.Opacity = 0.35;
					line.Row.IsHitTestVisible = false;
				}

				var gone = lines.Where(candidate => candidate.Removed).Select(candidate => candidate.Before!.Name).ToList();
				removedNote.Text = gone.Count == 0 ? "" : $"Pressing Apply removes {string.Join(", ", gone)} and every value in {(gone.Count == 1 ? "it" : "them")}.";
				removedNote.Visibility = gone.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
			};

			lines.Add(line);
			list.Children.Add(line.Row);
		}

		foreach (var column in existing?.Columns ?? []) {
			AddLine(column);
		}

		if (existing is null && attachTo is not null) {
			AddLine(null, "name", "text");
			AddLine(null, $"{attachTo.ToLowerInvariant()}_id", "integer", attachTo);
		}

		var add = new Button { Content = "+ Column" };
		add.Click += (_, _) => AddLine(null);

		var header = new Grid { ColumnSpacing = 6 };

		foreach (var width in new[] { 130, 100, 130, 32, 32, 36 }) {
			header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
		}

		var titles = new[] { "Name", "Type", "Points at", "Req", "Uniq", "" };

		for (var i = 0; i < titles.Length; i++) {
			var title = new TextBlock { Text = titles[i], FontSize = 11, Foreground = theme.Muted };
			Grid.SetColumn(title, i);
			header.Children.Add(title);
		}

		var content = new StackPanel { Spacing = 8, Width = 520 };
		if (existing is null && attachTo is not null) {
			content.Children.Add(new TextBlock { Text = $"The new table is linked to {attachTo} through the column below that points at it, and joins the fan under {attachTo}.", FontSize = 12, Foreground = theme.Muted, TextWrapping = TextWrapping.Wrap });
		}

		content.Children.Add(new TextBlock { Text = "Table name", FontSize = 12, Foreground = theme.Muted });
		content.Children.Add(tableName);

		if (existing is not null) {
			content.Children.Add(new TextBlock { Text = "Name its rows by (shown where a row is pointed at)", FontSize = 12, Foreground = theme.Muted });
			content.Children.Add(display);
		}

		content.Children.Add(new TextBlock { Text = "Columns (every table also has its own id)", FontSize = 12, Foreground = theme.Muted, Margin = new Thickness(0, 6, 0, 0) });
		content.Children.Add(header);
		content.Children.Add(list);
		content.Children.Add(add);
		content.Children.Add(removedNote);
		content.Children.Add(note);

		var dialog = new ContentDialog {
			Title = existing is not null ? $"Columns of {existing.Name}" : attachTo is not null ? $"New table linked to {attachTo}" : "New table",
			Content = new ScrollViewer { Content = content, MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto },
			PrimaryButtonText = existing is null ? "Create" : "Apply",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		var failure = "";

		if (existing is null && attachTo is not null) {
			dialog.Opened += (_, _) => {
				tableName.Focus(FocusState.Programmatic);
				tableName.SelectAll();
			};
		}

		dialog.PrimaryButtonClick += async (_, args) => {
			var deferral = args.GetDeferral();

			try {
				var problem = Check(tableName.Text.Trim(), lines, existing);

				if (problem is not null) {
					args.Cancel = true;
					note.Text = problem;
					return;
				}

				await ApplyDesignAsync(existing, tableName.Text.Trim(), lines, display);
			}
			catch (InvalidOperationException exception) {
				// Earlier steps may already have been applied: close, show what's there now.
				failure = exception.Message;
			}
			finally {
				deferral.Complete();
			}
		};

		var result = await Host.ShowDialogAsync(dialog);

		if (result == ContentDialogResult.Primary) {
			var name = tableName.Text.Trim();
			currentTable = name;
			state.Table = name;

			// From a bubble's +: the table hangs from that bubble (ChangedAsync below redraws the fan with it).
			if (existing is null && attachTo is not null && failure.Length == 0) {
				var fan = Fan();

				if (!fan.Any(node => node.Table.Equals(name, StringComparison.OrdinalIgnoreCase))) {
					fan.Add(new FanNode { Table = name, Parent = attachTo });
				}

				Save();
			}

			await ChangedAsync();

			if (failure.Length > 0) {
				Fail($"{failure} (Changes made before this are kept.)");
			}
			else {
				Say(existing is null ? $"Made table {name}." : $"Changed table {name}.");
			}
		}
	}

	// "NewTable", or "NewTable2", "NewTable3"... - the first one no table has.
	private string FreeTableName(string start) {
		var name = start;

		for (var n = 2; info!.Tables.Any(table => table.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); n++) {
			name = start + n;
		}

		return name;
	}

	// What's wrong with the dialog as filled in, before anything is sent (null when it's fine).
	private string? Check(string name, List<ColumnLine> lines, TableInfo? existing) {
		if (!NamePattern.IsMatch(name)) {
			return "The table's name: letters, digits and _ only, not starting with a digit.";
		}

		if (info!.Tables.Any(table => table != existing && table.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) {
			return $"There's already a table called {name}.";
		}

		var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var line in lines.Where(line => !line.Removed)) {
			var text = line.Name.Text.Trim();

			if (!NamePattern.IsMatch(text)) {
				return $"'{text}' isn't a column name: letters, digits and _ only, not starting with a digit.";
			}

			if (text.Equals("id", StringComparison.OrdinalIgnoreCase)) {
				return "'id' is every row's own id: pick another column name.";
			}

			if (!names.Add(text)) {
				return $"Two columns are called {text}.";
			}
		}

		return null;
	}

	private async Task ApplyDesignAsync(TableInfo? existing, string name, List<ColumnLine> lines, ComboBox display) {
		static JsonObject Describe(ColumnLine line) {
			var points = line.Points.SelectedItem as string;
			var column = new JsonObject {
				["name"] = line.Name.Text.Trim(),
				["type"] = line.Type.SelectedItem as string ?? "text",
				["required"] = line.Required.IsChecked == true,
				["unique"] = line.Unique.IsChecked == true
			};

			if (points is { Length: > 0 } && points != "(none)") {
				column["references"] = points;
			}

			return column;
		}

		if (existing is null) {
			var columns = new JsonArray(lines.Select(line => (JsonNode)Describe(line)).ToArray());
			await CallAsync("db.table.create", new JsonObject { ["name"] = name, ["columns"] = columns });
			return;
		}

		var table = existing.Name;

		if (!name.Equals(existing.Name, StringComparison.Ordinal)) {
			await CallAsync("db.table.rename", new JsonObject { ["name"] = existing.Name, ["to"] = name });
			table = name;
		}

		foreach (var line in lines.Where(line => line.Removed)) {
			await CallAsync("db.column.drop", new JsonObject { ["table"] = table, ["name"] = line.Before!.Name });
		}

		foreach (var line in lines.Where(line => !line.Removed && line.Before is not null)) {
			var before = line.Before!;
			var now = Describe(line);
			var change = new JsonObject { ["table"] = table, ["name"] = before.Name };
			var changed = false;

			if (!((string)now["name"]!).Equals(before.Name, StringComparison.Ordinal)) {
				change["to"] = (string)now["name"]!;
				changed = true;
			}

			if ((string)now["type"]! != before.Type && now["references"] is null) {
				change["type"] = (string)now["type"]!;
				changed = true;
			}

			if ((bool)now["required"]! != before.Required) {
				change["required"] = (bool)now["required"]!;
				changed = true;
			}

			if ((bool)now["unique"]! != before.Unique) {
				change["unique"] = (bool)now["unique"]!;
				changed = true;
			}

			if ((string?)now["references"] != before.References) {
				change["references"] = (string?)now["references"];
				changed = true;
			}

			if (changed) {
				await CallAsync("db.column.alter", change);
			}
		}

		foreach (var line in lines.Where(line => !line.Removed && line.Before is null)) {
			await CallAsync("db.column.add", new JsonObject { ["table"] = table, ["column"] = Describe(line) });
		}

		var wanted = display.SelectedItem is string chosen && display.SelectedIndex > 0 ? chosen : null;

		// The column the display named may have been renamed in this same dialog.
		if (wanted is not null) {
			var renamed = lines.FirstOrDefault(line => line.Before is not null && line.Before.Name == wanted && !line.Removed);
			wanted = renamed?.Name.Text.Trim() ?? wanted;
		}

		if (!string.Equals(wanted, existing.Display, StringComparison.Ordinal) && !(wanted is null && existing.Display is null)) {
			await CallAsync("db.table.display", new JsonObject { ["name"] = table, ["column"] = wanted });
		}
	}

	private async Task DropTableAsync() {
		var table = CurrentTable;

		if (table is null || info is null) {
			return;
		}

		var pointing = info.Relations.Where(relation => relation.To.Equals(table.Name, StringComparison.OrdinalIgnoreCase) && !relation.From.Equals(table.Name, StringComparison.OrdinalIgnoreCase)).ToList();
		var warning = pointing.Count == 0 ? "" : $"\n\n{string.Join(", ", pointing.Select(relation => $"{relation.From}.{relation.Column}"))} point at it.";

		if (!await ConfirmAsync($"Drop {table.Name}?", $"The table and its {table.Rows:N0} rows are deleted. This can't be undone (the file's .bak keeps the version before the last change).{warning}", "Drop")) {
			return;
		}

		try {
			await CallAsync("db.table.drop", new JsonObject { ["name"] = table.Name });
		}
		catch (InvalidOperationException exception) when (exception.Message.Contains("referenced by", StringComparison.OrdinalIgnoreCase)) {
			if (!await ConfirmAsync("Drop it anyway?", $"{exception.Message}\n\nDropping it anyway leaves those columns holding their numbers, but pointing at nothing.", "Drop anyway")) {
				return;
			}

			await CallAsync("db.table.drop", new JsonObject { ["name"] = table.Name, ["force"] = true });
		}

		currentTable = null;
		state.Table = null;
		selectedIds.Clear();
		await ChangedAsync();
		Say($"Dropped {table.Name}.");
	}
}
