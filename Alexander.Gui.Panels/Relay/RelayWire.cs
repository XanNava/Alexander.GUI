using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Relay;

// How one request to a relay went. Status 0 = it never got an answer (no network, a timeout, a certificate that doesn't check out).
internal sealed record WireResult(int Status, string Body, string? Limit, string? Reset, string? Next, int Ms, string? Error) {
	public bool Ok => Status is >= 200 and < 300;

	public JsonObject? Json {
		get {
			try {
				return Body.Length > 0 ? JsonNode.Parse(Body) as JsonObject : null;
			}
			catch (System.Text.Json.JsonException) {
				return null;
			}
		}
	}

	// The relay itself answered (JSON) - as opposed to a cloud's error page or a proxy: those say nothing about this relay's limits.
	public bool FromRelay => Limit is not null;
}

// The HTTP client for relays. Redirects are never followed (a server that sends us elsewhere is not one the key is meant for),
// the key goes in the Authorization header only, and nothing in a result or an error names the key.
internal sealed class RelayWire : IDisposable {
	private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) {
		Timeout = Timeout.InfiniteTimeSpan,
		MaxResponseContentBufferSize = 2_000_000
	};

	public void Dispose() => http.Dispose();

	public async Task<WireResult> SendAsync(string baseUrl, HttpMethod method, string path, string key, string? body, TimeSpan timeout, CancellationToken token) {
		var watch = Stopwatch.StartNew();

		using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
		limit.CancelAfter(timeout);

		try {
			using var request = new HttpRequestMessage(method, baseUrl + path);
			request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
			request.Headers.TryAddWithoutValidation("Accept", "application/json");

			if (body is not null) {
				request.Content = new StringContent(body, Encoding.UTF8, "application/json");
			}

			using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token).ConfigureAwait(false);
			var text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);

			string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

			return new WireResult((int)response.StatusCode, text, Header("X-Alexander-Limit"), Header("X-Alexander-Reset"), Header("X-Alexander-Next"), (int)watch.ElapsedMilliseconds, null);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) {
			throw;
		}
		catch (OperationCanceledException) {
			return new WireResult(0, "", null, null, null, (int)watch.ElapsedMilliseconds, "timed out");
		}
		catch (HttpRequestException exception) {
			// The reason class only (no URL, no header): "name not resolved", "connection refused", "certificate".
			return new WireResult(0, "", null, null, null, (int)watch.ElapsedMilliseconds, Describe(exception));
		}
	}

	private static string Describe(HttpRequestException exception) {
		var inner = exception.InnerException?.Message ?? exception.Message;

		return inner.Contains("certificate", StringComparison.OrdinalIgnoreCase) || inner.Contains("SSL", StringComparison.Ordinal) ? "TLS / certificate problem"
			: inner.Contains("No such host", StringComparison.OrdinalIgnoreCase) || inner.Contains("name", StringComparison.OrdinalIgnoreCase) && inner.Contains("resolved", StringComparison.OrdinalIgnoreCase) ? "name not found"
			: inner.Contains("refused", StringComparison.OrdinalIgnoreCase) ? "connection refused"
			: "can't connect";
	}
}
