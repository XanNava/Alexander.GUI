using System.Globalization;
using System.Text.Json;

namespace Alexander.ProxyServer;

public sealed record MeterReading(string Name, double Used, long Limit, double Percent);

public sealed record UsageSnapshot(string Period, DateTimeOffset ResetAt, string Level, string? Worst, IReadOnlyList<MeterReading> Meters);

// What this relay has used in the current period (a UTC day or month) against the limits it was given. The host's own meter
// is the real one; this is the early warning that lets the PC and the phone move to the next target before the host cuts us off.
//
//   requests       every request but /healthz
//   bytesOut       what was sent (bodies; headers counted as a flat 300 bytes a request)
//   cpuSeconds     processor time the program used
//   awakeSeconds   time the instance was awake: serving a request, plus LingerSeconds after the last one (a host that scales
//                  to zero bills until it is shut down) - overlapping requests count once
//
// Level: "ok" below NearPercent of every limit, "near" from NearPercent, "over" from StopPercent (the relay then refuses all
// but /healthz, /v1/status and what the PC needs to say where to go). Counted in memory and, with a DataDir, kept in usage.json;
// a relay that restarts without one starts from zero - the PC remembers what it last read here and gives it back (Seed).
// With a shared store (SharedUsage) every instance adds only what it counted since its last visit to the store's total and
// takes the total back, so the numbers are the whole relay's, not one instance's.
public sealed class UsageMeter(RelayOptions options, TimeProvider? clock = null) {
	public const string Ok = "ok";
	public const string Near = "near";
	public const string Over = "over";

	// The five counters, in the order they are kept and sent to a shared store.
	public const int CountRequests = 0, CountBytesIn = 1, CountBytesOut = 2, CountCpu = 3, CountAwake = 4, Counters = 5;

	private readonly TimeProvider time = clock ?? TimeProvider.System;
	private readonly object gate = new();
	private string period = "";
	private DateTimeOffset resetAt;
	private long requests, bytesIn, bytesOut;
	private double cpuSeconds, awakeSeconds;

	// The shared store's total as of the last visit (what this instance has already given it, and what others had added).
	private readonly double[] synced = new double[Counters];
	private TimeSpan lastCpu = Environment.CpuUsage.TotalTime;
	private DateTimeOffset awakeUntil = DateTimeOffset.MinValue;
	private bool dirty;

	public DateTimeOffset Now => time.GetUtcNow();

	// One finished request. `start` and `end` are when it began and ended.
	public void Record(DateTimeOffset start, DateTimeOffset end, long inBytes, long outBytes) {
		lock (gate) {
			Roll(end);
			requests++;
			bytesIn += inBytes;
			bytesOut += outBytes + 300;

			var cpu = Environment.CpuUsage.TotalTime;
			cpuSeconds += Math.Max(0, (cpu - lastCpu).TotalSeconds);
			lastCpu = cpu;

			var until = end + TimeSpan.FromSeconds(options.LingerSeconds);
			var from = start > awakeUntil ? start : awakeUntil;

			if (until > awakeUntil) {
				awakeSeconds += Math.Max(0, (until - from).TotalSeconds);
				awakeUntil = until;
			}

			dirty = true;
		}
	}

	public UsageSnapshot Snapshot() {
		lock (gate) {
			Roll(time.GetUtcNow());
			var limits = options.Limits;

			var meters = new List<MeterReading> {
				Reading("requests", requests, limits.RequestsPerPeriod),
				Reading("bytesOut", bytesOut, limits.BytesOutPerPeriod),
				Reading("cpuSeconds", Math.Round(cpuSeconds, 1), limits.CpuSecondsPerPeriod),
				Reading("awakeSeconds", Math.Round(awakeSeconds, 1), limits.AwakeSecondsPerPeriod)
			};

			var worst = meters.Where(meter => meter.Limit > 0).OrderByDescending(meter => meter.Percent).FirstOrDefault();
			var level = worst is null ? Ok : worst.Percent >= options.StopPercent ? Over : worst.Percent >= options.NearPercent ? Near : Ok;
			return new UsageSnapshot(period, resetAt, level, level == Ok ? null : worst?.Name, meters);
		}
	}

	public string Level => Snapshot().Level;

