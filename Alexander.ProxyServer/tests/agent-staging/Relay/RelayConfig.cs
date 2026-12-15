using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels.Relay;

// One cloud server the PC can use as its relay. The keys are DPAPI-protected (base64) - the same protection the phone keys and the
// AI keys have: only this Windows user can open them, and the cloud only ever has their hashes.
internal sealed class RelayTargetConfig {
	public string Name { get; set; } = "";

	// ibm | aws | azure | local | other - a label for the panel. "local" is a relay run on this PC for testing at home (Deploy-Local.ps1): friend links leave it out
	// while any other relay is on, so a link made now still works away from home.
	public string Kind { get; set; } = "other";

	// https://host (http only to this PC, for tests).
	public string Url { get; set; } = "";

	// For a relay on this PC: the https address phones and friends reach it by (a Tailscale "serve" in front of it), while Url (loopback) is what this PC uses.
	// Empty for every other relay: people use Url.
	public string PublicUrl { get; set; } = "";
	public bool Enabled { get; set; } = true;

	public string AgentKeyId { get; set; } = "";
	public string AgentKey { get; set; } = "";
	public string AdminKeyId { get; set; } = "";
	public string AdminKey { get; set; } = "";
	public string PhoneKeyId { get; set; } = "";
	public string PhoneKey { get; set; } = "";

	// The home-screen widget's key: scope "read" only, so the widget can look at the state but never send a command (it is also what
	// makes it a separate key: revoking it stops the widget and leaves the phone paired). Empty until a deploy has made one.
	public string WidgetKeyId { get; set; } = "";
	public string WidgetKey { get; set; } = "";
}

// %AppData%\Alexander\Gui\relay\targets.json
internal sealed class RelayConfigFile {
	// The whole relay: off until it is turned on (the panel's switch, or "enabled": true here).
	public bool Enabled { get; set; }
	public List<RelayTargetConfig> Targets { get; set; } = [];

	// Ids of phone keys that must stop working (sent to every target each time the PC connects).
	public List<string> Revoked { get; set; } = [];
}

// What the agent last read from a target, kept so a relay that restarts and forgets its counts can be told them again.
internal sealed class RelaySeen {
	public string Period { get; set; } = "";
	public double Requests { get; set; }
	public double BytesIn { get; set; }
	public double BytesOut { get; set; }
	public double CpuSeconds { get; set; }
	public double AwakeSeconds { get; set; }
	public int UptimeS { get; set; }
}

// The relay folder: targets.json, the inbox the deploy scripts drop new targets in, sign.bin, seen.json, agent.log.
internal sealed partial class RelayStore(string folder) {
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

	[GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$", RegexOptions.CultureInvariant)]
	private static partial Regex NameShape();

	public string Folder { get; } = folder;
	public string ConfigPath => Path.Combine(Folder, "targets.json");
	public string InboxPath => Path.Combine(Folder, "inbox");
	public string SignPath => Path.Combine(Folder, "sign.bin");
	public string SeenPath => Path.Combine(Folder, "seen.json");
	public string StatusPath => Path.Combine(Folder, "status.json");
	public string LogPath => Path.Combine(Folder, "agent.log");

	public static bool ValidName(string name) => NameShape().IsMatch(name);

	// A target's address as a plain "scheme://host[:port]": https, or http to this PC only; null when it is neither.
	public static string? NormalizeUrl(string text) {
		if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0) {
			return null;
		}

		if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) {
			return null;
		}

