using System.Numerics;

using Alexander.UI;

namespace Alexander.Gui.Panels.Database;

// Where one parent's bubbles go: the line length (centre to centre) and the direction it leaves the parent
// (degrees, 0 = up, clockwise).
internal readonly record struct RingSpot(float Angle, float Radius);

// One parent's bubbles laid out round it (FanLayout calls this for every table that has bubbles hanging from it).
//   * Plain fan: when every bubble fits on one ring - `span` between neighbours' centres, at the nearest wanted line
//     length - they are spaced evenly round it, each on its own wanted length (a bubble that brings a branch wants a
//     longer line), with one spoke kept free for the line back to the parent when there is one.
//   * Layers: when they don't, they are fanned in rings. The nearest ring is filled first (as many as keep `span`
//     between neighbours), then the next, and so on, the bubbles that want the shortest lines in the inner rings. Every
//     second ring is turned half a step, and each ring sits as near to the ones inside it as keeps `span` from every
//     bubble of the two rings inside it, so the rings pack close instead of leaving a wide empty ring.
//   * A bubble that wants a longer line than a ring's radius waits for a ring that is at least that far out.
internal static class Rings {
	// How near the next ring may be to the last, and how far it is tried, in spans (a step of 0.05 span at a time).
	private const float NearestStep = 0.7f;
	private const float FurthestStep = 2.2f;
	private const float StepBy = 0.05f;

	private sealed record Ring(float Radius, List<int> Members, List<float> Angles, List<Vector2> Points);

	// How many bubbles fit round a ring of this radius with `span` between neighbouring centres.
	public static int Capacity(float radius, float span) {
		var ratio = span / (2 * Math.Max(radius, 1f));
		return ratio >= 1f ? 2 : Math.Max(2, (int)MathF.Floor(MathF.PI / MathF.Asin(ratio) + 0.0001f));
	}

	// One spot for each of `wanted` (the line length each wants), in the same order. `start` is the angle of the first
	// spoke (the free one when freeSpoke, else the first bubble's).
	public static RingSpot[] Spread(IReadOnlyList<float> wanted, float span, float start, bool freeSpoke) {
		var count = wanted.Count;
		var spots = new RingSpot[count];

		if (count == 0) {
			return spots;
		}

		var reserved = freeSpoke ? 1 : 0;
		var nearest = wanted.Min();

		// One ring is enough.
		if (count + reserved <= Capacity(nearest, span)) {
			var angles = RadialLayout.GetAngles(count + reserved, start);

			for (var i = 0; i < count; i++) {
				spots[i] = new RingSpot(angles[i + reserved], wanted[i]);
			}

			return spots;
		}

		// Layers: the bubbles that want the shortest lines first (the order they came in among equals).
		var order = Enumerable.Range(0, count).OrderBy(index => wanted[index]).ToList();
		var inside = new List<Vector2>();
		var insideThat = new List<Vector2>();
		var radius = nearest;
		var at = 0;

		for (var number = 0; at < count; number++) {
			var least = number == 0 ? Math.Max(nearest, wanted[order[at]]) : Math.Max(radius + NearestStep * span, wanted[order[at]]);
			Ring ring;

			for (var reach = least; ; reach += StepBy * span) {
				ring = Fill(order, at, wanted, reach, span, reserved, start, number % 2 == 1);

				if (number == 0 || reach >= least + (FurthestStep - NearestStep) * span || ring.Points.All(point => Clear(point, inside, span) && Clear(point, insideThat, span))) {
					break;
				}
			}

			for (var k = 0; k < ring.Members.Count; k++) {
				spots[ring.Members[k]] = new RingSpot(ring.Angles[k], ring.Radius);
			}

			at += ring.Members.Count;
			radius = ring.Radius;
			insideThat = inside;
			inside = ring.Points;
		}

		return spots;
	}

	private static bool Clear(Vector2 point, List<Vector2> others, float span) => others.All(other => Vector2.Distance(point, other) >= span - 0.5f);

	// The bubbles that go on a ring at `radius`: those from order[at..] that want no more than it, as many as it has
	// room for, spaced evenly (turned half a step when `turned`).
	private static Ring Fill(List<int> order, int at, IReadOnlyList<float> wanted, float radius, float span, int reserved, float start, bool turned) {
		var room = Math.Max(1, Capacity(radius, span) - reserved);
		var members = new List<int>();

		while (at + members.Count < order.Count && members.Count < room && wanted[order[at + members.Count]] <= radius + 0.001f) {
			members.Add(order[at + members.Count]);
		}

		var spokes = members.Count + reserved;
		var spoke = RadialLayout.GetAngles(spokes, start + (turned ? 180f / spokes : 0f));
		var angles = new List<float>();
		var points = new List<Vector2>();

		for (var k = 0; k < members.Count; k++) {
			angles.Add(spoke[k + reserved]);
			points.Add(RadialLayout.PointAtAngle(Vector2.Zero, radius, spoke[k + reserved], yDown: true));
		}

		return new Ring(radius, members, angles, points);
	}
}
