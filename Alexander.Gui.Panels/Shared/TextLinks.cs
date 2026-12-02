using System.Text.RegularExpressions;

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace Alexander.Gui.Panels;

// Output text with the files it mentions as links: a full path to a file
// that exists (C:\..., \\server\..., or %AppData%\... style) becomes a link
// that opens it in the Text editor. Everything else stays plain text.
internal static partial class TextLinks {
	// Long outputs are shown plain: finding links in them every update costs more than it's worth.
	private const int MaxScanned = 200_000;

	// A drive, UNC or %VARIABLE% start, then anything up to the first
	// ".ext" followed by the end, a space or punctuation.
	[GeneratedRegex(@"(?:[A-Za-z]:\\|\\\\|%[A-Za-z_]+%\\)[^\r\n""<>|*?]*?\.[A-Za-z0-9]{1,8}(?=$|[\s""'),;\]]|\.(?:\s|$))", RegexOptions.Multiline)]
	private static partial Regex PathPattern();

	// Whether a path exists, remembered for a few seconds (outputs are
	// re-shown on every line while a worker runs).
	private static readonly Dictionary<string, (bool Exists, DateTime Checked)> Seen = new(StringComparer.OrdinalIgnoreCase);
	private static readonly TimeSpan Remember = TimeSpan.FromSeconds(5);

	public static void Show(TextBlock block, string text, IPanelHost host) {
		block.Inlines.Clear();

		if (text.Length > MaxScanned) {
			block.Text = text;
			return;
		}

		var at = 0;
		var any = false;

		foreach (Match match in PathPattern().Matches(text)) {
			var path = Environment.ExpandEnvironmentVariables(match.Value);

			if (!Exists(path)) {
				continue;
			}

			any = true;

			if (match.Index > at) {
				block.Inlines.Add(new Run { Text = text[at..match.Index] });
			}

			var link = new Hyperlink();
			link.Inlines.Add(new Run { Text = match.Value });
			ToolTipService.SetToolTip(link, $"Open {path} in the Text editor");
			link.Click += (_, _) => PanelActions.OpenInEditor(host, path);
			block.Inlines.Add(link);
			at = match.Index + match.Length;
		}

		if (!any) {
			block.Text = text;
			return;
		}

		if (at < text.Length) {
			block.Inlines.Add(new Run { Text = text[at..] });
		}
	}

	private static bool Exists(string path) {
		var now = DateTime.UtcNow;

		if (Seen.TryGetValue(path, out var known) && now - known.Checked < Remember) {
			return known.Exists;
		}

		bool exists;

		try {
			exists = File.Exists(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
			exists = false;
		}

		if (Seen.Count > 500) {
			Seen.Clear();
		}

		Seen[path] = (exists, now);
		return exists;
	}
}
