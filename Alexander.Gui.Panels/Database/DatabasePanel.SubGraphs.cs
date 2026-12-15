using System.Numerics;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Alexander.Gui.Panels.Database;

// The Visualizer's sub graphs and its +/- toggles.
//   * A table whose rows each have a database of their own fans one small bubble for each (in the Alexander database:
//     Panels -> one for each panel, Workers -> one for each worker). They are drawn every time from the Alexander
//     database's own tables, not kept in the fan.
//   * A worker's bubble opens out into what it returned in one of its versions: a bubble for each step that returned
//     something (red when it failed), and under a step one for each todo, question, download and file. The
//     "< v3 >" on an open worker picks the version (the worker's own database keeps every version's return).
//   * The +/- under a bubble opens it out or shrinks it: for a table it adds the tables connected to it, or takes the
//     ones hanging from it away; for a table with sub graphs, a worker or a step it shows or hides what hangs from it.
//     Panels and Workers start open, everything else closed; what was flipped is kept for each database.
//   * Single-click a sub bubble for what it is; double-click (or right-click) opens its database.
public sealed partial class DatabasePanel {
	private const int MostSteps = 60;
	private const int MostItems = 12;

	private readonly Dictionary<string, (DateTime Stamp, long Length, DbSummary? Value)> summaryCache = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, (DateTime Stamp, long Length, WorkerGraph? Value)> graphCache = new(StringComparer.OrdinalIgnoreCase);

	// A database file read again only when it changed.
	private static T? Cached<T>(Dictionary<string, (DateTime Stamp, long Length, T? Value)> cache, string path, Func<string, T?> read) where T : class {
		try {
			var stat = new FileInfo(path);

			if (!stat.Exists) {
				cache.Remove(path);
				return null;
			}

			if (cache.TryGetValue(path, out var known) && known.Stamp == stat.LastWriteTimeUtc && known.Length == stat.Length) {
				return known.Value;
			}

			var value = read(path);
			cache[path] = (stat.LastWriteTimeUtc, stat.Length, value);
			return value;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return null;
		}
	}

	private static string HolderId(string table) => "sub:" + table;

	private static string DbId(string path) => "db:" + path;

	private static string Shorten(string? text, int length) {
		var line = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
		return line.Length <= length ? line : line[..(length - 1)] + "…";
	}

	// --- open and closed ------------------------------------------------------------------------------------

	// Whether a bubble is open: how it starts, unless it was flipped (with its +/-).
	private bool IsOpen(string id, bool openAtFirst) {
		var flipped = file is not null && state.Flipped.TryGetValue(file, out var list) && list.Contains(id, StringComparer.OrdinalIgnoreCase);
		return openAtFirst != flipped;
	}

	private void Flip(string id) {
		if (file is null) {
			return;
		}

		if (!state.Flipped.TryGetValue(file, out var list)) {
			state.Flipped[file] = list = [];
		}

		var at = list.FindIndex(known => known.Equals(id, StringComparison.OrdinalIgnoreCase));

		if (at >= 0) {
			list.RemoveAt(at);
		}
		else {
			list.Add(id);

			// Ids of workers that are gone stay behind otherwise.
			if (list.Count > 400) {
				list.RemoveRange(0, list.Count - 400);
			}
		}

		if (list.Count == 0) {
			state.Flipped.Remove(file);
		}

		Save();
		RenderFan();
	}

	// --- the sub bubbles ------------------------------------------------------------------------------------

	// How many sub bubbles a table fans of its own: the databases its rows have.
	private static int SubCount(DbSummary? summary, string table) {
		return summary is null ? 0
			: table.Equals(AlexanderStateDb.PanelsTable, StringComparison.OrdinalIgnoreCase) ? summary.PanelDatabases.Count
			: table.Equals(AlexanderStateDb.WorkersTable, StringComparison.OrdinalIgnoreCase) ? summary.WorkerDatabases.Count
			: 0;
	}

