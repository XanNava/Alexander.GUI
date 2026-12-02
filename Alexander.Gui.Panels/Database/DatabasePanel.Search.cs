using System.Text.Json.Nodes;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Database;

// The Search tab. Two ways of asking, picked by the mode box (Auto: SQL when it starts with SELECT,
// INSERT, UPDATE, DELETE, CREATE, DROP, SHOW or DESCRIBE):
//   * Text search - words across every table (or the one in the scope box), the best matches first:
//     whole words and word starts, "phrases", column:value, price:>50, ranges, wildcards, typos,
//     OR, -not. A row's score is how much of it matches, weighted by how rare the words are. A column
//     that points at another table is searched by the name of the row it points at, so "ann" finds
//     Ann's orders too. The chips under the box count the matches per table (click one to look only there).
//   * SQL - the result as a grid; a row of a plain SELECT opens in the Table tab on a double-click.
// Clicking a text hit opens that row in the Table tab.
public sealed partial class DatabasePanel {
	private const string AllTables = "All tables";

	private const string SearchHelpText =
		"""
		Text search (every table, best matches first)
		  ann                   whole words, or the start of one, in any column
		  "fountain pen"        a phrase                     status:open       only in that column (id and table work too)
		  price:>50   price:[10 TO 50]   joined:>=2025-06-01   (>, >=, <, <=, or a range)
		  des*   p?n   lmap~    wildcards, and a typo or two        name:*     the column has something in it
		  desk OR chair         either                       -cancelled   NOT cancelled    leave those out
		SQL
		  SELECT c.name, COUNT(o.id) AS orders FROM Customers c LEFT JOIN Orders o ON o.customer_id = c.id GROUP BY c.name ORDER BY orders DESC
		  INSERT INTO Suppliers (name, rating) VALUES ('Acme', 5)      UPDATE Suppliers SET rating = 4 WHERE id = 1
		  DELETE FROM Orders WHERE status = 'cancelled'      CREATE TABLE Notes (body text, author_id integer REFERENCES Customers)
		  SHOW TABLES      DESCRIBE Orders      (functions: COUNT SUM AVG MIN MAX UPPER LOWER LENGTH ROUND COALESCE SUBSTR YEAR MONTH ...)
		""";

	private TextBox searchBox = null!;
	private ComboBox searchMode = null!;
	private ComboBox searchScope = null!;
	private ComboBox searchRecent = null!;
	private Button searchRun = null!;
	private Button searchHelpToggle = null!;
	private TextBlock searchStatus = null!;
	private StackPanel searchFacets = null!;
	private Border searchResultsHost = null!;
	private TextBlock searchHelp = null!;
	private bool updatingSearch;

	private void AttachSearch() {
		searchBox = Part<TextBox>("SearchBox");
		searchMode = Part<ComboBox>("SearchMode");
		searchScope = Part<ComboBox>("SearchScope");
		searchRecent = Part<ComboBox>("SearchRecent");
		searchRun = Part<Button>("SearchRun");
		searchHelpToggle = Part<Button>("SearchHelpToggle");
		searchStatus = Part<TextBlock>("SearchStatus");
		searchFacets = Part<StackPanel>("SearchFacets");
		searchResultsHost = Part<Border>("SearchResultsHost");
		searchHelp = Part<TextBlock>("SearchHelp");

		searchMode.ItemsSource = new[] { "Auto", "Text search", "SQL" };
		searchMode.SelectedIndex = 0;
		searchHelp.Text = SearchHelpText;
		searchHelp.FontFamily = new FontFamily(Host.Theme.MonoFont);

		searchRun.Click += (_, _) => Do(RunSearchAsync, "Searching");
		searchHelpToggle.Click += (_, _) => searchHelp.Visibility = searchHelp.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

		searchBox.KeyDown += (_, e) => {
			if (e.Key == Windows.System.VirtualKey.Enter) {
				e.Handled = true;
				Do(RunSearchAsync, "Searching");
			}
		};

		searchRecent.SelectionChanged += (_, _) => {
			if (!updatingSearch && searchRecent.SelectedItem is string text) {
				searchBox.Text = text;
				updatingSearch = true;
				searchRecent.SelectedItem = null;
				updatingSearch = false;
			}
		};
	}

	private IEnumerable<Control> SearchControlsList() => [searchBox, searchMode, searchScope, searchRecent, searchRun, searchHelpToggle];

	private void StyleSearch() {
		searchStatus.Foreground = Host.Theme.Muted;
		searchHelp.Foreground = Host.Theme.Muted;
	}

	// The scope box has the tables; the recent box what was asked before.
	private void RefreshSearchControls() {
		if (info is null) {
			return;
		}

		var previous = searchScope.SelectedItem as string;
		updatingSearch = true;
		searchScope.ItemsSource = new[] { AllTables }.Concat(info.Tables.Select(table => table.Name)).ToList();
		searchScope.SelectedItem = previous is not null && info.Table(previous) is not null ? previous : AllTables;
		searchRecent.ItemsSource = state.Searches.ToList();
		updatingSearch = false;
	}

