using System.Text.Json.Nodes;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Alexander.Gui.Panels.Database;

// The Table tab: the rows of the table in the Table box, a page at a time, in a TableView (Shared\TableView.cs:
// the console panel's look - mono text, no lines, cells shaded in turn, thin rows - and the grey lines in the
// header that widen, narrow and close a column).
//   * The Active / Selected toggle at the left of the filter says which table the view shows when a bubble is clicked
//     on the Visualizer: Selected - that table (the Table box follows, and so do the other tabs); Active - the one in
//     the Table box stays and the bubble is only marked (DatabaseState.FollowSelected; the click is in
//     DatabasePanel.Visualizer.cs).
//   * Click a row to select it; Ctrl or Shift for several (the + Row, Edit row and Delete row
//     buttons act on the selection). Click a column's name to sort by it.
//   * Double-click any cell to change it in place, empty or not (Enter keeps it, Esc leaves it); a
//     true / false cell flips; a reference or the id opens the whole row to edit.
//   * The arrow in front of a row opens what's attached to it (DatabasePanel.Attach.cs); right-click a
//     field - its header or a cell - to match it with another table (DatabasePanel.Keys.cs).
//   * The filter box keeps the rows with that text in any column, or in the name of a row it
//     points at (so "ann" finds the orders of Ann).
//   * The blank line under the last row, with a + in front, adds an empty row at once (a table that
//     won't take an empty row gets the New row form instead, with the reason).
//   * How wide the columns were dragged to is kept per table (DatabaseState.ColumnWidths).
public sealed partial class DatabasePanel {
	private TextBox rowFilter = null!;
	private Button pagePrev = null!;
	private Button pageNext = null!;
	private TextBlock pageInfo = null!;
	private Border tableGridHost = null!;
	private ToggleButton viewActive = null!;
	private ToggleButton viewSelected = null!;

	private int rowOffset;
	private int totalRows;
	private string? sortColumn;
	private bool sortDescending;
	private string rowFilterText = "";
	private long? focusId;
	private int loadVersion;
	private int filterVersion;
	private bool settingFilter;
	private bool disposed;
	private bool themeApplied;
	private bool addingRow;
	private readonly List<long> selectedIds = [];

	private TableLook? look;
	private TableView? tableView;
	private string? expandedTable;

	// The look every table of the panel shares (made again when the theme changes).
	private TableLook Look => look ??= new TableLook(Host.Theme);

	private int PageSize => int.TryParse(Setting("pageSize"), out var size) && size > 0 ? size : 100;

	public override void Dispose() {
		disposed = true;
		base.Dispose();
	}

	private void AttachTable() {
		rowFilter = Part<TextBox>("RowFilter");
		pagePrev = Part<Button>("PagePrev");
		pageNext = Part<Button>("PageNext");
		pageInfo = Part<TextBlock>("PageInfo");
		tableGridHost = Part<Border>("TableGridHost");
		viewActive = Part<ToggleButton>("ViewActive");
		viewSelected = Part<ToggleButton>("ViewSelected");

		// A click on either sets the mode (clicking the one that's on must not switch it off).
		viewActive.Click += (_, _) => SetFollow(false);
		viewSelected.Click += (_, _) => SetFollow(true);
		ShowFollow();

		rowFilter.TextChanged += async (_, _) => {
			if (settingFilter) {
				return;
			}

			var version = ++filterVersion;
			await Task.Delay(350);

			if (disposed || version != filterVersion || rowFilter.Text == rowFilterText) {
				return;
			}

			rowFilterText = rowFilter.Text;
			rowOffset = 0;
			Do(LoadRowsAsync, "Filtering the rows");
		};

		pagePrev.Click += (_, _) => {
			rowOffset = Math.Max(0, rowOffset - PageSize);
			Do(LoadRowsAsync, "Showing the rows");
		};

		pageNext.Click += (_, _) => {
			rowOffset += PageSize;
			Do(LoadRowsAsync, "Showing the rows");
		};
	}

	private IEnumerable<Control> TableControls() => [viewActive, viewSelected, rowFilter, pagePrev, pageNext];

	// Which of the two the view is on shows as the one that's pressed in.
	private void ShowFollow() {
		viewActive.IsChecked = !state.FollowSelected;
		viewSelected.IsChecked = state.FollowSelected;
	}

	// The toggle was clicked. Going to Selected takes up the bubble that was only marked while it was on Active.
	private void SetFollow(bool selected) {
		state.FollowSelected = selected;
		Save();
		ShowFollow();

		if (selected && graphPick is { } marked) {
			PickBubble(marked);
		}
		else {
			Highlight();
		}
	}

