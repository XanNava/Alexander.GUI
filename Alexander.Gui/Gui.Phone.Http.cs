using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Alexander.Gui;

// One request as the phone gateway sees it (Gui.Phone.Http.cs parses it, Gui.Phone.Gateway.cs answers it).
// Path is the raw path as sent (no query); Query is what follows the "?" (without it).
internal sealed record PhoneRequest(string Method, string Path, string Query, IReadOnlyDictionary<string, string> Headers, byte[] Body) {
	public string? Header(string name) {
		return Headers.TryGetValue(name, out var value) ? value : null;
	}
}

internal sealed record PhoneResponse(int Status, string ContentType, byte[] Body, IReadOnlyList<(string Name, string Value)>? Headers = null);

// A small HTTP/1.1 server for the phone gateway, on 127.0.0.1 only. Why not HttpListener (the Link uses it): http.sys
// answers 400 to a request whose Host header isn't a prefix it was given, and Tailscale Serve passes the tailnet name
// on as Host - the Windows way round that is an admin-only URL reservation. So this reads the requests itself, strictly:
//   * one request per connection ("Connection: close"), no keep-alive, no pipelining;
//   * the head at most 16 KB and within 10 s, the body (Content-Length only) at most 256 KB and within 20 s;
//   * anything unusual is a 400 and the connection closed: Transfer-Encoding, an obsolete folded header, a second
//     Content-Length / Host, a request line that isn't "METHOD /path HTTP/1.x", control characters, no Host;
//   * at most 32 connections at once, the rest are closed without being read.
// It does no routing and no security decisions: the gateway does (Host, Origin, keys, scopes).
internal sealed class PhoneHttpServer : IDisposable {
	public const int MaxHeadBytes = 16 * 1024;
	public const int MaxBodyBytes = 256 * 1024;
	public const int MaxConnections = 32;
	public static readonly TimeSpan HeadTimeout = TimeSpan.FromSeconds(10);
	public static readonly TimeSpan BodyTimeout = TimeSpan.FromSeconds(20);

	private static readonly HashSet<string> Methods = new(StringComparer.Ordinal) { "GET", "POST", "PUT", "PATCH", "DELETE" };

	private readonly Func<PhoneRequest, CancellationToken, Task<PhoneResponse>> handler;
	private readonly SemaphoreSlim slots = new(MaxConnections, MaxConnections);
	private readonly CancellationTokenSource stopping = new();
	private TcpListener? listener;

	public PhoneHttpServer(Func<PhoneRequest, CancellationToken, Task<PhoneResponse>> handler) {
		this.handler = handler;
	}

	public int Port { get; private set; }

	public bool IsListening => listener is not null;

	// Listens on 127.0.0.1:port (0 = any free port, for tests). False with the reason when it can't.
	public bool Start(int port, out string? problem) {
		problem = null;

		if (listener is not null) {
			return true;
		}

		var trying = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };

		try {
			trying.Start(backlog: 64);
		}
		catch (SocketException exception) {
			problem = $"port {port} on 127.0.0.1 can't be opened ({exception.SocketErrorCode})";
			return false;
		}

