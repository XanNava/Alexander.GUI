using System.Globalization;
using System.Text.Json.Nodes;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

using Windows.Foundation;

namespace Alexander.Gui.Panels.Database;

// The Graphics tab: a table's data as a chart. The numbers come from SQL run by the database
// (so a chart is a GROUP BY, which the Search tab can show as a grid too):
//   Bar / Pie / Line - "Group by" a column, "Show" Count, Sum, Average, Min or Max "of" a number
//     column. Top N keeps the biggest groups (a pie keeps 7 and folds the rest into "Other" for
//     Count and Sum). A date column is grouped by month, and a column that points at another
//     table is labelled with the names of those rows.
//   Histogram - how a number column's values spread over N equal ranges.
//   Scatter - one number column against another.
// Colours are the data-viz palette in its fixed order (one series: the first, blue); text is in
// the theme's ink, not the series colour; bars are thin with a rounded top, marks are separated by
// a 2 px gap in the surface colour, and every mark has a tooltip with its value.
public sealed partial class DatabasePanel {
	private static readonly string[] SeriesLight = ["#2a78d6", "#eb6834", "#1baf7a", "#eda100", "#e87ba4", "#008300", "#6250d6", "#e34948"];
	private static readonly string[] SeriesDark = ["#3987e5", "#d95926", "#199e70", "#c98500", "#d55181", "#0ca30c", "#9085e9", "#e66767"];
	private static readonly string[] ChartKinds = ["Bar", "Pie", "Line", "Histogram", "Scatter"];
	private static readonly string[] Aggregates = ["Count", "Sum", "Average", "Min", "Max"];
	private const string NoColumn = "(choose)";

	private ComboBox chartKind = null!;
	private ComboBox chartBy = null!;
	private ComboBox chartAggregate = null!;
	private ComboBox chartValue = null!;
	private TextBox chartTop = null!;
	private Button chartDraw = null!;
	private Grid chartHost = null!;
	private Canvas chartCanvas = null!;
	private TextBlock chartNote = null!;
	private TextBlock chartByLabel = null!;
	private TextBlock chartAggregateLabel = null!;
	private TextBlock chartValueLabel = null!;
	private TextBlock chartTopLabel = null!;
	private bool updatingChart;
	private ChartData? chartData;
	private int chartVersion;

	// What a chart shows, kept so a resize can draw it again without asking the database.
	private sealed class ChartData {
		public string Kind = "Bar";
		public string Title = "";
		public string XName = "";
		public string YName = "";
		public bool Money;
		public List<(string Label, double Value)> Points = [];
		public List<(double X, double Y)> Pairs = [];
		public double Other;
		public int Groups;
	}

	private void AttachGraphics() {
		chartKind = Part<ComboBox>("ChartKind");
		chartBy = Part<ComboBox>("ChartBy");
		chartAggregate = Part<ComboBox>("ChartAggregate");
		chartValue = Part<ComboBox>("ChartValue");
		chartTop = Part<TextBox>("ChartTop");
		chartDraw = Part<Button>("ChartDraw");
		chartHost = Part<Grid>("ChartHost");
		chartCanvas = Part<Canvas>("ChartCanvas");
		chartNote = Part<TextBlock>("ChartNote");
		chartByLabel = Part<TextBlock>("ChartByLabel");
		chartAggregateLabel = Part<TextBlock>("ChartAggregateLabel");
		chartValueLabel = Part<TextBlock>("ChartValueLabel");
		chartTopLabel = Part<TextBlock>("ChartTopLabel");

		chartKind.ItemsSource = ChartKinds;
		chartAggregate.ItemsSource = Aggregates;
		chartKind.SelectedItem = ChartKinds.Contains(state.Chart.Kind) ? state.Chart.Kind : "Bar";
		chartAggregate.SelectedItem = Aggregates.Contains(state.Chart.Aggregate) ? state.Chart.Aggregate : "Count";
		chartTop.Text = state.Chart.Top.ToString(CultureInfo.InvariantCulture);

		void Changed() {
			if (!updatingChart) {
				RememberChart();
				ShowChartControls();
				Do(DrawChartAsync, "Drawing the chart");
			}
		}

		chartKind.SelectionChanged += (_, _) => {
			if (!updatingChart) {
				RefreshChartControls();
				Changed();
			}
		};

		chartBy.SelectionChanged += (_, _) => Changed();
		chartAggregate.SelectionChanged += (_, _) => Changed();
		chartValue.SelectionChanged += (_, _) => Changed();
		chartDraw.Click += (_, _) => Changed();

		chartTop.KeyDown += (_, e) => {
			if (e.Key == Windows.System.VirtualKey.Enter) {
				e.Handled = true;
				Changed();
			}
		};

		chartHost.SizeChanged += (_, _) => {
			if (chartData is not null && IsShown("graphics")) {
				RenderChart(chartData);
			}
		};
	}