	private int SubCount(string table) => file is null ? 0 : SubCount(Cached(summaryCache, file, DbSummary.Read), table);

	// The sub bubbles of the fan's tables that are open, each after the bubble it hangs from.
	private List<SubNode> SubNodes(List<FanNode> fan) {
		var found = new List<SubNode>();

		if (file is null || Cached(summaryCache, file, DbSummary.Read) is not { } summary) {
			return found;
		}

		foreach (var table in fan.Select(node => node.Table)) {
			if (SubCount(summary, table) == 0 || !IsOpen(HolderId(table), true)) {
				continue;
			}

			if (table.Equals(AlexanderStateDb.PanelsTable, StringComparison.OrdinalIgnoreCase)) {
				foreach (var panel in summary.PanelDatabases) {
					var title = string.IsNullOrWhiteSpace(panel.Title) ? System.IO.Path.GetFileNameWithoutExtension(panel.File) : panel.Title;

					found.Add(new SubNode(DbId(panel.File), table, SubKind.Panel, title, panel.Kind, $"{title}: the panel's database{(panel.Open ? "" : " (the panel is closed)")}\n{panel.File}", panel.File) { Dim = !panel.Open });
				}
			}
			else {
				foreach (var worker in summary.WorkerDatabases) {
					AddWorker(found, table, worker);
				}
			}
		}

		// Two rows can't share a bubble's name.
		return [.. found.DistinctBy(sub => sub.Id, StringComparer.OrdinalIgnoreCase)];
	}

	private void AddWorker(List<SubNode> found, string table, DbWorkerLink link) {
		var title = string.IsNullOrWhiteSpace(link.Name) ? System.IO.Path.GetFileNameWithoutExtension(link.File) : link.Name;
		var id = DbId(link.File);
		var open = IsOpen(id, false);
		var graph = open ? Cached(graphCache, link.File, WorkerGraph.Read) : null;
		var line = link.Versions > 1 ? $"v{link.Version} of {link.Versions}" : link.Version > 0 ? $"v{link.Version}" : null;
		var tip = $"{title}: the worker's database{(link.Disabled ? " (the worker is turned off)" : "")}\n{link.File}";

		if (graph is null) {
			found.Add(new SubNode(id, table, SubKind.Worker, title, line, open ? tip + "\n(no database made for it yet: ⟳ makes it)" : tip, link.File) { Dim = link.Disabled, CanExpand = true, Expanded = open });
			return;
		}

		// The version shown: the one picked with the arrows, else the current one.
		var numbers = graph.Versions.Select(version => version.Number).Order().ToList();
		var shown = state.Versions.TryGetValue(link.File, out var picked) && numbers.Contains(picked) ? picked : graph.CurrentNumber;
		var steps = graph.StepsOf(shown);

		found.Add(new SubNode(id, table, SubKind.Worker, title, $"v{shown}", tip + $"\nShowing version {shown} of {numbers.Count}: {steps.Count} step{(steps.Count == 1 ? "" : "s")} returned something", link.File) {
			Dim = link.Disabled,
			CanExpand = true,
			Expanded = true,
			Versions = numbers,
			Version = shown
		});

		foreach (var step in steps.Take(MostSteps)) {
			var stepId = $"step:{link.File}#{step.Row}";
			var itemsOpen = step.Items.Count > 0 && IsOpen(stepId, false);
			var stepLine = step.Failed ? $"exit {step.Exit}" : step.Items.Count > 0 ? $"{step.Items.Count} item{(step.Items.Count == 1 ? "" : "s")}" : step.Exit is { } code ? $"exit {code}" : null;
			var stepTip = $"Step {step.Position} ({step.Kind}): {Shorten(step.Text, 160)}"
				+ (step.Exit is { } exit ? $"\nExit code {exit}" : "")
				+ (step.Output is null ? "" : $"\n{Shorten(step.Output, 300)}")
				+ (step.Items.Count > 0 ? $"\n{step.Items.Count} todo/question/download/file item{(step.Items.Count == 1 ? "" : "s")}" : "");

			found.Add(new SubNode(stepId, id, SubKind.Step, $"#{step.Position} {step.Kind}", stepLine, stepTip, null) { Danger = step.Failed, CanExpand = step.Items.Count > 0, Expanded = itemsOpen });

			if (!itemsOpen) {
				continue;
			}

			for (var index = 0; index < Math.Min(step.Items.Count, MostItems); index++) {
				var item = step.Items[index];
				var itemId = $"item:{link.File}#{step.Row}:{index}";

				var (mark, what) = item.Kind switch {
					SubKind.Todo => (item.Done ? "☑ " : "☐ ", item.Done ? "Todo (done)" : "Todo"),
					SubKind.Question => ("? ", item.Done ? "Question (answered)" : "Question (not answered)"),
					SubKind.Download => ("↓ ", item.Done ? "Download (done)" : "Download"),
					_ => ("", "File made or changed")
				};

				var shownText = item.Kind == SubKind.File ? System.IO.Path.GetFileName(item.Text.TrimEnd('\\', '/')) : item.Text;
				found.Add(new SubNode(itemId, stepId, item.Kind, Shorten(mark + shownText, 26), null, $"{what}: {Shorten(item.Text, 300)}", null) { Dim = item.Done });
			}

			if (step.Items.Count > MostItems) {
				found.Add(new SubNode($"more:{link.File}#{step.Row}", stepId, SubKind.More, $"+{step.Items.Count - MostItems} more", null, $"{step.Items.Count - MostItems} more items: the worker's database has them all", null));
			}
		}

		if (steps.Count > MostSteps) {
			found.Add(new SubNode($"more:{link.File}", id, SubKind.More, $"+{steps.Count - MostSteps} more", null, $"{steps.Count - MostSteps} more steps: the worker's database has them all", null));
		}
	}