	private void StyleTable() {
		var theme = Host.Theme;
		tableGridHost.BorderBrush = theme.Border;
		tableGridHost.Background = theme.Background;
		pageInfo.Foreground = theme.Muted;

		// The tables are drawn in the new colours: new views with a new look.
		look = null;
		tableView = null;

		if (themeApplied && info?.Exists == true) {
			Do(() => ShowTabContentAsync(), "Redrawing");
		}

		themeApplied = true;
	}

	// How wide the columns of a table were dragged to (shared by every view of that table, kept between runs).
	private Dictionary<string, double> WidthsOf(string table) {
		if (!state.ColumnWidths.TryGetValue(table, out var widths)) {
			widths = [];
			state.ColumnWidths[table] = widths;
		}

		return widths;
	}

	// --- reading the rows -------------------------------------------------------------------------

	private async Task LoadRowsAsync() {
		var table = CurrentTable;

		if (table is null) {
			tableView?.Set([], [], keepState: false);
			tableGridHost.Child = Note("This database has no tables yet. Add one with + Table.");
			pageInfo.Text = "";
			pagePrev.IsEnabled = pageNext.IsEnabled = false;
			SetStatus("No tables.");
			return;
		}

		var version = ++loadVersion;
		var payload = new JsonObject { ["table"] = table.Name, ["limit"] = PageSize, ["offset"] = rowOffset };

		if (focusId is { } focus) {
			payload["focus"] = focus;
		}

		if (sortColumn is not null) {
			payload["sort"] = sortColumn;
			payload["desc"] = sortDescending;
		}

		if (rowFilterText.Length > 0) {
			payload["filter"] = rowFilterText;
		}

		var result = await CallAsync("db.rows", payload);

		if (version != loadVersion || disposed) {
			return;
		}

		totalRows = (int?)result["total"] ?? 0;
		rowOffset = (int?)result["offset"] ?? 0;
		var labels = result["labels"] as JsonObject;
		var attached = result["attached"] as JsonObject;
		var rows = (result["rows"] as JsonArray ?? []).OfType<JsonObject>().Select(row => RowData.From(row, labels)).ToList();

		foreach (var row in rows) {
			row.Attached = RowData.AttachedFrom(attached, row.Id);
		}

		// Rows were deleted from the last page: step back to a page that has some.
		if (rows.Count == 0 && totalRows > 0 && rowOffset > 0) {
			rowOffset = Math.Max(0, (totalRows - 1) / PageSize * PageSize);
			await LoadRowsAsync();
			return;
		}

		if (rowFilter.Text != rowFilterText) {
			settingFilter = true;
			rowFilter.Text = rowFilterText;
			settingFilter = false;
		}

		RenderRows(table, rows);
		focusId = null;

		var first = rows.Count == 0 ? 0 : rowOffset + 1;
		pageInfo.Text = totalRows == 0 ? "no rows" : $"{first:N0}–{rowOffset + rows.Count:N0} of {totalRows:N0}";
		pagePrev.IsEnabled = rowOffset > 0;
		pageNext.IsEnabled = rowOffset + rows.Count < totalRows;
		SetStatus(rowFilterText.Length > 0 ? $"{table.Name}: {totalRows:N0} of {table.Rows:N0} rows match “{rowFilterText}”." : $"{table.Name}: {totalRows:N0} rows.");

		// The rows that are open get what's attached to them.
		await FillDetailsAsync(table, version);
	}

	private TextBlock Note(string text) {
		return new TextBlock { Text = text, Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap, Foreground = Host.Theme.Muted };
	}

	// --- drawing them ------------------------------------------------------------------------------------

	private string CellText(RowData row, ColumnInfo column) {
		var text = row.Text(column.Name);

		if (text.Length == 0) {
			return "";
		}

		return column.References is not null ? $"{row.LabelOf(column.Name) ?? "?"}  #{text}" : text;
	}

	// The field a view's column shows: the id first, then the table's columns.
	private static string FieldAt(TableInfo table, int index) => index == 0 ? "id" : table.Columns[index - 1].Name;

	private static string ColumnTip(ColumnInfo column) {
		return $"{column.Type}{(column.Required ? " · required" : "")}{(column.Unique ? " · unique" : "")}{(column.References is null ? "" : $" · points at {column.References}")}";
	}

