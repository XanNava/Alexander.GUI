using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Gui;

// Runs the phone gateway and answers the PC's own requests to it, the way the Link does for keys: the PC writes a line to
// %AppData%\Alexander\Gui\phone-request, the answer lands in phone-status.txt (Tools\Phone.ps1 does both).
//
//   status                      where it listens, the tailnet name, whether there is an account, keys, sessions
//   enable | disable            start / stop listening (kept in phone\settings.json; off until the PC says enable)
//   host <name> | host -        the tailnet name Tailscale Serve answers on (pc.tailXXXX.ts.net), or none
//   port <n>                    the port on 127.0.0.1 (default 47640; "tailscale serve" is told the same one)
//   pair                        a one-time code (8 digits, 5 minutes) to make the owner account from the phone
//   reset-account               takes the account and every session away (keys stay)
//   key <label> <read,run,edit> [days]    an API key: written DPAPI-protected to phone\keys\<label>.key, never shown here
//   revoke-key <label>          revoke-sessions
//   push-set <server> [topic]   the push service (ntfy): the topic is made for you when you give none
//   push-test                   one test notification (the only thing that sends anything)
//
// phone-status.txt only ever holds results: the pairing code (it is short-lived and single use) and where a key's file is -
// never a key, a password or a token.
internal sealed class PhoneController : IDisposable {
	public const string RequestName = "phone-request";
	public const string StatusName = "phone-status.txt";
	public const string InfoName = "phone.json";

	private static readonly Regex HostName = new("^(?=.{4,253}$)[a-z0-9]([a-z0-9-]*[a-z0-9])?(\\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$", RegexOptions.CultureInvariant);
	private static readonly Regex KeyLabel = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$", RegexOptions.CultureInvariant);

	private readonly string guiFolder;
	private readonly PhoneStore store;
	private readonly Func<PhoneGateway.Backend?> backend;
	private readonly PhoneGateway gateway;
	private readonly FileSystemWatcher watcher;
	private readonly object gate = new();
	private PhoneHttpServer? server;
	private DateTime handledUpTo = DateTime.UtcNow;
	private int pending;
	private bool disposed;

	public PhoneController(string guiFolder, PhoneStore store, string webRoot, Func<PhoneGateway.Backend?> backend) {
		this.guiFolder = guiFolder;
		this.store = store;
		this.backend = backend;
		gateway = new PhoneGateway(store, webRoot, backend, () => server?.Port ?? store.Settings.Port);

		Directory.CreateDirectory(guiFolder);

		watcher = new FileSystemWatcher(guiFolder, RequestName) {
			NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
		};

		watcher.Created += (_, _) => Notice();
		watcher.Changed += (_, _) => Notice();
		watcher.Renamed += (_, _) => Notice();
		watcher.EnableRaisingEvents = true;

		if (store.Settings.Enabled) {
			StartServer(out _);
		}
	}

	public bool IsListening => server?.IsListening == true;

	public int Port => server?.Port ?? 0;

	public PhoneGateway Gateway => gateway;

	private string StatusPath => Path.Combine(guiFolder, StatusName);

	private string RequestPath => Path.Combine(guiFolder, RequestName);

	public void Dispose() {
		disposed = true;
		watcher.Dispose();
		StopServer();
	}

	private bool StartServer(out string? problem) {
		lock (gate) {
			problem = null;

			if (server is { IsListening: true }) {
				return true;
			}

			var starting = new PhoneHttpServer(gateway.HandleAsync);

			if (!starting.Start(store.Settings.Port, out problem)) {
				starting.Dispose();
				return false;
			}

			server = starting;
			WriteInfo();
			return true;
		}
	}

