using System.Diagnostics;

namespace Alexander.Gui;

// The few things that differ per operating system. Everything is started
// on the thread pool by callers - launching processes can be slow.
internal static class PlatformShell {
	public static StringComparison PathComparison =>
		OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

	public static string FileManagerName =>
		OperatingSystem.IsWindows() ? "Explorer" : OperatingSystem.IsMacOS() ? "Finder" : "file manager";

	// Plain text onto the system clipboard. On Windows, Uno writes it with
	// SetClipboardData, so it's still there after Alexander closes. UI thread.
	public static void CopyText(string text) {
		var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
		package.SetText(text);
		Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
	}

	// Shows a folder in the OS file manager.
	public static void RevealFolder(string path) {
		var startInfo = new ProcessStartInfo(
			OperatingSystem.IsWindows() ? "explorer.exe"
			: OperatingSystem.IsMacOS() ? "open"
			: "xdg-open") { UseShellExecute = false };

		startInfo.ArgumentList.Add(path);
		Process.Start(startInfo);
	}

	// Opens a file (or folder) with its default application.
	public static void OpenPath(string path) {
		if (OperatingSystem.IsWindows()) {
			Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
			return;
		}

		var startInfo = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false };
		startInfo.ArgumentList.Add(path);
		Process.Start(startInfo);
	}

	// Runs a program in a new terminal window, in folder.
	public static void OpenInTerminal(string fileName, IReadOnlyList<string> arguments, string folder) {
		if (OperatingSystem.IsWindows()) {
			// A console program started through the shell gets its own console.
			Process.Start(new ProcessStartInfo(fileName, string.Join(' ', arguments.Select(WindowsQuote))) {
				UseShellExecute = true,
				WorkingDirectory = folder
			});

			return;
		}

		var command = $"cd {PosixQuote(folder)} && {PosixQuote(fileName)} {string.Join(' ', arguments.Select(PosixQuote))}";

		if (OperatingSystem.IsMacOS()) {
			var script = command.Replace("\\", "\\\\").Replace("\"", "\\\"");
			var startInfo = new ProcessStartInfo("osascript") { UseShellExecute = false };
			startInfo.ArgumentList.Add("-e");
			startInfo.ArgumentList.Add($"tell application \"Terminal\" to do script \"{script}\"");
			startInfo.ArgumentList.Add("-e");
			startInfo.ArgumentList.Add("tell application \"Terminal\" to activate");
			Process.Start(startInfo);
			return;
		}

		// Linux: the first terminal emulator that's installed.
		(string Program, string[] Prefix)[] terminals = [
			("x-terminal-emulator", ["-e"]),
			("gnome-terminal", ["--"]),
			("konsole", ["-e"]),
			("xfce4-terminal", ["-x"]),
			("kitty", []),
			("alacritty", ["-e"]),
			("xterm", ["-e"])
		];

		var (program, prefix) = terminals.FirstOrDefault(terminal => IsOnPath(terminal.Program));

		if (program is null) {
			throw new InvalidOperationException("No terminal emulator found (tried x-terminal-emulator, gnome-terminal, konsole, xfce4-terminal, kitty, alacritty, xterm).");
		}

		var linux = new ProcessStartInfo(program) { UseShellExecute = false, WorkingDirectory = folder };

		foreach (var part in prefix) {
			linux.ArgumentList.Add(part);
		}

		linux.ArgumentList.Add("sh");
		linux.ArgumentList.Add("-c");
		linux.ArgumentList.Add(command);
		Process.Start(linux);
	}

	private static bool IsOnPath(string program) {
		var path = Environment.GetEnvironmentVariable("PATH") ?? "";
		return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
			.Any(folder => File.Exists(Path.Combine(folder, program)));
	}

	private static string PosixQuote(string value) {
		return $"'{value.Replace("'", "'\\''")}'";
	}

	private static string WindowsQuote(string value) {
		return value.Contains(' ') || value.Contains('"') ? $"\"{value.Replace("\"", "\\\"")}\"" : value;
	}
}

