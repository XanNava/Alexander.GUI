using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels;

// A TL;DR of some output: one line (at most MaxLine characters - short
// enough for a third of the window), a few points, when it was made, and
// one short explanation per error line it was given (in their order).
internal sealed record TldrResult(string Line, IReadOnlyList<string> Points, DateTimeOffset Made) {
	public IReadOnlyList<string> Errors { get; init; } = [];

	// What its request cost (null: unknown, or made before costs were kept).
	public decimal? Cost { get; init; }
}

// TL;DRs for any output, one AI request each, made only when asked (a
// TL;DR button). Any panel can use it: MakeAsync(host, text, maxLine).
//   * The request goes through "ai.ask" (the active command window's Shell,
//     the default AI client), under the usual limits and budget.
//   * Long output is cut to its start and end first.
//   * Every TL;DR made for a text is kept (Host.Shared, so a panel reloading
//     keeps them), oldest first: its versions. Asking again without fresh
//     gives the newest one - the same output never costs a second request
//     unless you ask for a new one.
internal static class OutputTldr {
	public const int MinLine = 24;
	private const int MaxInput = 60_000;
	private const string CacheKey = "tldr.versions";

	private const string Prompt =
		"Summarize the output below for someone skimming it. Reply in exactly this form and nothing else:\n" +
		"LINE: <the whole output in one plain line of at most {0} characters>\n" +
		"TLDR:\n" +
		"- <3 to 6 short points: what ran, what happened, results, errors or warnings, anything left to do>\n" +
		"No Markdown besides the leading dashes.";

	// Added when the output has error lines: one explanation each.
	private const string ErrorsPrompt =
		"\nThen, for each of the numbered error lines listed after the output, one short line saying what went wrong (and the likely fix, if clear):\n" +
		"ERRORS:\n" +
		"1. <error 1>\n" +
		"2. <error 2>\n" +
		"(one per error line, in the same order; if a line isn't really an error - like \"0 Error(s)\" - say so)";

	// The prefix that marks a stored error explanation among the points.
	private const string ErrorMark = "ERR:";

	// ...and the one that holds what the request cost.
	private const string CostMark = "COST:";

	// Every TL;DR made for this text, oldest first (each line fitted to maxLine).
	public static IReadOnlyList<TldrResult> Versions(IPanelHost host, string text, int maxLine) {
		return Cache(host).TryGetValue(Key(text), out var saved)
			? saved.Select(version => Read(version, Math.Max(MinLine, maxLine))).ToList()
			: [];
	}

	// The newest one made for this text, if any.
	public static TldrResult? Cached(IPanelHost host, string text, int maxLine) {
		return Versions(host, text, maxLine).LastOrDefault();
	}

