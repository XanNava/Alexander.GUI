using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Input;

using Windows.Foundation;

namespace Alexander.Gui.Panels;

// TableView: the panels' table. Every table the panels draw (the Database panel's Table tab, the grids
// attached under its rows, its search results...) is one of these, so they look and behave alike:
//   * the console panel's look (TableLook): mono text, no lines, cells shaded in turn, thin rows, the
//     accent for what's selected;
//   * the header's little grey lines (grips): drag one to widen or narrow its column, double-click it to
//     fit the column to its values, and again to close it (a closed column is a sliver; double-click
//     again to open it). Widths are kept in `Widths`, a dictionary the owner may keep between runs or
//     share between the views of the same table;
//   * rows that can be picked (click; Ctrl for several; Shift for a range), double-clicked cell by cell,
//     right-clicked (header or cell) and edited in place (BeginEdit);
//   * rows that open (Expandable: an arrow in front of each) to show anything under them (SetDetail);
//   * a blank line at the end with a + that asks for a new row (AddLine);
//   * a header you can tap (to sort) and tag with a pill.
//
// To use it in a panel:
//     var view = new TableView(new TableLook(Host.Theme)) { Mode = TableSelect.Multiple, Expandable = true };
//     view.HeaderTapped += column => ...;           // sort, say
//     view.CellDoubleTapped += hit => view.BeginEdit(hit, text => ...);
//     view.Set(columns, rows, keepState: false);    // columns: TableColumn, rows: TableRow
//     host.Child = view;                            // it fills what it is put in and scrolls by itself
// A table with a look of its own (header, shades, grip: a TableTint) takes it from its group: GroupLooks.For(Host, "name").
// Rows are keyed by whatever identifies them (an id): a key that is still there after the next Set keeps its
// selection and open state when keepState is true. A table that is only drawn inside something else (a
// detail under a row) passes scrolls: false and is as big as its rows.
//
// Made in code: the panels' loose .xaml can't name the panels' own types.
internal enum TableSelect { None, Single, Multiple }

// One cell's text; muted shows it in the quiet colour; tip is its tooltip (a long text gets itself).
internal readonly record struct TableCell(string Text, bool Muted = false, string? Tip = null) {
	public static implicit operator TableCell(string text) => new(text);
}

// A column. Key names it when widths are remembered (the header's text when empty). Width is its natural
// width, the one a double-click on its grip fits it to. Badge puts a small pill by the header text.
internal sealed class TableColumn {
	public string Key { get; init; } = "";
	public string Header { get; init; } = "";
	public double Width { get; init; } = 80;
	public bool Right { get; init; }
	public bool Muted { get; init; }
	public string? Tip { get; init; }
	public string? Badge { get; init; }
	public string? BadgeTip { get; init; }
	public bool Resizable { get; init; } = true;
}

// The columns of a table and how wide each is: the width it asks for (Width, which a double-click on its grip
// goes back to), the width a drag set instead (kept in Widths, by column key), never narrower than a sliver.
// TableView sizes its columns with this - and so does anything that lays columns out its own way (the console
// panel's workers table, whose cells are part of the output list's rows), so a grip does the same everywhere.
internal sealed class TableColumns {
	private readonly List<TableColumn> items = [];

	// Widths set by dragging, by column key: a dictionary of the owner's, so it can be kept between runs.
	public Dictionary<string, double> Widths { get; set; } = [];

	public int Count => items.Count;

	public TableColumn this[int index] => items[index];

	public void Set(IEnumerable<TableColumn> columns) {
		items.Clear();
		items.AddRange(columns);
	}

	public static string KeyOf(TableColumn column) => column.Key.Length > 0 ? column.Key : column.Header;

	// How wide a column is: what was dragged to, else its own width.
	public double WidthOf(int index) {
		var column = items[index];

		if (column.Resizable && Widths.TryGetValue(KeyOf(column), out var set)) {
			return Math.Max(TableLook.MinColumnWidth, set);
		}

		return Math.Max(TableLook.MinColumnWidth, column.Width);
	}

	public double Total => Enumerable.Range(0, items.Count).Sum(WidthOf);

