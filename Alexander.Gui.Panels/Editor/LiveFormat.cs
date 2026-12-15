using System.Text;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels.Editor;

// How a piece of a line is drawn in the Text editor's Format view (the markers - ** ` ~~ [](..) - are gone from it).
[Flags]
internal enum Look {
	None = 0,
	Bold = 1,
	Italic = 2,
	Strike = 4,
	Code = 8,
	Link = 16
}

// A run of text with one look; Url is set for [text](url) and bare web addresses.
internal readonly record struct Piece(string Text, Look Look, string? Url = null);

internal enum LineKind { Blank, Paragraph, Heading, Task, Bullet, Numbered, Quote, Rule, Fence, Code }

// What one line is: its kind, how far it's indented, where its text starts (after "- [ ] ", "## ", "1. " ...) and the text.
// Level: a heading's # count, a numbered line's number.
internal sealed record LineInfo(LineKind Kind, int Level, int Indent, int PrefixLength, bool Done, string Content);

// The Markdown-like notes the Format view shows: pure functions on lines of text (no UI), so they can be
// tried in a plain console project. A note is plain text - nothing here changes what the file is.
internal static partial class LiveFormat {
	// Files the Format view is offered for.
	private static readonly string[] Extensions = [".txt", ".md", ".markdown", ".todo"];

