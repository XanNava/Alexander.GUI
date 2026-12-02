using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;

using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Alexander.Gui;

// The icons Explorer shows: a file's comes from the app that opens it (or
// the file itself, for programs and shortcuts), a folder's from the shell
// (Documents, Desktop, drives...). Windows only - elsewhere nothing is
// returned and rows go without.
//
// The shell is asked on one STA thread of its own (icon handlers expect
// COM there, and can be slow), never on the UI thread. Most files share
// their type's icon, so it's asked once per extension; programs,
// shortcuts, icon files and folders are asked per path. Results are
// cached for the session.
internal static class FileIcons {
	// Types whose icon is the file's own, not its type's.
	private static readonly HashSet<string> OwnIcon = new(StringComparer.OrdinalIgnoreCase) {
		".exe", ".lnk", ".url", ".ico", ".cur", ".ani", ".scr", ".cpl", ".msc", ".appref-ms", ".website"
	};

	private sealed record Waiter(Action<ImageSource> Ready, CancellationToken Token);

	private sealed record Pixels(int Width, int Height, byte[] Bgra);

	private static readonly object Gate = new();
	private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Dictionary<string, List<Waiter>> Waiting = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Lazy<System.Collections.Concurrent.BlockingCollection<(string Key, string Path, int Size)>> Queue = new(StartWorker);

	public static bool Supported => OperatingSystem.IsWindows();

	// UI thread. Calls ready (on the UI thread) with path's icon at size
	// pixels - at once when cached - unless token is cancelled first.
	public static void Request(string path, bool isFolder, int size, CancellationToken token, Action<ImageSource> ready) {
		if (!Supported || token.IsCancellationRequested) {
			return;
		}

		var key = KeyFor(path, isFolder, size);

		lock (Gate) {
			if (Cache.TryGetValue(key, out var cached)) {
				if (cached is not null) {
					ready(cached);
				}

				return;
			}

			if (Waiting.TryGetValue(key, out var waiters)) {
				waiters.Add(new Waiter(ready, token));
				return;
			}

			Waiting[key] = [new Waiter(ready, token)];
		}

		Queue.Value.Add((key, path, size));
	}

	private static string KeyFor(string path, bool isFolder, int size) {
		var extension = Path.GetExtension(path);

		return isFolder || extension.Length == 0 || OwnIcon.Contains(extension)
			? $"{size}|{path}"
			: $"{size}|*{extension}";
	}

	private static System.Collections.Concurrent.BlockingCollection<(string, string, int)> StartWorker() {
		var queue = new System.Collections.Concurrent.BlockingCollection<(string, string, int)>();

		var thread = new Thread(() => {
			foreach (var (key, path, size) in queue.GetConsumingEnumerable()) {
				// Everyone waiting gave up (another folder was picked).
				lock (Gate) {
					if (!Waiting.TryGetValue(key, out var waiters) || waiters.All(waiter => waiter.Token.IsCancellationRequested)) {
						Waiting.Remove(key);
						continue;
					}
				}

				Pixels? pixels = null;

				try {
					pixels = Extract(path, size);
				}
				catch (Exception exception) when (exception is COMException or ExternalException or InvalidCastException or ArgumentException) {
					// No icon for this one; the row goes without.
				}

				UiThread.Post(() => Deliver(key, pixels));
			}
		}) {
			IsBackground = true,
			Name = "File icons"
		};

		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		return queue;
	}

	// UI thread: images must be made there.
	private static void Deliver(string key, Pixels? pixels) {
		var image = pixels is null ? null : ToImage(pixels);
		List<Waiter>? waiters;

		lock (Gate) {
			Cache[key] = image;
			Waiting.Remove(key, out waiters);
		}

		if (image is null || waiters is null) {
			return;
		}

		foreach (var waiter in waiters.Where(waiter => !waiter.Token.IsCancellationRequested)) {
			waiter.Ready(image);
		}
	}