	// How big a sub bubble is (its diameter): the databases' are about three quarters of a table's, a step's less, the items' least.
	private static float SubDiameter(SubKind kind, double unit) {
		var database = Math.Clamp(Diameter(unit) * 0.8f, 54f, 92f);

		return kind switch {
			SubKind.Panel or SubKind.Worker => database,
			SubKind.Step => Math.Clamp(database * 0.8f, 46f, 72f),
			_ => Math.Clamp(database * 0.7f, 44f, 64f)
		};
	}

	// --- drawing them ---------------------------------------------------------------------------------------

	// The thin line from the edge of a bubble to the edge of a sub bubble hanging from it (none when they touch).
	private void SubEdge(Vector2 from, float fromRadius, Vector2 to, float toRadius) {
		var along = to - from;

		if (along.Length() < 1) {
			return;
		}

		along = Vector2.Normalize(along);
		var start = from + along * fromRadius;
		var finish = to - along * toRadius;

		if (Vector2.Dot(finish - start, along) > 1f) {
			fanCanvas.Children.Add(new Line { X1 = start.X, Y1 = start.Y, X2 = finish.X, Y2 = finish.Y, Stroke = Host.Theme.Muted, StrokeThickness = 1, Opacity = 0.6 });
		}
	}

	private void SubBubble(SubNode node, Vector2 centre, float diameter) {
		var theme = Host.Theme;
		var small = node.Kind is SubKind.Todo or SubKind.Question or SubKind.Download or SubKind.File or SubKind.More;

		var ring = node.Danger ? theme.Danger
			: node.Kind == SubKind.Worker ? theme.Accent
			: node.Kind == SubKind.Todo && node.Dim ? theme.Success
			: theme.Muted;

		var face = new Ellipse {
			Width = diameter,
			Height = diameter,
			Fill = BubbleFill(),
			Stroke = ring,
			StrokeThickness = node.Kind is SubKind.Panel or SubKind.Worker ? 1.75 : 1.25
		};

		var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };

		words.Children.Add(new TextBlock {
			Text = node.Title,
			FontWeight = small ? FontWeights.Normal : FontWeights.SemiBold,
			FontSize = small ? 9 : diameter >= 60 ? 11 : 10,
			TextAlignment = TextAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis,
			TextWrapping = small ? TextWrapping.Wrap : TextWrapping.NoWrap,
			MaxLines = small ? 3 : 1,
			MaxWidth = diameter * 0.84,
			Foreground = theme.Text
		});

		if (node.Versions.Count > 1) {
			var pill = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
			pill.Children.Add(VersionArrow("◂", "An older version", () => ChangeVersion(node, -1)));
			pill.Children.Add(new TextBlock { Text = $"v{node.Version}", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = theme.Accent, VerticalAlignment = VerticalAlignment.Center });
			pill.Children.Add(VersionArrow("▸", "A newer version", () => ChangeVersion(node, 1)));
			words.Children.Add(pill);
		}
		else if (!small && node.Line is { Length: > 0 } line && diameter >= 46) {
			words.Children.Add(new TextBlock {
				Text = line,
				FontSize = 9,
				TextAlignment = TextAlignment.Center,
				TextTrimming = TextTrimming.CharacterEllipsis,
				MaxWidth = diameter * 0.84,
				Foreground = node.Danger ? theme.Danger : theme.Muted
			});
		}

		var bubble = new Grid { Width = diameter, Height = diameter, Background = theme.Transparent, Opacity = node.Dim ? 0.55 : 1 };
		bubble.Children.Add(face);
		bubble.Children.Add(words);
		ToolTipService.SetToolTip(bubble, node.Tip);
		Canvas.SetLeft(bubble, centre.X - diameter / 2);
		Canvas.SetTop(bubble, centre.Y - diameter / 2);
		fanCanvas.Children.Add(bubble);

		bubble.Tapped += (_, _) => SetStatus(node.File is null ? Shorten(node.Tip, 220) : $"{Shorten(node.Tip, 160)}  (double-click opens it)");

		bubble.DoubleTapped += (_, e) => {
			e.Handled = true;

			if (node.File is { } path) {
				OpenDatabase(path);
			}
		};

		bubble.RightTapped += (_, e) => {
			e.Handled = true;
			SubMenu(node).ShowAt(bubble, e.GetPosition(bubble));
		};

