using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels;

// What came back from the Claude app's window: Claude's reply to what was
// sent, the whole chat as it shows, and whether the wait ran out first.
internal sealed record ClaudeAppReply(string Reply, string All, bool TimedOut);

// The Claude desktop app as an AI: while its window is open, an AI step or a
// TL;DR can go into it like you'd type it there - the window comes to the
// front, the files and the text are pasted into its prompt box, Enter - and
// Claude's reply is read back out of the chat once it has finished. Nothing
// goes through the API, so it costs no request (it's your Claude plan's).
//   * The work is done by a script (ClaudeAppScript, Windows PowerShell): it
//     finds the prompt box and reads the chat through UI Automation, and
//     sends with real input (focus, Ctrl+V, Enter). Your clipboard is put
//     back; the Claude window stays in front (it isn't switched back).
//   * It goes to whatever chat or session is showing in the Claude window.
//   * The reply is the chat's text as shown: Markdown marks (``` fences) are
//     gone, so a step's todo / questions blocks are asked for between plain
//     marker lines (BlockNote) and turned back into fences (WithFences).
//   * Off / on: the terminal's gear, "Claude app" (kept in SettingsPath).
internal static class ClaudeApp {
	public const string Model = "Claude app";
	public const string ProfileId = "its window";

	private static readonly TimeSpan DefaultWait = TimeSpan.FromMinutes(30);

