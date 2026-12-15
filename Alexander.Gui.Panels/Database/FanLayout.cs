using System.Numerics;

using Alexander.UI;

namespace Alexander.Gui.Panels.Database;

// One table in the relation fan: the table, and the table it hangs from (null for the root).
public sealed class FanNode {
	public string Table { get; set; } = "";
	public string? Parent { get; set; }
}

// One bubble to place: what it is called (a table's name; for a sub graph an id of its own), the bubble it
// hangs from (null for the root) and how big it is - a sub graph's bubble is smaller than a table's.
internal sealed record FanItem(string Id, string? Parent, float Radius);

// Where one bubble goes. Position is in layout units from the root (0, 0), Y down. Length is the
// line to its parent, Angle the direction that line leaves the parent (0 = up, clockwise), Number
// the bubble's place among its parent's children (1-based), Radius how big the bubble is.
internal sealed record FanPlacement(string Table, string? Parent, Vector2 Position, int Depth, float Length, float Angle, int Number, float Radius = 0f);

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
//   * A parent with more bubbles than fit round it on one ring (with `Gap` of air between neighbours) fans them in
//     layers: the nearest ring takes as many as fit, the next ring (staggered by half a step, as near as keeps the
//     air) takes the next lot, and so on (Rings.Spread). The lines to the outer layers run behind the inner bubbles.
//   * Bubbles never overlap: when two would (two sub graphs of the same table, or a branch
//     reaching into the next one), the lines from their lowest common parent to ALL of its
//     connected bubbles get longer - by a tenth a time - until nothing touches. So a parent
//     with many sub graphs simply gets a wider fan, and the tables round it make room. (The lines grow to 40 times
//     the plain length at most: past that the bubbles are left touching rather than the fan growing for ever.)
internal static class FanLayout {
	// The least air between two bubbles, in layout units.
	private const float Gap = 14f;
	private const float Growth = 1.1f;
	private const float MostScale = 40f;
	private const int MostRounds = 120;

	public static List<FanPlacement> Compute(IReadOnlyList<FanItem> items, float unit, bool stagger = true) {
		if (items.Count == 0) {
			return [];
		}

		var root = items[0].Id;
		var radii = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase) { [root] = items[0].Radius };
		var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

		// A bubble whose parent isn't in the fan (or comes later) hangs from the root instead.
		foreach (var item in items.Skip(1)) {
			if (radii.ContainsKey(item.Id)) {
				continue;
			}

			var parent = item.Parent is { } named && radii.ContainsKey(named) ? named : root;
			radii[item.Id] = item.Radius;
			parents[item.Id] = parent;

			if (!children.TryGetValue(parent, out var list)) {
				children[parent] = list = [];
			}

			list.Add(item.Id);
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

		// How much longer the lines from a parent to its bubbles are than the plain rule says.
		var scales = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
		float ScaleOf(string table) => scales.TryGetValue(table, out var scale) ? scale : 1f;

		List<FanPlacement> Layout() {
			var placed = new List<FanPlacement>();

			void Place(string table, string? parent, Vector2 position, float? outward, int depth, float length, int number) {
				placed.Add(new FanPlacement(table, parent, position, depth, length, outward ?? 0f, number, radii[table]));

				if (!children.TryGetValue(table, out var kids)) {
					return;
				}

				// The root fans from straight up. Any other table keeps the spoke back to its parent free (centred on the
				// way back), and every second table turns its fan by half a step so neighbouring branches don't line their
				// spokes up.
				var turn = outward is not null && stagger && number % 2 == 0 && kids.Count >= 2 ? 180f / kids.Count : 0f;
				var start = outward is null ? 0f : outward.Value + 180f + turn;
				var scale = ScaleOf(table);
				var wanted = kids.Select(kid => unit * (1 + Height(kid)) * scale).ToArray();
				var span = 2 * kids.Max(kid => radii[kid]) + Gap;
				var spots = Rings.Spread(wanted, span, start, freeSpoke: outward is not null);

				for (var i = 0; i < kids.Count; i++) {
					Place(kids[i], table, RadialLayout.PointAtAngle(position, spots[i].Radius, spots[i].Angle, yDown: true), spots[i].Angle, depth + 1, spots[i].Radius, i + 1);
				}
			}

			Place(root, null, Vector2.Zero, null, 0, 0f, 0);
			return placed;
		}

		// The bubble's own name and the ones above it, up to the root.
		List<string> Chain(string table) {
			var chain = new List<string> { table };

			while (parents.TryGetValue(chain[^1], out var above)) {
				chain.Add(above);
			}

			return chain;
		}

		var result = Layout();

		for (var round = 0; round < MostRounds; round++) {
			var spread = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			for (var a = 0; a < result.Count; a++) {
				for (var b = a + 1; b < result.Count; b++) {
					if ((result[a].Position - result[b].Position).LengthSquared() >= (result[a].Radius + result[b].Radius + Gap) * (result[a].Radius + result[b].Radius + Gap)) {
						continue;
					}

					// Pulled apart by their lowest common parent: the first name above one that is above the other too.
					var above = new HashSet<string>(Chain(result[b].Table), StringComparer.OrdinalIgnoreCase);
					spread.Add(Chain(result[a].Table).First(above.Contains));
				}
			}

			spread.RemoveWhere(table => ScaleOf(table) >= MostScale);

			if (spread.Count == 0) {
				break;
			}

			foreach (var table in spread) {
				scales[table] = Math.Min(MostScale, ScaleOf(table) * Growth);
			}

			result = Layout();
		}

		return result;
	}

	// The box round all the bubbles (each its radius and the margin wide), for sizing the canvas.
	public static (float Left, float Top, float Right, float Bottom) Bounds(IEnumerable<FanPlacement> placements, float margin) {
		float left = float.MaxValue, top = float.MaxValue, right = float.MinValue, bottom = float.MinValue;

		foreach (var placement in placements) {
			var reach = placement.Radius + margin;
			left = Math.Min(left, placement.Position.X - reach);
			top = Math.Min(top, placement.Position.Y - reach);
			right = Math.Max(right, placement.Position.X + reach);
			bottom = Math.Max(bottom, placement.Position.Y + reach);
		}

		return left > right ? (0, 0, 0, 0) : (left, top, right, bottom);
	}
}