		if (node.CanExpand) {
			AddToggle(centre, diameter, node.Expanded ? "−" : "+", node.Expanded ? $"Shrink: hide what hangs from {node.Title}" : $"Expand: show what hangs from {node.Title}", () => Flip(node.Id));
		}
	}

	// The < > round a worker's version: a tap there must not pick the bubble.
	private Border VersionArrow(string glyph, string tip, Action click) {
		var arrow = new Border {
			Background = Host.Theme.Transparent,
			Padding = new Thickness(3, 1, 3, 1),
			Child = new TextBlock { Text = glyph, FontSize = 11, Foreground = Host.Theme.Accent }
		};

		ToolTipService.SetToolTip(arrow, tip);

		arrow.Tapped += (_, e) => {
			e.Handled = true;
			click();
		};

		arrow.DoubleTapped += (_, e) => e.Handled = true;
		return arrow;
	}

	// The small round +/- under a bubble.
	private void AddToggle(Vector2 centre, float diameter, string glyph, string tip, Action click) {
		var theme = Host.Theme;
		const double dot = 18;

		var toggle = new Border {
			Width = dot,
			Height = dot,
			CornerRadius = new CornerRadius(dot / 2),
			Background = BubbleFill(),
			BorderBrush = theme.Accent,
			BorderThickness = new Thickness(1.5),
			Child = new TextBlock { Text = glyph, FontWeight = FontWeights.Bold, FontSize = 13, Foreground = theme.Accent, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -1, 0, 0) }
		};

		ToolTipService.SetToolTip(toggle, tip);
		Canvas.SetLeft(toggle, centre.X - dot / 2);
		Canvas.SetTop(toggle, centre.Y + diameter / 2 - dot / 2);
		fanCanvas.Children.Add(toggle);

		toggle.Tapped += (_, e) => {
			e.Handled = true;
			click();
		};

		toggle.DoubleTapped += (_, e) => e.Handled = true;
	}

	// --- the version of a worker's graph --------------------------------------------------------------------

	// The next (1) or the previous (-1) version, going round.
	private void ChangeVersion(SubNode node, int direction) {
		if (node.Versions.Count == 0) {
			return;
		}

		var at = Math.Max(0, node.Versions.ToList().IndexOf(node.Version));
		ShowVersion(node, node.Versions[(at + direction + node.Versions.Count) % node.Versions.Count]);
	}

	private void ShowVersion(SubNode node, long number) {
		if (node.File is null) {
			return;
		}

		// The current version isn't kept as a choice, so the graph follows the worker when a new version is made.
		if (Cached(graphCache, node.File, WorkerGraph.Read) is { } graph && graph.CurrentNumber == number) {
			state.Versions.Remove(node.File);
		}
		else {
			state.Versions[node.File] = number;
		}

		Save();
		RenderFan();
	}

	private void OpenDatabase(string path) {
		requestedFile = path;
		Do(() => OpenFileAsync(path), "Opening the database");
	}

	private MenuFlyout SubMenu(SubNode node) {
		var menu = new MenuFlyout();

		if (node.File is { } path) {
			menu.Items.Add(MenuItem("Open its database", () => OpenDatabase(path)));
		}

		if (node.CanExpand) {
			menu.Items.Add(MenuItem(node.Expanded ? "Shrink" : "Expand", () => Flip(node.Id)));
		}

		if (node.Versions.Count > 1) {
			var versions = new MenuFlyoutSubItem { Text = "Show version" };

			foreach (var number in node.Versions.OrderByDescending(known => known).Take(40)) {
				versions.Items.Add(MenuItem(number == node.Version ? $"v{number}   (shown)" : $"v{number}", () => ShowVersion(node, number)));
			}

			menu.Items.Add(versions);
		}

		if (menu.Items.Count == 0) {
			menu.Items.Add(new MenuFlyoutItem { Text = Shorten(node.Tip, 120), IsEnabled = false });
		}

		return menu;
	}

	// --- the +/- of a table ---------------------------------------------------------------------------------

	// What a table bubble's +/- does, or null when it has nothing to open or shrink.
	private (string Glyph, string Text, Action Click)? TableToggle(string table) {
		var sub = SubCount(table);

		if (sub > 0) {
			return IsOpen(HolderId(table), true)
				? ("−", $"Shrink: hide the {sub} databases of {table}", () => Flip(HolderId(table)))
				: ("+", $"Expand: show the {sub} databases of {table}", () => Flip(HolderId(table)));
		}

		var fan = Fan();
		var missing = Neighbours(table).Count(name => !fan.Any(node => node.Table.Equals(name, StringComparison.OrdinalIgnoreCase)));

		if (missing > 0) {
			return ("+", $"Expand: add the {missing} table{(missing == 1 ? "" : "s")} connected to {table}", () => AddConnections(table));
		}

		return fan.Any(node => node.Parent is not null && node.Parent.Equals(table, StringComparison.OrdinalIgnoreCase))
			? ("−", $"Shrink: take away the tables that hang from {table}", () => ShrinkFan(table))
			: null;
	}

	// Takes away what hangs from a table (the table stays).
	private void ShrinkFan(string table) {
		var fan = Fan();
		var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		for (var again = true; again;) {
			again = false;

			foreach (var node in fan.Where(node => node.Parent is not null && (node.Parent.Equals(table, StringComparison.OrdinalIgnoreCase) || gone.Contains(node.Parent)) && !gone.Contains(node.Table)).ToList()) {
				gone.Add(node.Table);
				again = true;
			}
		}

		fan.RemoveAll(node => node.Parent is not null && gone.Contains(node.Table));
		Save();
		RenderFan();
	}
}