	public static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "claude-app.json");

	// Whether an open Claude window is used at all (on unless turned off).
	public static bool Use {
		get {
			// Scratch test harnesses set ALEXANDER_CLAUDE_APP=0: a fake AI must never reach the user's real window.
			if (Environment.GetEnvironmentVariable("ALEXANDER_CLAUDE_APP") == "0") {
				return false;
			}

			try {
				return !File.Exists(SettingsPath)
					|| JsonNode.Parse(File.ReadAllText(SettingsPath)) is not JsonObject saved
					|| saved["use"] is not JsonValue value
					|| !value.TryGetValue<bool>(out var use)
					|| use;
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				return true;
			}
		}
		set {
			try {
				Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
				File.WriteAllText(SettingsPath, new JsonObject { ["use"] = value }.ToJsonString());
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// Stays as it was.
			}
		}
	}

	// The Claude app has a window showing (not just its tray icon).
	public static bool IsOpen() {
		if (Driver is not null) {
			return true;
		}

		if (!OperatingSystem.IsWindows()) {
			return false;
		}

		try {
			var processes = System.Diagnostics.Process.GetProcessesByName("claude");

			try {
				return processes.Any(process => process.MainWindowHandle != IntPtr.Zero);
			}
			finally {
				foreach (var process in processes) {
					process.Dispose();
				}
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
			return false;
		}
	}

	// Turned on, and open: AI steps and TL;DRs go to the window.
	public static bool Ready => Use && IsOpen();

	// For tests: stands in for the window (text, files -> reply).
	internal static Func<string, IReadOnlyList<string>, CancellationToken, Task<ClaudeAppReply>>? Driver { get; set; }

	// Sends text (and files, as attachments) to the chat showing in the Claude
	// window and waits for Claude's reply. Throws InvalidOperationException
	// with why it couldn't - most say whether anything was sent.
	public static async Task<ClaudeAppReply> SendAsync(string text, IEnumerable<string>? files, CancellationToken token, TimeSpan? wait = null) {
		var attached = files?.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

		if (Driver is { } driver) {
			return Remember(await driver(text, attached, token));
		}

		var request = new JsonObject {
			["text"] = text,
			["files"] = new JsonArray(attached.Select(file => (JsonNode)file).ToArray()),
			["timeoutSeconds"] = (int)(wait ?? DefaultWait).TotalSeconds
		};

		var answer = await RunAsync("send", request, token);
		var reply = Text(answer, "reply");

		if (reply.Length == 0) {
			throw new InvalidOperationException("It was sent to the Claude app, but its reply couldn't be read from the window.");
		}

		return Remember(new ClaudeAppReply(reply, Text(answer, "all"), answer["timedOut"] is JsonValue late && late.TryGetValue<bool>(out var ranOut) && ranOut));
	}

	// The reply of the last send (any step, TL;DR or plan request): the next one is compared with it
	// (WhyNotAnAnswer), since a reader that took the wrong message gives the same text twice.
	public static string LastReply { get; private set; } = "";

	private static ClaudeAppReply Remember(ClaudeAppReply reply) {
		LastReply = reply.Reply;
		return reply;
	}

	// The sentence BlockNote starts with: it is in every message sent through the window, so a reply that
	// holds it is our own message read back.
	private const string OwnMessageMark = "This message came through the Claude app's window";

	private static string Squash(string text) => Regex.Replace(text, @"\s+", " ").Trim();

	// Why a reply read from the window can't be Claude's answer to what was just sent - or null when it
	// can. It used to count as an answer whatever it was, and a step "finished" having done nothing:
	//   * empty;
	//   * our own message read back (Claude hadn't started, or the reader took the last message that
	//     was ours): it holds the BlockNote sentence, or nearly every line of it is a line of what was sent;
	//   * the same reply the window gave to the send before (earlier).
	internal static string? WhyNotAnAnswer(string sent, string reply, string earlier) {
		var text = Squash(reply);

		if (text.Length == 0) {
			return "Claude's window gave back an empty reply.";
		}

		if (text.Contains(OwnMessageMark, StringComparison.Ordinal)) {
			return "what came back from Claude's window was Alexander's own message, not an answer (Claude hadn't answered yet, or the wrong message was read).";
		}

		var mine = Squash(sent);
		var lines = reply.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(Squash).Where(line => line.Length >= 12).ToList();

		// Most of its lines are lines of what was sent (all of them, when there are only a few).
		var copied = lines.Count(line => mine.Contains(line, StringComparison.Ordinal));

		if (lines.Count >= 4 && copied >= lines.Count * 0.85 || lines.Count >= 2 && copied == lines.Count && lines.Sum(line => line.Length) >= 60) {
			return "what came back from Claude's window is made of lines of Alexander's own message, not an answer.";
		}

		if (lines.Count < 4 && text.Length >= 40 && mine.Contains(text, StringComparison.Ordinal)) {
			return "what came back from Claude's window is a piece of Alexander's own message, not an answer.";
		}

		if (earlier.Length >= 80 && string.Equals(Squash(earlier), text, StringComparison.Ordinal)) {
			return "Claude's window gave back the same reply as the send before, not a new one.";
		}

		return null;
	}

	// The chat showing in the Claude window, without sending anything.
	public static async Task<ClaudeAppReply> ReadAsync(CancellationToken token) {
		var answer = await RunAsync("read", null, token);
		return new ClaudeAppReply(Text(answer, "reply"), Text(answer, "all"), false);
	}

	// Added to a worker step sent this way: how to write its two blocks so
	// they survive being read back as plain text.
	public const string BlockNote =
		"\n\n(" + OwnMessageMark + ", and your reply is read back as plain text: ``` fences get lost. " +
		"So write those blocks like this instead - each marker on a line of its own, the items as a bullet list between them:\n\n" +
		"TODO-BLOCK\n\n- one step per item\n\nEND-TODO-BLOCK\n\n" +
		"QUESTIONS-BLOCK\n\n- one question per item\n\nEND-QUESTIONS-BLOCK\n\n" +
		"DOWNLOAD-BLOCK\n\n- name | https://the-full-address\n\nEND-DOWNLOAD-BLOCK\n\n" +
		"The download block is for files the user has to get for themselves (you can't download for them): one item each - a name, a bar, then the real address in plain text, never a Markdown link. " +
		"Leave out any block you don't need.)";

	// TODO-BLOCK ... END-TODO-BLOCK (and QUESTIONS, DOWNLOAD) as ```todo / ```questions / ```downloads blocks.
	public static string WithFences(string reply) {
		return Regex.Replace(
			reply.Replace("\r\n", "\n", StringComparison.Ordinal),
			@"^[ \t]*(?<kind>TODO|QUESTIONS|DOWNLOAD)-BLOCK[ \t]*\n(?<body>.*?)^[ \t]*END-\k<kind>-BLOCK[ \t]*$",
			match => $"```{(match.Groups["kind"].Value.Equals("DOWNLOAD", StringComparison.OrdinalIgnoreCase) ? "downloads" : match.Groups["kind"].Value.ToLowerInvariant())}\n{match.Groups["body"].Value.Trim('\n')}\n```",
			RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
	}

	// The Claude app's own usage, as its window words it ("Usage: 59% of
	// 5-hour limit, Resets at 10:00 AM"): read by every run of the script and
	// kept here, with when - the Claude usage window (AI.AiViews) shows it
	// under its chart.
	public static string UsagePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "claude-app-usage.json");

	private static void SaveUsage(string usage) {
		if (usage.Trim().Length == 0) {
			return;
		}

		try {
			Directory.CreateDirectory(Path.GetDirectoryName(UsagePath)!);
			var temporary = UsagePath + ".tmp";
			File.WriteAllText(temporary, new JsonObject { ["text"] = usage.Trim(), ["at"] = DateTimeOffset.Now.ToString("o") }.ToJsonString());
			File.Move(temporary, UsagePath, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// The next read saves it.
		}
	}

	// After an AI request that didn't go through the window: read the app's
	// usage anyway, in the background, if it's open (one read at a time).
	private static int noting;

	// Reads the app's usage from its window now and saves it (every run of the script does) - a
	// worker's usage cap (WorkerUsage) wants a fresh reading, not whatever the last request left.
	// Quietly nothing when the window isn't there or can't be read: what was read before stands.
	public static async Task RefreshUsageAsync(CancellationToken token) {
		if (Driver is not null || !IsOpen()) {
			return;
		}

		try {
			using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
			limit.CancelAfter(TimeSpan.FromSeconds(45));
			await RunAsync("status", null, limit.Token);
		}
		catch (Exception exception) when (exception is InvalidOperationException || (exception is OperationCanceledException && !token.IsCancellationRequested)) {
			// Not read this time.
		}
	}

	public static void NoteUsage() {
		if (Driver is not null || !IsOpen() || Interlocked.Exchange(ref noting, 1) == 1) {
			return;
		}

		_ = Task.Run(async () => {
			try {
				using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
				await RunAsync("status", null, limit.Token);
			}
			catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException) {
				// Not read this time.
			}
			finally {
				Interlocked.Exchange(ref noting, 0);
			}
		});
	}

	private static string Text(JsonObject answer, string key) {
		return answer[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
	}

	// One run of the script: the request and the answer are files beside it.
	private static async Task<JsonObject> RunAsync(string action, JsonObject? request, CancellationToken token) {
		if (!OperatingSystem.IsWindows()) {
			throw new InvalidOperationException("The Claude app's window can only be used on Windows.");
		}

		var folder = Path.Combine(Path.GetTempPath(), "Alexander", "claude-app");
		var id = Guid.NewGuid().ToString("N");
		var requestPath = Path.Combine(folder, id + ".request.json");
		var resultPath = Path.Combine(folder, id + ".result.json");

		try {
			Directory.CreateDirectory(folder);

			// The script, written once per version of it.
			var script = Path.Combine(folder, $"claude-window-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ClaudeAppScript.Text)))[..12]}.ps1");

			if (!File.Exists(script)) {
				await File.WriteAllTextAsync(script, ClaudeAppScript.Text, new UTF8Encoding(true), token);
			}

			var start = new System.Diagnostics.ProcessStartInfo {
				FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};

			foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-STA", "-ExecutionPolicy", "Bypass", "-File", script, "-Action", action, "-Result", resultPath }) {
				start.ArgumentList.Add(argument);
			}

			if (request is not null) {
				await File.WriteAllTextAsync(requestPath, request.ToJsonString(), new UTF8Encoding(false), token);
				start.ArgumentList.Add("-Request");
				start.ArgumentList.Add(requestPath);
			}

			using var process = System.Diagnostics.Process.Start(start)
				?? throw new InvalidOperationException("Windows PowerShell couldn't be started to reach the Claude app.");

			var errors = process.StandardError.ReadToEndAsync(token);
			var output = process.StandardOutput.ReadToEndAsync(token);

			try {
				await process.WaitForExitAsync(token);
			}
			catch (OperationCanceledException) {
				// Stopped: the script goes too (what it sent stays sent).
				try {
					process.Kill(entireProcessTree: true);
				}
				catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
				}

				throw;
			}

			if (!File.Exists(resultPath)) {
				var why = (await errors).Trim() is { Length: > 0 } said ? said : (await output).Trim();
				throw new InvalidOperationException($"The Claude app couldn't be reached: {(why.Length > 0 ? (why.Length <= 400 ? why : why[..400] + " …") : $"the script ended with code {process.ExitCode}")}");
			}

			// Kept for a look when something reads wrong: the script's last answer
			// per action (its "trace" says how it scrolled and what it found).
			File.Copy(resultPath, Path.Combine(folder, $"last-{action}.json"), overwrite: true);

			var answer = JsonNode.Parse(await File.ReadAllTextAsync(resultPath, token)) as JsonObject
				?? throw new InvalidOperationException("The Claude app's answer couldn't be read.");

			SaveUsage(Text(answer, "usage"));

			if (answer["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var worked) || !worked) {
				throw new InvalidOperationException(Text(answer, "error") is { Length: > 0 } error ? error : "The Claude app couldn't be used.");
			}

			return answer;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception) {
			throw new InvalidOperationException($"The Claude app couldn't be reached: {exception.Message}");
		}
		finally {
			foreach (var path in new[] { requestPath, resultPath }) {
				try {
					File.Delete(path);
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				}
			}
		}
	}
}
