using System.Runtime.InteropServices;

using Microsoft.UI.Xaml;

namespace Alexander.Gui;

// Keeps Alexander's windows out of screenshots, recordings and screen
// sharing - the way a video player protects what it shows: the window is
// marked for the operating system's compositor, which leaves it out of what
// it hands to capture (the window shows normally on the screen itself).
//   * Windows: SetWindowDisplayAffinity, WDA_EXCLUDEFROMCAPTURE (Windows 10
//     2004 on: the window is simply missing from the capture; before that
//     WDA_MONITOR: it's captured as a black box).
//   * macOS: NSWindow.sharingType = none. Honoured by the screenshot tools
//     and the older capture APIs; from macOS 15 the newer ScreenCaptureKit
//     ignores it (Apple's choice - nothing an app can do about it).
//   * Linux: nothing. Neither X11 nor Wayland lets a window refuse capture
//     (on X11 any program can read the whole screen), so Supported is false.
// It covers every top-level window of the process - the main one, floating
// ones, the tab-drag preview - and is re-applied every second, so a window
// opened later is covered without its opener having to say so.
// Off / on: Settings, "Let Alexander be captured" (GuiSettings.AllowScreenCapture).
// A camera pointed at the screen is, of course, beyond it.
internal static class CaptureGuard {
	private static DispatcherTimer? timer;
	private static bool block = !DebugBuild;

	// A Debug build (the one run from Visual Studio) is always capturable, so it
	// can be screenshotted while developing; Release builds follow the setting.
#if DEBUG
	private const bool DebugBuild = true;
#else
	private const bool DebugBuild = false;
#endif

	public static bool Supported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

	// Alexander's windows are being kept out of captures right now (the recorder won't start while they are:
	// it would film a hole - and lifting this protection is the user's setting, not the recorder's).
	public static bool Blocking => block && Supported;

	// What it last did, for the state snapshot / a look when it seems off.
	public static string Status { get; private set; } = "not started";

	// UI thread, once (MainWindow): applies now and keeps applying.
	public static void Start(bool allowCapture) {
		block = !allowCapture && !DebugBuild;

		if (!Supported) {
			Status = "not supported on this operating system";
			return;
		}

		Apply();

		if (timer is null) {
			timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
			timer.Tick += (_, _) => Apply();
			timer.Start();
		}
	}

	// Panels that may be captured though the rest of Alexander may not: the
	// AI usage windows ("Claude API usage", ai.*.usage). The protection is per
	// window, not per tab - so it holds only for such a panel floated into a
	// window of its own (with nothing else in it); docked beside other tabs it
	// stays out of captures with them.
	public static bool MayCapture(IPanel panel) {
		return panel is ServiceViewPanel view
			&& view.ViewId.StartsWith("ai.", StringComparison.Ordinal)
			&& view.ViewId.EndsWith(".usage", StringComparison.Ordinal);
	}

	// The windows left capturable, by title (DockManager.NoteCapturable names
	// them). Windows only: on macOS every window stays blocked.
	private static HashSet<string> open = new(StringComparer.Ordinal);

	public static void SetOpenWindows(IEnumerable<string> titles) {
		var now = new HashSet<string>(titles, StringComparer.Ordinal);

		if (!now.SetEquals(open)) {
			open = now;
			Apply();
		}
	}

	// The setting changed (UI thread).
	public static void Set(bool allowCapture) {
		block = !allowCapture && !DebugBuild;
		Apply();
	}

	// Every window of the process, now. UI thread (macOS needs the main one).
	public static void Apply() {
		if (!Supported) {
			return;
		}

		try {
			var (windows, failed) = OperatingSystem.IsWindows() ? ApplyWindows(block) : ApplyMac(block);
			Status = $"{(block ? "blocking capture" : "capture allowed")}: {windows} window(s){(failed > 0 ? $", {failed} refused" : "")}{(block && open.Count > 0 ? $"; left capturable: {string.Join(" | ", open)}" : "")}";
		}
		catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException) {
			Status = $"couldn't be applied: {exception.Message}";
		}
	}

	// --- Windows -------------------------------------------------------------------

	private const uint WdaNone = 0x0;
	private const uint WdaMonitor = 0x1;
	private const uint WdaExcludeFromCapture = 0x11;

	private delegate bool EnumWindowsCallback(IntPtr window, IntPtr state);

	private static (int Windows, int Failed) ApplyWindows(bool blockAll) {
		var mine = (uint)Environment.ProcessId;
		var count = 0;
		var failed = 0;
		var allowed = open;
		var text = new char[512];

		EnumWindows((window, _) => {
			GetWindowThreadProcessId(window, out var owner);

			if (owner != mine) {
				return true;
			}

			count++;

			// One of the windows left capturable (SetOpenWindows)?
			var blocked = blockAll;

			if (blocked && allowed.Count > 0) {
				var length = GetWindowTextW(window, text, text.Length);
				blocked = length <= 0 || !allowed.Contains(new string(text, 0, length));
			}

			// Already as wanted (nearly every tick): nothing to set.
			if (GetWindowDisplayAffinity(window, out var now) && (blocked ? now is WdaExcludeFromCapture or WdaMonitor : now == WdaNone)) {
				return true;
			}

			if (!blocked) {
				if (!SetWindowDisplayAffinity(window, WdaNone)) {
					failed++;
				}
			} else if (!SetWindowDisplayAffinity(window, WdaExcludeFromCapture) && !SetWindowDisplayAffinity(window, WdaMonitor)) {
				// Some windows can't have one (message-only helpers, child-less tool windows).
				failed++;
			}

			return true;
		}, IntPtr.Zero);

		return (count, failed);
	}

	[DllImport("user32.dll")]
	private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr state);

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetWindowTextW(IntPtr window, [Out] char[] text, int max);

	[DllImport("user32.dll")]
	private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);

	[DllImport("user32.dll")]
	private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

	// --- macOS ---------------------------------------------------------------------

	private const string ObjC = "/usr/lib/libobjc.A.dylib";

	// NSWindowSharingType: none (not captured) / read-only (the default).
	private const nint SharingNone = 0;
	private const nint SharingReadOnly = 1;

	private static (int Windows, int Failed) ApplyMac(bool blocked) {
		var application = Send(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));

		if (application == IntPtr.Zero) {
			return (0, 0);
		}

		var windows = Send(application, sel_registerName("windows"));

		if (windows == IntPtr.Zero) {
			return (0, 0);
		}

		var count = (int)SendCount(windows, sel_registerName("count"));
		var at = sel_registerName("objectAtIndex:");
		var set = sel_registerName("setSharingType:");

		for (var index = 0; index < count; index++) {
			var window = SendIndex(windows, at, (nuint)index);

			if (window != IntPtr.Zero) {
				SendValue(window, set, blocked ? SharingNone : SharingReadOnly);
			}
		}

		return (count, 0);
	}

	[DllImport(ObjC)]
	private static extern IntPtr objc_getClass(string name);

	[DllImport(ObjC)]
	private static extern IntPtr sel_registerName(string name);

	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern nuint SendCount(IntPtr receiver, IntPtr selector);

	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern IntPtr SendIndex(IntPtr receiver, IntPtr selector, nuint index);

	[DllImport(ObjC, EntryPoint = "objc_msgSend")]
	private static extern void SendValue(IntPtr receiver, IntPtr selector, nint value);
}
