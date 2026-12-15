using System.Globalization;

using Alexander.Gui.Panels.Relay;

namespace Alexander.Gui.Panels.Services;

// AWS: what the cloud relay (Alexander.ProxyServer, deployed on AWS Lambda) is doing and how close it is to its free limits - the same
// figures the Relay panel shows, taken from the RelayAgent that already runs in these panels (no AWS credential is used or read here).
// The bill and any credits are not known to Alexander: that is said on the tab, not guessed.
internal sealed class AwsTab : IServiceTab {
	public string Id => "aws";

	public string Title => "AWS";

	public int Order => 30;

	public TimeSpan Every(ServiceContext context) => TimeSpan.FromSeconds(3);

	public Task<ServiceSnapshot> ReadAsync(ServiceContext context, CancellationToken cancellationToken) {
		return Task.FromResult(Build(context));
	}

	private static ServiceSnapshot Build(ServiceContext context) {
		var open = new ServiceAction("Open the Relay panel", ButtonKind.Normal, () => {
			context.Host.ShowPanel("relay");
			return Task.CompletedTask;
		}, "Turn it on or off, copy the pairing codes, read the server log");

		var billNote = new NoteBlock("Your AWS bill and credits aren't read: Alexander holds no AWS credentials (they stay in your own aws login). The meters below are the relay's own count against its free limits.");

		if (RelayAgent.Current is not { } agent) {
			return new ServiceSnapshot(Tone.Off, "AWS", "The relay agent isn't running yet (the panels are loading).", [billNote], [open]);
		}

		var status = agent.Status();

		if (status.Targets.Count == 0) {
			return new ServiceSnapshot(Tone.Off, "AWS - no relay server set up", "Run one of the Deploy-*.ps1 scripts in Alexander.ProxyServer\\deploy to set one up; it shows up here by itself.", [billNote], [open]);
		}

		var blocks = new List<Block>();
		var current = status.Active is { } name ? status.Targets.FirstOrDefault(target => target.Name == name) : null;
		var worst = Tone.Off;

		foreach (var target in status.Targets) {
			var tone = TargetTone(target);
			worst = target.Enabled && tone > worst ? tone : worst;
			var rows = new List<Row>();

			if (target.Enabled) {
				rows.Add(new Row("Answers in", target.LatencyMs is { } latency ? $"{latency} ms" : "not measured yet"));

				if (target.LastOk is { Length: > 0 } ok) {
					rows.Add(new Row("Last good answer", Local(ok)));
				}

				if (target.Error is { Length: > 0 } error) {
					rows.Add(new Row("Last problem", error, Tone.Warn));
				}

				if (target.Level is "near" or "over" && target.Worst is { Length: > 0 } worstMeter) {
					rows.Add(new Row(target.Level == "over" ? "At its limit for" : "Near its limit for", MeterName(worstMeter).ToLowerInvariant(), target.Level == "over" ? Tone.Bad : Tone.Warn));
				}

				if (target.ResetAt is { Length: > 0 } reset) {
					rows.Add(new Row("Counts start over", Local(reset)));
				}
			}

			blocks.Add(new CardBlock($"{target.Name} ({target.Kind} · {target.Host})", StateText(target), tone, rows, []));

			if (target.Enabled) {
				foreach (var meter in target.Meters.Where(item => item.Limit > 0)) {
					var percent = meter.Percent;
					blocks.Add(new MeterBlock($"{target.Name}: {MeterName(meter.Name)}", percent / 100, $"{MeterValue(meter.Name, meter.Used)} of {MeterValue(meter.Name, meter.Limit)} ({percent:0}%)", null, percent >= 100 ? Tone.Bad : percent >= 80 ? Tone.Warn : Tone.Good));
				}
			}
		}

		blocks.Add(billNote);

		var title = !status.Enabled ? "AWS - relay off"
			: current is null ? "AWS - relay not connected"
			: $"AWS - relay connected through {current.Name}";

		var detail = !status.Enabled ? "The relay is turned off: nothing is sent anywhere."
			: $"{ServiceText.Plural(status.CommandsDone, "command", "commands")} done, {status.CommandsRefused} refused{(status.LastPush is { } push ? $"; state last sent {Local(push)}" : "")}.";

		var tone2 = !status.Enabled ? Tone.Off : current is null ? (worst == Tone.Bad ? Tone.Bad : Tone.Warn) : worst == Tone.Off ? Tone.Good : worst;
		return new ServiceSnapshot(tone2, title, detail, blocks, [open]);
	}

	private static Tone TargetTone(RelayTargetStatus target) => !target.Enabled ? Tone.Off : target.State switch {
		"over" or "down" or "rejected" => Tone.Bad,
		"near" => Tone.Warn,
		"active" or "standby" => Tone.Good,
		_ => Tone.Off
	};

	private static string StateText(RelayTargetStatus target) => !target.Enabled ? "– off" : target.State switch {
		"active" => "● working through it",
		"standby" => "○ standby",
		"near" => "◐ near a limit",
		"over" => "✕ at a limit",
		"down" => "✕ can't be reached",
		"rejected" => "✕ key refused",
		_ => "? not checked yet"
	};

	private static string MeterName(string name) => name switch {
		"requests" => "Requests",
		"bytesOut" => "Data sent",
		"cpuSeconds" => "CPU time",
		"awakeSeconds" => "Awake time",
		_ => name
	};

	private static string MeterValue(string name, double value) => name switch {
		"bytesOut" => value >= 1e9 ? $"{value / 1e9:0.00} GB" : $"{value / 1e6:0.0} MB",
		"cpuSeconds" or "awakeSeconds" => value >= 3600 ? $"{value / 3600:0.0} h" : $"{value / 60:0} min",
		_ => value.ToString("N0", CultureInfo.CurrentCulture)
	};

	private static string Local(string iso) => DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? ServiceText.Local(at) : iso;
}