	// The newest TL;DR, or - fresh, or none yet - a new one (one AI
	// request, added as the newest version). Throws InvalidOperationException
	// with why it couldn't (no command window, a limit, the AI's error).
	// errorLines: the output's lines flagged as errors - each gets an explanation.
	public static async Task<TldrResult> MakeAsync(IPanelHost host, string text, int maxLine, CancellationToken cancellationToken, bool fresh = false, IReadOnlyList<string>? errorLines = null) {
		maxLine = Math.Max(MinLine, maxLine);

		if (!fresh && Cached(host, text, maxLine) is { } done) {
			return done;
		}

		var errors = errorLines?.Take(30).ToList() ?? [];
		var prompt = string.Format(System.Globalization.CultureInfo.InvariantCulture, Prompt, maxLine) + (errors.Count > 0 ? ErrorsPrompt : "");
		var input = Shorten(text);

		if (errors.Count > 0) {
			input += "\n\n--- error lines ---\n" + string.Join('\n', errors.Select((line, index) => $"{index + 1}. {line}"));
		}

		var payload = new JsonObject {
			["prompt"] = prompt,
			["input"] = input
		};

		var said = "";
		decimal? cost = null;
		string? answer = null;

		// The Claude app's window is open: posted there, and its reply read
		// back (ClaudeApp) - no API request.
		if (ClaudeApp.Ready) {
			said = (await ClaudeApp.SendAsync($"{prompt}\n\n--- the output ---\n{input}", null, cancellationToken, TimeSpan.FromMinutes(10))).Reply;
			cost = 0m;
		} else {
			answer = await host.CallAsync("ai.ask", payload.ToJsonString(), cancellationToken);
			ClaudeApp.NoteUsage();
		}

		try {
			if (answer is { Length: > 0 } && JsonNode.Parse(answer) is JsonObject parsed) {
				if (parsed["text"] is JsonValue value && value.TryGetValue<string>(out var reply)) {
					said = reply;
				}

				if (parsed["cost"] is JsonValue spent && spent.TryGetValue<decimal>(out var dollars)) {
					cost = dollars;
				}
			}
		}
		catch (JsonException) {
			said = answer ?? "";
		}

		var result = Parse(said, maxLine) with { Made = DateTimeOffset.Now, Cost = cost };
		var cache = Cache(host);
		var key = Key(text);

		if (!cache.TryGetValue(key, out var versions)) {
			cache[key] = versions = [];
		}

		versions.Add(Serialize(result));
		Save(cache);
		return result;
	}

	// A TL;DR in its stored form: [made, line, points..., "ERR:"+error..., "COST:"+cost].
	public static string[] Serialize(TldrResult result) {
		return [result.Made.ToString("o"), result.Line, .. result.Points, .. result.Errors.Select(error => ErrorMark + error),
			.. (result.Cost is { } paid ? [CostMark + paid.ToString(System.Globalization.CultureInfo.InvariantCulture)] : Array.Empty<string>())];
	}

	// Stored versions (kept elsewhere - a worker's file) as TL;DRs.
	public static List<TldrResult> FromStored(IEnumerable<string[]> stored, int maxLine) {
		return stored.Select(version => Read(version, Math.Max(MinLine, maxLine))).ToList();
	}

	// This text's versions in their stored form (to keep them elsewhere too).
	public static List<string[]> Stored(IPanelHost host, string text) {
		return Cache(host).TryGetValue(Key(text), out var saved) ? saved.ToList() : [];
	}