		return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
	}

	// The address people outside this PC use: "" (none), or a plain https address; null when it is something else (a path, a login, http).
	public static string? NormalizePublicUrl(string text) {
		if (string.IsNullOrWhiteSpace(text)) {
			return "";
		}

		if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0) {
			return null;
		}

		return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
	}

	public RelayConfigFile Load() {
		try {
			return File.Exists(ConfigPath) && JsonSerializer.Deserialize<RelayConfigFile>(File.ReadAllText(ConfigPath), Json) is { } config ? config : new RelayConfigFile();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return new RelayConfigFile();
		}
	}

	public void Save(RelayConfigFile config) {
		Directory.CreateDirectory(Folder);
		WriteAtomic(ConfigPath, JsonSerializer.Serialize(config, Json));
	}

	public Dictionary<string, RelaySeen> LoadSeen() {
		try {
			return File.Exists(SeenPath) && JsonSerializer.Deserialize<Dictionary<string, RelaySeen>>(File.ReadAllText(SeenPath), Json) is { } seen ? seen : [];
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return [];
		}
	}

	public void SaveSeen(Dictionary<string, RelaySeen> seen) {
		try {
			Directory.CreateDirectory(Folder);
			WriteAtomic(SeenPath, JsonSerializer.Serialize(seen, Json));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Only a convenience: a relay that restarts then starts counting from zero.
		}
	}

	// The deploy scripts leave one file per target in inbox\ ({"version":1,"name","kind","url","agentKey",...}, keys already DPAPI-protected).
	// Each is read, added to (or replaces the target of the same name in) targets.json, and deleted. Returns what it did, one line each.
	public List<string> ImportInbox() {
		var done = new List<string>();

		if (!Directory.Exists(InboxPath)) {
			return done;
		}

		foreach (var file in Directory.EnumerateFiles(InboxPath, "*.json").Take(20)) {
			try {
				if (new FileInfo(file).Length > 20_000) {
					done.Add($"{Path.GetFileName(file)}: too big, left alone");
					continue;
				}

				using var document = JsonDocument.Parse(File.ReadAllText(file));
				var root = document.RootElement;

				string Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

				var name = Text("name");
				var url = NormalizeUrl(Text("url"));

				if (root.TryGetProperty("version", out var version) && version.TryGetInt32(out var number) && number != 1) {
					done.Add($"{Path.GetFileName(file)}: a newer format than this Alexander reads, left alone");
					continue;
				}

				// A widget key for a server that is already here ({"version":1,"name","widgetKeyId","widgetKey"}: what Deploy-Aws.ps1 -Update leaves,
				// because it adds a key to the running relay without making the others again).
				if (Text("agentKey").Length == 0 && Text("phoneKey").Length == 0 && Text("widgetKey").Length > 0) {
					var current = Load();

					if (!ValidName(name) || current.Targets.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } known) {
						done.Add($"{Path.GetFileName(file)}: a widget key for a server this PC doesn't have, left alone");
						continue;
					}

					known.WidgetKeyId = Text("widgetKeyId");
					known.WidgetKey = Text("widgetKey");
					Save(current);
					File.Delete(file);
					done.Add($"{name}: widget key added");
					continue;
				}

				// A public address for a server that is already here ({"version":1,"name","publicUrl"}: what Deploy-Local.ps1 -Update leaves when it was
				// given a new one). An empty one takes the address away again.
				if (Text("agentKey").Length == 0 && Text("phoneKey").Length == 0 && Text("widgetKey").Length == 0 && root.TryGetProperty("publicUrl", out _)) {
					var current = Load();

					if (!ValidName(name) || current.Targets.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } known || NormalizePublicUrl(Text("publicUrl")) is not { } address) {
						done.Add($"{Path.GetFileName(file)}: a public address for a server this PC doesn't have, or not a plain https address, left alone");
						continue;
					}

					known.PublicUrl = address;
					Save(current);
					File.Delete(file);
					done.Add($"{name}: public address {(address.Length == 0 ? "removed" : "set")}");
					continue;
				}

				if (!ValidName(name) || url is null || Text("agentKey").Length == 0 || Text("phoneKey").Length == 0) {
					done.Add($"{Path.GetFileName(file)}: not a usable target (name, https address, agentKey and phoneKey are needed), left alone");
					continue;
				}

				var config = Load();
				var existing = config.Targets.FirstOrDefault(target => target.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
				var target = existing ?? new RelayTargetConfig { Name = name };
				target.Kind = Text("kind") is { Length: > 0 and <= 20 } kind ? kind : "other";
				target.Url = url;
				target.AgentKeyId = Text("agentKeyId");
				target.AgentKey = Text("agentKey");
				target.AdminKeyId = Text("adminKeyId");
				target.AdminKey = Text("adminKey");
				target.PhoneKeyId = Text("phoneKeyId");
				target.PhoneKey = Text("phoneKey");

				// Optional: the https address people use for a relay on this PC (a bad one is ignored; the one it had stays).
				if (root.TryGetProperty("publicUrl", out _) && NormalizePublicUrl(Text("publicUrl")) is { } publicAddress) {
					target.PublicUrl = publicAddress;
				}

				// Optional: a server deployed before the widget existed has none (and keeps the one it had if this file has none).
				if (Text("widgetKey").Length > 0) {
					target.WidgetKeyId = Text("widgetKeyId");
					target.WidgetKey = Text("widgetKey");
				}

				if (existing is null) {
					config.Targets.Add(target);
				}

				Save(config);
				File.Delete(file);
				done.Add($"{name}: {(existing is null ? "added" : "updated")} ({url})");
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				done.Add($"{Path.GetFileName(file)}: couldn't be read, left alone");
			}
		}

		return done;
	}

	private static void WriteAtomic(string path, string text) {
		var temporary = path + ".tmp";
		File.WriteAllText(temporary, text);
		File.Move(temporary, path, overwrite: true);
	}
}
