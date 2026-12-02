using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.Gui;

// The link: how other programs on this computer (the game, a tool) talk to
// this GUI. A small HTTP server on 127.0.0.1 only - nothing off this
// computer can reach it, and it needs no firewall rule or admin right.
//
// Keys. A program asks for one by writing its name to link-request beside
// the settings (%AppData%\Alexander\Gui); Alexander makes a random key and
// writes it to link\<name>.key, protected for this Windows user (DPAPI,
// CryptUnprotectData - elsewhere a file only the owner can read). Alexander
// keeps only the key's hash (link\keys.json), so a key can't be read back
// out of it. Asking again replaces the key; "-<name>" takes it away.
// link-status.txt says how the request went. Keys are never logged.
//
// Finding it. link.json (same folder) has the port and the process; a
// program reads it, then sends "Authorization: Bearer <key>" with every
// request. The server only listens once there is a key.
//
//   GET  /v1/ping                  who answers
//   GET  /v1/tabs                  every tab: id, title, kind, where, glyph
//   POST /v1/tabs/activate?id=...  shows that tab
//   GET  /v1/panels/<name>/rows    a hot panel's rows and where they are   } the panel API,
//   GET  /v1/panels/<name>/events  its live events                         } see Gui.PanelApi.cs
//   POST /v1/panels/<name>/click?row=...   clicks a row with the real mouse }
//
// Requests from web pages (an Origin header) and ones addressed to another
// host name are refused: a page in a browser must not reach this.
internal sealed class LinkServer : IDisposable {
	private const int FirstPort = 47610;
	private const int PortsTried = 20;

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
	private static readonly Regex ProgramName = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$", RegexOptions.CultureInvariant);

	private sealed record LinkKey(string Program, string Hash, DateTime Created);

	private readonly Func<List<LinkTab>> tabs;       // UI thread
	private readonly Func<string, bool> activate;    // UI thread
	private readonly FileSystemWatcher watcher;
	private readonly object gate = new();
	private DateTime handledUpTo = DateTime.UtcNow;
	private int pending;
	private List<LinkKey> keys = [];
	private HttpListener? listener;
	private int port;
	private bool disposed;

	public LinkServer(Func<List<LinkTab>> tabs, Func<string, bool> activate) {
		this.tabs = tabs;
		this.activate = activate;

		GuiStore.EnsureFolder();
		Directory.CreateDirectory(Folder);
		keys = LoadKeys();

		watcher = new FileSystemWatcher(GuiStore.Folder, Path.GetFileName(RequestFile)) {
			NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
		};

		watcher.Created += (_, _) => Notice();
		watcher.Changed += (_, _) => Notice();
		watcher.Renamed += (_, _) => Notice();
		watcher.EnableRaisingEvents = true;

		if (keys.Count > 0) {
			Start();
		}
	}

	public static string Folder => Path.Combine(GuiStore.Folder, "link");

	public static string RequestFile => Path.Combine(GuiStore.Folder, "link-request");

	public static string StatusFile => Path.Combine(GuiStore.Folder, "link-status.txt");

	public static string InfoFile => Path.Combine(GuiStore.Folder, "link.json");

	private static string KeysFile => Path.Combine(Folder, "keys.json");

	// For the state snapshot: where it listens (0 = not listening) and for whom.
	public int Port => port;

	public List<string> Programs {
		get {
			lock (gate) {
				return keys.Select(key => key.Program).ToList();
			}
		}
	}

	public void Dispose() {
		disposed = true;
		watcher.Dispose();

		try {
			listener?.Close();
		}
		catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException) {
		}