	// The columns of a table's view: its id, then its columns - each as wide as its header and first values,
	// and tagged "key" when it has one (DatabasePanel.Keys.cs).
	private List<TableColumn> ColumnsFor(TableInfo table, IReadOnlyCollection<RowData> rows, double min, double idWidth) {
		var idTip = KeyTip(table, "id");

		var columns = new List<TableColumn> {
			new() { Key = "id", Header = "id", Width = idWidth, Right = true, Muted = true, Tip = "The row's own id: given when it's added, never changes", Badge = idTip is null ? null : "key", BadgeTip = idTip }
		};

		foreach (var column in table.Columns) {
			var keyTip = KeyTip(table, column.Name);

			columns.Add(new TableColumn {
				Key = column.Name,
				Header = column.Name,
				Width = TableView.WidthFor(column.Name, rows.Select(row => CellText(row, column)), min),
				Right = column.IsNumber,
				Tip = ColumnTip(column),
				Badge = keyTip is null ? null : "key",
				BadgeTip = keyTip
			});
		}

		return columns;
	}

	// A row of a table as a view row: keyed by its id, with its RowData kept on it.
	private TableRow RowFor(TableInfo table, RowData row) {
		var cells = new List<TableCell> { new(row.Id.ToString()) };

		foreach (var column in table.Columns) {
			cells.Add(new TableCell(CellText(row, column)));
		}

		return new TableRow(row.Id, cells) {
			Tag = row,
			OpenTip = row.Attached.Count == 0 ? "Open this row: attach a table to it" : $"Open this row: {string.Join(", ", row.Attached.Select(attach => attach.Other))} attached"
		};
	}

	// The view of the Table tab, made once (its scrolling and open rows live in it) and wired to the panel.
	private TableView MainView() {
		if (tableView is { } existing) {
			return existing;
		}

		var view = new TableView(Look) {
			Mode = TableSelect.Multiple,
			Expandable = true,
			AddLine = true,
			AddTip = "Add a row (an empty one: double-click its cells to fill them in)"
		};

		view.HeaderTapped += column => {
			if (CurrentTable is not { } table) {
				return;
			}

			var field = FieldAt(table, column);
			sortDescending = sortColumn == field && !sortDescending;
			sortColumn = field;
			rowOffset = 0;
			Do(LoadRowsAsync, "Sorting");
		};

		view.ContextRequested += hit => {
			if (CurrentTable is { } table) {
				FieldMenu(table, FieldAt(table, hit.Column)).ShowAt(hit.Cell, hit.Position);
			}
		};

		view.CellDoubleTapped += hit => {
			if (CurrentTable is { } table) {
				Do(() => DoubleTapCellAsync(table, view, hit), "Changing the value");
			}
		};

		view.SelectionChanged += () => {
			selectedIds.Clear();
			selectedIds.AddRange(view.Selected.Cast<long>());
			UpdateButtons();

			if (IsShown("references")) {
				Do(RenderRowLinksAsync, "Showing the connections");
			}
		};

		view.AddRequested += () => Do(AddEmptyRowAsync, "Adding the row");

		view.RowOpened += row => {
			if (CurrentTable is { } table) {
				Do(() => ShowDetailAsync(table, row), "Showing what's attached");
			}
		};

		view.WidthsChanged += Save;
		tableView = view;
		return view;
	}

	private void RenderRows(TableInfo table, List<RowData> rows) {
		var view = MainView();

		// The same table again keeps its open rows and how far down you were; another starts clean.
		var sameTable = table.Name.Equals(expandedTable, StringComparison.OrdinalIgnoreCase);
		expandedTable = table.Name;

		view.Widths = WidthsOf(table.Name);
		view.SortColumn = sortColumn is null ? -1 : sortColumn.Equals("id", StringComparison.OrdinalIgnoreCase) ? 0 : table.Columns.FindIndex(column => column.Name.Equals(sortColumn, StringComparison.OrdinalIgnoreCase)) + 1;
		view.SortDescending = sortDescending;
		view.Set(ColumnsFor(table, rows, min: 60, idWidth: 56), rows.Select(row => RowFor(table, row)).ToList(), keepState: sameTable);

		if (!ReferenceEquals(tableGridHost.Child, view)) {
			tableGridHost.Child = view;
		}

		// The selection comes back (or goes to the row that was asked for).
		var shown = rows.Select(row => row.Id).ToHashSet();
		selectedIds.RemoveAll(id => !shown.Contains(id));

		if (focusId is { } focus && shown.Contains(focus)) {
			selectedIds.Clear();
			selectedIds.Add(focus);
		}

		view.SetSelected(selectedIds.Select(id => (object)id));
		UpdateButtons();

		if (focusId is { } target && shown.Contains(target)) {
			view.ScrollTo(target);
		}
	}

	// --- adding ----------------------------------------------------------------------------------------------------------