	// A drag: the column is this wide now (not under a sliver).
	public void Resize(int index, double width) {
		if (index >= 0 && index < items.Count && items[index].Resizable) {
			Widths[KeyOf(items[index])] = Math.Round(Math.Max(TableLook.MinColumnWidth, width));
		}
	}

	// A double-click on a grip: a column that isn't at its own width goes back to it; one that is closes to a
	// sliver; a closed one opens (to its own width).
	public void FitOrClose(int index) {
		if (index < 0 || index >= items.Count || !items[index].Resizable) {
			return;
		}

		var column = items[index];
		var current = WidthOf(index);

		if (current > TableLook.MinColumnWidth + 0.5 && Math.Abs(current - Math.Max(TableLook.MinColumnWidth, column.Width)) < 1.5) {
			Widths[KeyOf(column)] = TableLook.MinColumnWidth;
		}
		else {
			Widths.Remove(KeyOf(column));
		}
	}
}

// A row: its key, one cell per column, anything the owner wants to remember about it (Tag), and what its
// arrow says (OpenTip). The view fills in the rest.
internal sealed class TableRow {
	public TableRow(object key, IReadOnlyList<TableCell> cells) {
		Key = key;
		Cells = cells;
	}

	public object Key { get; }
	public IReadOnlyList<TableCell> Cells { get; }
	public object? Tag { get; init; }
	public string? OpenTip { get; init; }

	internal TableView? Owner;
	internal int Index;
	internal StackPanel Block = null!;
	internal readonly List<Border> Ui = [];
	internal TextBlock? Arrow;
	internal Border? Detail;

	// Open in its view (false once a newer Set replaced this row).
	public bool IsOpen => Owner?.IsOpen(Key) ?? false;

	// Puts content under the row (null takes it away); width is how wide that content wants to be.
	public void SetDetail(FrameworkElement? content, double width) => Owner?.SetDetail(this, content, width);

	public void SetDetailWidth(double width) => Owner?.SetDetailWidth(this, width);
}

// What was hit: the row (null for the header), the column (an index into the columns), its cell, and where.
internal readonly record struct TableHit(TableRow? Row, int Column, Border Cell, Point Position);

// What a table (or a group of output that draws one) changes of the standard look; a part left null keeps the
// standard one. Colours are "#RRGGBB" or "#AARRGGBB" (a see-through header is laid over the panel's background,
// so it stays solid). GroupLooks hands one to each group by name, and reads the user's own from the state.
internal sealed class TableTint {
	// The header line's background and its text.
	public string? Header { get; set; }
	public string? HeaderText { get; set; }

	// The cells' two shades (they take turns) and the little grey line of a column's grip.
	public string? Light { get; set; }
	public string? Dark { get; set; }
	public string? Grip { get; set; }

	// What picks out the selected row, an open row's rule, the header's pills and the + of the add line.
	public string? Accent { get; set; }

	public static Windows.UI.Color? Parse(string? text) {
		if (string.IsNullOrWhiteSpace(text)) {
			return null;
		}

		var digits = text.Trim().TrimStart('#');

		if (!uint.TryParse(digits, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var value) || digits.Length is not (6 or 8)) {
			return null;
		}

		return digits.Length == 6
			? Windows.UI.Color.FromArgb(0xFF, (byte)(value >> 16), (byte)(value >> 8), (byte)value)
			: Windows.UI.Color.FromArgb((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value);
	}
}

// The console panel's look for a table.
internal sealed class TableLook {
	public const double MinColumnWidth = 14;
	public const double ArrowWidth = 24;

	public PanelTheme Theme { get; }
	public FontFamily Font { get; }
	public double Size { get; } = 12;
	public Brush Light { get; }
	public Brush Dark { get; }
	public Brush Selected { get; }
	public Brush Tag { get; }
	public Brush Detail { get; }
	public Brush Rule { get; }
	public Brush Grip { get; }
	public Brush GripArea { get; }

	// The header line (its background, its text) and the + of the add line.
	public Brush Header { get; }
	public Brush HeaderText { get; }
	public Brush Add { get; }

