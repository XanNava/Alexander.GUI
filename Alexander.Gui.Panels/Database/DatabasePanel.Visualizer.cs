using System.Numerics;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

using Windows.Foundation;

namespace Alexander.Gui.Panels.Database;

// The Visualizer tab: the tables as a bubble web - the relation fan. The root table is in the middle;
// each table connected to it is a bubble on a line from it; each of those fans its own connected
// tables the same way (FanLayout does the placing, with RadialLayout):
//   * A bubble is a table (its name and how many rows). A line is a reference: the arrow ends at the
//     table that is pointed at, the line says which column does the pointing. Dashed lines are other
//     references between tables that are both in the fan.
//   * The dot on top of every bubble is a + : it lists the tables not in the fan yet (the ones this
//     table is connected to first) and adds the one you pick to this bubble's fan.
//   * Click a bubble to make its table the one the tabs show; double-click to open it in the Table tab;
//     right-click for Make root, Add its connections, Remove. Root, Expand all, Reset, – + Fit choose
//     what's in the fan and how big it is. The fan is kept for each database.
//   * The +/- under a bubble opens it out or shrinks it; a table whose rows have databases of their own (the
//     Alexander database's Panels and Workers) fans a small bubble for each - the sub graphs, a worker's opening
//     out into what its steps returned, in the version picked: DatabasePanel.SubGraphs.cs, FanSubGraphs.cs.
//   * Bubbles never overlap: FanLayout lengthens the lines of a parent whose bubbles would touch.
public sealed partial class DatabasePanel {
	private ComboBox fanRoot = null!;
	private Button fanExpand = null!;
	private Button fanReset = null!;
	private Button fanZoomOut = null!;
	private Button fanZoomIn = null!;
	private Button fanFit = null!;
	private ScrollViewer fanScroll = null!;
	private Canvas fanCanvas = null!;
	private TextBlock fanNote = null!;
	private bool updatingFan;
	private readonly Dictionary<string, Ellipse> fanBubbles = new(StringComparer.OrdinalIgnoreCase);

	private void AttachVisualizer() {
		fanRoot = Part<ComboBox>("FanRoot");
		fanExpand = Part<Button>("FanExpand");
		fanReset = Part<Button>("FanReset");
		fanZoomOut = Part<Button>("FanZoomOut");
		fanZoomIn = Part<Button>("FanZoomIn");
		fanFit = Part<Button>("FanFit");
		fanScroll = Part<ScrollViewer>("FanScroll");
		fanCanvas = Part<Canvas>("FanCanvas");
		fanNote = Part<TextBlock>("FanNote");

		fanRoot.SelectionChanged += (_, _) => {
			if (!updatingFan && fanRoot.SelectedItem is string root) {
				ResetFan(root);
				RenderFan();
			}
		};

		fanExpand.Click += (_, _) => {
			ExpandFan();
			RenderFan();
		};

		fanReset.Click += (_, _) => {
			ResetFan(Fan().FirstOrDefault()?.Table ?? currentTable ?? "");
			RenderFan();
		};

		fanScroll.SizeChanged += (_, _) => {
			if (tab == "visualizer" && info?.Exists == true) {
				RenderFan();
			}
		};

		fanZoomOut.Click += (_, _) => Zoom(1 / 1.2);
		fanZoomIn.Click += (_, _) => Zoom(1.2);
		fanFit.Click += (_, _) => FitFan();
	}

	private IEnumerable<Control> VisualizerControlsList() => [fanRoot, fanExpand, fanReset, fanZoomOut, fanZoomIn, fanFit];

	private void StyleVisualizer() {
		fanScroll.BorderBrush = Host.Theme.Border;
		fanScroll.Background = Host.Theme.Surface;
		fanNote.Foreground = Host.Theme.Muted;
	}

	private void Zoom(double factor) {
		state.Unit = Math.Clamp(state.Unit * factor, 60, 260);
		Save();
		RenderFan();
	}

	// --- what's in the fan ----------------------------------------------------------------------------------

