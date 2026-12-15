namespace Alexander.ProxyServer;

// Everything the relay is told by its host, from configuration (appsettings.json, then environment variables named
// Relay__Name, Relay__Limits__RequestsPerPeriod, ... - what a cloud host's "environment variables" screen sets).
// A limit of 0 means "not counted". Nothing here is a secret except KeysJson, which holds only hashes.
public sealed class RelayOptions {
	public const string Section = "Relay";

	// Shown to the PC and the phone (not a secret): which target this is.
	public string Name { get; set; } = "Alexander relay";

	// The access keys, as hashes: [{"id":"k1","label":"phone","scopes":["read","command"],"hash":"<sha256 of the key, base64url>","expires":"2027-01-01T00:00:00Z"}].
	// Made by the PC (deploy\Common.ps1 / Tools\Relay.ps1) - the keys themselves are never sent here, only their hashes.
	public string KeysJson { get; set; } = "";

	// A folder that survives restarts (a mounted volume), if the host has one: usage.json and logs\. Empty = nothing is written.
	public string DataDir { get; set; } = "";

	// Where the state, the command queue, who was seen and the usage counts live.
	//   "memory"    this process's memory: right for a host that runs exactly one instance (IBM Code Engine, Azure, a container).
	//   "dynamodb"  a DynamoDB table that every instance shares: what AWS Lambda needs, because it starts a second instance
	//               whenever two requests overlap. The build must have the DynamoDB package (deploy\Deploy-Aws.ps1 does that),
	//               and the function's role must be allowed to use the table.
	//   "file"      one instance with its table in a file under DataDir (relay-table.json): for a relay run at home (deploy\Deploy-Local.ps1).
	//               The people it knows, what they wrote, access requests and usage counts survive a restart; no cloud is involved.
	public string Store { get; set; } = "memory";

	// The DynamoDB table (Store = dynamodb), its region (empty = the host's own, AWS_REGION), and an address for a local
	// DynamoDB instead of AWS (empty = AWS).
	public string Table { get; set; } = "alexander-relay";
	public string Region { get; set; } = "";
	public string DynamoEndpoint { get; set; } = "";

	// Origins (https://host) whose pages may call this API - the other targets that serve the phone app. Comma separated.
	public string AllowedOrigins { get; set; } = "";

	// The next targets, in order (https://host, comma separated): told to clients when this one is near or over a limit.
	public string Peers { get; set; } = "";

	// Behind a cloud's proxy the client address and scheme come in X-Forwarded-*; true believes the last hop.
	public bool TrustProxy { get; set; } = true;

	// Longest a request may wait for news (seconds). 0 = no long polling: a host that bills by the second, or can serve only
	// one request at a time (AWS Lambda with a concurrency of 1), answers at once and the clients poll.
	public int MaxWaitSeconds { get; set; } = 25;

	// How often the PC looks for commands while no phone is looking, and how long a phone counts as "looking".
	public int IdlePollSeconds { get; set; } = 120;
	public int PresenceSeconds { get; set; } = 90;

	// How long a queued command waits for the PC before it is dropped, and a finished result is kept.
	public int CommandTtlSeconds { get; set; } = 300;

	// What the limits count over: "day" or "month" (UTC).
	public string Period { get; set; } = "month";

	// Percent of a limit at which the relay says "near" (clients and the PC start moving to the next target) and at which it
	// stops answering ("over"). Set the limits below what the host really allows: the host's own meter is the real one.
	public int NearPercent { get; set; } = 80;
	public int StopPercent { get; set; } = 95;

	// How long the relay counts as awake after its last request: a host that scales to zero keeps billing for a while.
	public int LingerSeconds { get; set; } = 60;

	public LimitOptions Limits { get; set; } = new();

	// Requests per key per minute, and wrong keys per address in ten minutes.
	public int KeyPerMinute { get; set; } = 300;
	public int BadKeysPer10Min { get; set; } = 12;

	// The request log: how many lines the relay keeps in memory (GET /v1/logs), and whether each is also written to the
	// console (the host's log service picks it up there). No bodies, no keys, no query strings, no full addresses.
	public int LogKeep { get; set; } = 2000;
	public bool LogToConsole { get; set; } = true;

	// Where the phone app's files are (empty: wwwroot beside the program, else Alexander.UI.Mobile\web found above it).
	public string WebRoot { get; set; } = "";

	public static string[] List(string text) =>
		text.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

// Per period (see Period). 0 = not counted.
public sealed class LimitOptions {
	public long RequestsPerPeriod { get; set; }
	public long BytesOutPerPeriod { get; set; }

	// CPU time the program used (what Azure App Service's free plan counts: 60 minutes a day).
	public long CpuSecondsPerPeriod { get; set; }

	// Seconds the instance was awake - serving, plus LingerSeconds after (what IBM Code Engine and Azure Container Apps
	// bill: multiply by the vCPU / memory of the instance to compare with their allowance).
	public long AwakeSecondsPerPeriod { get; set; }
}