	public TableLook(PanelTheme theme, TableTint? tint = null) {
		Theme = theme;
		Font = new FontFamily(theme.MonoFont);
		var accent = TableTint.Parse(tint?.Accent) ?? (theme.Accent is SolidColorBrush solid ? solid.Color : Windows.UI.Color.FromArgb(0xFF, 0x3B, 0x82, 0xF6));
		Light = new SolidColorBrush(TableTint.Parse(tint?.Light) ?? Windows.UI.Color.FromArgb(0x30, 0x80, 0x80, 0x80));
		Dark = new SolidColorBrush(TableTint.Parse(tint?.Dark) ?? Windows.UI.Color.FromArgb(0x12, 0x80, 0x80, 0x80));
		Selected = new SolidColorBrush(Windows.UI.Color.FromArgb(0x70, accent.R, accent.G, accent.B));
		Tag = new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, accent.R, accent.G, accent.B));
		Rule = new SolidColorBrush(Windows.UI.Color.FromArgb(0x90, accent.R, accent.G, accent.B));
		Detail = new SolidColorBrush(Windows.UI.Color.FromArgb(0x1C, 0x80, 0x80, 0x80));
		Grip = new SolidColorBrush(TableTint.Parse(tint?.Grip) ?? Windows.UI.Color.FromArgb(0x88, 0x80, 0x80, 0x80));
		GripArea = new SolidColorBrush(Windows.UI.Color.FromArgb(0x01, 0x00, 0x00, 0x00));
		Header = TableTint.Parse(tint?.Header) is { } header ? Opaque(header, theme.Background) : theme.Surface;
		HeaderText = TableTint.Parse(tint?.HeaderText) is { } headerText ? new SolidColorBrush(headerText) : theme.Muted;
		Add = tint?.Accent is not null ? new SolidColorBrush(accent) : theme.Accent;
	}

	// The cells take turns: a checkerboard, so each column's and row's edges show.
	public Brush Shade(int row, int column) => (row + column) % 2 == 0 ? Light : Dark;

	// A colour laid over the background, so the result is solid (a header line covers what is under it).
	private static Brush Opaque(Windows.UI.Color top, Brush under) {
		if (top.A == 0xFF || under is not SolidColorBrush { Color: var below }) {
			return new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, top.R, top.G, top.B));
		}

		byte Mix(byte over, byte beneath) => (byte)(beneath + (over - beneath) * top.A / 255);

		return new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, Mix(top.R, below.R), Mix(top.G, below.G), Mix(top.B, below.B)));
	}
}

internal sealed class TableView : Grid {
	public TableLook Look { get; }

	// What it does and how it's laid out: set these before Set.
	public TableSelect Mode { get; set; } = TableSelect.None;
	public bool Expandable { get; set; }

	// Above 0: the view is as tall as its rows and what is open under them, up to this many pixels (it scrolls past that), and it
	// follows them as rows open, close or change - instead of keeping the height it was first laid out with. For a table that sits
	// where nothing gives it a height, and whose open rows hold buttons the user has to reach.
	public double FitMaxHeight { get; set; }
	public bool AddLine { get; set; }
	public string? AddTip { get; set; }
	public int SortColumn { get; set; } = -1;
	public bool SortDescending { get; set; }

	// Widths set by dragging, by column key. Give the view a dictionary of yours to keep them (or to share
	// them between views of the same table); it is changed as the grips are dragged.
	public Dictionary<string, double> Widths {
		get => columns.Widths;
		set => columns.Widths = value;
	}

	public event Action<int>? HeaderTapped;
	public event Action<TableHit>? CellDoubleTapped;
	public event Action<TableHit>? ContextRequested;

	// A right-click on the blank + line at the end (AddLine): Row is null, Column the cell, Position inside it.
	public event Action<TableHit>? AddLineContextRequested;
	public event Action? SelectionChanged;
	public event Action<TableRow>? RowOpened;
	public event Action<TableRow>? RowClosed;
	public event Action? AddRequested;
	public event Action? WidthsChanged;
	public event Action? ContentWidthChanged;

	private readonly TableColumns columns = new();
	private readonly List<TableRow> rows = [];
	private readonly List<RowPanel> panels = [];
	private readonly HashSet<object> open = [];
	private readonly List<object> selected = [];
	private readonly Dictionary<object, double> needs = [];
	private readonly Border headerSlot = new();
	private readonly StackPanel stack = new();
	private readonly Grid? inner;
	private readonly ScrollViewer? scroll;
	private object? anchor;
	private double pendingOffset;
	private int dragging = -1;
	private double dragFrom;
	private double dragWidth;