	private void StopServer() {
		lock (gate) {
			server?.Dispose();
			server = null;
		}

		try {
			File.Delete(Path.Combine(guiFolder, InfoName));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	// No secrets: where it listens and the name Serve should send to it.
	private void WriteInfo() {
		try {
			File.WriteAllText(Path.Combine(guiFolder, InfoName), JsonSerializer.Serialize(new {
				address = $"http://127.0.0.1:{Port}/",
				port = Port,
				host = store.Settings.Host,
				processId = Environment.ProcessId
			}, new JsonSerializerOptions { WriteIndented = true }));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	// --- the request file --------------------------------------------------------

	private void Notice() {
		if (Interlocked.Exchange(ref pending, 1) == 1) {
			return;
		}

		_ = Task.Delay(300).ContinueWith(_ => RespondAsync(), TaskScheduler.Default).Unwrap();
	}

	private async Task RespondAsync() {
		Volatile.Write(ref pending, 0);

		if (disposed) {
			return;
		}

		string text;
		DateTime written;

		try {
			written = File.GetLastWriteTimeUtc(RequestPath);
			text = File.ReadAllText(RequestPath).Trim().TrimStart((char)0xFEFF);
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

		string result;

		try {
			result = await ExecuteAsync(text).ConfigureAwait(false);
		}
		catch (Exception exception) {
			result = $"failed: {exception.Message}";
		}

		Say(result);
	}

	private void Say(string status) {
		try {
			File.WriteAllText(StatusPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} (process {Environment.ProcessId}) {status}{Environment.NewLine}");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	// One request, in words. Public so the tests can drive it without the file.
	public async Task<string> ExecuteAsync(string request) {
		var words = request.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

		if (words.Length == 0) {
			return "nothing asked: status | enable | disable | host <name> | port <n> | pair | reset-account | key | revoke-key | revoke-sessions | push-set | push-test";
		}

		string Argument(int index) => index < words.Length ? words[index] : "";

		switch (words[0].ToLowerInvariant()) {
			case "status":
				return Status();

			case "enable":
				store.SaveSettings(settings => settings.Enabled = true);
				return StartServer(out var problem)
					? $"listening on 127.0.0.1:{Port}. " + Hint()
					: $"not listening: {problem}";

			case "disable":
				store.SaveSettings(settings => settings.Enabled = false);
				StopServer();
				return "stopped listening (the account, sessions and keys are kept)";

			case "host":
				var name = Argument(1).ToLowerInvariant();

				if (name == "-") {
					store.SaveSettings(settings => settings.Host = null);
					return "tailnet name cleared: this computer only";
				}

				if (!HostName.IsMatch(name)) {
					return "host needs a name like pc.tail1234.ts.net (or - for none)";
				}

				store.SaveSettings(settings => settings.Host = name);
				return $"tailnet name is {name}";

			case "port":
				if (!int.TryParse(Argument(1), out var port) || port is < 1024 or > 65535) {
					return "port needs a number from 1024 to 65535";
				}

				store.SaveSettings(settings => settings.Port = port);

				if (IsListening) {
					StopServer();
					StartServer(out var again);
					return again is null ? $"now on 127.0.0.1:{Port}; tell tailscale serve" : $"port saved, but: {again}";
				}

				return $"port is {port}";

			case "pair":
				return $"pairing code {store.NewPairingCode()} - open the phone app, choose 'Pair', type it with the user name and password you want. Valid 5 minutes, once. "
					+ (store.HasAccount ? "(An account exists: 'reset-account' first, or pairing will say so.)" : "");

			case "reset-account":
				store.ResetAccount();
				store.Audit("pc", "reset-account", "", "done");
				return "account and sessions removed: ask for a pairing code";

			case "key":
				return MakeKey(Argument(1), Argument(2), Argument(3));

			case "revoke-key":
				store.Audit("pc", "revoke-key " + Argument(1), "", store.RevokeKey(Argument(1)) ? "done" : "none");
				DeleteKeyFile(Argument(1));
				return store.Keys().Any(key => string.Equals(key.Label, Argument(1), StringComparison.OrdinalIgnoreCase)) ? "not revoked" : $"key '{Argument(1)}' is revoked";

			case "revoke-sessions":
				var count = store.RevokeAllSessions();
				store.Audit("pc", "revoke-sessions", "", count.ToString(System.Globalization.CultureInfo.InvariantCulture));
				return $"{count} session(s) signed out";

			case "push-set" or "push-test":
				return await PushAsync(words[0].ToLowerInvariant(), Argument(1), Argument(2)).ConfigureAwait(false);

			default:
				return $"unknown request '{words[0]}'";
		}
	}

	private string Hint() {
		return store.Settings.Host is null
			? "No tailnet name yet: 'host <name>' (after 'tailscale serve --bg --https=443 http://127.0.0.1:" + Port + "')."
			: $"Reachable on https://{store.Settings.Host}/ once tailscale serve points at 127.0.0.1:{Port}.";
	}

	private string Status() {
		return $"{(IsListening ? $"listening on 127.0.0.1:{Port}" : "not listening")}; tailnet name: {store.Settings.Host ?? "none"}; account: {(store.HasAccount ? "yes" : "no (pair)")}; "
			+ $"sessions: {store.Sessions().Count}; keys: {store.Keys().Count}; backend: {(backend() is null ? "not attached (panels loading?)" : "attached")}";
	}

	private string MakeKey(string label, string scopes, string days) {
		if (!KeyLabel.IsMatch(label)) {
			return "key needs a label (letters, digits . _ -), the scopes (read,run,edit) and optionally the days";
		}

		var made = store.CreateKey(label, scopes.Split(',', StringSplitOptions.RemoveEmptyEntries), int.TryParse(days, out var span) ? span : null, out var problem);

		if (made is not { } key) {
			return $"no key: {problem}";
		}

		var folder = Path.Combine(store.Folder, "keys");
		Directory.CreateDirectory(folder);
		var file = Path.Combine(folder, label + ".key");
		var plain = Encoding.UTF8.GetBytes(key.Plain);

		try {
			File.WriteAllBytes(file, PhoneProtect.Protect(plain));
		}
		finally {
			CryptographicOperations.ZeroMemory(plain);
		}

		store.Audit("pc", $"key {label} ({string.Join(',', key.Key.Scopes)})", "", "made");
		return $"key '{label}' ({string.Join(',', key.Key.Scopes)}, until {key.Key.Expires:yyyy-MM-dd}) written to {file}, protected for this Windows user: read it with Tools\\Phone.ps1 key-show {label}";
	}

	private void DeleteKeyFile(string label) {
		try {
			var file = Path.Combine(store.Folder, "keys", label + ".key");

			if (KeyLabel.IsMatch(label) && File.Exists(file)) {
				File.Delete(file);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	// The push settings and the test notification belong to the hot panels (the notifier lives there): asked as the PC.
	private async Task<string> PushAsync(string command, string server, string topic) {
		if (backend() is not { } hot) {
			return "the panels aren't attached yet (loading?) - try again in a moment";
		}

		var (status, json) = command == "push-test"
			? await hot("POST", "/v1/admin/push/test", "", "{}", "pc", true, CancellationToken.None).ConfigureAwait(false)
			: await hot("PUT", "/v1/admin/push", "", new JsonObject { ["server"] = server, ["topic"] = topic.Length == 0 ? null : topic }.ToJsonString(), "pc", true, CancellationToken.None).ConfigureAwait(false);

		try {
			using var document = JsonDocument.Parse(json);
			var root = document.RootElement;

			var message = root.TryGetProperty("message", out var said) && said.ValueKind == JsonValueKind.String ? said.GetString()
				: root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? "error: " + error.GetString()
				: json;

			return $"{status}: {message}";
		}
		catch (JsonException) {
			return $"{status}: {json}";
		}
	}
}

// Windows' per-user protection (DPAPI), the same the Link's keys use: a file only this Windows user can read back.
internal static class PhoneProtect {
	[StructLayout(LayoutKind.Sequential)]
	private struct Blob {
		public int Size;
		public IntPtr Data;
	}

	[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

	[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
	private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

	[DllImport("kernel32.dll")]
	private static extern IntPtr LocalFree(IntPtr handle);

	// Null when it can't be read back (another Windows user, another machine, or not protected at all).
	public static byte[]? Unprotect(byte[] protectedBytes) {
		if (!OperatingSystem.IsWindows() || protectedBytes.Length == 0) {
			return null;
		}

		var pinned = GCHandle.Alloc(protectedBytes, GCHandleType.Pinned);

		try {
			var input = new Blob { Size = protectedBytes.Length, Data = pinned.AddrOfPinnedObject() };

			// 1 = CRYPTPROTECT_UI_FORBIDDEN.
			if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output)) {
				return null;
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

	public static byte[] Protect(byte[] plain) {
		if (!OperatingSystem.IsWindows()) {
			throw new PlatformNotSupportedException("The phone keys are protected with Windows' DPAPI.");
		}

		var pinned = GCHandle.Alloc(plain, GCHandleType.Pinned);

		try {
			var input = new Blob { Size = plain.Length, Data = pinned.AddrOfPinnedObject() };

			// 1 = CRYPTPROTECT_UI_FORBIDDEN.
			if (!CryptProtectData(ref input, "Alexander phone key", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output)) {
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
