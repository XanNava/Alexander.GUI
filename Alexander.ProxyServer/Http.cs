using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.ProxyServer;

// Small helpers for the endpoints: JSON replies, the body, the client's address, headers.
public static class Http {
	public static readonly JsonSerializerOptions JsonOut = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

	public static async Task Reply(HttpContext context, int status, object body) {
		var bytes = JsonSerializer.SerializeToUtf8Bytes(body, JsonOut);
		await Bytes(context, status, bytes).ConfigureAwait(false);
	}

	// A body that is already JSON text (the PC's state, a command's answer): sent as it is.
	public static Task Raw(HttpContext context, int status, string json) => Bytes(context, status, Encoding.UTF8.GetBytes(json));

	public static Task NoContent(HttpContext context, int status = 204) {
		context.Response.StatusCode = status;
		context.Items["out"] = 0L;
		return Task.CompletedTask;
	}

	private static async Task Bytes(HttpContext context, int status, byte[] bytes) {
		context.Response.StatusCode = status;
		context.Response.ContentType = "application/json; charset=utf-8";
		context.Response.ContentLength = bytes.Length;
		context.Items["out"] = (long)bytes.Length;
		await context.Response.Body.WriteAsync(bytes).ConfigureAwait(false);
	}

	// The request body as text, or null when it is longer than `max` characters.
	public static async Task<string?> Body(HttpContext context, int max) {
		if (context.Request.ContentLength > max) {
			return null;
		}

		using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, false, 4096, leaveOpen: true);
		var buffer = new char[max + 1];
		var read = await reader.ReadBlockAsync(buffer, 0, max + 1).ConfigureAwait(false);
		return read > max ? null : new string(buffer, 0, read);
	}

	// Seconds the caller wants to wait for news (?wait=), at most `cap` (0 = answer at once).
	public static TimeSpan Wait(HttpContext context, int cap) =>
		TimeSpan.FromSeconds(Math.Clamp(int.TryParse(context.Request.Query["wait"], out var seconds) ? seconds : 0, 0, Math.Max(0, cap)));

	// Behind a cloud's proxy the address that matters is the last one it added to X-Forwarded-For.
	public static string ClientIp(HttpContext context, bool trustProxy) {
		if (trustProxy && context.Request.Headers["X-Forwarded-For"].ToString() is { Length: > 0 } forwarded) {
			var last = forwarded.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

			if (last is not null && System.Net.IPAddress.TryParse(last, out var parsed)) {
				return parsed.ToString();
			}
		}

		return context.Connection.RemoteIpAddress?.ToString() ?? "";
	}

	public static bool IsHttps(HttpContext context, bool trustProxy) =>
		context.Request.IsHttps || trustProxy && string.Equals(context.Request.Headers["X-Forwarded-Proto"].ToString().Split(',')[0].Trim(), "https", StringComparison.OrdinalIgnoreCase);

	// "https://Host:443/path" -> "https://host" (what a browser sends as Origin); null if it isn't a plain http(s) address.
	public static string? Origin(string text) {
		if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) {
			return null;
		}

		return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
	}

	public static string Iso(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

	// What goes in the log for a path: the route's shape, never what a caller typed into it.
	public static string Route(string path) {
		var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

		if (parts.Length == 0) {
			return "/";
		}

		if (parts[0] != "v1") {
			return path is "/relay.json" ? path : "/static";
		}

		return parts.Length switch {
			1 => "/v1",
			2 when parts[1] is "status" or "state" or "commands" or "logs" or "keys" => "/v1/" + parts[1],
			3 when parts[1] is "state" or "commands" => $"/v1/{parts[1]}/:id",
			3 when parts[1] == "agent" && parts[2] is "next" or "handoff" or "revoked" or "seed" => "/v1/agent/" + parts[2],
			4 when parts[1] == "agent" && parts[2] == "result" => "/v1/agent/result/:id",
			_ => "/v1/other"
		};
	}
}