		listener = trying;
		Port = ((IPEndPoint)trying.LocalEndpoint).Port;
		_ = AcceptLoopAsync(trying);
		return true;
	}

	public void Dispose() {
		stopping.Cancel();

		try {
			listener?.Stop();
		}
		catch (SocketException) {
		}

		listener = null;
	}

	private async Task AcceptLoopAsync(TcpListener accepting) {
		while (!stopping.IsCancellationRequested) {
			TcpClient client;

			try {
				client = await accepting.AcceptTcpClientAsync(stopping.Token).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException) {
				return;
			}

			if (!slots.Wait(0)) {
				client.Dispose();
				continue;
			}

			_ = ServeAsync(client);
		}
	}

	private async Task ServeAsync(TcpClient client) {
		try {
			using (client) {
				client.NoDelay = true;
				using var stream = client.GetStream();

				PhoneResponse response;

				try {
					response = await ReadAndHandleAsync(stream).ConfigureAwait(false);
				}
				catch (BadRequest bad) {
					response = Plain(bad.Status, bad.Message);
				}
				catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException) {
					return;
				}

				await WriteAsync(stream, response).ConfigureAwait(false);
			}
		}
		catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) {
			// The other end went away.
		}
		finally {
			slots.Release();
		}
	}

	private async Task<PhoneResponse> ReadAndHandleAsync(NetworkStream stream) {
		using var headLimit = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
		headLimit.CancelAfter(HeadTimeout);

		var (head, extra) = await ReadHeadAsync(stream, headLimit.Token).ConfigureAwait(false);
		var request = Parse(head);

		var length = 0;

		if (request.Header("content-length") is { } given) {
			if (given.Length == 0 || given.Length > 9 || !given.All(char.IsAsciiDigit)) {
				throw new BadRequest(400, "bad Content-Length");
			}

			length = int.Parse(given, System.Globalization.CultureInfo.InvariantCulture);

			if (length > MaxBodyBytes) {
				throw new BadRequest(413, "body too large");
			}
		} else if (request.Method is "POST" or "PUT" or "PATCH") {
			throw new BadRequest(411, "Content-Length is needed");
		}

		var body = new byte[length];

		if (length > 0) {
			var have = Math.Min(extra.Length, length);
			Array.Copy(extra, body, have);

			using var bodyLimit = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
			bodyLimit.CancelAfter(BodyTimeout);

			while (have < length) {
				var read = await stream.ReadAsync(body.AsMemory(have, length - have), bodyLimit.Token).ConfigureAwait(false);

				if (read == 0) {
					throw new BadRequest(400, "the body ended early");
				}

				have += read;
			}
		}

		PhoneResponse response;

		try {
			response = await handler(request with { Body = body }, stopping.Token).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is not OperationCanceledException) {
			response = Plain(500, "failed");
		}

		return response;
	}

	// The bytes up to and including the blank line (as text), and whatever was read past it (the start of the body).
	private static async Task<(string Head, byte[] Extra)> ReadHeadAsync(NetworkStream stream, CancellationToken token) {
		var buffer = new byte[MaxHeadBytes + 4];
		var have = 0;

		while (true) {
			var end = IndexOfBlankLine(buffer, have);

			if (end >= 0) {
				var head = Encoding.Latin1.GetString(buffer, 0, end);
				var extra = buffer.AsSpan(end + 4, have - end - 4).ToArray();
				return (head, extra);
			}

			if (have >= MaxHeadBytes) {
				throw new BadRequest(431, "the request head is too large");
			}

			var read = await stream.ReadAsync(buffer.AsMemory(have, Math.Min(buffer.Length - have, 4096)), token).ConfigureAwait(false);

			if (read == 0) {
				throw new IOException("closed before a request");
			}

			have += read;
		}
	}

	private static int IndexOfBlankLine(byte[] buffer, int count) {
		for (var index = 0; index + 3 < count; index++) {
			if (buffer[index] == '\r' && buffer[index + 1] == '\n' && buffer[index + 2] == '\r' && buffer[index + 3] == '\n') {
				return index;
			}
		}

		return -1;
	}

	// A request head -> PhoneRequest (no body yet). Strict: anything odd is a BadRequest.
	internal static PhoneRequest Parse(string head) {
		var lines = head.Split("\r\n");

		if (lines.Length == 0 || lines[0].Length == 0) {
			throw new BadRequest(400, "no request line");
		}

		var parts = lines[0].Split(' ');

		if (parts.Length != 3 || parts.Any(part => part.Length == 0)) {
			throw new BadRequest(400, "bad request line");
		}

		var (method, target, version) = (parts[0], parts[1], parts[2]);

		if (version is not ("HTTP/1.1" or "HTTP/1.0")) {
			throw new BadRequest(505, "HTTP/1.0 and 1.1 only");
		}

		if (!Methods.Contains(method)) {
			throw new BadRequest(405, "method not allowed");
		}

		if (target[0] != '/' || target.Any(character => character <= ' ' || character == 0x7F || character > 0x7E)) {
			throw new BadRequest(400, "bad target");
		}

		var split = target.IndexOf('?');
		var path = split < 0 ? target : target[..split];
		var query = split < 0 ? "" : target[(split + 1)..];

		var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		for (var index = 1; index < lines.Length; index++) {
			var line = lines[index];

			if (line.Length == 0) {
				continue;
			}

			if (line[0] is ' ' or '\t') {
				throw new BadRequest(400, "folded headers aren't accepted");
			}

			var colon = line.IndexOf(':');

			if (colon <= 0 || line.Any(character => (character < ' ' && character != '\t') || character == 0x7F)) {
				throw new BadRequest(400, "bad header");
			}

			var name = line[..colon];

			if (name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '-' || character == '_'))) {
				throw new BadRequest(400, "bad header name");
			}

			var value = line[(colon + 1)..].Trim(' ', '\t');

			if (headers.TryGetValue(name, out var existing)) {
				if (name.Equals("content-length", StringComparison.OrdinalIgnoreCase) || name.Equals("host", StringComparison.OrdinalIgnoreCase)) {
					throw new BadRequest(400, $"two {name} headers");
				}

				value = existing + ", " + value;
			}

			headers[name] = value;

			if (headers.Count > 100) {
				throw new BadRequest(431, "too many headers");
			}
		}

		if (headers.ContainsKey("transfer-encoding")) {
			throw new BadRequest(400, "Transfer-Encoding isn't accepted: send a Content-Length");
		}

		if (headers.ContainsKey("expect")) {
			throw new BadRequest(417, "Expect isn't accepted");
		}

		if (!headers.ContainsKey("host")) {
			throw new BadRequest(400, "Host is needed");
		}

		return new PhoneRequest(method, path, query, headers, []);
	}

	internal static PhoneResponse Plain(int status, string text) {
		return new PhoneResponse(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));
	}

	private static async Task WriteAsync(NetworkStream stream, PhoneResponse response) {
		var head = new StringBuilder();
		head.Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(Reason(response.Status)).Append("\r\n");
		head.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
		head.Append("Content-Length: ").Append(response.Body.Length).Append("\r\n");
		head.Append("Connection: close\r\n");

		foreach (var (name, value) in response.Headers ?? []) {
			// A header value from our own code, but never let one split the head.
			if (name.Contains('\r') || name.Contains('\n') || value.Contains('\r') || value.Contains('\n')) {
				continue;
			}

			head.Append(name).Append(": ").Append(value).Append("\r\n");
		}

		head.Append("\r\n");

		await stream.WriteAsync(Encoding.Latin1.GetBytes(head.ToString())).ConfigureAwait(false);
		await stream.WriteAsync(response.Body).ConfigureAwait(false);
		await stream.FlushAsync().ConfigureAwait(false);
	}

	private static string Reason(int status) {
		return status switch {
			200 => "OK",
			204 => "No Content",
			400 => "Bad Request",
			401 => "Unauthorized",
			403 => "Forbidden",
			404 => "Not Found",
			405 => "Method Not Allowed",
			409 => "Conflict",
			411 => "Length Required",
			413 => "Content Too Large",
			417 => "Expectation Failed",
			423 => "Locked",
			429 => "Too Many Requests",
			431 => "Request Header Fields Too Large",
			500 => "Internal Server Error",
			501 => "Not Implemented",
			503 => "Service Unavailable",
			505 => "HTTP Version Not Supported",
			_ => "Status"
		};
	}

	internal sealed class BadRequest(int status, string message) : Exception(message) {
		public int Status { get; } = status;
	}
}
