using System.Globalization;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels;

// What AI requests cost, read back from output. Every AI request that shows
// in output ends with a usage line of one form:
//   "    claude-opus-5-5 (claude): 23,891 tokens in, 1,253 out · $0.12"
// (a worker's AI step, /ai ask; "(estimated)" may follow "out"). Adding up
// those lines gives a command's cost, a run's, or a worker's whole log.
internal static partial class AiCost {
	[GeneratedRegex(@"^\s*\S+ \([^)]*\): [\d,]+ tokens in, [\d,]+ out(?: \(estimated\))? · \$(\d+(?:\.\d+)?)\s*$", RegexOptions.CultureInvariant)]
	private static partial Regex UsageLine();

	// The cost on a usage line; null on any other line.
	public static decimal? Of(string line) {
		if (line.IndexOf(" tokens in, ", StringComparison.Ordinal) < 0) {
			return null;
		}

		var match = UsageLine().Match(line);
		return match.Success && decimal.TryParse(match.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var cost) ? cost : null;
	}

	// Every usage line's cost in some output, added up (0 when none).
	public static decimal Sum(string output) {
		var total = 0m;

		foreach (var line in output.Split('\n')) {
			if (Of(line.TrimEnd('\r')) is { } cost) {
				total += cost;
			}
		}

		return total;
	}

	// "$0.12"; under a cent "$0.0034".
	public static string Money(decimal cost) {
		return "$" + cost.ToString(cost is > 0 and < 0.01m ? "0.0000" : "0.00", CultureInfo.InvariantCulture);
	}
}
