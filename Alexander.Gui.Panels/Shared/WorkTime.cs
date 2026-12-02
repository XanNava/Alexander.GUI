using System.Globalization;

namespace Alexander.Gui.Panels;

// Time spent working on something made of steps (a worker's runs, a
// terminal's commands): each step's own time, plus half of the gap before it
// and half of the gap after it - the time between two steps is split between
// them. A gap longer than the cap is a break and counts for neither (null:
// every gap counts). Time in sleep mode (SleepLog) never counts.
internal static class WorkTime {
	// Each step's time, in order (the steps sorted by start).
	//
	// Pressing Sleep ends the time that was running: a gap with a sleep in it
	// isn't split - the time from the step before it up to the sleep goes
	// wholly to that step (it was being worked on), and the time from waking
	// up to the next step wholly to that one. After the last step, the time up
	// to a sleep goes to it too. Each part is still a break if over the cap.
	public static List<TimeSpan> Of(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> steps, TimeSpan? cap) {
		var times = new List<TimeSpan>(steps.Count);
		var sleeps = SleepLog.Periods();

		for (var index = 0; index < steps.Count; index++) {
			var (start, end) = steps[index];
			var time = SleepLog.Awake(start, end);

			// The gap before it.
			if (index > 0) {
				var from = steps[index - 1].End;
				time += LastWake(sleeps, from, start) is { } woke ? Capped(SleepLog.Awake(woke, start), cap) : Gap(from, start, cap) / 2;
			}

			// The gap after it - up to the next step, or (the last) to a sleep since.
			var next = index + 1 < steps.Count ? steps[index + 1].Start : (DateTimeOffset?)null;

			if (FirstSleep(sleeps, end, next ?? DateTimeOffset.MaxValue) is { } slept) {
				time += Capped(SleepLog.Awake(end, slept), cap);
			} else if (next is { } following && !Overlaps(sleeps, end, following)) {
				// A gap a sleep reaches into (it began before this step ended)
				// isn't split: what's after waking is the next step's.
				time += Gap(end, following, cap) / 2;
			}

			times.Add(time);
		}

		return times;
	}

	// The first sleep that starts between two times, if any.
	private static DateTimeOffset? FirstSleep(List<(DateTimeOffset Start, DateTimeOffset? End)> sleeps, DateTimeOffset from, DateTimeOffset to) {
		foreach (var (start, _) in sleeps) {
			if (start > from && start < to) {
				return start;
			}
		}

		return null;
	}

	// Whether any sleep covers part of from..to.
	private static bool Overlaps(List<(DateTimeOffset Start, DateTimeOffset? End)> sleeps, DateTimeOffset from, DateTimeOffset to) {
		return sleeps.Any(sleep => sleep.Start < to && (sleep.End ?? DateTimeOffset.MaxValue) > from);
	}

	// When the last sleep between two times ended (it may have begun before them).
	private static DateTimeOffset? LastWake(List<(DateTimeOffset Start, DateTimeOffset? End)> sleeps, DateTimeOffset from, DateTimeOffset to) {
		DateTimeOffset? woke = null;

		foreach (var (start, end) in sleeps) {
			if (start < to && end is { } stop && stop > from && stop <= to) {
				woke = woke is { } earlier && earlier > stop ? earlier : stop;
			}
		}

		return woke;
	}

	private static TimeSpan Capped(TimeSpan time, TimeSpan? cap) {
		return time <= TimeSpan.Zero || cap is { } most && time > most ? TimeSpan.Zero : time;
	}

	// All of it.
	public static TimeSpan Total(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> steps, TimeSpan? cap) {
		return Of(steps, cap).Aggregate(TimeSpan.Zero, (sum, time) => sum + time);
	}

	// The awake part of a gap; over the cap it's a break.
	private static TimeSpan Gap(DateTimeOffset from, DateTimeOffset to, TimeSpan? cap) {
		var gap = SleepLog.Awake(from, to);
		return gap <= TimeSpan.Zero || cap is { } most && gap > most ? TimeSpan.Zero : gap;
	}

	// A single span's awake time (a line's, a running command's).
	public static TimeSpan Awake(DateTimeOffset from, DateTimeOffset to) {
		return SleepLog.Awake(from, to);
	}

	// "2h 05m", "3m 07s", "12s", "1.4s".
	public static string Format(TimeSpan time) {
		return time.TotalHours >= 1 ? $"{(int)time.TotalHours}h {time.Minutes:00}m"
			: time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes}m {time.Seconds:00}s"
			: time.TotalSeconds >= 10 ? $"{(int)time.TotalSeconds}s"
			: time.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s";
	}
}