	// The notepad button's files (the GUI's PanelNotes keeps the same folder): they open in the Format view.
	public static string NotesFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "notes");

	public static bool Applies(string path) {
		return Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
	}

	public static bool IsNote(string path) {
		try {
			var folder = Path.GetFullPath(NotesFolder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
			return Path.GetFullPath(path).StartsWith(folder, StringComparison.OrdinalIgnoreCase);
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			return false;
		}
	}

	[GeneratedRegex(@"^(?<hash>#{1,6})[ \t]+(?<rest>.*)$")]
	private static partial Regex HeadingLine();

	[GeneratedRegex(@"^[ \t]*([-*_])(?:[ \t]*\1){2,}[ \t]*$")]
	private static partial Regex RuleLine();

	[GeneratedRegex(@"^(?<indent>[ \t]*)(?<mark>[-*+])[ \t]+\[(?<box>[ xX])\](?:[ \t]+|$)")]
	private static partial Regex TaskLine();

	[GeneratedRegex(@"^(?<indent>[ \t]*)(?<mark>[-*+•])[ \t]+")]
	private static partial Regex BulletLine();

	[GeneratedRegex(@"^(?<indent>[ \t]*)(?<num>\d{1,6})(?<sep>[.)])[ \t]+")]
	private static partial Regex NumberedLine();

	[GeneratedRegex(@"^(?<indent>[ \t]*)>[ ]?")]
	private static partial Regex QuoteLine();

	[GeneratedRegex(@"^(?<text>https?://[^\s<>""]+?)(?<tail>[.,;:!?)\]]*)(?=\s|$)")]
	private static partial Regex WebAddress();

	// --- lines ---------------------------------------------------------------------------

	public static bool IsFence(string line) {
		return line.AsSpan().TrimStart().StartsWith("```", StringComparison.Ordinal);
	}

	// For each line: is it inside a ``` block (before the line itself counts)?
	public static bool[] FenceStates(IReadOnlyList<string> lines) {
		var states = new bool[lines.Count];
		var inside = false;

		for (var index = 0; index < lines.Count; index++) {
			states[index] = inside;

			if (IsFence(lines[index])) {
				inside = !inside;
			}
		}

		return states;
	}

	public static LineInfo Classify(string line, bool inFence = false) {
		if (IsFence(line)) {
			return new LineInfo(LineKind.Fence, 0, 0, line.Length, false, line.Trim().TrimStart('`').Trim());
		}

		if (inFence) {
			return new LineInfo(LineKind.Code, 0, 0, 0, false, line);
		}

		if (line.Trim().Length == 0) {
			return new LineInfo(LineKind.Blank, 0, 0, line.Length, false, "");
		}

		if (HeadingLine().Match(line) is { Success: true } heading) {
			var rest = heading.Groups["rest"];
			return new LineInfo(LineKind.Heading, heading.Groups["hash"].Length, 0, rest.Index, false, rest.Value);
		}

		if (RuleLine().IsMatch(line)) {
			return new LineInfo(LineKind.Rule, 0, 0, line.Length, false, "");
		}

		if (TaskLine().Match(line) is { Success: true } task) {
			return new LineInfo(LineKind.Task, 0, Width(task.Groups["indent"].Value), task.Length, task.Groups["box"].Value != " ", line[task.Length..]);
		}

		if (BulletLine().Match(line) is { Success: true } bullet) {
			return new LineInfo(LineKind.Bullet, 0, Width(bullet.Groups["indent"].Value), bullet.Length, false, line[bullet.Length..]);
		}

		if (NumberedLine().Match(line) is { Success: true } numbered) {
			_ = int.TryParse(numbered.Groups["num"].Value, out var number);
			return new LineInfo(LineKind.Numbered, number, Width(numbered.Groups["indent"].Value), numbered.Length, false, line[numbered.Length..]);
		}

		if (QuoteLine().Match(line) is { Success: true } quote) {
			return new LineInfo(LineKind.Quote, 0, Width(quote.Groups["indent"].Value), quote.Length, false, line[quote.Length..]);
		}

		var indent = line.Length - line.TrimStart().Length;
		return new LineInfo(LineKind.Paragraph, 0, Width(line[..indent]), indent, false, line[indent..]);
	}

	// Indent in columns (a tab = 4).
	private static int Width(string indent) {
		return indent.Sum(character => character == '\t' ? 4 : 1);
	}

	// --- inline: **bold** *italic* ~~strike~~ `code` [text](url) https://... ----------------------

	public static List<Piece> Inline(string text) {
		var pieces = new List<Piece>();
		Parse(text, Look.None, null, pieces);

		// Neighbours that look the same are one piece.
		var merged = new List<Piece>(pieces.Count);

		foreach (var piece in pieces.Where(piece => piece.Text.Length > 0)) {
			if (merged.Count > 0 && merged[^1].Look == piece.Look && merged[^1].Url == piece.Url) {
				merged[^1] = merged[^1] with { Text = merged[^1].Text + piece.Text };
			} else {
				merged.Add(piece);
			}
		}

		return merged;
	}

	private static void Parse(string text, Look look, string? url, List<Piece> into) {
		var plain = new StringBuilder();
		var at = 0;

		void Flush() {
			if (plain.Length > 0) {
				into.Add(new Piece(plain.ToString(), look, url));
				plain.Clear();
			}
		}

		while (at < text.Length) {
			var character = text[at];

			// `code`: nothing inside it is read.
			if (character == '`') {
				var close = text.IndexOf('`', at + 1);

				if (close > at + 1) {
					Flush();
					into.Add(new Piece(text[(at + 1)..close], look | Look.Code, url));
					at = close + 1;
					continue;
				}
			}

			// [text](address)
			if (character == '[') {
				var middle = text.IndexOf("](", at + 1, StringComparison.Ordinal);
				var end = middle < 0 ? -1 : text.IndexOf(')', middle + 2);

				if (middle > at + 1 && end > middle + 2 && text.IndexOf('[', at + 1, middle - at - 1) < 0) {
					Flush();
					Parse(text[(at + 1)..middle], look | Look.Link, text[(middle + 2)..end], into);
					at = end + 1;
					continue;
				}
			}

			// A bare web address.
			if (character == 'h' && (at == 0 || !char.IsLetterOrDigit(text[at - 1])) && WebAddress().Match(text[at..]) is { Success: true } address) {
				Flush();
				into.Add(new Piece(address.Groups["text"].Value, look | Look.Link, address.Groups["text"].Value));
				at += address.Groups["text"].Length;
				continue;
			}

			// **bold**, __bold__, ~~strike~~, then *italic* and _italic_
			var (marker, added) = MarkerAt(text, at);

			if (marker is not null && Opens(text, at, marker)) {
				var close = FindClose(text, at + marker.Length, marker);

				if (close > at + marker.Length) {
					Flush();
					Parse(text[(at + marker.Length)..close], look | added, url, into);
					at = close + marker.Length;
					continue;
				}
			}

			plain.Append(character);
			at++;
		}

		Flush();
	}

	private static (string? Marker, Look Look) MarkerAt(string text, int at) {
		var two = at + 1 < text.Length ? text.AsSpan(at, 2) : default;

		if (two is "**" or "__") {
			return (two.ToString(), Look.Bold);
		}

		if (two is "~~") {
			return ("~~", Look.Strike);
		}

		return text[at] is '*' or '_' ? (text[at].ToString(), Look.Italic) : (null, Look.None);
	}

	// The opening marker is followed by something that isn't a space; an _ doesn't open inside a word (snake_case).
	private static bool Opens(string text, int at, string marker) {
		var next = at + marker.Length;

		if (next >= text.Length || char.IsWhiteSpace(text[next])) {
			return false;
		}

		if (marker.Length == 1 && text[next] == marker[0]) {
			return false;
		}

		return marker[0] != '_' || at == 0 || !char.IsLetterOrDigit(text[at - 1]);
	}

	// The marker that closes it: not after a space, and (for one character) not part of a pair.
	private static int FindClose(string text, int from, string marker) {
		for (var found = text.IndexOf(marker, from, StringComparison.Ordinal); found >= 0; found = text.IndexOf(marker, found + 1, StringComparison.Ordinal)) {
			if (found == from || char.IsWhiteSpace(text[found - 1])) {
				continue;
			}

			if (marker.Length == 1) {
				var same = marker[0];

				if (text[found - 1] == same || found + 1 < text.Length && text[found + 1] == same) {
					continue;
				}

				if (same == '_' && found + 1 < text.Length && char.IsLetterOrDigit(text[found + 1])) {
					continue;
				}
			}

			return found;
		}

		return -1;
	}

	// --- Enter: the start of the next list item ----------------------------------------------

	// What Enter at the end of `before` (the line's text up to the caret) adds at the start of the new line:
	// "- [ ] ", "- ", "3. ", "> " with the same indent - or null on a line that isn't a list item.
	// endsList: the item is empty, so Enter ends the list (the marker goes) instead of starting another item.
	public static string? Continue(string before, out bool endsList) {
		endsList = false;
		var info = Classify(before);

		if (info.Kind is not (LineKind.Task or LineKind.Bullet or LineKind.Numbered or LineKind.Quote) || before.Length < info.PrefixLength) {
			return null;
		}

		endsList = info.Content.Trim().Length == 0;
		var indent = before[..(before.Length - before.TrimStart().Length)];

		return info.Kind switch {
			LineKind.Task => indent + BulletMark(before) + " [ ] ",
			LineKind.Bullet => indent + BulletMark(before) + " ",
			LineKind.Numbered => indent + (info.Level + 1) + (NumberedLine().Match(before).Groups["sep"].Value) + " ",
			_ => indent + "> "
		};
	}

	private static string BulletMark(string line) {
		return line.TrimStart()[0].ToString();
	}

	// --- the toolbar: each gives the line's new text -----------------------------------------

	// **bold** / *italic* / ~~strike~~ / `code` around the selection (start, length) of a line; marks that are
	// already there - inside the selection or just outside it - come off instead. Nothing selected: the marks
	// go in with the caret between them.
	public static (string Line, int Start, int Length) Wrap(string line, int start, int length, string open, string close) {
		start = Math.Clamp(start, 0, line.Length);
		length = Math.Clamp(length, 0, line.Length - start);
		var before = line[..start];
		var selected = line.Substring(start, length);
		var after = line[(start + length)..];

		if (selected.Length >= open.Length + close.Length && selected.StartsWith(open, StringComparison.Ordinal) && selected.EndsWith(close, StringComparison.Ordinal)) {
			var inner = selected[open.Length..^close.Length];
			return (before + inner + after, start, inner.Length);
		}

		// Outside the selection - but an italic * isn't the end of a bold **.
		var pair = open.Length == 1 && before.EndsWith(open + open, StringComparison.Ordinal);

		if (!pair && before.EndsWith(open, StringComparison.Ordinal) && after.StartsWith(close, StringComparison.Ordinal)) {
			return (before[..^open.Length] + selected + after[close.Length..], start - open.Length, length);
		}

		return (before + open + selected + close + after, start + open.Length, length);
	}

	// A heading: none -> # -> ## -> ### -> none (the text of a list item or a quote stays).
	public static string CycleHeading(string line) {
		var info = Classify(line);

		if (info.Kind == LineKind.Heading) {
			return info.Level >= 3 ? info.Content : new string('#', info.Level + 1) + " " + info.Content;
		}

		return "# " + Plain(info);
	}

	// - item / plain
	public static string ToggleBullet(string line) {
		var info = Classify(line);
		var indent = new string(' ', info.Indent);
		return info.Kind == LineKind.Bullet ? indent + info.Content : indent + "- " + Plain(info);
	}

	// - [ ] task / plain
	public static string ToggleTask(string line) {
		var info = Classify(line);
		var indent = new string(' ', info.Indent);
		return info.Kind == LineKind.Task ? indent + info.Content : indent + "- [ ] " + Plain(info);
	}

	// [ ] <-> [x] on a task (anything else becomes a task, done).
	public static string ToggleDone(string line) {
		var info = Classify(line);

		if (info.Kind != LineKind.Task) {
			return new string(' ', info.Indent) + "- [x] " + Plain(info);
		}

		var open = line.IndexOf('[');
		return line[..(open + 1)] + (info.Done ? ' ' : 'x') + line[(open + 2)..];
	}

	public static string Indent(string line) {
		return "  " + line;
	}

	public static string Outdent(string line) {
		if (line.StartsWith('\t')) {
			return line[1..];
		}

		var spaces = Math.Min(2, line.Length - line.TrimStart(' ').Length);
		return line[spaces..];
	}

	// The line's words without its marker (a list item's text, a heading's...).
	private static string Plain(LineInfo info) {
		return info.Kind is LineKind.Blank or LineKind.Rule ? "" : info.Content;
	}
}
