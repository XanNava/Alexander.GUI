using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;

namespace Alexander.Gui.Chrome;

// A tab group's strip of tabs (TabBar). Two ways of laying them out, picked by GuiSettings.TabOverflow:
//   * Wrap off ("menu"): one row, as wide as its tabs - inside a horizontal ScrollViewer, which scrolls
//     what doesn't fit (and the strip's list button shows every tab);
//   * Wrap on ("rows"): rows, started again whenever the next tab doesn't fit in the width given. With
//     ShowUntil set (the open group's tab), the rows under the one it is in are hidden, so that group's
//     own tabs (the group bar, under the strip) come right after its row.
// A hidden row's tabs stay in the panel, arranged with no size (so Bounds() of them is empty).
internal sealed class TabStripPanel : Panel {
	// A divider between the ordinary tabs and the groups (TabBar marks it): not drawn at the start of a row.
	public const string DividerTag = "divider";

	private bool wrap;
	private FrameworkElement? showUntil;
	private bool hasHiddenRows;

	public bool Wrap {
		get => wrap;
		set {
			if (wrap != value) {
				wrap = value;
				InvalidateMeasure();
			}
		}
	}

	// The tab whose row is the last one shown (null: every row is).
	public FrameworkElement? ShowUntil {
		get => showUntil;
		set {
			if (!ReferenceEquals(showUntil, value)) {
				showUntil = value;
				InvalidateMeasure();
			}
		}
	}

	// Some row is hidden under ShowUntil's - the strip's list button then lists the tabs that aren't shown.
	public bool HasHiddenRows => hasHiddenRows;

	// HasHiddenRows changed (after the layout pass that found it).
	public event Action? HiddenRowsChanged;

	private sealed class Row {
		public List<UIElement> Tabs { get; } = [];
		public double Width { get; set; }
		public double Height { get; set; }
	}

	// The tabs' rows for a width to wrap at (infinity: one row), from their measured sizes.
	private List<Row> Rows(double wrapAt) {
		var rows = new List<Row>();
		var row = new Row();

		void EndRow() {
			// A divider left at the end of a row has nothing after it there.
			while (row.Tabs.Count > 0 && row.Tabs[^1] is FrameworkElement { Tag: DividerTag } divider) {
				row.Tabs.RemoveAt(row.Tabs.Count - 1);
				row.Width -= divider.DesiredSize.Width;
			}

			if (row.Tabs.Count > 0) {
				rows.Add(row);
			}

			row = new Row();
		}

		foreach (var child in Children) {
			if (child.Visibility == Visibility.Collapsed) {
				continue;
			}

			var size = child.DesiredSize;

			if (row.Tabs.Count > 0 && row.Width + size.Width > wrapAt) {
				EndRow();
			}

			// A divider that would start a row is left out.
			if (row.Tabs.Count == 0 && child is FrameworkElement { Tag: DividerTag } && rows.Count > 0) {
				continue;
			}

			row.Tabs.Add(child);
			row.Width += size.Width;
			row.Height = Math.Max(row.Height, size.Height);
		}

		EndRow();
		return rows;
	}

	// How many rows are shown: all, or up to the one holding ShowUntil.
	private int ShownCount(List<Row> rows) {
		if (showUntil is null) {
			return rows.Count;
		}

		var index = rows.FindIndex(row => row.Tabs.Contains(showUntil));
		return index < 0 ? rows.Count : index + 1;
	}

	protected override Size MeasureOverride(Size availableSize) {
		foreach (var child in Children) {
			child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
		}

		var wrapping = wrap && !double.IsInfinity(availableSize.Width);
		var rows = Rows(wrapping ? availableSize.Width : double.PositiveInfinity);
		var shown = rows.Take(ShownCount(rows)).ToList();
		var width = shown.Count > 0 ? shown.Max(row => row.Width) : 0;

		// Wrapping: as wide as it was given, so the whole strip is a drop target.
		return new Size(wrapping ? availableSize.Width : width, shown.Sum(row => row.Height));
	}

	protected override Size ArrangeOverride(Size finalSize) {
		var rows = Rows(wrap && !double.IsInfinity(finalSize.Width) ? finalSize.Width : double.PositiveInfinity);
		var shownCount = ShownCount(rows);
		var placed = new HashSet<UIElement>();
		var y = 0.0;

		for (var index = 0; index < shownCount; index++) {
			var x = 0.0;

			foreach (var tab in rows[index].Tabs) {
				tab.Arrange(new Rect(x, y, tab.DesiredSize.Width, rows[index].Height));
				placed.Add(tab);
				x += tab.DesiredSize.Width;
			}

			y += rows[index].Height;
		}

		foreach (var child in Children) {
			if (!placed.Contains(child)) {
				child.Arrange(new Rect(0, 0, 0, 0));
			}
		}

		var hidden = shownCount < rows.Count;

		// Nothing of a hidden row is drawn, whatever its tabs think of a size of nothing.
		Clip = hidden ? new RectangleGeometry { Rect = new Rect(0, 0, finalSize.Width, finalSize.Height) } : null;

		if (hidden != hasHiddenRows) {
			hasHiddenRows = hidden;
			DispatcherQueue?.TryEnqueue(() => HiddenRowsChanged?.Invoke());
		}

		return finalSize;
	}
}