	// "LINE: ..." then "TLDR:" and its points. Lenient: a reply that doesn't
	// follow the form still gives a line (its first) and points (the rest).
	public static TldrResult Parse(string reply, int maxLine) {
		var lines = reply.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
			.Select(line => line.Trim())
			.Where(line => line.Length > 0)
			.ToList();

		string? line = null;
		var points = new List<string>();
		var errors = new List<string>();
		var inPoints = false;
		var inErrors = false;

		foreach (var raw in lines) {
			if (raw.StartsWith("ERRORS:", StringComparison.OrdinalIgnoreCase)) {
				inErrors = true;
				continue;
			}

			// "1. what went wrong" (or "- ...") under ERRORS.
			if (inErrors) {
				var explained = System.Text.RegularExpressions.Regex.Replace(raw, @"^(?:\d+[.)]|[-*•])\s*", "").Trim();

				if (explained.Length > 0) {
					errors.Add(explained);
				}

				continue;
			}

			if (raw.StartsWith("LINE:", StringComparison.OrdinalIgnoreCase)) {
				line = raw[5..].Trim();
				continue;
			}

			if (raw.StartsWith("TLDR:", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("TL;DR:", StringComparison.OrdinalIgnoreCase)) {
				inPoints = true;
				var rest = raw[(raw.IndexOf(':') + 1)..].Trim();

				if (rest.Length > 0) {
					points.Add(rest);
				}

				continue;
			}

			if (inPoints || line is not null) {
				points.Add(raw.TrimStart('-', '*', '•', ' '));
			} else {
				line = raw;
			}
		}

		line ??= points.FirstOrDefault() ?? "(no summary)";
		line = Fit(line.Trim('"', ' '), maxLine);
		return new TldrResult(line, points.Where(point => point.Length > 0).ToList(), DateTimeOffset.Now) { Errors = errors };
	}

	// At most max characters, with … when cut.
	public static string Fit(string text, int max) {
		return text.Length <= max ? text : text[..Math.Max(1, max - 1)].TrimEnd() + "…";
	}

	private static TldrResult Read(string[] version, int maxLine) {
		var made = version.Length > 0 && DateTimeOffset.TryParse(version[0], out var at) ? at : DateTimeOffset.Now;
		var line = version.Length > 1 ? Fit(version[1], maxLine) : "(no summary)";
		var rest = version.Skip(2).ToList();
		var paid = rest.FirstOrDefault(item => item.StartsWith(CostMark, StringComparison.Ordinal));

		return new TldrResult(line, rest.Where(item => !item.StartsWith(ErrorMark, StringComparison.Ordinal) && !item.StartsWith(CostMark, StringComparison.Ordinal)).ToList(), made) {
			Errors = rest.Where(item => item.StartsWith(ErrorMark, StringComparison.Ordinal)).Select(item => item[ErrorMark.Length..]).ToList(),
			Cost = paid is not null && decimal.TryParse(paid[CostMark.Length..], System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var dollars) ? dollars : null
		};
	}

	// Long output: its start and end (where results and errors usually are).
	private static string Shorten(string text) {
		if (text.Length <= MaxInput) {
			return text;
		}

		var head = MaxInput / 3;
		var tail = MaxInput - head;
		return text[..head] + $"\n… ({text.Length - MaxInput:N0} characters left out) …\n" + text[^tail..];
	}

	// What an output's TL;DRs are kept by (a hash of its text).
	public static string KeyOf(string text) {
		return Key(text);
	}

	private static string Key(string text) {
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
	}

	// Shared values outlive a panels reload (BCL types only): text key ->
	// versions, each [made, line, points...]. The first time in a GUI run
	// they're read from FilePath, so TL;DRs outlive restarts too.
	private static Dictionary<string, List<string[]>> Cache(IPanelHost host) {
		if (host.Shared.Read<Dictionary<string, List<string[]>>>(CacheKey) is { } cache) {
			// Made before they were saved: saved now.
			if (cache.Count > 0 && !File.Exists(FilePath)) {
				Save(cache);
			}

			return cache;
		}

		var created = Load();
		host.Shared.Post(CacheKey, created);
		return created;
	}

	// Every TL;DR made, kept between sessions (each one cost a request).
	// At most MaxSaved outputs: the ones with the oldest newest version go first.
	private const int MaxSaved = 2000;
	private static readonly object FileGate = new();

	public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "tldr-cache.json");

	private static Dictionary<string, List<string[]>> Load() {
		try {
			lock (FileGate) {
				if (File.Exists(FilePath)
					&& JsonSerializer.Deserialize<Dictionary<string, List<string[]>>>(File.ReadAllText(FilePath)) is { } saved) {

					return new Dictionary<string, List<string[]>>(saved, StringComparer.Ordinal);
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Unreadable: start empty (the file is replaced on the next save).
		}

		return new Dictionary<string, List<string[]>>(StringComparer.Ordinal);
	}

	// Written whole, through a temporary file, so a crash mid-write leaves the old one.
	private static void Save(Dictionary<string, List<string[]>> cache) {
		try {
			lock (FileGate) {
				foreach (var old in cache.OrderBy(pair => pair.Value.LastOrDefault()?.FirstOrDefault() ?? "", StringComparer.Ordinal).Take(Math.Max(0, cache.Count - MaxSaved)).Select(pair => pair.Key).ToList()) {
					cache.Remove(old);
				}

				Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
				var temporary = FilePath + ".tmp";
				File.WriteAllText(temporary, JsonSerializer.Serialize(cache), new UTF8Encoding(false));
				File.Move(temporary, FilePath, overwrite: true);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Still kept for this session.
		}
	}
}