	// The tables a table is connected to, either way round (it points at them, or they point at it).
	private List<string> Neighbours(string table) {
		var found = new List<string>();

		foreach (var relation in info?.Relations ?? []) {
			var other = relation.From.Equals(table, StringComparison.OrdinalIgnoreCase) ? relation.To
				: relation.To.Equals(table, StringComparison.OrdinalIgnoreCase) ? relation.From
				: null;

			if (other is not null && !other.Equals(table, StringComparison.OrdinalIgnoreCase) && !found.Contains(other, StringComparer.OrdinalIgnoreCase)) {
				found.Add(other);
			}
		}

		return found;
	}

	// The references between two tables, as "column" for each (pointer in either of them).
	private List<RelationInfo> Between(string a, string b) {
		return [.. (info?.Relations ?? []).Where(relation =>
			(relation.From.Equals(a, StringComparison.OrdinalIgnoreCase) && relation.To.Equals(b, StringComparison.OrdinalIgnoreCase))
			|| (relation.From.Equals(b, StringComparison.OrdinalIgnoreCase) && relation.To.Equals(a, StringComparison.OrdinalIgnoreCase)))];
	}

	private List<FanNode> Fan() {
		if (file is not null && state.Fans.TryGetValue(file, out var known) && known.Count > 0) {
			return known;
		}

		ResetFan(DefaultFanRoot());
		return file is not null && state.Fans.TryGetValue(file, out var made) ? made : [];
	}

	// Just the root and the tables connected to it.
	private void ResetFan(string root) {
		if (file is null || root.Length == 0) {
			return;
		}

		var nodes = new List<FanNode> { new() { Table = info?.Table(root)?.Name ?? root } };
		nodes.AddRange(Neighbours(root).Select(table => new FanNode { Table = table, Parent = nodes[0].Table }));
		state.Fans[file] = nodes;
		Save();
	}

	// Every table that connects to the fan, level by level (each hangs from the one it was found from).
	private void ExpandFan() {
		var fan = Fan();
		var inFan = new HashSet<string>(fan.Select(node => node.Table), StringComparer.OrdinalIgnoreCase);

		for (var i = 0; i < fan.Count; i++) {
			foreach (var neighbour in Neighbours(fan[i].Table).Where(inFan.Add)) {
				fan.Add(new FanNode { Table = neighbour, Parent = fan[i].Table });
			}
		}

		Save();
	}

	private void AddToFan(string parent, string table) {
		var fan = Fan();

		if (!fan.Any(node => node.Table.Equals(table, StringComparison.OrdinalIgnoreCase))) {
			fan.Add(new FanNode { Table = table, Parent = parent });
			Save();
		}

		RenderFan();
	}

	private void AddConnections(string table) {
		var fan = Fan();

		foreach (var neighbour in Neighbours(table).Where(name => !fan.Any(node => node.Table.Equals(name, StringComparison.OrdinalIgnoreCase)))) {
			fan.Add(new FanNode { Table = neighbour, Parent = table });
		}

		Save();
		RenderFan();
	}

	// Takes a table out of the fan, with everything that hangs from it.
	private void RemoveFromFan(string table) {
		var fan = Fan();
		var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { table };

		for (var again = true; again;) {
			again = false;

			foreach (var node in fan.Where(node => node.Parent is not null && gone.Contains(node.Parent) && !gone.Contains(node.Table))) {
				gone.Add(node.Table);
				again = true;
			}
		}

		fan.RemoveAll(node => gone.Contains(node.Table) && !node.Table.Equals(fan[0].Table, StringComparison.OrdinalIgnoreCase));
		Save();
		RenderFan();
	}

	// After the tables changed: tables that are gone leave the fan (with what hung from them).
	private void PruneFan() {
		if (file is null || info is null || !state.Fans.TryGetValue(file, out var fan)) {
			return;
		}

		var kept = new List<FanNode>();
		var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var node in fan) {
			if (info.Table(node.Table) is not { } table || (node.Parent is not null && !names.Contains(node.Parent))) {
				continue;
			}

			if (kept.Count == 0 && node.Parent is not null) {
				break;
			}

			kept.Add(new FanNode { Table = table.Name, Parent = node.Parent is null ? null : info.Table(node.Parent)?.Name });
			names.Add(table.Name);
		}

