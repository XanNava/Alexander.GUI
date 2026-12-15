namespace Alexander.Gui.Panels;

// The look of a group of output that draws a table - the console's [wrk] workers, and any other group that wants
// its own (a [svc] or [app] table, one day). A group asks for its look by name:
//     var look = GroupLooks.For(Host, "wrk");        // a TableLook: the standard one with the group's tint over it
// What the tint holds comes from two places, the second over the first:
//   * what the group's own code asks for (Defaults below), so a group looks like itself without anyone setting it;
//   * what the user wrote for it in the panel state ("groupLooks", in state.json under %AppData%\Alexander\Gui):
//         "groupLooks": { "Groups": { "wrk": { "Header": "#303794FF", "Light": "#30808080", "Grip": "#88FFFFFF" } } }
//     A part written there replaces the same part of the default; the parts it leaves out stay. The parts are
//     TableTint's: Header, HeaderText, Light, Dark, Grip, Accent (colours as "#RRGGBB" or "#AARRGGBB").
// Read when the panel makes its rows, so a change shows after the next reload of the panels.
internal static class GroupLooks {
	internal sealed class State {
		public Dictionary<string, TableTint> Groups { get; set; } = [];
	}

	private const string Key = "groupLooks";

	// What each group's code asks for. The workers' table has a faint blue header line (the database table's is the
	// plain surface colour).
	private static readonly Dictionary<string, TableTint> Defaults = new(StringComparer.OrdinalIgnoreCase) {
		["wrk"] = new TableTint { Header = "#303794FF" },

		// The hardware panels (Audio playback / recording): the same table, with a faint green header line.
		["hardware"] = new TableTint { Header = "#3034C28B" }
	};

	// The group's tint: its defaults with the user's parts over them.
	public static TableTint TintOf(IPanelHost host, string group) {
		var tint = new TableTint();

		if (Defaults.TryGetValue(group, out var own)) {
			Put(tint, own);
		}

		var written = host.LoadState<State>(Key).Groups ?? [];

		foreach (var (name, user) in written) {
			if (string.Equals(name, group, StringComparison.OrdinalIgnoreCase) && user is not null) {
				Put(tint, user);
			}
		}

		return tint;
	}

	public static TableLook For(IPanelHost host, string group) => new(host.Theme, TintOf(host, group));

	// Whether the group has a look of its own at all (its code asked for one, or the user wrote one): a group that
	// hasn't is drawn as it always was.
	public static bool Has(IPanelHost host, string group) {
		return Defaults.ContainsKey(group)
			|| (host.LoadState<State>(Key).Groups ?? []).Keys.Any(name => string.Equals(name, group, StringComparison.OrdinalIgnoreCase));
	}

	// The parts `from` sets go onto `onto`.
	private static void Put(TableTint onto, TableTint from) {
		onto.Header = from.Header ?? onto.Header;
		onto.HeaderText = from.HeaderText ?? onto.HeaderText;
		onto.Light = from.Light ?? onto.Light;
		onto.Dark = from.Dark ?? onto.Dark;
		onto.Grip = from.Grip ?? onto.Grip;
		onto.Accent = from.Accent ?? onto.Accent;
	}
}