	public TableView(TableLook look, bool scrolls = true) {
		Look = look;

		if (!scrolls) {
			var box = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left };
			box.Children.Add(headerSlot);
			box.Children.Add(stack);
			Children.Add(box);
			return;
		}

		// The header and the rows scroll sideways together; the rows alone scroll up and down. (A scroll area
		// inside a sideways one is as tall as its rows unless told otherwise, so the height is set here.)
		Background = look.Theme.Background;
		inner = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
		inner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		inner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

		scroll = new ScrollViewer {
			Content = stack,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
			VerticalScrollMode = ScrollMode.Auto,
			HorizontalScrollMode = ScrollMode.Disabled
		};

		SetRow(scroll, 1);
		inner.Children.Add(headerSlot);
		inner.Children.Add(scroll);

		Children.Add(new ScrollViewer {
			Content = inner,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
			VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
			HorizontalScrollMode = ScrollMode.Auto,
			VerticalScrollMode = ScrollMode.Disabled
		});

		SizeChanged += (_, _) => {
			if (FitMaxHeight <= 0 && ActualHeight > 40) {
				inner.Height = Math.Max(60, ActualHeight - 20);
			}
		};

		stack.SizeChanged += (_, _) => FitHeight();
		headerSlot.SizeChanged += (_, _) => FitHeight();
	}

	// FitMaxHeight: the header and the rows (with what is open under them), but no more than that.
	private void FitHeight() {
		if (inner is null || FitMaxHeight <= 0) {
			return;
		}

		var wanted = Math.Max(60, Math.Min(FitMaxHeight, headerSlot.ActualHeight + stack.ActualHeight + 2));

		if (double.IsNaN(inner.Height) || Math.Abs(inner.Height - wanted) > 0.5) {
			inner.Height = wanted;
		}
	}

	public IReadOnlyList<TableRow> Rows => rows;

	public IReadOnlyList<object> Selected => selected;

	public IEnumerable<TableRow> OpenRows => rows.Where(row => open.Contains(row.Key));

	// Everything the columns add up to (and the widest open row, when that's more): what the view needs to be
	// to show it all without scrolling sideways.
	public double ContentWidth => Math.Max(TotalWidth, needs.Count == 0 ? 0 : needs.Values.Max());

	private double TotalWidth => (Expandable ? TableLook.ArrowWidth : 0) + columns.Total;

	// How wide a column is: what was dragged to, else its own width.
	public double WidthOf(int column) => columns.WidthOf(column);

	// How wide a column should be for its header and the longest of its first values.
	public static double WidthFor(string header, IEnumerable<string> values, double min = 70, double max = 300) {
		var longest = Math.Max(header.Length + 3, values.Take(60).Select(value => value.Length).DefaultIfEmpty(0).Max());
		return Math.Clamp(longest * 7.2 + 24, min, max);
	}

	private double SlotWidth(int slot) => Expandable ? (slot == 0 ? TableLook.ArrowWidth : WidthOf(slot - 1)) : WidthOf(slot);

	// --- filling it ---------------------------------------------------------------------------------

	// Shows these columns and rows. keepState: the rows (by key) that were selected or open still are, and
	// the view stays scrolled where it was; else it starts clean. (What goes under open rows is the owner's to
	// draw again: ask OpenRows.)
	public void Set(IReadOnlyList<TableColumn> newColumns, IReadOnlyList<TableRow> newRows, bool keepState) {
		var offset = keepState ? scroll?.VerticalOffset ?? 0 : 0;

		if (!keepState) {
			open.Clear();
			selected.Clear();
			anchor = null;
		}

		foreach (var old in rows) {
			old.Owner = null;
		}

		columns.Set(newColumns);
		rows.Clear();
		rows.AddRange(newRows);
		panels.Clear();
		needs.Clear();
		stack.Children.Clear();
		headerSlot.Child = BuildHeader();

		for (var r = 0; r < rows.Count; r++) {
			BuildRow(rows[r], r);
			stack.Children.Add(rows[r].Block);
		}

		if (AddLine) {
			stack.Children.Add(BuildAddLine(rows.Count));
		}

		var keys = new HashSet<object>(rows.Select(row => row.Key));
		selected.RemoveAll(key => !keys.Contains(key));
		open.RemoveWhere(key => !keys.Contains(key));

		if (anchor is not null && !keys.Contains(anchor)) {
			anchor = null;
		}

		Paint();
		RefitWidth();
		pendingOffset = offset;
		RestoreScroll(keep: true);
	}

	// Scrolls back to where the last Set found it (call it again once what goes under open rows is drawn: it is
	// taller then).
	public void RestoreScroll(bool keep = false) {
		if (pendingOffset > 0 && scroll is not null) {
			try {
				scroll.UpdateLayout();
				scroll.ChangeView(null, pendingOffset, null, true);
			}
			catch (Exception exception) when (exception is InvalidOperationException or ArgumentException) {
				// Only the scrolling is lost.
			}
		}

		if (!keep) {
			pendingOffset = 0;
		}
	}

	public void ScrollTo(object key) {
		pendingOffset = 0;

		if (scroll is null || rows.FirstOrDefault(row => row.Key.Equals(key)) is not { } target) {
			return;
		}

		try {
			scroll.UpdateLayout();
			var y = target.Block.TransformToVisual((UIElement)scroll.Content).TransformPoint(new Point(0, 0)).Y;
			scroll.ChangeView(null, Math.Max(0, y - 30), null, true);
		}
		catch (Exception exception) when (exception is InvalidOperationException or ArgumentException) {
			// The rows are there; they just aren't scrolled to.
		}
	}

	// --- the header and its grips -------------------------------------------------------------------

	private RowPanel NewPanel() {
		var panel = new RowPanel(this) { HorizontalAlignment = HorizontalAlignment.Left };
		panels.Add(panel);
		return panel;
	}

	private RowPanel BuildHeader() {
		var header = NewPanel();
		header.Background = Look.Header;

		if (Expandable) {
			header.Children.Add(new Border { Background = Look.Header });
		}

		for (var i = 0; i < columns.Count; i++) {
			header.Children.Add(HeaderCell(i));
		}

		return header;
	}

	private Border HeaderCell(int index) {
		var column = columns[index];
		var layer = new Grid();
		layer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		layer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

		layer.Children.Add(new TextBlock {
			Text = column.Header + (index == SortColumn ? (SortDescending ? " ▼" : " ▲") : ""),
			FontFamily = Look.Font,
			FontSize = Look.Size,
			FontWeight = FontWeights.SemiBold,
			Foreground = Look.HeaderText,
			TextTrimming = TextTrimming.CharacterEllipsis,
			MaxLines = 1,
			HorizontalAlignment = column.Right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Center
		});

		if (column.Badge is { Length: > 0 } badge) {
			var pill = new Border {
				Background = Look.Tag,
				CornerRadius = new CornerRadius(3),
				Padding = new Thickness(4, 0, 4, 0),
				Margin = new Thickness(4, 0, 0, 0),
				VerticalAlignment = VerticalAlignment.Center,
				Child = new TextBlock { Text = badge, FontFamily = Look.Font, FontSize = 10, Foreground = Look.Theme.Accent }
			};

			if (column.BadgeTip is not null) {
				ToolTipService.SetToolTip(pill, column.BadgeTip);
			}

			SetColumn(pill, 1);
			layer.Children.Add(pill);
		}

		var cell = new Border { Padding = new Thickness(5, 2, column.Resizable ? 7 : 5, 2), Background = Look.Header, Child = layer };

		if (column.Resizable) {
			var grip = Grip(index);
			SetColumnSpan(grip, 2);
			layer.Children.Add(grip);
		}

		var lines = new List<string> { column.Header };

		if (column.Tip is { Length: > 0 } tip) {
			lines.Add(tip);
		}

		if (column.Resizable) {
			lines.Add("Drag the grey line to widen or narrow it. Double-click it to fit the column, and again to close it.");
		}

		ToolTipService.SetToolTip(cell, string.Join("\n", lines));

		cell.Tapped += (_, _) => HeaderTapped?.Invoke(index);

		cell.RightTapped += (_, e) => {
			e.Handled = true;
			ContextRequested?.Invoke(new TableHit(null, index, cell, e.GetPosition(cell)));
		};

		return cell;
	}

	// The little grey line at a column's right edge, with a wider strip around it to take the mouse.
	private Border Grip(int index) {
		var line = new Border { Width = 2, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 2, 0, 2), Background = Look.Grip, IsHitTestVisible = false };
		var grip = new GripStrip { Width = 8, HorizontalAlignment = HorizontalAlignment.Right, Background = Look.GripArea, Child = line };

		grip.PointerPressed += (_, e) => {
			if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) {
				return;
			}

			dragging = index;
			dragFrom = e.GetCurrentPoint(this).Position.X;
			dragWidth = WidthOf(index);
			grip.CapturePointer(e.Pointer);
			e.Handled = true;
		};

		grip.PointerMoved += (_, e) => {
			if (dragging != index) {
				return;
			}

			SetWidth(index, dragWidth + (e.GetCurrentPoint(this).Position.X - dragFrom));
			e.Handled = true;
		};

		void End(PointerRoutedEventArgs e) {
			if (dragging != index) {
				return;
			}

			dragging = -1;
			grip.ReleasePointerCapture(e.Pointer);
			WidthsChanged?.Invoke();
		}

		grip.PointerReleased += (_, e) => End(e);
		grip.PointerCaptureLost += (_, e) => End(e);

		// The grip's taps are its own: they mustn't sort the column.
		grip.Tapped += (_, e) => e.Handled = true;

		grip.DoubleTapped += (_, e) => {
			e.Handled = true;
			FitOrClose(index);
		};

		return grip;
	}

	private void SetWidth(int index, double width) {
		columns.Resize(index, width);
		Relayout();
	}

	// Double-click on a grip (TableColumns.FitOrClose).
	private void FitOrClose(int index) {
		columns.FitOrClose(index);
		Relayout();
		WidthsChanged?.Invoke();
	}

	// The widths changed: every line lays its cells out again.
	public void Relayout() {
		foreach (var panel in panels) {
			panel.InvalidateMeasure();
		}

		RefitWidth();
	}

	private void RefitWidth() {
		if (inner is not null) {
			inner.Width = ContentWidth;
		}

		ContentWidthChanged?.Invoke();
	}

	// A cursor that says "drag me sideways", where the toolkit offers one.
	private sealed class GripStrip : Border {
		public GripStrip() {
			try {
				ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast);
			}
			catch (Exception exception) when (exception is NotImplementedException or NotSupportedException or InvalidOperationException) {
				// No cursor change: the grip still works.
			}
		}
	}

	// A line of cells: each as wide as its column (the header and every row read the same widths, so dragging
	// a grip only has to ask them all to lay out again).
	private sealed class RowPanel(TableView owner) : Panel {
		protected override Size MeasureOverride(Size availableSize) {
			double width = 0, height = 0;
			var slot = 0;

			foreach (var child in Children) {
				var wide = owner.SlotWidth(slot++);
				child.Measure(new Size(wide, double.PositiveInfinity));
				height = Math.Max(height, child.DesiredSize.Height);
				width += wide;
			}

			return new Size(width, height);
		}

		protected override Size ArrangeOverride(Size finalSize) {
			double x = 0;
			var slot = 0;

			foreach (var child in Children) {
				var wide = owner.SlotWidth(slot++);
				child.Arrange(new Rect(x, 0, wide, finalSize.Height));
				x += wide;
			}

			return new Size(x, finalSize.Height);
		}
	}

	// --- rows ---------------------------------------------------------------------------------------

	private Border MakeCell(string text, bool right, Brush shade, bool muted, string? tip) {
		var block = new TextBlock {
			Text = text,
			FontFamily = Look.Font,
			FontSize = Look.Size,
			TextTrimming = TextTrimming.CharacterEllipsis,
			MaxLines = 1,
			Foreground = muted ? Look.Theme.Muted : Look.Theme.Text,
			HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Center
		};

		// A background (even a faint one) is what makes the whole cell take a click, empty or not.
		var cell = new Border { Padding = new Thickness(6, 1, 6, 1), Background = shade, Child = block };

		if (tip is not null) {
			ToolTipService.SetToolTip(cell, tip);
		}

		return cell;
	}

	private void BuildRow(TableRow row, int index) {
		row.Owner = this;
		row.Index = index;
		row.Ui.Clear();
		row.Detail = null;
		var line = NewPanel();
		var offset = Expandable ? 1 : 0;

		if (Expandable) {
			var arrow = new TextBlock { Text = open.Contains(row.Key) ? "▾" : "▸", FontSize = 11, Foreground = Look.Theme.Muted, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
			var arrowCell = new Border { Background = Look.Shade(index, 0), Padding = new Thickness(0, 1, 0, 1), Child = arrow };
			ToolTipService.SetToolTip(arrowCell, row.OpenTip ?? "Open this row");
			row.Arrow = arrow;
			row.Ui.Add(arrowCell);
			line.Children.Add(arrowCell);

			arrowCell.Tapped += (_, e) => {
				e.Handled = true;
				Toggle(row);
			};
		}

		for (var c = 0; c < columns.Count; c++) {
			var column = columns[c];
			var data = c < row.Cells.Count ? row.Cells[c] : default;
			var text = data.Text ?? "";
			var cell = MakeCell(text, column.Right, Look.Shade(index, c + offset), data.Muted || column.Muted, data.Tip ?? (text.Length > 30 ? text : null));
			var columnIndex = c;
			row.Ui.Add(cell);
			line.Children.Add(cell);

			// One tap picks the row (in place: drawing it again would lose the second tap of a double-click).
			cell.Tapped += (_, _) => Click(row);

			cell.DoubleTapped += (_, e) => {
				e.Handled = true;
				CellDoubleTapped?.Invoke(new TableHit(row, columnIndex, cell, default));
			};

			cell.RightTapped += (_, e) => {
				e.Handled = true;
				ContextRequested?.Invoke(new TableHit(row, columnIndex, cell, e.GetPosition(cell)));
			};
		}

		row.Block = new StackPanel();
		row.Block.Children.Add(line);
	}

	// The blank line at the end: a + in front, nothing in the cells. Tapping it asks for a new row.
	private UIElement BuildAddLine(int index) {
		var line = NewPanel();
		var cells = new List<Border>();
		var slots = columns.Count + (Expandable ? 1 : 0);

		for (var s = 0; s < slots; s++) {
			var cell = s == 0
				? new Border {
					Background = Look.Shade(index, 0),
					Padding = new Thickness(0, 1, 0, 1),
					Child = new TextBlock { Text = "+", FontFamily = Look.Font, FontWeight = FontWeights.Bold, FontSize = Look.Size, Foreground = Look.Add, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
				}
				: MakeCell("", right: false, Look.Shade(index, s), muted: false, tip: null);

			cell.Tapped += (_, e) => {
				e.Handled = true;
				AddRequested?.Invoke();
			};

			var slot = s;
			var shown = cell;

			cell.RightTapped += (_, e) => {
				e.Handled = true;
				AddLineContextRequested?.Invoke(new TableHit(null, slot, shown, e.GetPosition(shown)));
			};

			cells.Add(cell);
			line.Children.Add(cell);
		}

		ToolTipService.SetToolTip(line, AddTip ?? "Add a row");
		return line;
	}

	// --- opening rows ----------------------------------------------------------------------------------

	public bool IsOpen(object key) => open.Contains(key);

	// Marks a row open without asking for its content (the owner draws it with the rows that come next).
	public void MarkOpen(object key) {
		open.Add(key);

		if (rows.FirstOrDefault(row => row.Key.Equals(key)) is { Arrow: { } arrow }) {
			arrow.Text = "▾";
		}
	}

	public void Toggle(TableRow row) {
		if (open.Remove(row.Key)) {
			if (row.Arrow is not null) {
				row.Arrow.Text = "▸";
			}

			SetDetail(row, null, 0);
			RowClosed?.Invoke(row);
			return;
		}

		open.Add(row.Key);

		if (row.Arrow is not null) {
			row.Arrow.Text = "▾";
		}

		RowOpened?.Invoke(row);
	}

	internal void SetDetail(TableRow row, FrameworkElement? content, double width) {
		if (row.Owner != this) {
			return;
		}

		if (row.Detail is not null) {
			row.Block.Children.Remove(row.Detail);
			row.Detail = null;
		}

		needs.Remove(row.Key);

		if (content is null) {
			RefitWidth();
			return;
		}

		row.Detail = new Border {
			Background = Look.Detail,
			BorderBrush = Look.Rule,
			BorderThickness = new Thickness(2, 0, 0, 0),
			Padding = new Thickness(8, 4, 6, 4),
			Margin = new Thickness(Expandable ? TableLook.ArrowWidth : 0, 0, 0, 2),
			Child = content
		};

		row.Block.Children.Add(row.Detail);
		needs[row.Key] = (Expandable ? TableLook.ArrowWidth : 0) + 18 + width;
		RefitWidth();
	}

	internal void SetDetailWidth(TableRow row, double width) {
		if (row.Owner == this && row.Detail is not null) {
			needs[row.Key] = (Expandable ? TableLook.ArrowWidth : 0) + 18 + width;
			RefitWidth();
		}
	}

	// --- picking rows ----------------------------------------------------------------------------------

	private static bool KeyIsDown(Windows.System.VirtualKey key) {
		return Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
	}

	// Click picks a row; Ctrl adds or takes one; Shift takes everything from the last one picked.
	private void Click(TableRow row) {
		if (Mode == TableSelect.None) {
			return;
		}

		var ctrl = Mode == TableSelect.Multiple && KeyIsDown(Windows.System.VirtualKey.Control);
		var shift = Mode == TableSelect.Multiple && KeyIsDown(Windows.System.VirtualKey.Shift);
		var from = anchor is null ? -1 : rows.FindIndex(other => other.Key.Equals(anchor));

		if (shift && from >= 0) {
			var to = row.Index;

			if (!ctrl) {
				selected.Clear();
			}

			foreach (var between in rows.Skip(Math.Min(from, to)).Take(Math.Abs(from - to) + 1)) {
				if (!selected.Contains(between.Key)) {
					selected.Add(between.Key);
				}
			}
		}
		else if (ctrl) {
			if (!selected.Remove(row.Key)) {
				selected.Add(row.Key);
			}

			anchor = row.Key;
		}
		else {
			selected.Clear();
			selected.Add(row.Key);
			anchor = row.Key;
		}

		Paint();
		SelectionChanged?.Invoke();
	}

	// Picks these rows (those that are there), without telling SelectionChanged: it's the owner's doing.
	public void SetSelected(IEnumerable<object> keys) {
		var there = new HashSet<object>(rows.Select(row => row.Key));
		selected.Clear();
		selected.AddRange(keys.Where(there.Contains));
		anchor = selected.Count > 0 ? selected[^1] : null;
		Paint();
	}

	private void Paint() {
		var picked = new HashSet<object>(selected);

		foreach (var row in rows) {
			var on = picked.Contains(row.Key);

			for (var i = 0; i < row.Ui.Count; i++) {
				row.Ui[i].Background = on ? Look.Selected : Look.Shade(row.Index, i);
			}
		}
	}

	// --- changing a value in place ------------------------------------------------------------------------

	// Puts a box in the cell that was double-clicked: Enter (or leaving it) keeps what was typed, Esc leaves the
	// cell as it was. commit gets the text, and only when it differs.
	public void BeginEdit(TableHit hit, Action<string> commit) {
		var cell = hit.Cell;

		if (cell.Child is not TextBlock block) {
			return;
		}

		var original = block.Text;
		var box = new TextBox { Text = original, MinHeight = 0, Padding = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, FontFamily = block.FontFamily, FontSize = block.FontSize };
		var finished = false;

		void Finish(bool keep) {
			if (finished) {
				return;
			}

			finished = true;
			cell.Child = block;

			if (keep && box.Text != original) {
				commit(box.Text);
			}
		}

		box.KeyDown += (_, e) => {
			if (e.Key == Windows.System.VirtualKey.Enter) {
				e.Handled = true;
				Finish(keep: true);
			}
			else if (e.Key == Windows.System.VirtualKey.Escape) {
				e.Handled = true;
				Finish(keep: false);
			}
		};

		box.LostFocus += (_, _) => Finish(keep: true);
		cell.Child = box;
		box.Focus(FocusState.Programmatic);
		box.SelectAll();
	}
}
