using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels.Hardware;

// Linux: pactl, the PulseAudio command line tool - PipeWire answers it too (pipewire-pulse), so this is the sound
// settings of nearly every desktop. Playback devices are "sinks", recording devices "sources" (the monitor sources
// that mirror a sink are left out: they are not microphones).
//
//   pactl --format=json list sinks|sources         the devices (PulseAudio 16 / PipeWire; older ones don't print JSON)
//   pactl get-default-sink|source                  which one is the default
//   pactl set-sink-volume NAME 60%                 (set-source-volume for recording)
//   pactl set-sink-mute NAME 1|0
//   pactl set-default-sink NAME
//   pactl set-sink-port NAME PORT                  speakers / headphones...
//
// Written from pactl's documented output; not run on a Linux machine by the one who wrote it.
internal sealed class LinuxAudio : IAudioBackend {
	public string Name => "Linux (pactl)";

	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

	public async Task<IReadOnlyList<AudioDevice>> ListAsync(AudioKind kind, CancellationToken cancellationToken) {
		var noun = Noun(kind);
		var listed = await PactlAsync(["--format=json", "list", noun + "s"], cancellationToken);

		if (!listed.Ok) {
			throw new InvalidOperationException(listed.Reason.Contains("format", StringComparison.OrdinalIgnoreCase) || listed.Reason.Contains("option", StringComparison.OrdinalIgnoreCase)
				? "This pactl can't print JSON (it needs PulseAudio 16 or PipeWire)."
				: $"pactl couldn't list the {noun}s: {listed.Reason}");
		}

		var chosen = await PactlAsync(["get-default-" + noun], cancellationToken);

		return ParseDevices(listed.Output, chosen.Ok ? chosen.Output.Trim() : "", kind);
	}

	public async Task SetAsync(AudioKind kind, string deviceId, string key, string value, CancellationToken cancellationToken) {
		var noun = Noun(kind);

		string[] arguments;

		switch (key) {
			case AudioKeys.Volume:
				arguments = [$"set-{noun}-volume", deviceId, value + "%"];
				break;

			case AudioKeys.Mute:
				arguments = [$"set-{noun}-mute", deviceId, value == "true" ? "1" : "0"];
				break;

			case AudioKeys.Default:
				if (value != "true") {
					throw new InvalidOperationException("A default can't be switched off: make another device the default instead.");
				}

				arguments = [$"set-default-{noun}", deviceId];
				break;

			case AudioKeys.Port:
				arguments = [$"set-{noun}-port", deviceId, value];
				break;

			default:
				throw new InvalidOperationException($"'{key}' can't be changed here.");
		}

		var result = await PactlAsync(arguments, cancellationToken);

		if (!result.Ok) {
			throw new InvalidOperationException($"pactl refused: {result.Reason}");
		}
	}

	private static string Noun(AudioKind kind) => kind == AudioKind.Recording ? "source" : "sink";

	private static async Task<AudioProcess.Result> PactlAsync(IEnumerable<string> arguments, CancellationToken cancellationToken) {
		try {
			return await AudioProcess.RunAsync("pactl", arguments, Timeout, cancellationToken);
		}
		catch (InvalidOperationException exception) when (exception.Message.Contains("couldn't be run", StringComparison.Ordinal)) {
			throw new InvalidOperationException("pactl isn't installed (it is in pulseaudio-utils, or pipewire-pulse): " + exception.Message);
		}
	}

	// --- reading what pactl printed -----------------------------------------------------------------------

	// The devices of a `pactl --format=json list sinks|sources`, and the name `get-default-...` gave (public so the
	// parsing can be tried without a Linux machine).
	public static List<AudioDevice> ParseDevices(string json, string defaultName, AudioKind kind) {
		JsonNode? root;

		try {
			root = JsonNode.Parse(json);
		}
		catch (JsonException) {
			throw new InvalidOperationException("pactl printed something that isn't JSON.");
		}

		var devices = new List<AudioDevice>();

		foreach (var item in root as JsonArray ?? new JsonArray()) {
			if (item is not JsonObject device || Text(device["name"]) is not { Length: > 0 } name) {
				continue;
			}

			// A recording list also holds a "monitor" of every playback device: what is playing, not a microphone.
			if (kind == AudioKind.Recording && (device["monitor_of_sink"] is JsonValue || Text(device["properties"]?["device.class"]) == "monitor")) {
				continue;
			}

			var values = new List<AudioValue>();

			if (Percent(device["volume"]) is { } volume) {
				values.Add(new AudioValue(AudioKeys.Volume, "Volume", volume.ToString(CultureInfo.InvariantCulture), AudioType.Percent, Writable: true, Max: 150, Note: "Above 100 the sound is amplified in software."));
			}

			if (device["mute"] is JsonValue mute && mute.TryGetValue<bool>(out var muted)) {
				values.Add(new AudioValue(AudioKeys.Mute, "Mute", muted ? "true" : "false", AudioType.Toggle, Writable: true));
			}

			values.Add(new AudioValue(AudioKeys.Default, "Default device", name == defaultName ? "true" : "false", AudioType.Toggle, Writable: true));

			if (device["ports"] is JsonArray { Count: > 0 } ports) {
				var names = ports.Select(port => Text((port as JsonObject)?["name"])).Where(text => text.Length > 0).ToList();
				var described = string.Join("; ", ports.Select(port => $"{Text((port as JsonObject)?["name"])}: {Text((port as JsonObject)?["description"])}"));

				values.Add(new AudioValue(AudioKeys.Port, "Port", Text(device["active_port"]), AudioType.Choice, Writable: names.Count > 1, Choices: names, Note: described));
			}

			var spec = Text(device["sample_specification"]);

			if (Regex.Match(spec, @"(\d+)\s*Hz", RegexOptions.IgnoreCase) is { Success: true } rate) {
				values.Add(new AudioValue(AudioKeys.Rate, "Sample rate", rate.Groups[1].Value, AudioType.Text, Writable: false, Unit: "Hz", Note: "The sound server's format for the device. Not changed from here."));
			}

			if (Regex.Match(spec, @"^\D*(\d+)") is { Success: true } bits) {
				values.Add(new AudioValue(AudioKeys.Bits, "Bit depth", bits.Groups[1].Value, AudioType.Text, Writable: false, Unit: "bit"));
			}

			if (Regex.Match(spec, @"(\d+)\s*ch", RegexOptions.IgnoreCase) is { Success: true } channels) {
				values.Add(new AudioValue(AudioKeys.Channels, "Channels", channels.Groups[1].Value, AudioType.Text, Writable: false));
			}

			var description = Text(device["description"]);
			var state = Text(device["state"]).ToLowerInvariant();

			devices.Add(new AudioDevice(name, description.Length > 0 ? description : name, Text(device["driver"]), state.Length == 0 ? "Ready" : char.ToUpperInvariant(state[0]) + state[1..], values));
		}

		return devices;
	}

	// The volume of the channels, as one number: their average ("value_percent" is "65%").
	private static int? Percent(JsonNode? volume) {
		if (volume is not JsonObject channels) {
			return null;
		}

		var found = new List<int>();

		foreach (var (_, channel) in channels) {
			if (Text((channel as JsonObject)?["value_percent"]).TrimEnd('%', ' ') is { Length: > 0 } digits && int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent)) {
				found.Add(percent);
			}
		}

		return found.Count == 0 ? null : (int)Math.Round(found.Average());
	}

	private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}
