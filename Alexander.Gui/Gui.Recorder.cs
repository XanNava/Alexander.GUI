using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Alexander.Gui;

internal enum RecordMode {
	// Alexander's main window.
	Program,

	// A box around the mouse, wherever it goes on the screen.
	AroundMouse
}

// What a recording left behind: the files made (video playlist, video, input log), or why there are none.
internal sealed record RecordingResult(bool Ok, string Message, IReadOnlyList<string> Files);

// Records the screen into HLS - an .m3u8 playlist and one .ts file (H.264 in MPEG-TS, Apple's streaming
// format) - and writes what the user did beside it, as a text file of JSON lines (the input log).
//
//   * The picture is taken by this class (GDI, the screen as the user sees it, with the mouse drawn in) and
//     piped to ffmpeg, which encodes and segments it. ffmpeg is not part of Alexander: it is looked for on the
//     PATH and where winget puts it, and a missing one is said so (nothing is downloaded).
//   * Program: the main window's own rectangle (it follows the window if it moves; the size stays the one it
//     had at the start). AroundMouse: a box of 2 x radius pixels centred on the mouse, wherever it is.
//   * Windows keep out of this when they are set to stay out of captures (CaptureGuard): the recording would
//     be a hole where Alexander is, so it refuses to start rather than lifting that protection by itself.
//   * The input log has one JSON object per line: a header, then mouse positions (when they change, at the
//     video's frame rate), pointer presses / releases, wheel turns and key presses (InputTap). Every time is in
//     milliseconds from the first video frame, so the log lines up with the video.
internal sealed class ScreenRecorder {
	public const int Fps = 30;

	// What the log says about itself, for whoever reads it (a person, or an AI the file is sent to).
	private const string LogNotes = "One JSON object per line. t = milliseconds from the first video frame. x,y = screen pixels; "
		+ "rx,ry = the same point inside the video frame. e = mouse (moved), down / up (pointer button), wheel, key. "
		+ "Keys typed into a password box, or a box holding an --api-key, are left out (key: hidden).";

	private static readonly JsonSerializerOptions LogJson = new(JsonSerializerDefaults.Web);

	private readonly object gate = new();
	private readonly Stopwatch clock = new();
	private readonly StringBuilder encoderOutput = new();

	private Process? encoder;
	private Thread? capture;
	private StreamWriter? log;
	private volatile bool stopping;
	private string? captureError;

	private RecordMode mode;
	private IntPtr window;
	private int width;
	private int height;
	private int originX;
	private int originY;
	private string baseName = "";

	public bool IsRecording { get; private set; }

	public RecordMode Mode => mode;

	public TimeSpan Elapsed => IsRecording ? clock.Elapsed : TimeSpan.Zero;

	// Where recordings go: %AppData%\Alexander\recordings (beside the GUI's own folder).
	public static string Folder => Path.Combine(Directory.GetParent(GuiStore.Folder)?.FullName ?? GuiStore.Folder, "recordings");

	public static bool Supported => OperatingSystem.IsWindows();

	// Looks for ffmpeg: the PATH, then winget's folder. Null when there is none.
	public static string? FindFfmpeg() {
		var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

		foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) {
			try {
				var candidate = Path.Combine(directory.Trim().Trim('"'), name);

				if (File.Exists(candidate)) {
					return candidate;
				}
			}
			catch (ArgumentException) {
				// Not a folder name.
			}
		}

		try {
			var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");

			if (Directory.Exists(packages)) {
				return Directory.EnumerateDirectories(packages, "Gyan.FFmpeg*")
					.SelectMany(package => Directory.EnumerateFiles(package, name, SearchOption.AllDirectories))
					.OrderByDescending(File.GetLastWriteTimeUtc)
					.FirstOrDefault();
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Looked, and couldn't.
		}

		return null;
	}

