using System.Text.Json.Nodes;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Database;

// What's attached to a row. The arrow in front of a row of the Table tab opens it: under the row come the
// tables attached to it, each as a small TableView of the rows that match this row (through a reference, or
// through two fields matched by hand: DatabasePanel.Keys.cs), and a + to attach another table. An
// attachment belongs to that one row only - the next row has its own. A row made from an attached table's
// own + line gets the matching value, so it belongs to this row and no other.
//
// Which rows are open is kept while the table stays the same (not between runs: the TableView keeps it); the
// attachments themselves live in the database file (db.attach.*, db.matches).
public sealed partial class DatabasePanel {
	private static long IdOf(TableRow row) => (long)row.Key;

	private static RowData DataOf(TableRow row) => (RowData)row.Tag!;

	// After the rows are drawn: the open ones get what's attached to them.
	private async Task FillDetailsAsync(TableInfo table, int version) {
		if (tableView is not { } view) {
			return;
		}

		foreach (var row in view.OpenRows.ToList()) {
			if (disposed || version != loadVersion) {
				return;
			}

			await ShowDetailAsync(table, row);
		}

		if (!disposed && version == loadVersion) {
			view.RestoreScroll();
		}
	}

	private async Task ShowDetailAsync(TableInfo table, TableRow row) {
		var version = loadVersion;
		var content = new StackPanel { Spacing = 8 };
		var sections = new List<TableView>();
		var data = DataOf(row);

		foreach (var attach in data.Attached) {
			var found = MatchResult.From(await CallAsync("db.matches", new JsonObject {
				["table"] = table.Name,
				["id"] = IdOf(row),
				["field"] = attach.Field,
				["other"] = attach.Other,
				["otherField"] = attach.OtherField
			}));

			// The rows were drawn again, or the row was closed, while this was being asked.
			if (disposed || version != loadVersion || !row.IsOpen) {
				return;
			}

			var (section, grid) = BuildSection(table, row, attach, found);
			content.Children.Add(section);

			if (grid is not null) {
				sections.Add(grid);
			}
		}

		if (data.Attached.Count == 0) {
			content.Children.Add(new TextBlock {
				Text = "No table is attached to this row yet.",
				FontFamily = Look.Font,
				FontSize = Look.Size,
				Foreground = Look.Theme.Muted
			});
		}

		content.Children.Add(BuildAttachLine(table, row));

		// The row is as wide as its widest attached table, also while one of them is being resized.
		double Widest() => sections.Count == 0 ? 0 : sections.Max(grid => grid.ContentWidth);

		foreach (var grid in sections) {
			grid.ContentWidthChanged += () => row.SetDetailWidth(Widest());
		}

		row.SetDetail(content, Widest());
	}

	// One attached table: a heading (its name, how it matches, how many rows, a ✕ to detach it), then its rows.
	private (UIElement Section, TableView? Grid) BuildSection(TableInfo table, TableRow row, AttachInfo attach, MatchResult found) {
		var theme = Look.Theme;
		var section = new StackPanel { Spacing = 2 };
		var other = info?.Table(found.Table);

		var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		heading.Children.Add(new TextBlock { Text = found.Table, FontFamily = Look.Font, FontSize = Look.Size, FontWeight = FontWeights.SemiBold, Foreground = theme.Accent, VerticalAlignment = VerticalAlignment.Center });
		heading.Children.Add(new TextBlock {
			Text = $"{table.Name}.{attach.Field} = {found.Table}.{attach.OtherField}  ·  {found.Total:N0} {(found.Total == 1 ? "row" : "rows")}{(attach.Kind == "key" ? "  ·  key" : "")}",
			FontFamily = Look.Font,
			FontSize = Look.Size,
			Foreground = theme.Muted,
			VerticalAlignment = VerticalAlignment.Center
		});

		var detach = new Button { Content = "✕", Padding = new Thickness(6, 0, 6, 0), MinHeight = 0, MinWidth = 0, FontSize = 11, Background = theme.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
		ToolTipService.SetToolTip(detach, $"Detach {found.Table} from this row (no row is deleted)");
		detach.Click += (_, _) => Do(() => DetachAsync(table, row, attach), "Detaching");
		heading.Children.Add(detach);
		section.Children.Add(heading);

		if (other is null) {
			section.Children.Add(new TextBlock { Text = $"{found.Table} isn't in this database any more.", Foreground = theme.Muted, FontSize = Look.Size });
			return (section, null);
		}

		// The same table view as the Table tab, only not scrolling by itself: it is as big as its rows.
		var grid = new TableView(Look, scrolls: false) {
			Widths = WidthsOf(other.Name),
			AddLine = found.CanAdd,
			AddTip = $"Add a row to {found.Table} that matches this row ({found.OtherField} = {RowData.Display(found.Value)})"
		};

		grid.Set(ColumnsFor(other, found.Rows, min: 56, idWidth: 46), found.Rows.Select(match => RowFor(other, match)).ToList(), keepState: false);
		grid.ContextRequested += hit => FieldMenu(other, FieldAt(other, hit.Column)).ShowAt(hit.Cell, hit.Position);
		grid.CellDoubleTapped += hit => Do(() => DoubleTapCellAsync(other, grid, hit, main: false), "Changing the value");
		grid.AddRequested += () => Do(() => AddMatchingRowAsync(other, found), "Adding the row");
		grid.WidthsChanged += Save;
		section.Children.Add(grid);
		return (section, grid);
	}

	// The + line: attach another table to this row.
	private UIElement BuildAttachLine(TableInfo table, TableRow row) {
		var theme = Look.Theme;

		var plus = new Border {
			Width = 18,
			Height = 18,
			CornerRadius = new CornerRadius(9),
			Background = theme.Surface,
			BorderBrush = theme.Accent,
			BorderThickness = new Thickness(1.5),
			Child = new TextBlock { Text = "+", FontWeight = FontWeights.Bold, FontSize = 12, Foreground = theme.Accent, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -2, 0, 0) }
		};

		var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Background = theme.Transparent, HorizontalAlignment = HorizontalAlignment.Left };
		line.Children.Add(plus);
		line.Children.Add(new TextBlock { Text = "Attach a table to this row", FontFamily = Look.Font, FontSize = Look.Size, Foreground = theme.Muted, VerticalAlignment = VerticalAlignment.Center });
		ToolTipService.SetToolTip(line, $"Attach another table to row {IdOf(row)}: it shows the rows that match this one, and only this row gets it");