		if (kept.Count == 0) {
			state.Fans.Remove(file);
		}
		else {
			state.Fans[file] = kept;
		}
	}

	// The fan opened on one reference (from the References tab): both its tables in it.
	private void RevealRelationInFan(string from, string to) {
		if (!Fan().Any(node => node.Table.Equals(from, StringComparison.OrdinalIgnoreCase))) {
			ResetFan(from);
		}

		var fan = Fan();

		if (!fan.Any(node => node.Table.Equals(to, StringComparison.OrdinalIgnoreCase))) {
			fan.Add(new FanNode { Table = to, Parent = from });
			Save();
		}

		ShowTab("visualizer");
	}

	// --- drawing the fan --------------------------------------------------------------------------------------

	private static float Diameter(double unit) => (float)Math.Clamp(unit * 0.62, 64, 120);

	// The bubbles to place: the fan's tables (each Diameter wide), then their sub bubbles (smaller: SubDiameter).
	private List<FanItem> FanItems(List<FanNode> fan, float unit, IReadOnlyList<SubNode> subs) {
		var radius = Diameter(unit) / 2;
		List<FanItem> items = [.. fan.Select(node => new FanItem(node.Table, node.Parent, radius))];
		items.AddRange(subs.Select(sub => new FanItem(sub.Id, sub.Parent, SubDiameter(sub.Kind, unit) / 2)));
		return items;
	}

	private void FitFan() {
		var fan = Fan();
		var subs = SubNodes(fan);
		var viewW = Math.Max(200, fanScroll.ActualWidth - 8);
		var viewH = Math.Max(150, fanScroll.ActualHeight - 8);
		var stagger = Setting("stagger") != "off";
		var best = 60.0;

		// A big graph (many sub bubbles) is tried in bigger steps: every try places all of them.
		var stepBy = fan.Count + subs.Count > 150 ? 20 : 5;

		for (var unit = 260.0; unit >= 60; unit -= stepBy) {
			var placed = FanLayout.Compute(FanItems(fan, (float)unit, subs), (float)unit, stagger);
			var (left, top, right, bottom) = FanLayout.Bounds(placed, 44);
			best = unit;

			if (right - left <= viewW && bottom - top <= viewH) {
				break;
			}
		}

		state.Unit = best;
		Save();
		RenderFan();
	}

	private void RenderFan() {
		fanCanvas.Children.Clear();
		fanBubbles.Clear();

		if (info is null || info.Tables.Count == 0) {
			fanNote.Text = "This database has no tables yet: add one with + Table, then point columns at other tables to see them here.";
			return;
		}

		var theme = Host.Theme;
		var fan = Fan();

		if (fan.Count == 0) {
			return;
		}

		updatingFan = true;
		fanRoot.ItemsSource = info.Tables.Select(table => table.Name).ToList();
		fanRoot.SelectedItem = fan[0].Table;
		updatingFan = false;

		var unit = (float)state.Unit;
		var subList = SubNodes(fan);
		var subs = subList.ToDictionary(sub => sub.Id, StringComparer.OrdinalIgnoreCase);
		var placed = FanLayout.Compute(FanItems(fan, unit, subList), unit, Setting("stagger") != "off");
		var diameter = Diameter(unit);
		var radius = diameter / 2;
		var (left, top, right, bottom) = FanLayout.Bounds(placed, 44);
		var contentW = right - left + 40;
		var contentH = bottom - top + 40;
		var width = Math.Max(contentW, fanScroll.ActualWidth - 4);
		var height = Math.Max(contentH, fanScroll.ActualHeight - 4);
		var shift = new Vector2((float)((width - (right - left)) / 2 - left), (float)((height - (bottom - top)) / 2 - top));
		var at = placed.ToDictionary(placement => placement.Table, placement => placement.Position + shift, StringComparer.OrdinalIgnoreCase);
		fanCanvas.Width = width;
		fanCanvas.Height = height;

		var inFan = new HashSet<string>(placed.Select(placement => placement.Table), StringComparer.OrdinalIgnoreCase);
		var drawn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		// Every bubble (for the labels to keep clear of), and the labels placed so far.
		var circles = placed.Select(placement => (at[placement.Table], placement.Radius)).ToList();
		var taken = new List<LabelBox>();

		// Lines first (so the bubbles cover their ends): each parent to each child.
		foreach (var placement in placed.Where(placement => placement.Parent is not null)) {
			var parent = placement.Parent!;

			// A sub bubble hangs from its bubble on a thin plain line (no reference, so no arrow or name).
			if (subs.ContainsKey(placement.Table)) {
				SubEdge(at[parent], at[placement.Table]);
				continue;
			}

			var references = Between(parent, placement.Table);
			Edge(parent, at[parent], placement.Table, at[placement.Table], radius, references, dashed: references.Count == 0, label: true, circles: circles, taken: taken);
			drawn.Add(Key(parent, placement.Table));
		}

		// Other references between tables that are both in the fan.
		foreach (var relation in info.Relations.Where(relation => inFan.Contains(relation.From) && inFan.Contains(relation.To) && !relation.From.Equals(relation.To, StringComparison.OrdinalIgnoreCase))) {
			if (drawn.Add(Key(relation.From, relation.To))) {
				Edge(relation.From, at[relation.From], relation.To, at[relation.To], radius, Between(relation.From, relation.To), dashed: true, label: false);
			}
		}

		foreach (var placement in placed) {
			if (subs.TryGetValue(placement.Table, out var sub)) {
				SubBubble(sub, at[placement.Table], SubDiameter(sub.Kind, unit));
			}
			else {
				Bubble(placement, at[placement.Table], diameter, root: placement.Parent is null);
			}
		}

		var root = fan[0].Table;
		fanNote.Text = $"Root: {root}. {fan.Count} of {info.Tables.Count} tables shown. A line is a reference (the arrow ends at the table that's pointed at; the name is the column that points); dashed ones are other references between tables in the fan. "
			+ "Click a bubble to pick its table, double-click to open it, right-click for more; the + on top makes a new table linked to that bubble (right-click the + to add one that exists already). "
			+ "The +/– under a bubble opens it out (the tables connected to it, or its sub graphs) or shrinks it back."
			+ (subs.Count > 0 || fan.Any(node => SubCount(node.Table) > 0)
				? " The small bubbles are sub graphs: a panel's or a worker's own database (double-click opens it). A worker opens out into what each of its steps returned (red: it failed), a step into its todos and questions, and ◂ v3 ▸ on an open worker picks which version of it is shown."
				: "");
	}

	private static string Key(string a, string b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase) < 0 ? $"{a}|{b}" : $"{b}|{a}";

	// A line from one bubble's middle to another's, with an arrow for each reference (ending at the
	// table that is pointed at) and, on request, the columns' names halfway.
	private void Edge(string nameA, Vector2 from, string nameB, Vector2 to, float radius, List<RelationInfo> references, bool dashed, bool label, IReadOnlyList<(Vector2 Centre, float Radius)>? circles = null, List<LabelBox>? taken = null) {
		var theme = Host.Theme;
		var line = new Line { X1 = from.X, Y1 = from.Y, X2 = to.X, Y2 = to.Y, Stroke = theme.Muted, StrokeThickness = dashed ? 1.25 : 2, Opacity = dashed ? 0.7 : 0.9 };

		if (dashed) {
			line.StrokeDashArray = [4, 4];
		}

		fanCanvas.Children.Add(line);
		var direction = to - from;

		if (direction.Length() < 1) {
			return;
		}

		direction = Vector2.Normalize(direction);

		foreach (var relation in references) {
			var towardsB = relation.To.Equals(nameB, StringComparison.OrdinalIgnoreCase);
			var tip = towardsB ? to - direction * radius : from + direction * radius;
			var back = towardsB ? -direction : direction;
			var side = new Vector2(-back.Y, back.X);

			var head = new Polygon {
				Fill = theme.Muted,
				Points = [new Point(tip.X, tip.Y), new Point(tip.X + back.X * 11 + side.X * 5, tip.Y + back.Y * 11 + side.Y * 5), new Point(tip.X + back.X * 11 - side.X * 5, tip.Y + back.Y * 11 - side.Y * 5)]
			};

			ToolTipService.SetToolTip(head, $"{relation.From}.{relation.Column} → {relation.To}");
			fanCanvas.Children.Add(head);
		}

		if (!label) {
			return;
		}

		var text = references.Count == 0 ? "no reference" : string.Join(", ", references.Select(relation => relation.Column));

		// The text stands off the line on an underline of its own, joined to the line by a 45 degree leader (FanLabels).
		var ink = LabelBrush();

		var words = new TextBlock {
			Text = text,
			FontSize = 11,
			FontWeight = FontWeights.SemiBold,
			Foreground = ink,
			Padding = new Thickness(2, 0, 2, 1),
			FontStyle = references.Count == 0 ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal
		};

		words.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
		var size = new Vector2(words.DesiredSize.Width > 1 ? (float)words.DesiredSize.Width : text.Length * 6.5f + 4, words.DesiredSize.Height > 1 ? (float)words.DesiredSize.Height : 15f);
		var place = FanLabels.Place(from, to, radius, radius, size, circles ?? [], taken ?? []);

		fanCanvas.Children.Add(new Line { X1 = place.Anchor.X, Y1 = place.Anchor.Y, X2 = place.Elbow.X, Y2 = place.Elbow.Y, Stroke = ink, StrokeThickness = 1.5 });
		fanCanvas.Children.Add(new Line { X1 = place.Elbow.X, Y1 = place.Elbow.Y, X2 = place.End.X, Y2 = place.End.Y, Stroke = ink, StrokeThickness = 1.5 });
		Canvas.SetLeft(words, place.Text.X);
		Canvas.SetTop(words, place.Text.Y);
		fanCanvas.Children.Add(words);
	}

	// The colour of the words on the lines: stands out from the bubbles' own text and the muted lines, light or dark.
	private SolidColorBrush LabelBrush() {
		return new SolidColorBrush(Host.Theme.IsDark ? Windows.UI.Color.FromArgb(255, 255, 214, 102) : Windows.UI.Color.FromArgb(255, 150, 70, 0));
	}

	private void Bubble(FanPlacement placement, Vector2 centre, float diameter, bool root) {
		var theme = Host.Theme;
		var table = info?.Table(placement.Table);
		var selected = placement.Table.Equals(currentTable, StringComparison.OrdinalIgnoreCase);
		var face = new Ellipse {
			Width = diameter,
			Height = diameter,
			Fill = theme.Surface,
			Stroke = selected || root ? theme.Accent : theme.Muted,
			StrokeThickness = root ? 3.5 : selected ? 3 : 1.5
		};

		fanBubbles[placement.Table] = face;

		var name = new TextBlock {
			Text = placement.Table,
			FontWeight = FontWeights.SemiBold,
			FontSize = diameter >= 90 ? 14 : 12,
			TextAlignment = TextAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis,
			MaxWidth = diameter * 0.82,
			Foreground = theme.Text
		};

		var rows = new TextBlock {
			Text = root ? $"{table?.Rows:N0} rows · root" : $"{table?.Rows:N0} rows",
			FontSize = 10,
			TextAlignment = TextAlignment.Center,
			Foreground = theme.Muted
		};

		var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 1 };
		words.Children.Add(name);
		words.Children.Add(rows);

		var bubble = new Grid { Width = diameter, Height = diameter, Background = theme.Transparent };
		bubble.Children.Add(face);
		bubble.Children.Add(words);
		ToolTipService.SetToolTip(bubble, $"{placement.Table}: {table?.Rows:N0} rows, {table?.Columns.Count} columns");
		Canvas.SetLeft(bubble, centre.X - diameter / 2);
		Canvas.SetTop(bubble, centre.Y - diameter / 2);
		fanCanvas.Children.Add(bubble);

		var tableName = placement.Table;

		// One tap picks the table (in place: a re-draw would lose the second tap of a double-click).
		bubble.Tapped += (_, _) => {
			PickTable(tableName);
			Highlight();
		};

		bubble.DoubleTapped += (_, e) => {
			e.Handled = true;
			Do(() => OpenRowAsync(tableName, null), "Opening the table");
		};

		bubble.RightTapped += (_, e) => {
			e.Handled = true;
			BubbleMenu(tableName, root).ShowAt(bubble, e.GetPosition(bubble));
		};

		// The dot on top: + makes a new table linked to this one (right-click: add a table that exists already).
		const double dot = 22;
		var plus = new Border {
			Width = dot,
			Height = dot,
			CornerRadius = new CornerRadius(dot / 2),
			Background = theme.Surface,
			BorderBrush = theme.Accent,
			BorderThickness = new Thickness(2),
			Child = new TextBlock { Text = "+", FontWeight = FontWeights.Bold, FontSize = 14, Foreground = theme.Accent, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -2, 0, 0) }
		};

		ToolTipService.SetToolTip(plus, $"New table linked to {tableName} (right-click: add an existing table to its fan)");
		Canvas.SetLeft(plus, centre.X - dot / 2);
		Canvas.SetTop(plus, centre.Y - diameter / 2 - dot / 2);
		fanCanvas.Children.Add(plus);

		plus.Tapped += (_, e) => {
			e.Handled = true;
			Do(() => DesignTableAsync(null, tableName), "Adding the table");
		};

		plus.RightTapped += (_, e) => {
			e.Handled = true;
			AddMenu(tableName).ShowAt(plus);
		};

		// The +/- under it: opens the bubble out (its connected tables, its sub graphs) or shrinks it back.
		if (TableToggle(tableName) is { } toggle) {
			AddToggle(centre, diameter, toggle.Glyph, toggle.Text, toggle.Click);
		}
	}

	// Makes a table the one the tabs show, without redrawing anything.
	private void PickTable(string name) {
		if (name.Equals(currentTable, StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		currentTable = name;
		state.Table = name;
		rowOffset = 0;
		sortColumn = null;
		sortDescending = false;
		selectedIds.Clear();
		Save();
		updatingBox = true;
		tableBox.SelectedItem = name;
		updatingBox = false;
		UpdateButtons();
	}

	private void Highlight() {
		var root = Fan().FirstOrDefault()?.Table;

		foreach (var (name, face) in fanBubbles) {
			var isRoot = name.Equals(root, StringComparison.OrdinalIgnoreCase);
			var selected = name.Equals(currentTable, StringComparison.OrdinalIgnoreCase);
			face.Stroke = selected || isRoot ? Host.Theme.Accent : Host.Theme.Muted;
			face.StrokeThickness = isRoot ? 3.5 : selected ? 3 : 1.5;
		}
	}

	// Right-click on a bubble's +: tables that exist but aren't in the fan, the ones connected to this table first.
	private MenuFlyout AddMenu(string parent) {
		var menu = new MenuFlyout();
		var fan = Fan();
		var rest = (info?.Tables ?? []).Select(table => table.Name).Where(name => !fan.Any(node => node.Table.Equals(name, StringComparison.OrdinalIgnoreCase))).ToList();
		var related = rest.Where(name => Between(parent, name).Count > 0).ToList();
		var others = rest.Except(related).ToList();

		if (rest.Count == 0) {
			menu.Items.Add(new MenuFlyoutItem { Text = "Every table is in the fan already", IsEnabled = false });
			return menu;
		}

		foreach (var name in related) {
			var columns = string.Join(", ", Between(parent, name).Select(relation => $"{relation.From}.{relation.Column}"));
			menu.Items.Add(MenuItem($"{name}   ({columns})", () => AddToFan(parent, name)));
		}

		if (related.Count > 0 && others.Count > 0) {
			menu.Items.Add(new MenuFlyoutSeparator());
		}

		foreach (var name in others) {
			menu.Items.Add(MenuItem($"{name}   (no reference to {parent})", () => AddToFan(parent, name)));
		}

		return menu;
	}

	private MenuFlyout BubbleMenu(string table, bool root) {
		var menu = new MenuFlyout();
		menu.Items.Add(MenuItem("New table linked to it…", () => Do(() => DesignTableAsync(null, table), "Adding the table")));
		menu.Items.Add(new MenuFlyoutSeparator());
		menu.Items.Add(MenuItem("Open table", () => Do(() => OpenRowAsync(table, null), "Opening the table")));

		if (TableToggle(table) is { } toggle) {
			menu.Items.Add(MenuItem(toggle.Glyph == "+" ? "Expand" : "Shrink", toggle.Click));
		}

		menu.Items.Add(MenuItem("Make root", () => {
			ResetFan(table);
			RenderFan();
		}));
		menu.Items.Add(MenuItem("Add its connected tables", () => AddConnections(table)));

		var remove = MenuItem("Remove from the fan", () => RemoveFromFan(table));
		remove.IsEnabled = !root;
		menu.Items.Add(remove);
		return menu;
	}

	private static MenuFlyoutItem MenuItem(string text, Action click) {
		var item = new MenuFlyoutItem { Text = text };
		item.Click += (_, _) => click();
		return item;
	}
}