	// UI thread. Null when it started; else why it didn't. radius: pixels each side of the mouse.
	public string? Start(RecordMode newMode, int radius, IntPtr mainWindow) {
		if (!Supported) {
			return "Recording works on Windows only (it takes the picture from the screen).";
		}

		if (IsRecording) {
			return "Already recording.";
		}

		if (CaptureGuard.Blocking) {
			return "Alexander is set to stay out of screenshots and recordings (Settings > Let Alexander be captured), so a recording would show a hole where it is. Turn that setting on, then record.";
		}

		if (FindFfmpeg() is not { } ffmpeg) {
			return "ffmpeg wasn't found. Recording needs it to make the video: install it (winget install Gyan.FFmpeg) or put ffmpeg.exe on the PATH, then try again.";
		}

		mode = newMode;
		window = mainWindow;
		stopping = false;
		captureError = null;
		encoderOutput.Clear();

		if (mode == RecordMode.Program) {
			if (window == IntPtr.Zero || IsIconic(window) || !TryFrameBounds(window, out var bounds)) {
				return "Alexander's window isn't showing (minimized?), so there is nothing to record.";
			}

			width = Even(bounds.Right - bounds.Left);
			height = Even(bounds.Bottom - bounds.Top);
			originX = bounds.Left;
			originY = bounds.Top;
		} else {
			width = height = Even(Math.Max(32, radius) * 2);
		}

		if (width < 64 || height < 64) {
			return "The area to record is too small.";
		}

		baseName = $"{DateTime.Now:yyyyMMdd-HHmmss}-{(mode == RecordMode.Program ? "program" : "mouse")}";

		try {
			Directory.CreateDirectory(Folder);
			log = new StreamWriter(new FileStream(Path.Combine(Folder, baseName + ".input.jsonl"), FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
			encoder = StartEncoder(ffmpeg);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) {
			log?.Dispose();
			log = null;
			encoder = null;
			return $"Couldn't start the recording: {exception.Message}";
		}

		WriteHeader();
		clock.Restart();
		IsRecording = true;

		capture = new Thread(CaptureLoop) { IsBackground = true, Name = "Screen recorder" };
		capture.Start();
		return null;
	}

	private Process StartEncoder(string ffmpeg) {
		var start = new ProcessStartInfo(ffmpeg) {
			WorkingDirectory = Folder,
			RedirectStandardInput = true,
			RedirectStandardError = true,
			RedirectStandardOutput = true,
			UseShellExecute = false,
			CreateNoWindow = true
		};

		// Raw frames in on stdin; out: H.264 in MPEG-TS segments (one file, byte ranges) and the playlist, which
		// is finished (ENDLIST) when stdin closes. Names are relative to Folder so the playlist stays movable.
		foreach (var argument in new[] {
			"-hide_banner", "-loglevel", "error", "-y",
			"-f", "rawvideo", "-pix_fmt", "bgr0", "-video_size", $"{width}x{height}", "-framerate", Fps.ToString(), "-i", "pipe:0",
			"-an", "-vf", "format=yuv420p",
			"-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-g", (Fps * 2).ToString(), "-keyint_min", (Fps * 2).ToString(), "-sc_threshold", "0",
			"-f", "hls", "-hls_time", "2", "-hls_playlist_type", "event", "-hls_flags", "single_file",
			"-hls_segment_filename", baseName + ".ts", baseName + ".m3u8" }) {

			start.ArgumentList.Add(argument);
		}

		var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg didn't start.");

		process.ErrorDataReceived += (_, e) => {
			if (e.Data is { Length: > 0 }) {
				lock (encoderOutput) {
					encoderOutput.AppendLine(e.Data);
				}
			}
		};

		process.OutputDataReceived += (_, _) => { };
		process.BeginErrorReadLine();
		process.BeginOutputReadLine();
		return process;
	}

	private void WriteHeader() {
		Write(new Dictionary<string, object?> {
			["e"] = "header",
			["format"] = 1,
			["app"] = "Alexander",
			["started"] = DateTimeOffset.Now.ToString("o"),
			["video"] = baseName + ".m3u8",
			["mode"] = mode == RecordMode.Program ? "program" : "mouse",
			["fps"] = Fps,
			["width"] = width,
			["height"] = height,
			["notes"] = LogNotes
		});
	}

	// Ends the recording: the last frames go to ffmpeg, which finishes the files. The names of what was made.
	public async Task<RecordingResult> StopAsync() {
		if (!IsRecording) {
			return new RecordingResult(false, "Not recording.", []);
		}

		stopping = true;
		var thread = capture;
		var process = encoder;

		await Task.Run(() => {
			thread?.Join(5000);

			try {
				// Closing its input is what tells ffmpeg to finish the playlist.
				process?.StandardInput.BaseStream.Flush();
				process?.StandardInput.Close();
			}
			catch (IOException) {
				// ffmpeg was gone already; what it said is below.
			}

			if (process is { HasExited: false } && !process.WaitForExit(20000)) {
				process.Kill(entireProcessTree: true);
				captureError ??= "ffmpeg didn't finish in time and was stopped.";
			}
		});

		var ended = clock.Elapsed;
		IsRecording = false;

		lock (gate) {
			log?.Dispose();
			log = null;
		}

		var failedWith = process is { HasExited: true, ExitCode: not 0 } ? $"ffmpeg stopped with code {process.ExitCode}" : null;
		process?.Dispose();
		encoder = null;
		capture = null;

		var files = new[] { baseName + ".m3u8", baseName + ".ts", baseName + ".input.jsonl" }
			.Select(file => Path.Combine(Folder, file))
			.Where(File.Exists)
			.ToList();

		string said;

		lock (encoderOutput) {
			said = encoderOutput.ToString().Trim();
		}

		var playlist = files.FirstOrDefault(file => file.EndsWith(".m3u8", StringComparison.Ordinal));
		var ok = playlist is not null && failedWith is null && captureError is null;

		var message = ok
			? $"Recorded {ended.TotalSeconds:0.#} s: {string.Join(", ", files.Select(Path.GetFileName))}"
			: $"The recording has a problem: {string.Join(" ", new[] { captureError, failedWith, said.Length > 0 ? said : null }.Where(part => part is not null))}";

		return new RecordingResult(ok, message, files);
	}

	// --- the picture ------------------------------------------------------------------------------

	private void CaptureLoop() {
		var screen = IntPtr.Zero;
		var memory = IntPtr.Zero;
		var bitmap = IntPtr.Zero;
		var previous = IntPtr.Zero;

		try {
			screen = GetDC(IntPtr.Zero);
			memory = CreateCompatibleDC(screen);

			var info = new BitmapInfoHeader {
				Size = Marshal.SizeOf<BitmapInfoHeader>(),
				Width = width,
				Height = -height,
				Planes = 1,
				BitCount = 32
			};

			bitmap = CreateDIBSection(screen, ref info, 0, out var bits, IntPtr.Zero, 0);

			if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) {
				throw new InvalidOperationException("The screen couldn't be read (no bitmap for the frames).");
			}

			previous = SelectObject(memory, bitmap);

			var frame = new byte[width * height * 4];
			var output = encoder!.StandardInput.BaseStream;
			long sent = 0;
			var lastX = int.MinValue;
			var lastY = int.MinValue;
			var lastFlush = clock.ElapsedMilliseconds;

			while (!stopping) {
				// The frame that should be showing now; one that is late is sent again for each it missed, so
				// the video keeps real time (after a long stall - sleep - it just carries on).
				var due = (long)(clock.Elapsed.TotalSeconds * Fps);

				if (sent > due) {
					Thread.Sleep(1);
					continue;
				}

				MoveBox();
				BitBlt(memory, 0, 0, width, height, screen, originX, originY, SrcCopy | CaptureBlt);
				DrawCursor(memory);
				Marshal.Copy(bits, frame, 0, frame.Length);

				if (GetCursorPos(out var mouse) && (mouse.X != lastX || mouse.Y != lastY)) {
					lastX = mouse.X;
					lastY = mouse.Y;
					Note("mouse", null);
				}

				var copies = (int)Math.Clamp(due - sent + 1, 1, Fps * 2);

				for (var copy = 0; copy < copies; copy++) {
					output.Write(frame, 0, frame.Length);
				}

				sent = Math.Max(sent + copies, due + 1);

				if (clock.ElapsedMilliseconds - lastFlush > 1000) {
					lastFlush = clock.ElapsedMilliseconds;

					lock (gate) {
						log?.Flush();
					}
				}
			}
		}
		catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException) {
			captureError = exception is IOException ? "ffmpeg stopped taking the picture (it quit: " + EncoderOutputText() + ")" : exception.Message;
		}
		finally {
			if (memory != IntPtr.Zero && previous != IntPtr.Zero) {
				SelectObject(memory, previous);
			}

			if (bitmap != IntPtr.Zero) {
				DeleteObject(bitmap);
			}

			if (memory != IntPtr.Zero) {
				DeleteDC(memory);
			}

			if (screen != IntPtr.Zero) {
				ReleaseDC(IntPtr.Zero, screen);
			}
		}
	}