		// Only this GUI's own note: another GUI may have written a newer one.
		try {
			if (File.Exists(InfoFile)
				&& JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(InfoFile)).TryGetProperty("processId", out var id)
				&& id.GetInt32() == Environment.ProcessId) {

				File.Delete(InfoFile);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) {
		}
	}

	// --- keys -----------------------------------------------------------------

	private static List<LinkKey> LoadKeys() {
		try {
			return File.Exists(KeysFile)
				? JsonSerializer.Deserialize<List<LinkKey>>(File.ReadAllText(KeysFile), Json) ?? []
				: [];
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			Diagnostics.Report("Reading the link's keys", exception, quiet: true);
			return [];
		}
	}

	private static string HashOf(string key) {
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
	}

	private static void Say(string status) {
		try {
			File.WriteAllText(StatusFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} (process {Environment.ProcessId}) {status}{Environment.NewLine}");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	// One answer per burst of events (a save is several).
	private void Notice() {
		if (Interlocked.Exchange(ref pending, 1) == 1) {
			return;
		}

		Task.Delay(300).ContinueWith(_ => Respond(), TaskScheduler.Default);
	}

	private void Respond() {
		Volatile.Write(ref pending, 0);

		if (disposed) {
			return;
		}

		DateTime written;
		string text;

		try {
			written = File.GetLastWriteTimeUtc(RequestFile);
			text = File.ReadAllText(RequestFile).Trim().TrimStart((char)0xFEFF);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return;
		}

		lock (gate) {
			// From before this GUI started, or done already.
			if (written <= handledUpTo) {
				return;
			}

			handledUpTo = written;
		}

		try {
			var revoke = text.StartsWith('-');
			var program = revoke ? text[1..].Trim() : text;

			if (!ProgramName.IsMatch(program)) {
				Say("no key: link-request must hold a program's name - letters, digits, . _ - (40 at most); -name takes its key away");
				return;
			}

			if (revoke) {
				Revoke(program);
			} else {
				Issue(program);
			}
		}
		catch (Exception exception) {
			Diagnostics.Report("Answering a link request", exception, quiet: true);
			Say($"no key: {exception.Message}");
		}
	}

	private void Issue(string program) {
		var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
		var file = Path.Combine(Folder, program + ".key");
		var format = WriteProtected(file, key);

		lock (gate) {
			keys.RemoveAll(have => string.Equals(have.Program, program, StringComparison.OrdinalIgnoreCase));
			keys.Add(new LinkKey(program, HashOf(key), DateTime.UtcNow));
			File.WriteAllText(KeysFile, JsonSerializer.Serialize(keys, Json));
		}

		Start();
		WriteInfo();
		Say(port > 0
			? $"key for {program} written to {file} ({format}); listening on 127.0.0.1:{port} (see {InfoFile})"
			: $"key for {program} written to {file} ({format}), but no port could be opened - see gui.log");
	}

	private void Revoke(string program) {
		bool had;

		lock (gate) {
			had = keys.RemoveAll(have => string.Equals(have.Program, program, StringComparison.OrdinalIgnoreCase)) > 0;
			File.WriteAllText(KeysFile, JsonSerializer.Serialize(keys, Json));
		}

		var file = Path.Combine(Folder, program + ".key");

		if (File.Exists(file)) {
			File.Delete(file);
		}

		WriteInfo();
		Say(had ? $"{program}'s key is taken away" : $"{program} had no key");
	}

	// The key in a file only this user can open. Returns how (for link.json).
	private static string WriteProtected(string file, string key) {
		var plain = Encoding.UTF8.GetBytes(key);

		try {
			if (OperatingSystem.IsWindows()) {
				File.WriteAllBytes(file, Dpapi.Protect(plain));
				return KeyFormat;
			}

			File.WriteAllBytes(file, plain);
			File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
			return KeyFormat;
		}
		finally {
			CryptographicOperations.ZeroMemory(plain);
		}
	}

	private static string KeyFormat => OperatingSystem.IsWindows() ? "dpapi-current-user" : "plain-owner-only";

	// --- the server -------------------------------------------------------------

	private void Start() {
		lock (gate) {
			if (listener is not null || disposed) {
				return;
			}

			for (var candidate = FirstPort; candidate < FirstPort + PortsTried; candidate++) {
				var trying = new HttpListener();
				trying.Prefixes.Add($"http://127.0.0.1:{candidate}/");

				try {
					trying.Start();
				}
				catch (Exception exception) when (exception is HttpListenerException or InvalidOperationException) {
					trying.Close();
					continue;
				}

				listener = trying;
				port = candidate;
				break;
			}

			if (listener is null) {
				Diagnostics.Report("Opening the link", new IOException($"None of the ports {FirstPort}-{FirstPort + PortsTried - 1} on 127.0.0.1 could be opened."), quiet: true);
				return;
			}
		}

		WriteInfo();
		AcceptAsync(listener).Forget("Listening on the link");
	}

	// No secrets: where to connect, and how the key files are protected.
	private void WriteInfo() {
		if (port == 0) {
			return;
		}

		try {
			File.WriteAllText(InfoFile, JsonSerializer.Serialize(new {
				port,
				address = $"http://127.0.0.1:{port}/",
				processId = Environment.ProcessId,
				keyFolder = Folder,
				keyFormat = KeyFormat,
				programs = Programs
			}, Json));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	private async Task AcceptAsync(HttpListener listening) {
		while (!disposed) {
			HttpListenerContext context;

			try {
				context = await listening.GetContextAsync().ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException) {
				return;
			}

			HandleAsync(context).Forget("Answering a link request");
		}
	}

	private async Task HandleAsync(HttpListenerContext context) {
		var request = context.Request;
		var response = context.Response;

		try {
			// A web page, or a name that only resolves here: not a program of ours.
			if (request.Headers["Origin"] is not null || !IsOurHost(request.Headers["Host"])) {
				await WriteAsync(response, 403, new { error = "refused" }).ConfigureAwait(false);
				return;
			}

			if (Authorize(request.Headers["Authorization"]) is not { } program) {
				response.AddHeader("WWW-Authenticate", "Bearer");
				await WriteAsync(response, 401, new { error = "a key is needed: Authorization: Bearer <key>" }).ConfigureAwait(false);
				return;
			}

			var path = (request.Url?.AbsolutePath ?? "/").TrimEnd('/');

			switch (request.HttpMethod, path) {
				case ("GET", "/v1/ping"):
					await WriteAsync(response, 200, new { app = "Alexander", program, processId = Environment.ProcessId }).ConfigureAwait(false);
					break;

				case ("GET", "/v1/tabs"):
					await WriteAsync(response, 200, new { tabs = await OnUi(tabs).ConfigureAwait(false) }).ConfigureAwait(false);
					break;

				case ("POST", "/v1/tabs/activate"):
					var id = request.QueryString["id"] ?? "";

					if (await OnUi(() => activate(id)).ConfigureAwait(false)) {
						await WriteAsync(response, 200, new { activated = id }).ConfigureAwait(false);
					} else {
						await WriteAsync(response, 404, new { error = "no such tab" }).ConfigureAwait(false);
					}

					break;

				default:
					// /v1/panels/<name>/rows | events | click: the panel API (Gui.PanelApi.cs).
					if (PanelApi.TryParse(path, out var panelName, out var panelAction)) {
						var (status, body) = await PanelApi.HandleAsync(request.HttpMethod, panelName, panelAction, request.QueryString).ConfigureAwait(false);
						await WriteAsync(response, status, body).ConfigureAwait(false);
						break;
					}

					await WriteAsync(response, 404, new { error = "no such call" }).ConfigureAwait(false);
					break;
			}
		}
		catch (Exception exception) when (exception is not HttpListenerException and not ObjectDisposedException) {
			Diagnostics.Report("Answering a link request", exception, quiet: true);

			try {
				await WriteAsync(response, 500, new { error = "failed" }).ConfigureAwait(false);
			}
			catch (Exception inner) when (inner is HttpListenerException or ObjectDisposedException or InvalidOperationException) {
			}
		}
		finally {
			try {
				response.Close();
			}
			catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException) {
			}
		}
	}

	private bool IsOurHost(string? host) {
		return host is not null
			&& (string.Equals(host, $"127.0.0.1:{port}", StringComparison.Ordinal)
				|| string.Equals(host, $"localhost:{port}", StringComparison.OrdinalIgnoreCase));
	}

	// Whose key it is, or null. Compared by hash, in constant time.
	private string? Authorize(string? header) {
		const string scheme = "Bearer ";

		if (header is null || !header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) {
			return null;
		}

		var given = Encoding.ASCII.GetBytes(HashOf(header[scheme.Length..].Trim()));
		string? program = null;

		lock (gate) {
			foreach (var key in keys) {
				if (CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(key.Hash))) {
					program = key.Program;
				}
			}
		}

		return program;
	}

	private static Task<T> OnUi<T>(Func<T> work) {
		var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

		UiThread.Post(() => {
			try {
				done.SetResult(work());
			}
			catch (Exception exception) {
				done.SetException(exception);
			}
		});

		return done.Task;
	}

	private static async Task WriteAsync(HttpListenerResponse response, int status, object body) {
		var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
		response.StatusCode = status;
		response.ContentType = "application/json; charset=utf-8";
		response.ContentLength64 = bytes.Length;
		await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
	}

	// Windows' per-user protection, the same the AI keys use.
	private static class Dpapi {
		[StructLayout(LayoutKind.Sequential)]
		private struct Blob {
			public int Size;
			public IntPtr Data;
		}

		[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

		[DllImport("kernel32.dll")]
		private static extern IntPtr LocalFree(IntPtr handle);

		public static byte[] Protect(byte[] plain) {
			var pinned = GCHandle.Alloc(plain, GCHandleType.Pinned);

			try {
				var input = new Blob { Size = plain.Length, Data = pinned.AddrOfPinnedObject() };

				// 1 = CRYPTPROTECT_UI_FORBIDDEN.
				if (!CryptProtectData(ref input, "Alexander link key", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output)) {
					throw new CryptographicException(Marshal.GetLastWin32Error());
				}

				try {
					var result = new byte[output.Size];
					Marshal.Copy(output.Data, result, 0, output.Size);
					return result;
				}
				finally {
					LocalFree(output.Data);
				}
			}
			finally {
				pinned.Free();
			}
		}
	}
}

// One tab, as another program sees it. Glyph: a Segoe MDL2 Assets character
// (hex) - an icon to draw it with - as the panel gives it (its TabIcon); IconGroup is the
// colour group it belongs to ("system", "application" or "automation"). A panel with no
// icon gets the one its kind has below.
internal sealed record LinkTab(string Id, string Title, string Kind, bool Tool, bool Showing, int Window, int Group, string? Stack, string Glyph, string IconGroup = "application") {
	// Every tab of every window: window 0 is the main one; group counts the
	// tab groups of its window; stack is its group of tabs' name, if in one.
	public static List<LinkTab> From(DockManager dock) {
		var all = new List<LinkTab>();
		var window = 0;

		foreach (var host in dock.Hosts) {
			var index = 0;

			foreach (var group in DockManager.Groups(host.Root)) {
				foreach (var panel in group.Items) {
					var icon = panel.TabIcon is { IsNone: false } given ? given : null;

					all.Add(new LinkTab(
						panel.ContentId,
						panel.Title,
						panel.SavedKind,
						panel.IsTool,
						ReferenceEquals(group.Selected, panel),
						window,
						index,
						group.StackFor(panel)?.Name,
						icon is not null ? char.ConvertToUtf32(icon.Glyph, 0).ToString("X4", System.Globalization.CultureInfo.InvariantCulture) : GlyphOf(panel.SavedKind),
						(icon?.Group ?? Alexander.Gui.Panels.PanelGroup.Application).ToString().ToLowerInvariant()));
				}

				index++;
			}

			window++;
		}

		return all;
	}

	// Command prompt, folder, document, gear, chart, a window.
	private static string GlyphOf(string kind) {
		return kind switch {
			PanelKinds.Command => "E756",
			PanelKinds.Explorer => "E8B7",
			PanelKinds.Files => "E8A5",
			PanelKinds.Settings => "E713",
			PanelKinds.View => "E9D2",
			_ => "E737"
		};
	}
}