		line.Tapped += (_, e) => {
			e.Handled = true;
			AttachMenu(table, row).ShowAt(line);
		};

		return line;
	}

	// The tables this one is matched with (by a reference or a key) that aren't attached to the row yet.
	private MenuFlyout AttachMenu(TableInfo table, TableRow row) {
		var menu = new MenuFlyout();
		var attached = DataOf(row).Attached;
		var open = table.Rules.Where(rule => !attached.Any(done => rule.Same(done.Field, done.Other, done.OtherField))).ToList();

		foreach (var rule in open) {
			var how = rule.IsKey ? "key" : "reference";
			menu.Items.Add(MenuItem($"{rule.Other}      {table.Name}.{rule.Field} = {rule.Other}.{rule.OtherField}   ({how})", () => Do(() => AttachAsync(table, row, rule), "Attaching")));
		}

		if (open.Count == 0) {
			menu.Items.Add(new MenuFlyoutItem { Text = table.Rules.Count == 0 ? "No table is matched with this one yet" : "Every matched table is attached already", IsEnabled = false });
		}

		menu.Items.Add(new MenuFlyoutSeparator());
		menu.Items.Add(MenuItem("Match with another table…", () => Do(() => MatchAndAttachAsync(table, row), "Matching")));
		return menu;
	}

	private async Task AttachAsync(TableInfo table, TableRow row, MatchRuleInfo rule) {
		await CallAsync("db.attach.add", new JsonObject { ["table"] = table.Name, ["id"] = IdOf(row), ["field"] = rule.Field, ["other"] = rule.Other, ["otherField"] = rule.OtherField });
		tableView?.MarkOpen(row.Key);
		Say($"Attached {rule.Other} to row {IdOf(row)} of {table.Name} ({rule.Field} = {rule.Other}.{rule.OtherField}).");
		await LoadRowsAsync();
	}

	// For a table that isn't matched with this one yet: pick the two fields, then it's attached to the row.
	private async Task MatchAndAttachAsync(TableInfo table, TableRow row) {
		if (await MatchDialogAsync(table.Name, null) is not { } link) {
			return;
		}

		await CallAsync("db.attach.add", new JsonObject { ["table"] = table.Name, ["id"] = IdOf(row), ["field"] = link.Field, ["other"] = link.Target, ["otherField"] = link.TargetField });
		tableView?.MarkOpen(row.Key);
		Say($"Matched {link.Table}.{link.Field} with {link.Target}.{link.TargetField} and attached {link.Target} to row {IdOf(row)}.");
		await ChangedAsync();
	}

	private async Task DetachAsync(TableInfo table, TableRow row, AttachInfo attach) {
		await CallAsync("db.attach.remove", new JsonObject { ["table"] = table.Name, ["id"] = IdOf(row), ["field"] = attach.Field, ["other"] = attach.Other, ["otherField"] = attach.OtherField });
		Say($"Detached {attach.Other} from row {IdOf(row)} of {table.Name}; its rows are still there.");
		await LoadRowsAsync();
	}

	// An attached table's + line: a new row of that table, made to match this row (so it's this row's alone).
	private async Task AddMatchingRowAsync(TableInfo other, MatchResult found) {
		if (addingRow) {
			return;
		}

		addingRow = true;

		try {
			var values = new JsonObject { [found.OtherField] = found.Value?.DeepClone() };

			try {
				var added = await CallAsync("db.row.add", new JsonObject { ["table"] = other.Name, ["values"] = values });
				Say($"Added row {(long?)added["id"]} to {other.Name}, matching this row ({found.OtherField} = {RowData.Display(found.Value)}).");
			}
			catch (InvalidOperationException exception) {
				// It needs more than the match: the form asks for the rest, with the match already in.
				var preset = new Dictionary<string, string> { [found.OtherField] = RowData.Display(found.Value) };
				await RowFormAsync(null, $"This table needs more than the match: {exception.Message}", other, preset);
				return;
			}

			await ChangedAsync();
		}
		finally {
			addingRow = false;
		}
	}
}