	private string EncoderOutputText() {
		lock (encoderOutput) {
			return encoderOutput.ToString().Trim();
		}
	}

	// Where the box is for the next frame: the window's (it may have moved), or around the mouse.
	private void MoveBox() {
		if (mode == RecordMode.Program) {
			if (window != IntPtr.Zero && !IsIconic(window) && TryFrameBounds(window, out var bounds)) {
				originX = bounds.Left;
				originY = bounds.Top;
			}

			return;
		}

		if (!GetCursorPos(out var mouse)) {
			return;
		}

		var screenLeft = GetSystemMetrics(SmXVirtualScreen);
		var screenTop = GetSystemMetrics(SmYVirtualScreen);
		var screenWidth = GetSystemMetrics(SmCxVirtualScreen);
		var screenHeight = GetSystemMetrics(SmCyVirtualScreen);

		// Centred on the mouse, but never off the screen (the box keeps its size at the edges).
		originX = Math.Clamp(mouse.X - width / 2, screenLeft, Math.Max(screenLeft, screenLeft + screenWidth - width));
		originY = Math.Clamp(mouse.Y - height / 2, screenTop, Math.Max(screenTop, screenTop + screenHeight - height));
	}

	// The mouse pointer, drawn where it is - the screen copy leaves it out.
	private void DrawCursor(IntPtr dc) {
		var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };

		if (!GetCursorInfo(ref cursor) || (cursor.Flags & CursorShowing) == 0 || cursor.Handle == IntPtr.Zero) {
			return;
		}

		var x = cursor.X - originX;
		var y = cursor.Y - originY;

		if (GetIconInfo(cursor.Handle, out var icon)) {
			x -= icon.XHotspot;
			y -= icon.YHotspot;

			if (icon.Mask != IntPtr.Zero) {
				DeleteObject(icon.Mask);
			}

			if (icon.Color != IntPtr.Zero) {
				DeleteObject(icon.Color);
			}
		}

		DrawIconEx(dc, x, y, cursor.Handle, 0, 0, 0, IntPtr.Zero, DiNormal);
	}

	private static int Even(int value) => value & ~1;

	// --- the input log ----------------------------------------------------------------------------

	// Any thread, while recording. One line: its time, its kind, the mouse where it is, and fields (may be null).
	public void Note(string kind, IReadOnlyDictionary<string, object?>? fields) {
		if (!IsRecording) {
			return;
		}

		var line = new Dictionary<string, object?> {
			["t"] = (long)clock.Elapsed.TotalMilliseconds,
			["e"] = kind
		};

		if (GetCursorPos(out var mouse)) {
			line["x"] = mouse.X;
			line["y"] = mouse.Y;
			line["rx"] = mouse.X - originX;
			line["ry"] = mouse.Y - originY;
		}

		if (fields is not null) {
			foreach (var (key, value) in fields) {
				line[key] = value;
			}
		}

		Write(line);
	}

	private void Write(Dictionary<string, object?> line) {
		try {
			var text = JsonSerializer.Serialize(line, LogJson);

			lock (gate) {
				log?.WriteLine(text);
			}
		}
		catch (Exception exception) when (exception is IOException or ObjectDisposedException) {
			// The log is a companion: the video goes on.
		}
	}

	// --- native -----------------------------------------------------------------------------------

	private const int SrcCopy = 0x00CC0020;
	private const int CaptureBlt = 0x40000000;
	private const int CursorShowing = 0x1;
	private const int DiNormal = 0x3;
	private const int SmXVirtualScreen = 76;
	private const int SmYVirtualScreen = 77;
	private const int SmCxVirtualScreen = 78;
	private const int SmCyVirtualScreen = 79;
	private const int DwmwaExtendedFrameBounds = 9;

	[StructLayout(LayoutKind.Sequential)]
	private struct NativePoint {
		public int X;
		public int Y;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeRect {
		public int Left;
		public int Top;
		public int Right;
		public int Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct CursorInfo {
		public int Size;
		public int Flags;
		public IntPtr Handle;
		public int X;
		public int Y;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct IconInfo {
		public int IsIcon;
		public int XHotspot;
		public int YHotspot;
		public IntPtr Mask;
		public IntPtr Color;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct BitmapInfoHeader {
		public int Size;
		public int Width;
		public int Height;
		public ushort Planes;
		public ushort BitCount;
		public int Compression;
		public int SizeImage;
		public int XPelsPerMeter;
		public int YPelsPerMeter;
		public int ClrUsed;
		public int ClrImportant;
	}

	// The window as drawn (without the invisible resize border and shadow); the plain rectangle if that fails.
	private static bool TryFrameBounds(IntPtr handle, out NativeRect bounds) {
		if (DwmGetWindowAttribute(handle, DwmwaExtendedFrameBounds, out bounds, Marshal.SizeOf<NativeRect>()) == 0) {
			return bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
		}

		return GetWindowRect(handle, out bounds) && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
	}

	[DllImport("user32.dll")]
	private static extern bool GetCursorPos(out NativePoint point);

	[DllImport("user32.dll")]
	private static extern bool GetCursorInfo(ref CursorInfo info);

	[DllImport("user32.dll")]
	private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);

	[DllImport("user32.dll")]
	private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height, int step, IntPtr brush, int flags);

	[DllImport("user32.dll")]
	private static extern bool IsIconic(IntPtr window);

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);

	[DllImport("user32.dll")]
	private static extern int GetSystemMetrics(int index);

	[DllImport("user32.dll")]
	private static extern IntPtr GetDC(IntPtr window);

	[DllImport("user32.dll")]
	private static extern int ReleaseDC(IntPtr window, IntPtr dc);

	[DllImport("dwmapi.dll")]
	private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect value, int size);

	[DllImport("gdi32.dll")]
	private static extern IntPtr CreateCompatibleDC(IntPtr dc);

	[DllImport("gdi32.dll")]
	private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);

	[DllImport("gdi32.dll")]
	private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

	[DllImport("gdi32.dll")]
	private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, int operation);

	[DllImport("gdi32.dll")]
	private static extern bool DeleteObject(IntPtr obj);

	[DllImport("gdi32.dll")]
	private static extern bool DeleteDC(IntPtr dc);
}