	// The blank line's tap: a row with nothing in it, saved at once and shown selected (double-click its cells to
	// fill them in). A table with a required column won't take that (empty values pass a unique column): the
	// New row form opens instead, with the database's reason on it.
	private async Task AddEmptyRowAsync() {
		var table = CurrentTable;

		// A double-click is two taps: the second finds the first still adding.
		if (table is null || addingRow) {
			return;
		}

		addingRow = true;

		try {
			var values = new JsonObject();

			foreach (var column in table.Columns) {
				values[column.Name] = null;
			}

			long? saved;

			try {
				var added = await CallAsync("db.row.add", new JsonObject { ["table"] = table.Name, ["values"] = values });
				saved = (long?)added["id"];
			}
			catch (InvalidOperationException exception) {
				await RowFormAsync(null, $"An empty row isn't allowed here: {exception.Message}");
				return;
			}

			// Like + Row: nothing may hide the new row (a filter that doesn't match it, a sort that puts it on another page).
			rowFilterText = "";
			sortColumn = null;
			sortDescending = false;
			selectedIds.Clear();

			if (saved is { } id) {
				selectedIds.Add(id);
				focusId = id;
			}

			await ChangedAsync();
			Say(saved is { } rowNumber ? $"Added row {rowNumber} to {table.Name}: double-click its cells to fill them in." : $"Added a row to {table.Name}.");
		}
		finally {
			addingRow = false;
		}
	}

	// --- changing a value in place -------------------------------------------------------------------------

	// hit.Column: 0 is the id, then the table's columns. main: false for a row of a table attached under a row.
	private async Task DoubleTapCellAsync(TableInfo table, TableView view, TableHit hit, bool main = true) {
		var rowId = (long)hit.Row!.Key;

		if (hit.Column == 0) {
			await RowFormAsync(rowId, tableOverride: main ? null : table);
			return;
		}

		var column = table.Columns[hit.Column - 1];

		if (column.References is not null) {
			await RowFormAsync(rowId, tableOverride: main ? null : table);
			return;
		}

		if (column.Type == "boolean") {
			var isTrue = hit.Row.Cells[hit.Column].Text == "true";
			await ChangeValueAsync(table, rowId, column, isTrue ? "false" : "true", main);
			return;
		}

		view.BeginEdit(hit, text => Do(() => ChangeValueAsync(table, rowId, column, text, main), "Changing the value"));
	}

	private async Task ChangeValueAsync(TableInfo table, long rowId, ColumnInfo column, string text, bool main = true) {
		var value = text.Length == 0 && column.Type != "text" ? null : text;
		await CallAsync("db.row.update", new JsonObject { ["table"] = table.Name, ["id"] = rowId, ["values"] = new JsonObject { [column.Name] = value } });

		if (main) {
			selectedIds.Clear();
			selectedIds.Add(rowId);
		}

		await LoadRowsAsync();
	}

	// --- deleting -----------------------------------------------------------------------------------------------------

	private async Task DeleteSelectedAsync() {
		var table = CurrentTable;
		var ids = selectedIds.ToList();

		if (table is null || ids.Count == 0) {
			return;
		}

		var what = ids.Count == 1 ? $"row {ids[0]} of {table.Name}" : $"{ids.Count} rows of {table.Name}";

		if (!await ConfirmAsync("Delete rows", $"Delete {what}? This can't be undone (the file's .bak keeps the version before the last change).", "Delete")) {
			return;
		}

		var mode = "restrict";

		while (true) {
			try {
				var result = await CallAsync("db.row.delete", new JsonObject { ["table"] = table.Name, ["ids"] = new JsonArray(ids.Select(id => (JsonNode)id).ToArray()), ["onReferenced"] = mode });
				var cleared = (int?)result["cleared"] ?? 0;
				Say($"Deleted {(int?)result["deleted"]} row(s) of {table.Name}{(cleared > 0 ? $", emptied {cleared} link(s)" : "")}.");
				break;
			}
			catch (InvalidOperationException exception) when (mode == "restrict" && exception.Message.Contains("still point to it", StringComparison.OrdinalIgnoreCase)) {
				var dialog = new ContentDialog {
					Title = "Other rows still point at these",
					Content = new TextBlock { Text = exception.Message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
					PrimaryButtonText = "Delete those too",
					SecondaryButtonText = "Empty their links",
					CloseButtonText = "Cancel"
				};

				var answer = await Host.ShowDialogAsync(dialog);

				if (answer == ContentDialogResult.None) {
					return;
				}

				mode = answer == ContentDialogResult.Primary ? "cascade" : "clear";
			}
		}

		selectedIds.Clear();
		await ChangedAsync();
	}
}