	// The PC gives back what it last read here (after a restart that lost the counts): each counter takes the larger of the two,
	// and only for the same period - last month's numbers say nothing about this one.
	public bool Seed(string seededPeriod, IReadOnlyDictionary<string, double> values) {
		lock (gate) {
			Roll(time.GetUtcNow());

			if (seededPeriod != period) {
				return false;
			}

			requests = Math.Max(requests, (long)Get(values, "requests"));
			bytesIn = Math.Max(bytesIn, (long)Get(values, "bytesIn"));
			bytesOut = Math.Max(bytesOut, (long)Get(values, "bytesOut"));
			cpuSeconds = Math.Max(cpuSeconds, Get(values, "cpuSeconds"));
			awakeSeconds = Math.Max(awakeSeconds, Get(values, "awakeSeconds"));
			dirty = true;
			return true;
		}
	}

	// A shared store: what this instance counted since its last visit (to add to the store's total).
	public (string Period, double[] Delta) TakeDelta() {
		lock (gate) {
			Roll(time.GetUtcNow());
			var now = Current();
			var delta = new double[Counters];

			for (var i = 0; i < Counters; i++) {
				delta[i] = Math.Max(0, now[i] - synced[i]);
			}

			return (period, delta);
		}
	}

	// A shared store: its total after our `sent` was added. Takes in what the other instances added, keeps what was counted here
	// since TakeDelta. Ignored when the period has rolled over meanwhile (the next visit starts the new one).
	public void Reconcile(string syncedPeriod, double[] sent, double[] total) {
		lock (gate) {
			Roll(time.GetUtcNow());

			if (syncedPeriod != period) {
				return;
			}

			var now = Current();

			for (var i = 0; i < Counters; i++) {
				// Others added (total - what we knew - what we sent); a store that was wiped makes that negative, which is right too.
				now[i] += total[i] - synced[i] - sent[i];
				synced[i] = total[i];
			}

			requests = (long)Math.Max(0, now[CountRequests]);
			bytesIn = (long)Math.Max(0, now[CountBytesIn]);
			bytesOut = (long)Math.Max(0, now[CountBytesOut]);
			cpuSeconds = Math.Max(0, now[CountCpu]);
			awakeSeconds = Math.Max(0, now[CountAwake]);
		}
	}

	private double[] Current() => [requests, bytesIn, bytesOut, cpuSeconds, awakeSeconds];

	public void Load(string file) {
		try {
			if (!File.Exists(file) || JsonSerializer.Deserialize<Saved>(File.ReadAllText(file), new JsonSerializerOptions(JsonSerializerDefaults.Web)) is not { } saved) {
				return;
			}

			lock (gate) {
				Roll(time.GetUtcNow());

				if (saved.Period == period) {
					requests = saved.Requests;
					bytesIn = saved.BytesIn;
					bytesOut = saved.BytesOut;
					cpuSeconds = saved.CpuSeconds;
					awakeSeconds = saved.AwakeSeconds;
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Unreadable: start from zero.
		}
	}

	public void SaveIfChanged(string file) {
		Saved saved;

		lock (gate) {
			if (!dirty) {
				return;
			}

			dirty = false;
			saved = new Saved(period, requests, bytesIn, bytesOut, cpuSeconds, awakeSeconds);
		}

		try {
			Directory.CreateDirectory(Path.GetDirectoryName(file)!);
			var temporary = file + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(saved, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
			File.Move(temporary, file, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			lock (gate) {
				dirty = true;
			}
		}
	}

	private static double Get(IReadOnlyDictionary<string, double> values, string name) =>
		values.TryGetValue(name, out var value) && double.IsFinite(value) && value >= 0 ? value : 0;

	private static MeterReading Reading(string name, double used, long limit) =>
		new(name, used, limit, limit > 0 ? Math.Round(used / limit * 100, 1) : 0);

	// A new period starts everything from zero.
	private void Roll(DateTimeOffset now) {
		var utc = now.UtcDateTime;
		var day = string.Equals(options.Period, "day", StringComparison.OrdinalIgnoreCase);
		var name = utc.ToString(day ? "yyyy-MM-dd" : "yyyy-MM", CultureInfo.InvariantCulture);

		if (name == period) {
			return;
		}

		period = name;
		resetAt = day ? new DateTimeOffset(utc.Date.AddDays(1), TimeSpan.Zero) : new DateTimeOffset(new DateTime(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1), TimeSpan.Zero);
		requests = bytesIn = bytesOut = 0;
		cpuSeconds = awakeSeconds = 0;
		Array.Clear(synced);
		dirty = true;
	}

	private sealed record Saved(string Period, long Requests, long BytesIn, long BytesOut, double CpuSeconds, double AwakeSeconds);
}