	private static ImageSource ToImage(Pixels pixels) {
		var bitmap = new WriteableBitmap(pixels.Width, pixels.Height);

		using (var stream = bitmap.PixelBuffer.AsStream()) {
			stream.Write(pixels.Bgra, 0, pixels.Bgra.Length);
		}

		bitmap.Invalidate();
		return bitmap;
	}

	// --- shell -----------------------------------------------------------

	private const int IconOnly = 0x4;
	private const int BiRgb = 0;
	private const uint DibRgbColors = 0;

	[ComImport]
	[Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IShellItemImageFactory {
		[PreserveSig]
		int GetImage(NativeSize size, int flags, out IntPtr bitmap);
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeSize {
		public int Width;
		public int Height;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct BitmapHeader {
		public int Type;
		public int Width;
		public int Height;
		public int WidthBytes;
		public ushort Planes;
		public ushort BitsPixel;
		public IntPtr Bits;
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

	// The icon as premultiplied BGRA, top row first - what WriteableBitmap takes.
	private static Pixels? Extract(string path, int size) {
		var factoryId = typeof(IShellItemImageFactory).GUID;

		if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref factoryId, out var factory) != 0 || factory is null) {
			return null;
		}

		var handle = IntPtr.Zero;

		try {
			if (factory.GetImage(new NativeSize { Width = size, Height = size }, IconOnly, out handle) != 0 || handle == IntPtr.Zero) {
				return null;
			}

			if (GetObjectW(handle, Marshal.SizeOf<BitmapHeader>(), out var header) == 0 || header.Width <= 0 || header.Height == 0) {
				return null;
			}

			var width = header.Width;
			var height = Math.Abs(header.Height);

			var info = new BitmapInfoHeader {
				Size = Marshal.SizeOf<BitmapInfoHeader>(),
				Width = width,
				Height = -height,
				Planes = 1,
				BitCount = 32,
				Compression = BiRgb
			};

			var bgra = new byte[width * height * 4];
			var screen = GetDC(IntPtr.Zero);

			try {
				if (GetDIBits(screen, handle, 0, (uint)height, bgra, ref info, DibRgbColors) == 0) {
					return null;
				}
			}
			finally {
				ReleaseDC(IntPtr.Zero, screen);
			}

			FixAlpha(bgra);
			return new Pixels(width, height, bgra);
		}
		finally {
			if (handle != IntPtr.Zero) {
				DeleteObject(handle);
			}

			Marshal.ReleaseComObject(factory);
		}
	}

	// Old icons carry no alpha at all (all zero): show them opaque. Some
	// handlers hand back straight alpha (a channel above its alpha):
	// premultiply those.
	private static void FixAlpha(byte[] bgra) {
		var anyAlpha = false;
		var straight = false;

		for (var index = 0; index < bgra.Length; index += 4) {
			var alpha = bgra[index + 3];
			anyAlpha |= alpha != 0;
			straight |= bgra[index] > alpha || bgra[index + 1] > alpha || bgra[index + 2] > alpha;
		}

		if (!anyAlpha) {
			for (var index = 3; index < bgra.Length; index += 4) {
				bgra[index] = 255;
			}

			return;
		}

		if (straight) {
			for (var index = 0; index < bgra.Length; index += 4) {
				var alpha = bgra[index + 3];
				bgra[index] = (byte)(bgra[index] * alpha / 255);
				bgra[index + 1] = (byte)(bgra[index + 1] * alpha / 255);
				bgra[index + 2] = (byte)(bgra[index + 2] * alpha / 255);
			}
		}
	}

	[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
	private static extern int SHCreateItemFromParsingName(
		string path,
		IntPtr bindContext,
		ref Guid id,
		[MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? factory);

	[DllImport("gdi32.dll")]
	private static extern int GetObjectW(IntPtr handle, int size, out BitmapHeader header);

	[DllImport("gdi32.dll")]
	private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BitmapInfoHeader info, uint usage);

	[DllImport("gdi32.dll")]
	private static extern bool DeleteObject(IntPtr handle);

	[DllImport("user32.dll")]
	private static extern IntPtr GetDC(IntPtr window);

	[DllImport("user32.dll")]
	private static extern int ReleaseDC(IntPtr window, IntPtr dc);
}
