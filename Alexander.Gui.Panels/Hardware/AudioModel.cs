using System.Globalization;

namespace Alexander.Gui.Panels.Hardware;

// What the hardware audio panels (Playback, Recording) know about a sound device, the same on every operating
// system: a device is a list of values (volume, mute, whether it is the default, its sample rate...), and each
// value says whether it can be changed. Nothing here touches the screen or the operating system - the backends
// (AudioBackend.*.cs) fill it in, the panels (AudioPanel.cs) show it, the database (AudioDb.cs) keeps it.
internal enum AudioKind { Playback, Recording }

internal enum AudioType {
	// A whole number between Min and Max ("75").
	Percent,

	// "true" or "false".
	Toggle,

	// One of Choices.
	Choice,

	// Anything (a sample rate, a status): shown as it is.
	Text
}

// Keys every backend uses for the same thing (a backend leaves out the ones it can't know).
internal static class AudioKeys {
	public const string Volume = "volume";
	public const string Mute = "mute";
	public const string Default = "default";
	public const string DefaultComm = "defaultComm";
	public const string Enabled = "enabled";
	public const string Port = "port";
	public const string Rate = "rate";
	public const string Bits = "bits";
	public const string Channels = "channels";
}

// One value of a device. Value is the canonical text (a whole number, "true"/"false", a choice, or text): the same
// text the database holds, so a value is the same in the panel, in the database and on the command line.
internal sealed record AudioValue(
	string Key,
	string Label,
	string Value,
	AudioType Type,
	bool Writable,
	string Unit = "",
	IReadOnlyList<string>? Choices = null,
	int Min = 0,
	int Max = 100,
	string? Note = null) {

	// How the panel writes it in a cell.
	public string Shown => Type switch {
		AudioType.Percent => Value.Length == 0 ? "-" : Value + " %",
		AudioType.Toggle => Value == "true" ? "on" : "off",
		_ => Value.Length == 0 ? "-" : Unit.Length == 0 ? Value : Value + " " + Unit
	};

	// What it can be set to, in a few words.
	public string Range => Type switch {
		AudioType.Percent => $"{Min} to {Max}",
		AudioType.Toggle => "on / off",
		AudioType.Choice => string.Join(" / ", Choices ?? []),
		_ => ""
	};

	// The text a person typed, as this value's canonical text; throws FormatException with the reason when it
	// isn't a value this one can take. ("on", "yes", "1" and "true" all become "true"; "75%" becomes "75".)
	public string Canon(string typed) => AudioValues.Canon(this, typed);
}

internal static class AudioValues {
	public static string Canon(AudioValue like, string typed) {
		var text = (typed ?? "").Trim();

		switch (like.Type) {
			case AudioType.Percent:
				var digits = text.TrimEnd('%', ' ');

				if (!int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole)) {
					throw new FormatException($"{like.Label} is a whole number from {like.Min} to {like.Max}, not '{typed}'.");
				}

				if (whole < like.Min || whole > like.Max) {
					throw new FormatException($"{like.Label} is {like.Min} to {like.Max}, not {whole}.");
				}

				return whole.ToString(CultureInfo.InvariantCulture);

			case AudioType.Toggle:
				switch (text.ToLowerInvariant()) {
					case "true" or "on" or "yes" or "1" or "y":
						return "true";

					case "false" or "off" or "no" or "0" or "n":
						return "false";

					default:
						throw new FormatException($"{like.Label} is on or off, not '{typed}'.");
				}

			case AudioType.Choice:
				var choice = (like.Choices ?? []).FirstOrDefault(option => string.Equals(option, text, StringComparison.OrdinalIgnoreCase));

				return choice ?? throw new FormatException($"{like.Label} is one of: {string.Join(", ", like.Choices ?? [])}.");

			default:
				return text;
		}
	}
}

// One sound device. Id is the operating system's own (stable between runs), Name what the sound settings call it
// ("Speakers"), Description what it is made of ("Realtek High Definition Audio"), Status "Ready", "Disabled", "Not
// plugged in"...
internal sealed record AudioDevice(string Id, string Name, string Description, string Status, IReadOnlyList<AudioValue> Values) {
	public AudioValue? Find(string key) => Values.FirstOrDefault(value => value.Key == key);

	public bool IsDefault => Find(AudioKeys.Default)?.Value == "true";

	// The device's name for a list: the default one is marked.
	public string Title => Name.Length > 0 ? Name : Id;
}
