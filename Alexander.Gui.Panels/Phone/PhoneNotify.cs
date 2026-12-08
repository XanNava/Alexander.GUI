using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Alexander.Gui.Panels.Workers;

namespace Alexander.Gui.Panels.Phone;

// Push notifications to the phone, through ntfy (an HTTP POST to <server>/<topic>; the ntfy Android app subscribes to the
// topic). It listens to every whole run that ends - the PC's own Worker window's as much as the phone's
// (WorkerRunner.RunEnded) - and says so for the few things worth a buzz:
//   * an AI step is waiting on your answers (or paused for your reply)     - high priority
//   * a worker failed                                                      - high priority
//   * a run stopped at the Claude usage cap                                - default
//   * a run finished: only one you started from the phone, or one that took long (phone\push.json "longRunMinutes", 10)
//   A run you stopped yourself says nothing.
//
// What it sends: the worker's name, what happened, how long it took - never its output, its prompt or a path. (The topic
// is the only thing that keeps a public ntfy server from showing the messages to anyone who guesses it: it is made at
// random, kept DPAPI-protected, and shown only on the PC with Tools\Phone.ps1 push-show.) At most one message per
// worker and outcome in 30 seconds and thirty an hour in all. Nothing is sent until push.json exists - set up on the PC
// (Tools\Phone.ps1 push-init) - and a test message is the only thing that sends without a run.
//
// phone\push.json   {"server": "https://ntfy.sh", "topic": "<DPAPI-protected, base64>", "longRunMinutes": 10}
// phone\push-token.bin   an ntfy access token, DPAPI-protected (for a server that needs one); optional
internal sealed class PhoneNotify : IDisposable {
	private static readonly TimeSpan SameAgain = TimeSpan.FromSeconds(30);
	private const int PerHour = 30;

	private readonly PhoneContext context;
	private readonly HttpClient client;
	private readonly object gate = new();
	private readonly Dictionary<string, DateTimeOffset> last = new(StringComparer.OrdinalIgnoreCase);
	private readonly Queue<DateTimeOffset> sent = new();
	private DateTimeOffset? lastSentAt;
	private string? lastError;
	private bool disposed;

	public PhoneNotify(PhoneContext context) {
		this.context = context;

		// Redirects off: a server that sends us elsewhere is not one the token is meant for.
		client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
		WorkerRunner.RunEnded += OnEnded;
	}

	public void Dispose() {
		disposed = true;
		WorkerRunner.RunEnded -= OnEnded;
		client.Dispose();
	}

	private string FilePath => Path.Combine(context.Folder, "push.json");

	private record struct Target(Uri Endpoint, string? Token, int LongRunMinutes);

	// push.json read now (it can be changed from the PC any time); null when the push service isn't set up.
	private Target? Read(out string problem) {
		problem = "no push service is set up: Tools\\Phone.ps1 push-init";

		try {
			if (!File.Exists(FilePath) || JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject saved) {
				return null;
			}

			var server = PhoneJson.Str(saved, "server");
			var topicBlob = PhoneJson.Str(saved, "topic");

			if (server is null || topicBlob is null || !ValidServer(server, out var baseUri)) {
				problem = "the push settings aren't valid: Tools\\Phone.ps1 push-init";
				return null;
			}

			var topic = context.Unprotect(Convert.FromBase64String(topicBlob)) is { } plain ? Encoding.UTF8.GetString(plain) : null;

			if (topic is null || !ValidTopic(topic)) {
				problem = "the push topic can't be read (it is protected for the Windows user that set it up): push-init again";
				return null;
			}

			string? token = null;
			var tokenFile = Path.Combine(context.Folder, "push-token.bin");

			if (File.Exists(tokenFile) && context.Unprotect(File.ReadAllBytes(tokenFile)) is { } tokenBytes) {
				token = Encoding.UTF8.GetString(tokenBytes).Trim();
			}

			return new Target(new Uri(baseUri, Uri.EscapeDataString(topic)), token is { Length: > 0 } ? token : null, Math.Clamp(PhoneJson.Int(saved, "longRunMinutes") ?? 10, 1, 24 * 60));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or FormatException or CryptographicException) {
			problem = "the push settings can't be read";
			return null;
		}
	}

