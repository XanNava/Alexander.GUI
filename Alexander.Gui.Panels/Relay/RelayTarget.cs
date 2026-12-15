using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Relay;

internal sealed record RelayMeter(string Name, double Used, long Limit, double Percent);

// What the panel (and Tools\Relay.ps1 status, through status.json) shows for one target. Never a key.
internal sealed record RelayTargetStatus(
	string Name,
	string Kind,
	string Host,
	bool Enabled,
	// active (we are connected and working through it) | standby | near | over | down | rejected | unknown | off
	string State,
	string Level,
	string? Worst,
	string? ResetAt,
	IReadOnlyList<RelayMeter> Meters,
	bool? AgentOnline,
	string? LastOk,
	string? Error,
	int? LatencyMs,
	string? RetryAt);

internal sealed record RelayStatus(
	bool Enabled,
	bool Running,
	string? Active,
	bool Pinned,
	bool HasSign,
	IReadOnlyList<RelayTargetStatus> Targets,
	int CommandsDone,
	int CommandsRefused,
	string? LastPush,
	string? LastCommand,
	string? Problem);

// One target while the agent runs: its configuration, its keys (decrypted, in memory only) and what the last calls to it showed.
internal sealed class RelayTarget(RelayTargetConfig config) {
	public RelayTargetConfig Config { get; set; } = config;

	public string Name => Config.Name;
	public string Url => Config.Url;

	// What people and phones use: the public https address of a relay run on this PC, else the one this PC uses.
	public string PublicUrl => Config.PublicUrl.Length > 0 ? Config.PublicUrl : Config.Url;

	public string AgentKey = "";
	public string AdminKey = "";

	// ok | near | over, from the relay's own X-Alexander-Limit; unknown until it has been asked.
	public string Level = "unknown";
	public string? Worst;
	public string? ResetAt;
	public string? Period;
	public List<RelayMeter> Meters = [];
	public bool? AgentOnline;
	public DateTimeOffset? LastOk;
	public DateTimeOffset? LastStatusAt;
	public string? Error;
	public int? LatencyMs;
	public int MaxWaitS;
	public int UptimeS;
	public Dictionary<string, long> Channels = [];
	public bool PhonePresent;

	// "" | down | over | rejected - and when it may be tried again.
	public string Problem = "";
	public DateTimeOffset RetryAt = DateTimeOffset.MinValue;
	public int Fails;

	public bool Usable(DateTimeOffset now) => Config.Enabled && (Problem.Length == 0 || now >= RetryAt);

	public double Used(string meter) => Meters.FirstOrDefault(item => item.Name == meter)?.Used ?? 0;

	public void ReadMeters(JsonObject limit) {
		Period = limit["period"]?.GetValue<string>();
		Worst = limit["worst"]?.GetValue<string>();
		ResetAt = limit["resetAt"]?.GetValue<string>();
		Meters = [];

		if (limit["meters"] is JsonArray array) {
			foreach (var item in array.OfType<JsonObject>()) {
				Meters.Add(new RelayMeter(
					item["name"]?.GetValue<string>() ?? "",
					item["used"]?.GetValue<double>() ?? 0,
					item["limit"]?.GetValue<long>() ?? 0,
					item["percent"]?.GetValue<double>() ?? 0));
			}
		}
	}
}