	private IEnumerable<Control> GraphicsControlsList() => [chartKind, chartBy, chartAggregate, chartValue, chartTop, chartDraw];

	private void StyleGraphics() {
		chartNote.Foreground = Host.Theme.Muted;
		chartHost.Background = Host.Theme.Surface;
	}

	private string Kind => chartKind.SelectedItem as string ?? "Bar";

	// Which controls the chart kind uses, and what they're called for it.
	private void ShowChartControls() {
		var grouped = Kind is "Bar" or "Pie" or "Line";
		chartByLabel.Text = grouped ? "Group by" : Kind == "Histogram" ? "Values of" : "X";
		chartAggregate.Visibility = chartAggregateLabel.Visibility = grouped ? Visibility.Visible : Visibility.Collapsed;
		var counting = (chartAggregate.SelectedItem as string ?? "Count") == "Count";
		chartValue.Visibility = chartValueLabel.Visibility = (grouped && !counting) || Kind == "Scatter" ? Visibility.Visible : Visibility.Collapsed;
		chartValueLabel.Text = Kind == "Scatter" ? "Y" : "of";
		chartTop.Visibility = chartTopLabel.Visibility = Kind == "Line" ? Visibility.Collapsed : Visibility.Visible;
		chartTopLabel.Text = Kind switch { "Histogram" => "Ranges", "Scatter" => "Points", _ => "Top" };
	}

	private void RememberChart() {
		state.Chart.Kind = Kind;
		state.Chart.By = chartBy.SelectedItem as string;
		state.Chart.Aggregate = chartAggregate.SelectedItem as string ?? "Count";
		state.Chart.Value = chartValue.SelectedItem as string;
		state.Chart.Top = int.TryParse(chartTop.Text.Trim(), out var top) ? Math.Clamp(top, 1, 5000) : 12;
		Save();
	}

	// The boxes' choices from the current table's columns (the choices kept before are put back).
	private void RefreshChartControls() {
		var table = CurrentTable;
		updatingChart = true;

		var all = table?.Columns.Select(column => column.Name).ToList() ?? [];
		var numeric = table?.Columns.Where(column => column.IsNumber).Select(column => column.Name).ToList() ?? [];
		var byChoices = Kind is "Histogram" or "Scatter" ? numeric : all;
		var by = chartBy.SelectedItem as string ?? state.Chart.By;
		var value = chartValue.SelectedItem as string ?? state.Chart.Value;

		chartBy.ItemsSource = byChoices;
		chartBy.SelectedItem = by is not null && byChoices.Contains(by) ? by : byChoices.FirstOrDefault(name => table?.Column(name) is { Type: "text" or "boolean" } && Kind != "Histogram") ?? byChoices.FirstOrDefault();

		var valueChoices = Kind == "Scatter" ? numeric : numeric;
		chartValue.ItemsSource = valueChoices;
		chartValue.SelectedItem = value is not null && valueChoices.Contains(value) ? value : valueChoices.Skip(Kind == "Scatter" && valueChoices.Count > 1 ? 1 : 0).FirstOrDefault();

		updatingChart = false;
		ShowChartControls();
	}

	private static string Q(string name) => "\"" + name + "\"";