	private static bool LooksLikeSql(string text) {
		var first = new string(text.TrimStart().TakeWhile(char.IsLetter).ToArray()).ToLowerInvariant();
		return first is "select" or "insert" or "update" or "delete" or "create" or "drop" or "show" or "describe";
	}

	private async Task RunSearchAsync() {
		var text = searchBox.Text.Trim();

		if (text.Length == 0) {
			SetStatus("Type something to look for - or an SQL statement.");
			return;
		}

		state.Searches.RemoveAll(known => known.Equals(text, StringComparison.Ordinal));
		state.Searches.Insert(0, text);

		if (state.Searches.Count > 15) {
			state.Searches.RemoveRange(15, state.Searches.Count - 15);
		}

		Save();
		RefreshSearchControls();

		var sql = searchMode.SelectedIndex switch {
			1 => false,
			2 => true,
			_ => LooksLikeSql(text)
		};

		if (sql) {
			await RunSqlAsync(text);
		}
		else {
			await RunTextSearchAsync(text);
		}
	}

	// --- text search --------------------------------------------------------------------------------

	private async Task RunTextSearchAsync(string text) {
		var payload = new JsonObject { ["q"] = text, ["limit"] = 200 };

		if (searchScope.SelectedItem is string scope && scope != AllTables) {
			payload["tables"] = new JsonArray(JsonValue.Create(scope));
		}

		var result = await CallAsync("db.search", payload);
		var theme = Host.Theme;
		var total = (int?)result["total"] ?? 0;
		var hits = (result["hits"] as JsonArray ?? []).OfType<JsonObject>().ToList();
		var warnings = (result["warnings"] as JsonArray ?? []).Select(node => (string?)node).OfType<string>().ToList();

		searchStatus.Text = (total == 0 ? "Nothing matches." : total > hits.Count ? $"{total:N0} rows match; the best {hits.Count} are shown." : $"{total:N0} rows match.")
			+ $"  ({(long?)result["ms"]} ms)" + (warnings.Count > 0 ? "  " + string.Join("  ", warnings) : "");

		searchStatus.Foreground = warnings.Count > 0 ? theme.Danger : theme.Muted;

		searchFacets.Children.Clear();

		foreach (var facet in (result["facets"] as JsonArray ?? []).OfType<JsonObject>().Where(facet => ((int?)facet["count"] ?? 0) > 0)) {
			var table = (string?)facet["table"] ?? "";
			var chip = Chip($"{table}  {(int?)facet["count"]}", accent: false);
			ToolTipService.SetToolTip(chip, $"Look only in {table}");

			chip.Tapped += (_, _) => {
				searchScope.SelectedItem = table;
				Do(RunSearchAsync, "Searching");
			};

			searchFacets.Children.Add(chip);
		}

		if (searchScope.SelectedItem is string narrowed && narrowed != AllTables) {
			var all = Chip("all tables", accent: true);
			all.Tapped += (_, _) => {
				searchScope.SelectedItem = AllTables;
				Do(RunSearchAsync, "Searching");
			};

			searchFacets.Children.Add(all);
		}

		var list = new StackPanel { Spacing = 4 };

		foreach (var hit in hits) {
			list.Children.Add(HitCard(hit));
		}

		searchResultsHost.Child = hits.Count == 0
			? Note("Nothing found. Words match whole words or word starts; try fewer words, a wildcard (des*) or a typo-tolerant ~ (lmap~).")
			: new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

		Say($"Searched for “{text}”: {total:N0} rows match ({(long?)result["ms"]} ms).");
	}

	private Border Chip(string text, bool accent) {
		var theme = Host.Theme;

		return new Border {
			Padding = new Thickness(10, 3, 10, 3),
			CornerRadius = new CornerRadius(10),
			BorderThickness = new Thickness(1),
			BorderBrush = accent ? theme.Accent : theme.Border,
			Background = theme.Surface,
			Child = new TextBlock { Text = text, FontSize = 12, Foreground = accent ? theme.Accent : theme.Text }
		};
	}