// Win32 calls for the tab-drag preview window: find a window, make it a
// see-through, click-through, non-activating overlay, move it, and read
// the cursor and mouse button while a drag runs. Windows only - callers
// check Supported, and everything reports failure elsewhere.
internal static class NativeWindows {
	private const int GwlExStyle = -20;
	private const long WsExLayered = 0x00080000;
	private const long WsExTransparent = 0x00000020;
	private const long WsExToolWindow = 0x00000080;
	private const long WsExNoActivate = 0x08000000;
	private const uint LwaAlpha = 0x2;
	private const uint SwpNoActivate = 0x0010;
	private const uint SwpShowWindow = 0x0040;
	private const uint SwpFrameChanged = 0x0020;
	private const uint SwpNoSize = 0x0001;
	private const uint SwpNoZOrder = 0x0004;
	private const int SwHide = 0;
	private const int SmSwapButton = 23;
	private static readonly IntPtr HwndTopmost = new(-1);

	[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
	private struct NativePoint {
		public int X;
		public int Y;
	}

	public static bool Supported => OperatingSystem.IsWindows();

	public static IntPtr Find(string title) {
		return Supported ? FindWindowW(null, title) : IntPtr.Zero;
	}

	public static bool TryGetCursor(out int x, out int y) {
		x = y = 0;

		if (!Supported || !GetCursorPos(out var point)) {
			return false;
		}

		(x, y) = (point.X, point.Y);
		return true;
	}

	// The primary button, honouring swapped buttons.
	public static bool IsPrimaryButtonDown() {
		if (!Supported) {
			return false;
		}

		var key = GetSystemMetrics(SmSwapButton) != 0 ? 0x02 : 0x01;
		return (GetAsyncKeyState(key) & 0x8000) != 0;
	}

	// Hidden first, so the new styles (no taskbar button, no activation)
	// take effect when it's shown again.
	public static void MakeOverlay(IntPtr window, byte alpha) {
		ShowWindow(window, SwHide);
		var style = GetExStyle(window) | WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate;
		SetExStyle(window, style);
		SetLayeredWindowAttributes(window, 0, alpha, LwaAlpha);
	}

	public static void ShowTopmostAt(IntPtr window, int x, int y, int width, int height) {
		SetWindowPos(window, HwndTopmost, x, y, width, height, SwpNoActivate | SwpShowWindow | SwpFrameChanged);
	}

	public static void MoveTo(IntPtr window, int x, int y) {
		SetWindowPos(window, IntPtr.Zero, x, y, 0, 0, SwpNoActivate | SwpNoSize | SwpNoZOrder);
	}

	public static void Hide(IntPtr window) {
		ShowWindow(window, SwHide);
	}

	private static long GetExStyle(IntPtr window) {
		return IntPtr.Size == 8 ? GetWindowLongPtrW(window, GwlExStyle).ToInt64() : GetWindowLongW(window, GwlExStyle);
	}

	private static void SetExStyle(IntPtr window, long style) {
		if (IntPtr.Size == 8) {
			SetWindowLongPtrW(window, GwlExStyle, new IntPtr(style));
		} else {
			SetWindowLongW(window, GwlExStyle, unchecked((int)style));
		}
	}

	[System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
	private static extern IntPtr FindWindowW(string? className, string windowName);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool GetCursorPos(out NativePoint point);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int key);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern int GetSystemMetrics(int index);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern IntPtr GetWindowLongPtrW(IntPtr window, int index);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern IntPtr SetWindowLongPtrW(IntPtr window, int index, IntPtr value);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern int GetWindowLongW(IntPtr window, int index);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern int SetWindowLongW(IntPtr window, int index, int value);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, uint flags);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool ShowWindow(IntPtr window, int command);
}