	// https, or http to this computer (for a test server).
	internal static bool ValidServer(string server, out Uri baseUri) {
		baseUri = null!;

		if (!Uri.TryCreate(server.EndsWith('/') ? server : server + "/", UriKind.Absolute, out var uri) || uri.Query.Length > 0 || uri.UserInfo.Length > 0) {
			return false;
		}

		if (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) {
			baseUri = uri;
			return true;
		}

		return false;
	}

	internal static bool ValidTopic(string topic) => topic.Length is >= 8 and <= 64 && topic.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

	// --- setting up (from the PC) ----------------------------------------------------

	public (int, string) Configure(JsonObject? body) {
		var server = PhoneJson.Str(body, "server");

		if (server is null || !ValidServer(server, out var baseUri)) {
			return (400, PhoneJson.Error("the server must be an https address (https://ntfy.sh, or your own)"));
		}

		var topic = PhoneJson.Str(body, "topic");
		var made = false;

		if (string.IsNullOrWhiteSpace(topic)) {
			topic = NewTopic();
			made = true;
		}
		else if (!ValidTopic(topic)) {
			return (400, PhoneJson.Error("a topic is 8 to 64 letters, digits, - or _"));
		}

		var saved = new JsonObject {
			["server"] = baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/'),
			["topic"] = Convert.ToBase64String(context.Protect(Encoding.UTF8.GetBytes(topic))),
			["longRunMinutes"] = 10
		};

		Directory.CreateDirectory(context.Folder);
		var temporary = FilePath + ".tmp";
		File.WriteAllText(temporary, saved.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		File.Move(temporary, FilePath, overwrite: true);

		return PhoneJson.Reply(200, new JsonObject {
			["message"] = $"push goes to {baseUri.Host}; the topic is {(made ? "new" : "set")} and stored protected - show it on the PC with Tools\\Phone.ps1 push-show, then subscribe to it in the ntfy app",
			["audit"] = "push settings"
		});
	}

	// 130 random bits as lower-case letters and digits: not guessable.
	private static string NewTopic() {
		const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
		var bytes = RandomNumberGenerator.GetBytes(26);
		var topic = new StringBuilder("alexander-");

		foreach (var value in bytes) {
			topic.Append(Alphabet[value & 31]);
		}

		return topic.ToString();
	}

	public JsonObject StatusJson() {
		var target = Read(out var problem);

		lock (gate) {
			return new JsonObject {
				["configured"] = target is not null,
				["server"] = target?.Endpoint.Host,
				["token"] = target?.Token is not null,
				["note"] = target is null ? problem : null,
				["lastSent"] = PhoneJson.Time(lastSentAt),
				["lastError"] = lastError
			};
		}
	}

	public async Task<(int, string)> TestAsync(CancellationToken token) {
		var (ok, note) = await SendAsync(new Message("test", "Alexander: test", "This is a test notification from your PC.", 3, "bell", null), force: true, token).ConfigureAwait(false);
		return ok ? PhoneJson.Reply(200, new JsonObject { ["message"] = "sent a test notification", ["audit"] = "push test" }) : (502, PhoneJson.Error(note));
	}

	// --- runs that ended -------------------------------------------------------------

	private void OnEnded(WorkerRunEnded ended) {
		if (disposed) {
			return;
		}

		// Off the run's own thread: reading the file and the HTTP call must not hold the run up.
		_ = Task.Run(async () => {
			try {
				await NotifyAsync(ended).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or TaskCanceledException or InvalidOperationException) {
				lock (gate) {
					lastError = "a notification couldn't be sent";
				}
			}
		});
	}

	private async Task NotifyAsync(WorkerRunEnded ended) {
		if (Read(out _) is not { } target) {
			return;
		}

		var mine = context.Runs.IsMine(ended.Path);
		var open = 0;

		try {
			open = WorkerSummary.Of(WorkerFile.Load(ended.Path)).Questions;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Not readable now: no count.
		}

		var worker = await context.Projects.FindByPathAsync(ended.Path, CancellationToken.None).ConfigureAwait(false);
		var click = ClickUrl(worker?.Id);
		var name = ended.Name;
		var took = Duration(ended.Took);

		Message? message = ended.Kind switch {
			"needs-answers" or "needs-reply" => new Message(ended.Path + "|ask", "Alexander: waiting on you", $"{name} has {(open > 0 ? $"{open} question{(open == 1 ? "" : "s")}" : "a question")} for you.", 4, "question", click),
			"failed" => new Message(ended.Path + "|failed", "Alexander: a worker failed", $"{name} failed{(ended.ExitCode is { } code ? $" (exit {code})" : "")} after {took}.", 4, "warning", click),
			"usage-stopped" => new Message(ended.Path + "|cap", "Alexander: stopped at the usage cap", $"{name} stopped: the Claude usage is at the cap.", 3, "hourglass", click),
			"done" when open > 0 => new Message(ended.Path + "|ask", "Alexander: waiting on you", $"{name} finished and has {open} question{(open == 1 ? "" : "s")} for you.", 4, "question", click),
			"done" when mine || ended.Took >= TimeSpan.FromMinutes(target.LongRunMinutes) => new Message(ended.Path + "|done", "Alexander: finished", $"{name} finished in {took}.", 2, "white_check_mark", click),
			_ => null
		};

		if (message is not null) {
			await SendAsync(message, force: false, CancellationToken.None).ConfigureAwait(false);
		}
	}

	// Where tapping the notification goes: the phone app at that worker (only once a tailnet name is set).
	private string? ClickUrl(string? workerId) {
		try {
			var file = Path.Combine(context.Folder, "settings.json");

			if (workerId is not null && File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject settings && PhoneJson.Str(settings, "host") is { Length: > 0 } host) {
				return $"https://{host}/#/w/{workerId}";
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// No link.
		}

		return null;
	}

	private static string Duration(TimeSpan span) => span.TotalMinutes < 1 ? $"{(int)span.TotalSeconds} s" : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min" : $"{(int)span.TotalHours} h {span.Minutes} min";

	// --- sending ---------------------------------------------------------------------

	// Key: what makes two messages "the same" (a worker and an outcome). Title: ASCII only (it travels as a header).
	private sealed record Message(string Key, string Title, string Body, int Priority, string Tag, string? Click);

	private async Task<(bool Ok, string Note)> SendAsync(Message message, bool force, CancellationToken token) {
		if (Read(out var problem) is not { } target) {
			return (false, problem);
		}

		lock (gate) {
			var now = DateTimeOffset.Now;

			if (!force) {
				if (last.TryGetValue(message.Key, out var before) && now - before < SameAgain) {
					return (false, "the same message was just sent");
				}

				while (sent.Count > 0 && now - sent.Peek() > TimeSpan.FromHours(1)) {
					sent.Dequeue();
				}

				if (sent.Count >= PerHour) {
					return (false, "too many notifications this hour");
				}
			}

			last[message.Key] = now;
			sent.Enqueue(now);
		}

		using var request = new HttpRequestMessage(HttpMethod.Post, target.Endpoint) { Content = new StringContent(message.Body, Encoding.UTF8, "text/plain") };
		request.Headers.TryAddWithoutValidation("Title", message.Title);
		request.Headers.TryAddWithoutValidation("Priority", message.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture));
		request.Headers.TryAddWithoutValidation("Tags", message.Tag);

		if (message.Click is not null) {
			request.Headers.TryAddWithoutValidation("Click", message.Click);
		}

		if (target.Token is not null) {
			request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + target.Token);
		}

		try {
			using var response = await client.SendAsync(request, token).ConfigureAwait(false);

			lock (gate) {
				if (response.IsSuccessStatusCode) {
					lastSentAt = DateTimeOffset.Now;
					lastError = null;
				}
				else {
					lastError = $"the push server answered {(int)response.StatusCode}";
				}
			}

			// The server's own words are not passed on (they could echo the topic).
			return response.IsSuccessStatusCode ? (true, "sent") : (false, $"the push server answered {(int)response.StatusCode}");
		}
		catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException) {
			lock (gate) {
				lastError = "the push server couldn't be reached";
			}

			return (false, "the push server couldn't be reached");
		}
	}
}
