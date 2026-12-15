using System.Numerics;

namespace Alexander.Gui.Panels.Database;

// A box on the canvas (top-left corner and size), for keeping labels off the bubbles and off each other.
internal readonly record struct LabelBox(float X, float Y, float Width, float Height) {
	public float Right => X + Width;
	public float Bottom => Y + Height;

	public LabelBox Grown(float by) => new(X - by, Y - by, Width + 2 * by, Height + 2 * by);

	public bool Meets(LabelBox other) => X < other.Right && other.X < Right && Y < other.Bottom && other.Y < Bottom;

	public bool Meets(Vector2 centre, float radius) {
		var nearest = new Vector2(Math.Clamp(centre.X, X, Right), Math.Clamp(centre.Y, Y, Bottom));
		return Vector2.DistanceSquared(nearest, centre) < radius * radius;
	}

	public bool Holds(Vector2 point) => point.X >= X && point.X <= Right && point.Y >= Y && point.Y <= Bottom;
}

// Where a line's label goes: a leader from the Anchor (on the line) to the Elbow, an underline from the Elbow to
// the End, and the Text box standing on the underline.
internal sealed record LabelPlacement(Vector2 Anchor, Vector2 Elbow, Vector2 End, LabelBox Text);

// The text on a line in the relation fan is kept off the line: it sits on an underline of its own, and the end of the
// underline nearest the line is joined to it by a short leader at 45 degrees to the screen. Pure geometry (the UI
// measures the text and draws what this says).
//
//   * The leader runs along one of the four screen diagonals; the one most square to the line is tried first (up
//     before down, right before left when two are equally square), so the label stands clear of the line.
//   * The underline runs on from the leader's end in the way the leader was heading (left or right), as long as the
//     text; the text stands on it.
//   * A spot that would put the label on a bubble, on another label or across the line itself is passed over: the
//     middle of the line is tried first, then spots either side of it. When none is free the first one is used.
internal static class FanLabels {
	public const float LeaderLength = 16f;

	private static readonly float[] Spots = [0.5f, 0.38f, 0.62f, 0.27f, 0.73f];

	private static readonly float Diagonal = MathF.Sqrt(0.5f);

	private static readonly Vector2[] Diagonals = [
		new(Diagonal, -Diagonal), new(-Diagonal, -Diagonal), new(Diagonal, Diagonal), new(-Diagonal, Diagonal)
	];

	// A label for the line from `from` to `to` (bubbles of the given radii at its ends). `bubbles` are all the bubbles
	// of the fan, `taken` the labels already placed; the one chosen is added to `taken`.
	public static LabelPlacement Place(Vector2 from, Vector2 to, float fromRadius, float toRadius, Vector2 textSize,
		IReadOnlyList<(Vector2 Centre, float Radius)> bubbles, List<LabelBox> taken) {

		var along = to - from;
		var length = along.Length();
		var direction = length < 0.001f ? new Vector2(0, -1) : along / length;

		// The part of the line outside both bubbles; when they touch, just its middle.
		var start = from + direction * fromRadius;
		var finish = to - direction * toRadius;

		if (Vector2.Dot(finish - start, direction) < 0) {
			start = finish = (from + to) / 2;
		}

		var ordered = Diagonals
			.OrderByDescending(diagonal => MathF.Abs(direction.X * diagonal.Y - direction.Y * diagonal.X) + (diagonal.Y < 0 ? 0.02f : 0f) + (diagonal.X > 0 ? 0.01f : 0f))
			.ToArray();

		LabelPlacement? first = null;

		foreach (var spot in Spots) {
			var anchor = start + (finish - start) * spot;

			foreach (var diagonal in ordered) {
				var candidate = Candidate(anchor, diagonal, textSize);
				first ??= candidate;

				if (IsFree(candidate, start, finish, bubbles, taken)) {
					taken.Add(Footprint(candidate));
					return candidate;
				}
			}
		}

		taken.Add(Footprint(first!));
		return first!;
	}

	private static LabelPlacement Candidate(Vector2 anchor, Vector2 diagonal, Vector2 textSize) {
		var elbow = anchor + diagonal * LeaderLength;
		var right = diagonal.X > 0;
		var end = new Vector2(elbow.X + (right ? textSize.X : -textSize.X), elbow.Y);
		var text = new LabelBox(right ? elbow.X : elbow.X - textSize.X, elbow.Y - textSize.Y, textSize.X, textSize.Y);
		return new LabelPlacement(anchor, elbow, end, text);
	}

	// What a label covers on the canvas: its text and underline (the leader is a few pixels).
	private static LabelBox Footprint(LabelPlacement label) => label.Text.Grown(1);

	private static bool IsFree(LabelPlacement label, Vector2 start, Vector2 finish, IReadOnlyList<(Vector2 Centre, float Radius)> bubbles, List<LabelBox> taken) {
		var box = label.Text.Grown(3);
		var middle = (label.Anchor + label.Elbow) / 2;

		foreach (var (centre, radius) in bubbles) {
			if (box.Meets(centre, radius + 2) || Vector2.Distance(middle, centre) < radius + 2) {
				return false;
			}
		}

		foreach (var other in taken) {
			if (box.Meets(other)) {
				return false;
			}
		}

		// Across the line itself: sample along it.
		var run = Vector2.Distance(start, finish);

		for (var at = 0f; at <= run; at += 4f) {
			if (box.Holds(run < 0.001f ? start : start + (finish - start) * (at / run))) {
				return false;
			}
		}

		return true;
	}
}