	// One hit: its table and name, the score, and the row's values with the columns that matched picked out.
	private Border HitCard(JsonObject hit) {
		var theme = Host.Theme;
		var table = (string?)hit["table"] ?? "";
		var id = (long?)hit["id"] ?? 0;
		var matched = (hit["matched"] as JsonArray ?? []).Select(node => (string?)node).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
		var row = RowData.From(new JsonObject { ["id"] = id, ["values"] = hit["values"]?.DeepClone() }, hit["labels"] as JsonObject);
		var columns = info?.Table(table)?.Columns ?? [];

		var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		title.Children.Add(new Border {
			Padding = new Thickness(7, 1, 7, 1),
			CornerRadius = new CornerRadius(8),
			Background = theme.Background,
			BorderBrush = theme.Border,
			BorderThickness = new Thickness(1),
			Child = new TextBlock { Text = table, FontSize = 11, Foreground = theme.Muted }
		});
		title.Children.Add(new TextBlock { Text = (string?)hit["label"] ?? $"#{id}", FontWeight = FontWeights.SemiBold });
		title.Children.Add(new TextBlock { Text = $"#{id}", Foreground = theme.Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

		var score = new TextBlock {
			Text = $"score {(double?)hit["score"]:0.##}",
			FontSize = 11,
			Foreground = theme.Muted,
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center
		};

		var header = new Grid();
		header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(score, 1);
		header.Children.Add(title);
		header.Children.Add(score);

		var values = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
		var shown = 0;

		foreach (var column in columns) {
			var text = CellText(row, column);

			if (text.Length == 0 || (shown >= 8 && !matched.Contains(column.Name))) {
				continue;
			}

			var hitColumn = matched.Contains(column.Name);
			values.Inlines.Add(new Run { Text = column.Name + ": ", Foreground = theme.Muted });
			values.Inlines.Add(new Run { Text = text.Length > 60 ? text[..60] + "…" : text, FontWeight = hitColumn ? FontWeights.SemiBold : FontWeights.Normal, Foreground = hitColumn ? theme.Accent : theme.Text });
			values.Inlines.Add(new Run { Text = "     " });
			shown++;
		}

		var body = new StackPanel { Spacing = 2 };
		body.Children.Add(header);
		body.Children.Add(values);

		var card = new Border {
			Padding = new Thickness(10, 6, 10, 6),
			BorderThickness = new Thickness(1),
			BorderBrush = theme.Border,
			Background = theme.Surface,
			CornerRadius = new CornerRadius(4),
			Child = body
		};

		ToolTipService.SetToolTip(card, $"Open row {id} of {table}");
		card.Tapped += (_, _) => Do(() => OpenRowAsync(table, id), "Opening the row");
		return card;
	}

	// --- SQL --------------------------------------------------------------------------------------------

	private async Task RunSqlAsync(string sql) {
		Host.Output.WriteLine($"SQL> {sql}", timestamp: true);
		var result = await CallAsync("db.query", new JsonObject { ["sql"] = sql, ["limit"] = 2000 });
		var theme = Host.Theme;
		var message = (string?)result["message"] ?? "";
		var ms = (long?)result["ms"] ?? 0;
		var truncated = (bool?)result["truncated"] ?? false;
		searchFacets.Children.Clear();
		searchStatus.Foreground = theme.Muted;
		searchStatus.Text = $"{message}  ({ms} ms){(truncated ? "  Add LIMIT or a WHERE to see the rest." : "")}";

		if ((string?)result["kind"] == "change") {
			searchResultsHost.Child = Note(message);

			if ((bool?)result["changed"] == true) {
				await ChangedAsync();
			}

			Say(message);
			return;
		}

		var names = (result["columns"] as JsonArray ?? []).Select(node => (string?)node ?? "").ToList();
		var rows = (result["rows"] as JsonArray ?? []).OfType<JsonArray>().ToList();
		var sources = (result["sources"] as JsonArray)?.OfType<JsonObject>().ToList();

		if (names.Count == 0 || rows.Count == 0) {
			searchResultsHost.Child = Note("No rows.");
			Say(message);
			return;
		}

		// The results in a TableView, like every table of the panel: its grey lines resize the columns (the widths
		// are this result's own, not kept), a click picks a row, a double-click opens it in the Table tab.
		var columns = new List<TableColumn>();

		for (var c = 0; c < names.Count; c++) {
			var index = c;
			var texts = rows.Select(row => RowData.Display(row[index])).ToList();
			var numeric = rows.All(row => row[index] is null || (row[index] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.Number));
			columns.Add(new TableColumn { Key = c.ToString(), Header = names[c], Width = TableView.WidthFor(names[c], texts), Right = numeric });
		}

		var results = new List<TableRow>();

		for (var r = 0; r < rows.Count; r++) {
			var row = rows[r];
			var cells = new List<TableCell>();

			for (var c = 0; c < names.Count; c++) {
				cells.Add(new TableCell(RowData.Display(row[c]), Muted: row[c] is null));
			}

			results.Add(new TableRow(r, cells));
		}

		var view = new TableView(Look) { Mode = TableSelect.Single, Widths = [] };

		if (sources is not null) {
			view.CellDoubleTapped += hit => {
				var at = (int)hit.Row!.Key;

				if (at < sources.Count) {
					var table = (string?)sources[at]["table"] ?? "";
					var id = (long?)sources[at]["id"] ?? 0;
					Do(() => OpenRowAsync(table, id), "Opening the row");
				}
			};
		}

		view.Set(columns, results, keepState: false);
		searchResultsHost.Child = view;
		Say(message);
		SetStatus($"{message}{(sources is not null ? " Double-click a row to open it in the Table tab." : "")}");
	}
}
