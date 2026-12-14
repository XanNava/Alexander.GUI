using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Alexander.Gui.Panels;

// Icons drawn by a theme's own page: <theme>\icon.html?seed=<name>&size=<px> - one self-contained HTML/CSS page that
// draws a single picture (a candy, say) from the seed, with a transparent background. Alexander renders it to a PNG
// with the Chrome (or Edge) that is already on the PC, headless, and keeps the PNG in %AppData%\Alexander\Gui\icons
// (named by a hash of the page's bytes + seed + size, so a changed page draws everything again). Nothing here touches the
// UI: Request runs the render in the background, one at a time, at idle priority, and says when it is done; a caller that
// has no PNG yet shows its plain tile. The seed is a worker's or a folder's name - nothing a friend typed, nothing secret.
//
// Where the pages are: <panels project>\..\Alexander.UI.Mobile\web\themes\<theme>\icon.html (the phone / friends'
// themes, found from the entry assembly's AlexanderPanelsProject metadata) and %AppData%\Alexander\themes\<theme>\icon.html
// (yours; wins when both have the theme). Only BCL types, so a console harness can run it.
internal static class IconRender {
	public const int DefaultSize = 128;

	private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(30);
	private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
	private static readonly SemaphoreSlim Gate = new(1);
	private static readonly Dictionary<string, List<Action<string?>>> Waiting = [];
	private static readonly Dictionary<string, DateTime> Failed = [];
	private static readonly Dictionary<string, (string Signature, string Hash)> PageHashes = new(StringComparer.OrdinalIgnoreCase);
	private static string? chrome;
	private static bool chromeLooked;

	// Folders searched for themes after the two above - for tests.
	public static readonly List<string> ExtraRoots = [];

	// A browser to use instead of looking for one - for tests ("" = pretend there is none).
	public static string? BrowserOverride { get; set; }

	// How many pages were rendered since the panels loaded, and why the last render failed (the debug snapshot shows both).
	public static int Rendered { get; private set; }
	public static string LastError { get; private set; } = "";

	// A folder to keep the pictures in instead of the real one - for tests.
	public static string? CacheOverride { get; set; }

