using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels.Hardware;

// macOS: nothing to install for most of it.
//   system_profiler SPAudioDataType -json     the devices, which is the default one, their sample rate and channels
//   osascript -e 'get volume settings'        "output volume:50, input volume:75, alert volume:100, output muted:false"
//   osascript -e 'set volume output volume 40' / 'input volume 40' / 'output muted true'
//   SwitchAudioSource -s NAME -t output|input making a device the default - only when it is installed
//                                              (brew install switchaudio-osx); macOS has no built-in command for it.
// The catch: macOS's own scripting reaches the volume and mute of the *default* device only, so a device that
// isn't the default shows no Volume row (make it the default, then it has one), and an input device has no mute.
//
// Written from the tools' documented output; not run on a Mac by the one who wrote it.
internal sealed class MacAudio : IAudioBackend {
	public string Name => "macOS (osascript, system_profiler)";

	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

	// A GUI program's PATH leaves out Homebrew's folders.
	private static string? Switcher => AudioProcess.Find("SwitchAudioSource", "/opt/homebrew/bin", "/usr/local/bin");

	public async Task<IReadOnlyList<AudioDevice>> ListAsync(AudioKind kind, CancellationToken cancellationToken) {
		var profile = await AudioProcess.RunAsync("system_profiler", ["SPAudioDataType", "-json"], Timeout, cancellationToken);

		if (!profile.Ok) {
			throw new InvalidOperationException($"system_profiler couldn't list the audio devices: {profile.Reason}");
		}

		var settings = await AudioProcess.RunAsync("osascript", ["-e", "get volume settings"], Timeout, cancellationToken);

		return ParseDevices(profile.Output, settings.Ok ? settings.Output : "", kind, Switcher is not null);
	}

	public async Task SetAsync(AudioKind kind, string deviceId, string key, string value, CancellationToken cancellationToken) {
		var side = kind == AudioKind.Recording ? "input" : "output";

		switch (key) {
			case AudioKeys.Volume or AudioKeys.Mute:
				if (key == AudioKeys.Mute && kind == AudioKind.Recording) {
					throw new InvalidOperationException("macOS has no mute for a microphone: set its volume to 0.");
				}

				// The script changes the default device: make sure that's the one meant.
				if (Switcher is { } finder) {
					var current = await AudioProcess.RunAsync(finder, ["-c", "-t", side], Timeout, cancellationToken);

					if (current.Ok && current.Output.Trim() is { Length: > 0 } now && !now.Equals(deviceId, StringComparison.Ordinal)) {
						throw new InvalidOperationException($"macOS only changes the volume of its default {side} device, which is '{now}' now, not '{deviceId}'.");
					}
				}

				var script = key == AudioKeys.Volume ? $"set volume {side} volume {value}" : $"set volume output muted {value}";
				await Osascript(script, cancellationToken);
				return;

			case AudioKeys.Default:
				if (value != "true") {
					throw new InvalidOperationException("A default can't be switched off: make another device the default instead.");
				}

				var switcher = Switcher ?? throw new InvalidOperationException("Changing the default device needs SwitchAudioSource (brew install switchaudio-osx): macOS has no built-in command for it.");
				var result = await AudioProcess.RunAsync(switcher, ["-s", deviceId, "-t", side], Timeout, cancellationToken);

				if (!result.Ok) {
					throw new InvalidOperationException($"SwitchAudioSource refused: {result.Reason}");
				}

				return;

			default:
				throw new InvalidOperationException($"'{key}' can't be changed here.");
		}
	}

	private static async Task Osascript(string script, CancellationToken cancellationToken) {
		var result = await AudioProcess.RunAsync("osascript", ["-e", script], Timeout, cancellationToken);

		if (!result.Ok) {
			throw new InvalidOperationException($"macOS refused: {result.Reason}");
		}
	}

	// --- reading what the tools printed -------------------------------------------------------------------

	// The devices of `system_profiler SPAudioDataType -json`, with the default device's volume from `get volume
	// settings` (public so the parsing can be tried without a Mac).
	public static List<AudioDevice> ParseDevices(string profileJson, string volumeSettings, AudioKind kind, bool canSwitch) {
		JsonNode? root;

		try {
			root = JsonNode.Parse(profileJson);
		}
		catch (JsonException) {
			throw new InvalidOperationException("system_profiler printed something that isn't JSON.");
		}

		var side = kind == AudioKind.Recording ? "input" : "output";
		var devices = new List<AudioDevice>();

		foreach (var group in root?["SPAudioDataType"] as JsonArray ?? new JsonArray()) {
			foreach (var item in group?["_items"] as JsonArray ?? new JsonArray()) {
				if (item is not JsonObject device || Text(device["_name"]) is not { Length: > 0 } name) {
					continue;
				}

				var channels = Whole(device[$"coreaudio_device_{side}"]);

				// A device with no channels this way (a microphone is not a playback device).
				if (channels <= 0) {
					continue;
				}

				var isDefault = Text(device[$"coreaudio_default_audio_{side}_device"]) == "spaudio_yes";
				var values = new List<AudioValue>();

				if (isDefault) {
					var settings = Settings(volumeSettings);

					if (settings.TryGetValue(side + " volume", out var volume) && int.TryParse(volume, NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent)) {
						values.Add(new AudioValue(AudioKeys.Volume, "Volume", percent.ToString(CultureInfo.InvariantCulture), AudioType.Percent, Writable: true));
					}

					if (kind == AudioKind.Playback && settings.TryGetValue("output muted", out var muted)) {
						values.Add(new AudioValue(AudioKeys.Mute, "Mute", muted == "true" ? "true" : "false", AudioType.Toggle, Writable: true));
					}
				}

				values.Add(new AudioValue(AudioKeys.Default, "Default device", isDefault ? "true" : "false", AudioType.Toggle, Writable: canSwitch, Note: canSwitch ? null : "Needs SwitchAudioSource (brew install switchaudio-osx)."));

				if (Whole(device["coreaudio_device_srate"]) is > 0 and var rate) {
					values.Add(new AudioValue(AudioKeys.Rate, "Sample rate", rate.ToString(CultureInfo.InvariantCulture), AudioType.Text, Writable: false, Unit: "Hz", Note: "Set in Audio MIDI Setup. Not changed from here."));
				}

				values.Add(new AudioValue(AudioKeys.Channels, "Channels", channels.ToString(CultureInfo.InvariantCulture), AudioType.Text, Writable: false));

				var made = Text(device["coreaudio_device_manufacturer"]);

				devices.Add(new AudioDevice(name, name, made, "Ready", values));
			}
		}

		return devices;
	}

	// "output volume:50, input volume:75, alert volume:100, output muted:false" -> {"output volume": "50", ...}
	private static Dictionary<string, string> Settings(string text) {
		var found = new Dictionary<string, string>(StringComparer.Ordinal);

		foreach (Match match in Regex.Matches(text, @"([a-z ]+):\s*([^,\r\n]+)")) {
			found[match.Groups[1].Value.Trim()] = match.Groups[2].Value.Trim();
		}

		return found;
	}

	private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

	// A number the profiler may print as a number or as text.
	private static int Whole(JsonNode? node) {
		if (node is JsonValue value) {
			if (value.TryGetValue<int>(out var number)) {
				return number;
			}

			if (value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) {
				return parsed;
			}
		}

		return 0;
	}
}