	private async Task DrawChartAsync() {
		var table = CurrentTable;
		var version = ++chartVersion;

		if (table is null) {
			chartData = null;
			chartCanvas.Children.Clear();
			chartNote.Text = "This database has no tables yet.";
			return;
		}

		var by = chartBy.SelectedItem as string;

		if (by is null || table.Column(by) is not { } byColumn) {
			chartData = null;
			chartCanvas.Children.Clear();
			chartNote.Text = Kind is "Histogram" or "Scatter" ? $"{table.Name} has no number column to chart." : $"{table.Name} has no columns to group by: add some with Columns….";
			return;
		}

		RememberChart();
		var top = state.Chart.Top;
		var aggregate = chartAggregate.SelectedItem as string ?? "Count";
		var valueName = chartValue.SelectedItem as string;
		var data = new ChartData { Kind = Kind, XName = by, YName = valueName ?? "" };

		if (Kind is "Bar" or "Pie" or "Line") {
			if (aggregate != "Count" && (valueName is null || table.Column(valueName) is null)) {
				chartData = null;
				chartCanvas.Children.Clear();
				chartNote.Text = $"{aggregate} needs a number column to add up: {table.Name} has none.";
				return;
			}

			var key = byColumn.Type == "date" ? $"SUBSTR({Q(by)}, 1, 7)" : Q(by);
			var function = aggregate switch { "Sum" => "SUM", "Average" => "AVG", "Min" => "MIN", "Max" => "MAX", _ => "COUNT" };
			var measure = aggregate == "Count" ? "COUNT(*)" : $"{function}({Q(valueName!)})";
			var folds = Kind == "Pie" && aggregate is "Count" or "Sum";
			var limit = Kind == "Line" ? 500 : Kind == "Pie" ? (folds ? 7 : 8) : top;
			var order = Kind == "Line" ? "1" : "2 DESC";
			var result = await CallAsync("db.query", new JsonObject { ["sql"] = $"SELECT {key}, {measure} FROM {Q(table.Name)} GROUP BY 1 ORDER BY {order} LIMIT {limit}", ["limit"] = limit });

			if (version != chartVersion) {
				return;
			}

			var rows = (result["rows"] as JsonArray ?? []).OfType<JsonArray>().ToList();
			data.Points = [.. rows.Select(row => (Label: row[0] is null ? "(none)" : RowData.Display(row[0]), Value: Number(row[1])))];
			data.Money = aggregate is "Sum" or "Average" or "Min" or "Max";
			data.Title = aggregate == "Count" ? $"{table.Name} by {by}" : $"{aggregate} of {valueName} by {by}";

			// A pie of the biggest few, the rest together.
			if (folds && data.Points.Count >= limit) {
				var totalResult = await CallAsync("db.query", new JsonObject { ["sql"] = $"SELECT {(aggregate == "Count" ? "COUNT(*)" : $"SUM({Q(valueName!)})")} FROM {Q(table.Name)}" });
				var total = (totalResult["rows"] as JsonArray)?.OfType<JsonArray>().FirstOrDefault() is { } first ? Number(first[0]) : 0;
				data.Other = Math.Max(0, total - data.Points.Sum(point => point.Value));
			}

			// A column that points at another table: say whose rows these are.
			if (byColumn.References is { } target) {
				var ids = data.Points.Select(point => long.TryParse(point.Label, out var id) ? id : (long?)null).OfType<long>().ToList();

				if (ids.Count > 0) {
					var named = await CallAsync("db.labels", new JsonObject { ["table"] = target, ["ids"] = new JsonArray(ids.Select(id => (JsonNode)id).ToArray()) });
					var names = (named["items"] as JsonArray ?? []).OfType<JsonObject>().ToDictionary(item => (long?)item["id"] ?? 0, item => (string?)item["label"] ?? "");
					data.Points = [.. data.Points.Select(point => long.TryParse(point.Label, out var id) && names.TryGetValue(id, out var name) ? (name, point.Value) : point)];
				}
			}

			data.Groups = data.Points.Count;
		}
		else if (Kind == "Histogram") {
			var result = await CallAsync("db.query", new JsonObject { ["sql"] = $"SELECT {Q(by)} FROM {Q(table.Name)} WHERE {Q(by)} IS NOT NULL", ["limit"] = 50000 });

			if (version != chartVersion) {
				return;
			}

			var values = (result["rows"] as JsonArray ?? []).OfType<JsonArray>().Select(row => Number(row[0])).ToList();
			data.Title = $"How {by} is spread over {table.Name}";
			data.Points = Bins(values, Math.Clamp(top, 2, 60));
			data.Groups = values.Count;
		}
		else {
			if (valueName is null || table.Column(valueName) is null) {
				chartData = null;
				chartCanvas.Children.Clear();
				chartNote.Text = "A scatter chart needs two number columns.";
				return;
			}

			var result = await CallAsync("db.query", new JsonObject { ["sql"] = $"SELECT {Q(by)}, {Q(valueName)} FROM {Q(table.Name)} WHERE {Q(by)} IS NOT NULL AND {Q(valueName)} IS NOT NULL", ["limit"] = Math.Clamp(top, 10, 5000) });

			if (version != chartVersion) {
				return;
			}

			data.Pairs = [.. (result["rows"] as JsonArray ?? []).OfType<JsonArray>().Select(row => (Number(row[0]), Number(row[1])))];
			data.Title = $"{valueName} against {by}";
			data.Groups = data.Pairs.Count;
		}

		chartData = data;
		RenderChart(data);
	}