	public static string CacheFolder => CacheOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "Gui", "icons");

	// --- themes --------------------------------------------------------------------------------

	private static IEnumerable<string> ThemeRoots() {
		yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "themes");

		string? project = null;

		try {
			project = Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(entry => entry.Key == "AlexanderPanelsProject")?.Value;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			// No metadata: only the user's own folder.
		}

		if (!string.IsNullOrEmpty(project) && Path.GetDirectoryName(project) is { } panels) {
			yield return Path.GetFullPath(Path.Combine(panels, "..", "Alexander.UI.Mobile", "web", "themes"));
		}

		foreach (var extra in ExtraRoots) {
			yield return extra;
		}
	}

	// The themes that have an icon page, by folder name ("candy").
	public static IReadOnlyList<string> Themes() {
		var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var root in ThemeRoots()) {
			try {
				if (Directory.Exists(root)) {
					foreach (var folder in Directory.EnumerateDirectories(root).Where(folder => File.Exists(Path.Combine(folder, "icon.html")))) {
						names.Add(Path.GetFileName(folder));
					}
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			}
		}

		return [.. names];
	}

	// The theme's icon page, or null.
	public static string? PageOf(string theme) {
		if (theme.Length == 0 || theme.IndexOfAny(['\\', '/', ':']) >= 0 || theme.Contains("..", StringComparison.Ordinal)) {
			return null;
		}

		foreach (var root in ThemeRoots()) {
			var page = Path.Combine(root, theme, "icon.html");

			if (File.Exists(page)) {
				return page;
			}
		}

		return null;
	}

	public static string DisplayName(string theme) {
		return theme.Length == 0 ? theme : char.ToUpperInvariant(theme[0]) + theme[1..];
	}

	// --- the cache -----------------------------------------------------------------------------

	// A hash of the page and of the files next to it (a page may load its drawing from a script beside it: the candy
	// page does), so a changed script draws everything again. Remembered while no file's size or time changes.
	private static string HashOf(string page) {
		// (A page that isn't there must not get as far as the browser, which would draw its "not found" page.)
		if (!File.Exists(page)) {
			throw new FileNotFoundException("The icon page isn't there.", page);
		}

		var folder = Path.GetDirectoryName(page) ?? "";
		var files = Directory.EnumerateFiles(folder).Select(path => new FileInfo(path)).OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase).Take(64).ToList();
		var signature = string.Join('|', files.Select(file => $"{file.Name}:{file.Length}:{file.LastWriteTimeUtc.Ticks}"));

		lock (PageHashes) {
			if (PageHashes.TryGetValue(page, out var known) && known.Signature == signature) {
				return known.Hash;
			}
		}

		using var hasher = SHA256.Create();

		foreach (var file in files) {
			var name = Encoding.UTF8.GetBytes(file.Name + "\n");
			hasher.TransformBlock(name, 0, name.Length, null, 0);
			var bytes = File.ReadAllBytes(file.FullName);
			hasher.TransformBlock(bytes, 0, bytes.Length, null, 0);
		}

		hasher.TransformFinalBlock([], 0, 0);
		var hash = Convert.ToHexString(hasher.Hash!);

		lock (PageHashes) {
			PageHashes[page] = (signature, hash);
		}

		return hash;
	}

	public static string CachePath(string page, string seed, int size) {
		var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{HashOf(page)}|{seed}|{size}")))[..24].ToLowerInvariant();
		return Path.Combine(CacheFolder, key + ".png");
	}

	// The PNG when it has been rendered already (cheap: a hash of the page, remembered, and a file check); null otherwise.
	public static string? Cached(string page, string seed, int size = DefaultSize) {
		try {
			var path = CachePath(page, seed, size);
			return File.Exists(path) ? path : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
			return null;
		}
	}

	// --- rendering -----------------------------------------------------------------------------

	// The picture for seed: done gets the PNG's path - at once (on the calling thread) when it is cached, else from a
	// background thread when the render is over - or null when there is none (no Chrome, the page failed, the render
	// timed out; a failed one is not tried again for five minutes). One render runs at a time, however many ask.
	public static void Request(string page, string seed, int size, Action<string?> done) {
		string target;

		try {
			target = CachePath(page, seed, size);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
			LastError = $"the page can't be read: {exception.Message}";
			done(null);
			return;
		}

		if (File.Exists(target)) {
			done(target);
			return;
		}

		lock (Waiting) {
			if (Failed.TryGetValue(target, out var when) && DateTime.UtcNow - when < RetryAfter) {
				done(null);
				return;
			}

			if (Waiting.TryGetValue(target, out var list)) {
				list.Add(done);
				return;
			}

			Waiting[target] = [done];
		}

		Task.Run(async () => {
			string? result = null;
			await Gate.WaitAsync();

			try {
				result = File.Exists(target) ? target : await RenderAsync(page, seed, size, target);
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				LastError = exception.Message;
			}
			finally {
				Gate.Release();
			}

			List<Action<string?>> callbacks;

			lock (Waiting) {
				callbacks = Waiting[target];
				Waiting.Remove(target);

				if (result is null) {
					Failed[target] = DateTime.UtcNow;
				}
			}

			foreach (var callback in callbacks) {
				try {
					callback(result);
				}
				catch (Exception exception) when (exception is not OutOfMemoryException) {
					LastError = $"a callback failed: {exception.Message}";
				}
			}
		});
	}

	private static async Task<string?> RenderAsync(string page, string seed, int size, string target) {
		var browser = FindBrowser();

		if (browser is null) {
			LastError = "no Chrome or Edge found";
			return null;
		}

		Directory.CreateDirectory(CacheFolder);
		// Chrome only writes a screenshot to a name that ends in .png.
		var temporary = Path.Combine(CacheFolder, $"tmp-{Environment.ProcessId}-{Path.GetFileName(target)}");
		var profile = Path.Combine(Path.GetTempPath(), "alexander-icon-render");
		var url = new Uri(page).AbsoluteUri + "?seed=" + Uri.EscapeDataString(seed) + "&size=" + size;

		var info = new ProcessStartInfo(browser) {
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};

		// A profile of its own: with the default one a Chrome that is already running takes the job and this one exits.
		foreach (var argument in new[] {
			"--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-background-networking",
			"--hide-scrollbars", "--default-background-color=00000000", "--force-device-scale-factor=1", "--virtual-time-budget=3000",
			$"--window-size={size},{size}", $"--user-data-dir={profile}", $"--screenshot={temporary}", url }) {
			info.ArgumentList.Add(argument);
		}

		try {
			using var process = Process.Start(info);

			if (process is null) {
				LastError = "the browser didn't start";
				return null;
			}

			try {
				process.PriorityClass = ProcessPriorityClass.Idle;
			}
			catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) {
			}

			process.BeginOutputReadLine();
			process.BeginErrorReadLine();
			using var timeout = new CancellationTokenSource(RenderTimeout);

			try {
				await process.WaitForExitAsync(timeout.Token);
			}
			catch (OperationCanceledException) {
				try {
					process.Kill(entireProcessTree: true);
				}
				catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
				}

				LastError = $"the render took over {RenderTimeout.TotalSeconds:0} s and was stopped";
				return null;
			}

			if (!IsPng(temporary)) {
				LastError = $"the browser (exit {process.ExitCode}) made no picture";
				return null;
			}

			File.Move(temporary, target, overwrite: true);
			Rendered++;
			LastError = "";
			return target;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) {
			LastError = exception.Message;
			return null;
		}
		finally {
			try {
				File.Delete(temporary);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			}
		}
	}

	private static bool IsPng(string path) {
		try {
			var info = new FileInfo(path);

			if (!info.Exists || info.Length < 100) {
				return false;
			}

			using var stream = File.OpenRead(path);
			Span<byte> head = stackalloc byte[8];
			return stream.Read(head) == 8 && head.SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return false;
		}
	}

	// Chrome, else Edge (the same engine), found once.
	private static string? FindBrowser() {
		if (BrowserOverride is not null) {
			return BrowserOverride.Length > 0 && File.Exists(BrowserOverride) ? BrowserOverride : null;
		}

		if (chromeLooked) {
			return chrome;
		}

		chromeLooked = true;
		var candidates = new List<string?>();

		if (OperatingSystem.IsWindows()) {
			foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser }) {
				try {
					candidates.Add(hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe")?.GetValue(null) as string);
				}
				catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException) {
				}
			}

			var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
			var programsX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
			var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
			candidates.Add(Path.Combine(programs, "Google", "Chrome", "Application", "chrome.exe"));
			candidates.Add(Path.Combine(programsX86, "Google", "Chrome", "Application", "chrome.exe"));
			candidates.Add(Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe"));
			candidates.Add(Path.Combine(programsX86, "Microsoft", "Edge", "Application", "msedge.exe"));
			candidates.Add(Path.Combine(programs, "Microsoft", "Edge", "Application", "msedge.exe"));
		} else {
			candidates.AddRange(["/usr/bin/google-chrome", "/usr/bin/google-chrome-stable", "/usr/bin/chromium", "/usr/bin/chromium-browser", "/usr/bin/microsoft-edge"]);
		}

		chrome = candidates.FirstOrDefault(path => !string.IsNullOrEmpty(path) && File.Exists(path));
		return chrome;
	}

	// A colour for a seed - the plain tile shown until the picture is there (hue from a hash, fixed saturation and lightness).
	public static (byte Red, byte Green, byte Blue) TileColour(string seed) {
		var hash = 17u;

		foreach (var character in seed) {
			hash = unchecked(hash * 31 + character);
		}

		var hue = hash % 360 / 60.0;
		const double saturation = 0.55;
		const double lightness = 0.42;
		var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
		var second = chroma * (1 - Math.Abs(hue % 2 - 1));
		var match = lightness - chroma / 2;

		var (red, green, blue) = (int)hue switch {
			0 => (chroma, second, 0.0),
			1 => (second, chroma, 0.0),
			2 => (0.0, chroma, second),
			3 => (0.0, second, chroma),
			4 => (second, 0.0, chroma),
			_ => (chroma, 0.0, second)
		};

		return ((byte)Math.Round((red + match) * 255), (byte)Math.Round((green + match) * 255), (byte)Math.Round((blue + match) * 255));
	}
}
