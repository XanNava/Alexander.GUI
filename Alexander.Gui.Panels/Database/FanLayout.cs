using System.Numerics;

using Alexander.UI;

namespace Alexander.Gui.Panels.Database;

// One table in the relation fan: the table, and the table it hangs from (null for the root).
public sealed class FanNode {
	public string Table { get; set; } = "";
	public string? Parent { get; set; }
}

// Where one table's bubble goes. Position is in layout units from the root (0, 0), Y down.
// Length is the line to its parent, Angle the direction that line leaves the parent (0 = up,
// clockwise), Number the table's place among its parent's children (1-based).
internal sealed record FanPlacement(string Table, string? Parent, Vector2 Position, int Depth, float Length, float Angle, int Number);

// The relation fan: the root table in the middle, each table's connected tables fanned
// round it with RadialLayout (evenly round the circle, 0 degrees up).
//   * The root's n tables are spaced 360/n apart from straight up: one is straight up,
//     two are up and down, three at 120 degrees...
//   * A table's line to its parent is `unit` long when it has no tables of its own under
//     it, and one `unit` longer for every level of tables beneath it - so a bubble that
//     brings a whole branch with it sits further out, and the branch has room.
//   * A table that isn't the root fans its own tables round itself with one spoke kept
//     free for the line back to its parent (n tables use n + 1 spokes), centred on the way
//     out. Every second table (2nd, 4th...) of a parent turns its fan by 180/n degrees (n =
//     how many tables it fans), so neighbouring branches don't line their spokes up.
internal static class FanLayout {
	public static List<FanPlacement> Compute(IReadOnlyList<FanNode> nodes, float unit, bool stagger = true) {
		var placed = new List<FanPlacement>();

		if (nodes.Count == 0) {
			return placed;
		}

		var root = nodes[0].Table;
		var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
		var children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

		// A node whose parent isn't in the fan (or comes later) hangs from the root instead.
		foreach (var node in nodes.Skip(1)) {
			if (!known.Add(node.Table)) {
				continue;
			}

			var parent = node.Parent is { } named && known.Contains(named) ? named : root;

			if (!children.TryGetValue(parent, out var list)) {
				children[parent] = list = [];
			}

			list.Add(node.Table);
		}

		var heights = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

		int Height(string table) {
			if (heights.TryGetValue(table, out var cached)) {
				return cached;
			}

			var height = children.TryGetValue(table, out var kids) ? 1 + kids.Max(Height) : 0;
			heights[table] = height;
			return height;
		}

		void Place(string table, string? parent, Vector2 position, float? outward, int depth, float length, int number) {
			placed.Add(new FanPlacement(table, parent, position, depth, length, outward ?? 0f, number));

			if (!children.TryGetValue(table, out var kids)) {
				return;
			}

			float[] angles;

			if (outward is null) {
				angles = RadialLayout.GetAngles(kids.Count, 0f);
			}
			else {
				var back = outward.Value + 180f;
				var turn = stagger && number % 2 == 0 && kids.Count >= 2 ? 180f / kids.Count : 0f;
				angles = RadialLayout.GetAngles(kids.Count + 1, back + turn)[1..];
			}

			for (var i = 0; i < kids.Count; i++) {
				var line = unit * (1 + Height(kids[i]));
				Place(kids[i], table, RadialLayout.PointAtAngle(position, line, angles[i], yDown: true), angles[i], depth + 1, line, i + 1);
			}
		}

		Place(root, null, Vector2.Zero, null, 0, 0f, 0);
		return placed;
	}

	// The box round all the bubbles (each radius wide), for sizing the canvas.
	public static (float Left, float Top, float Right, float Bottom) Bounds(IEnumerable<FanPlacement> placements, float radius) {
		float left = float.MaxValue, top = float.MaxValue, right = float.MinValue, bottom = float.MinValue;

		foreach (var placement in placements) {
			left = Math.Min(left, placement.Position.X - radius);
			top = Math.Min(top, placement.Position.Y - radius);
			right = Math.Max(right, placement.Position.X + radius);
			bottom = Math.Max(bottom, placement.Position.Y + radius);
		}

		return left > right ? (0, 0, 0, 0) : (left, top, right, bottom);
	}
}