	private static double Number(JsonNode? node) {
		return node is JsonValue value && value.TryGetValue<double>(out var number) ? number : double.NaN;
	}

	// n equal-width ranges over the values, counted; each labelled with where it starts.
	private static List<(string Label, double Value)> Bins(List<double> values, int bins) {
		var clean = values.Where(double.IsFinite).ToList();

		if (clean.Count == 0) {
			return [];
		}

		double min = clean.Min(), max = clean.Max();

		if (min == max) {
			return [(Format(min), clean.Count)];
		}

		var width = (max - min) / bins;
		var counts = new double[bins];

		foreach (var value in clean) {
			counts[Math.Min(bins - 1, (int)((value - min) / width))]++;
		}

		return [.. counts.Select((count, i) => ($"{Format(min + i * width)} – {Format(min + (i + 1) * width)}", count))];
	}

	private static string Format(double value) {
		if (!double.IsFinite(value)) {
			return "";
		}

		var magnitude = Math.Abs(value);

		if (magnitude >= 1e6) {
			return (value / 1e6).ToString("0.##", CultureInfo.InvariantCulture) + "M";
		}

		if (magnitude >= 10000) {
			return (value / 1e3).ToString("0.#", CultureInfo.InvariantCulture) + "k";
		}

		return magnitude >= 100 || value == Math.Floor(value) ? value.ToString("#,0.##", CultureInfo.InvariantCulture) : value.ToString("0.##", CultureInfo.InvariantCulture);
	}

	// --- drawing ---------------------------------------------------------------------------------------------

	private static SolidColorBrush Hex(string hex) {
		var rgb = int.Parse(hex.TrimStart('#'), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
		return new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
	}

	private SolidColorBrush Series(int slot) => Hex((Host.Theme.IsDark ? SeriesDark : SeriesLight)[slot % 8]);

	private TextBlock Label(string text, double x, double y, double width = 0, bool right = false, bool center = false, bool muted = true, double size = 11) {
		var block = new TextBlock { Text = text, FontSize = size, Foreground = muted ? Host.Theme.Muted : Host.Theme.Text, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };

		if (width > 0) {
			block.Width = width;
			block.TextAlignment = right ? TextAlignment.Right : center ? TextAlignment.Center : TextAlignment.Left;
		}

		Canvas.SetLeft(block, x);
		Canvas.SetTop(block, y);
		chartCanvas.Children.Add(block);
		return block;
	}

	// A tick step that lands on round numbers, and the range it covers (always including zero).
	private static (double Low, double High, double Step) NiceRange(double min, double max) {
		var low = Math.Min(0, min);
		var high = Math.Max(0, max);

		if (high == low) {
			high = low + 1;
		}

		var rough = (high - low) / 5;
		var scale = Math.Pow(10, Math.Floor(Math.Log10(rough)));
		var normal = rough / scale;
		var step = (normal <= 1 ? 1 : normal <= 2 ? 2 : normal <= 2.5 ? 2.5 : normal <= 5 ? 5 : 10) * scale;
		return (Math.Floor(low / step) * step, Math.Ceiling(high / step) * step, step);
	}

	private void RenderChart(ChartData data) {
		chartCanvas.Children.Clear();
		var w = chartHost.ActualWidth;
		var h = chartHost.ActualHeight;
		chartNote.Text = data.Title;

		if (w < 120 || h < 100) {
			return;
		}

		if (data.Points.Count == 0 && data.Pairs.Count == 0) {
			Label("Nothing to chart: no rows with a value.", 16, 16, muted: true, size: 12);
			return;
		}

		switch (data.Kind) {
			case "Pie":
				DrawPie(data, w, h);
				break;

			case "Scatter":
				DrawScatter(data, w, h);
				break;

			case "Line":
				DrawLine(data, w, h);
				break;

			default:
				DrawBars(data, w, h);
				break;
		}

		var detail = data.Kind switch {
			"Histogram" => $"{data.Groups:N0} values in {data.Points.Count} ranges.",
			"Scatter" => $"{data.Groups:N0} points.",
			"Pie" => data.Other > 0 ? $"The biggest {data.Points.Count} of the groups; the rest is “Other”." : $"{data.Points.Count} groups.",
			"Bar" => $"The top {data.Points.Count} groups.",
			_ => $"{data.Points.Count} groups."
		};

		chartNote.Text = $"{data.Title}. {detail} Hover a mark for its value.";
	}

	// The frame of a chart with a vertical scale: gridlines and their numbers, and the zero line.
	private (double Left, double Top, double Width, double Height, Func<double, double> Y) Frame(double w, double h, double low, double high, double step, double bottomRoom) {
		var theme = Host.Theme;
		const double left = 52, top = 14, right = 14;
		var width = w - left - right;
		var height = h - top - bottomRoom;
		double Y(double value) => top + (high - value) / (high - low) * height;

		for (var tick = low; tick <= high + step / 1000; tick += step) {
			var y = Y(tick);

			var rule = new Line { X1 = left, X2 = left + width, Y1 = y, Y2 = y, Stroke = Math.Abs(tick) < step / 1000 ? theme.Muted : theme.Border, StrokeThickness = 1 };
			chartCanvas.Children.Add(rule);
			Label(Format(tick), 0, y - 8, left - 8, right: true);
		}

		return (left, top, width, height, Y);
	}

	private void DrawBars(ChartData data, double w, double h) {
		var theme = Host.Theme;
		var histogram = data.Kind == "Histogram";
		var values = data.Points.Select(point => point.Value).Where(double.IsFinite).ToList();
		var (low, high, step) = NiceRange(values.DefaultIfEmpty(0).Min(), values.DefaultIfEmpty(0).Max());
		var frame = Frame(w, h, low, high, step, bottomRoom: 34);
		var slot = frame.Width / Math.Max(1, data.Points.Count);
		var barWidth = histogram ? Math.Max(2, slot - 2) : Math.Min(56, Math.Max(3, slot * 0.7));
		var zero = frame.Y(0);
		var labelEvery = (int)Math.Ceiling(46 / Math.Max(1, slot));

		for (var i = 0; i < data.Points.Count; i++) {
			var (label, value) = data.Points[i];

			if (!double.IsFinite(value)) {
				continue;
			}

			var x = frame.Left + i * slot + (slot - barWidth) / 2;
			var y = frame.Y(value);
			var top = Math.Min(y, zero);
			var bar = new Border {
				Width = barWidth,
				Height = Math.Max(1, Math.Abs(zero - y)),
				Background = Series(0),
				CornerRadius = value >= 0 ? new CornerRadius(4, 4, 0, 0) : new CornerRadius(0, 0, 4, 4)
			};

			ToolTipService.SetToolTip(bar, $"{label}: {Format(value)}");
			Canvas.SetLeft(bar, x);
			Canvas.SetTop(bar, top);
			chartCanvas.Children.Add(bar);

			if (data.Points.Count <= 10 && barWidth >= 26) {
				Label(Format(value), x - 10, value >= 0 ? top - 16 : top + bar.Height + 2, barWidth + 20, center: true, muted: false);
			}

			if (i % labelEvery == 0) {
				var room = Math.Max(slot * labelEvery, 40);
				Label(label, frame.Left + i * slot + slot / 2 - room / 2, h - 28, room, center: true);
			}
		}
	}

	private void DrawLine(ChartData data, double w, double h) {
		var theme = Host.Theme;
		var values = data.Points.Select(point => point.Value).Where(double.IsFinite).ToList();
		var (low, high, step) = NiceRange(values.DefaultIfEmpty(0).Min(), values.DefaultIfEmpty(0).Max());
		var frame = Frame(w, h, low, high, step, bottomRoom: 34);
		var count = data.Points.Count;
		var slot = frame.Width / Math.Max(1, count);
		var line = new Polyline { Stroke = Series(0), StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
		var points = new PointCollection();
		var labelEvery = (int)Math.Ceiling(60 / Math.Max(1, slot));
		var maxAt = -1;

		for (var i = 0; i < data.Points.Count; i++) {
			if (double.IsFinite(data.Points[i].Value) && (maxAt < 0 || data.Points[i].Value > data.Points[maxAt].Value)) {
				maxAt = i;
			}
		}

		for (var i = 0; i < count; i++) {
			if (double.IsFinite(data.Points[i].Value)) {
				points.Add(new Point(frame.Left + i * slot + slot / 2, frame.Y(data.Points[i].Value)));
			}
		}

		line.Points = points;
		chartCanvas.Children.Add(line);

		for (var i = 0; i < count; i++) {
			var (label, value) = data.Points[i];

			if (!double.IsFinite(value)) {
				continue;
			}

			var x = frame.Left + i * slot + slot / 2;
			var y = frame.Y(value);
			var marker = new Ellipse { Width = 8, Height = 8, Fill = Series(0), Stroke = theme.Surface, StrokeThickness = 2 };
			ToolTipService.SetToolTip(marker, $"{label}: {Format(value)}");
			Canvas.SetLeft(marker, x - 4);
			Canvas.SetTop(marker, y - 4);
			chartCanvas.Children.Add(marker);

			// Only the highest and the last point are written out.
			if (i == maxAt || i == count - 1) {
				Label(Format(value), x - 30, y - 20, 60, center: true, muted: false);
			}

			if (i % labelEvery == 0) {
				Label(label, x - 30, h - 28, 60, center: true);
			}
		}
	}

	private void DrawScatter(ChartData data, double w, double h) {
		var theme = Host.Theme;
		double xMin = data.Pairs.Min(pair => pair.X), xMax = data.Pairs.Max(pair => pair.X);
		var (yLow, yHigh, yStep) = NiceRange(data.Pairs.Min(pair => pair.Y), data.Pairs.Max(pair => pair.Y));
		var frame = Frame(w, h, yLow, yHigh, yStep, bottomRoom: 34);
		var (xLow, xHigh, xStep) = NiceRange(xMin, xMax);
		xLow = Math.Min(xLow, xMin >= 0 ? 0 : xLow);
		double X(double value) => frame.Left + (value - xLow) / (xHigh - xLow) * frame.Width;

		for (var tick = xLow; tick <= xHigh + xStep / 1000; tick += xStep) {
			Label(Format(tick), X(tick) - 30, h - 28, 60, center: true);
		}

		foreach (var (x, y) in data.Pairs) {
			var dot = new Ellipse { Width = 9, Height = 9, Fill = Series(0), Opacity = 0.75, Stroke = theme.Surface, StrokeThickness = 2 };
			ToolTipService.SetToolTip(dot, $"{data.XName} {Format(x)}, {data.YName} {Format(y)}");
			Canvas.SetLeft(dot, X(x) - 4.5);
			Canvas.SetTop(dot, frame.Y(y) - 4.5);
			chartCanvas.Children.Add(dot);
		}

		Label(data.XName, frame.Left + frame.Width - 150, h - 14, 150, right: true, size: 10);
		Label(data.YName, 4, 0, 120, size: 10);
	}

	private void DrawPie(ChartData data, double w, double h) {
		var theme = Host.Theme;
		var slices = data.Points.Where(point => double.IsFinite(point.Value) && point.Value > 0).ToList();
		var all = slices.Select((point, i) => (point.Label, point.Value, Brush: (Brush)Series(i))).ToList();

		if (data.Other > 0) {
			all.Add(("Other", data.Other, theme.Muted));
		}

		var total = all.Sum(slice => slice.Value);

		if (total <= 0) {
			Label("Nothing to chart: every group is empty.", 16, 16, muted: true, size: 12);
			return;
		}

		var legendWidth = Math.Min(230, w * 0.4);
		var size = Math.Min(w - legendWidth - 24, h - 24);

		if (size < 80) {
			size = Math.Min(w - 24, h - 24);
			legendWidth = 0;
		}

		var outer = size / 2;
		var inner = outer * 0.58;
		double cx = 12 + outer, cy = h / 2;
		var angle = 0.0;

		foreach (var (label, value, brush) in all) {
			var sweep = Math.Min(value / total * 2 * Math.PI, 2 * Math.PI - 0.0002);
			var path = SlicePath(cx, cy, outer, inner, angle, angle + sweep, brush, theme.Surface);
			ToolTipService.SetToolTip(path, $"{label}: {Format(value)} ({value / total:P0})");
			chartCanvas.Children.Add(path);
			angle += sweep;
		}

		Label(Format(total), cx - inner, cy - 16, inner * 2, center: true, muted: false, size: 18);
		Label(data.YName.Length > 0 ? data.YName : "rows", cx - inner, cy + 8, inner * 2, center: true);

		if (legendWidth == 0) {
			return;
		}

		var legend = new StackPanel { Spacing = 4, Width = legendWidth };

		foreach (var (label, value, brush) in all) {
			var row = new Grid { ColumnSpacing = 6 };
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			var swatch = new Rectangle { Width = 10, Height = 10, RadiusX = 2, RadiusY = 2, Fill = brush, VerticalAlignment = VerticalAlignment.Center };
			var name = new TextBlock { Text = label, FontSize = 12, Foreground = theme.Text, TextTrimming = TextTrimming.CharacterEllipsis };
			var share = new TextBlock { Text = $"{value / total:P0}", FontSize = 12, Foreground = theme.Muted };
			Grid.SetColumn(name, 1);
			Grid.SetColumn(share, 2);
			row.Children.Add(swatch);
			row.Children.Add(name);
			row.Children.Add(share);
			ToolTipService.SetToolTip(row, $"{label}: {Format(value)}");
			legend.Children.Add(row);
		}

		Canvas.SetLeft(legend, w - legendWidth - 12);
		Canvas.SetTop(legend, Math.Max(8, cy - Math.Min(h / 2 - 8, all.Count * 13)));
		chartCanvas.Children.Add(legend);
	}

	// A ring segment from a0 to a1 (radians, clockwise from the top), with a gap in the surface colour round it.
	private static Microsoft.UI.Xaml.Shapes.Path SlicePath(double cx, double cy, double outer, double inner, double a0, double a1, Brush fill, Brush surface) {
		Point At(double radius, double angle) => new(cx + radius * Math.Sin(angle), cy - radius * Math.Cos(angle));

		var large = a1 - a0 > Math.PI;
		var figure = new PathFigure { StartPoint = At(outer, a0), IsClosed = true };
		figure.Segments.Add(new ArcSegment { Point = At(outer, a1), Size = new Size(outer, outer), SweepDirection = SweepDirection.Clockwise, IsLargeArc = large });
		figure.Segments.Add(new LineSegment { Point = At(inner, a1) });
		figure.Segments.Add(new ArcSegment { Point = At(inner, a0), Size = new Size(inner, inner), SweepDirection = SweepDirection.Counterclockwise, IsLargeArc = large });
		var geometry = new PathGeometry();
		geometry.Figures.Add(figure);
		return new Microsoft.UI.Xaml.Shapes.Path { Data = geometry, Fill = fill, Stroke = surface, StrokeThickness = 2 };
	}
}
