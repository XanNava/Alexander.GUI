using System.Runtime.InteropServices;

namespace Alexander.Gui.Panels;

// A picture on the Windows clipboard, as the bytes of an image file: the
// "PNG" format when the source offers one (browsers, the Snipping Tool), else
// the plain bitmap (CF_DIB) wrapped as a .bmp. Uno has no bitmap decoder, so
// this reads the clipboard directly. UI thread. Null when there's no picture
// (or not on Windows).
internal static class ClipboardImage {
	private const uint CfDib = 8;

	public static (byte[] Bytes, string Extension)? Read() {
		if (!OperatingSystem.IsWindows() || !OpenClipboard(IntPtr.Zero)) {
			return null;
		}

		try {
			var png = RegisterClipboardFormat("PNG");

			if (png != 0 && IsClipboardFormatAvailable(png) && CopyOut(png) is { } pngBytes) {
				return (pngBytes, ".png");
			}

			if (IsClipboardFormatAvailable(CfDib) && CopyOut(CfDib) is { Length: > 40 } dib) {
				return (WrapAsBmp(dib), ".bmp");
			}

			return null;
		}
		finally {
			CloseClipboard();
		}
	}

	private static byte[]? CopyOut(uint format) {
		var handle = GetClipboardData(format);

		if (handle == IntPtr.Zero) {
			return null;
		}

		var size = (int)GlobalSize(handle);
		var locked = GlobalLock(handle);

		if (locked == IntPtr.Zero || size <= 0) {
			return null;
		}

		try {
			var bytes = new byte[size];
			Marshal.Copy(locked, bytes, 0, size);
			return bytes;
		}
		finally {
			GlobalUnlock(handle);
		}
	}

	// A .bmp is the DIB with a 14-byte file header in front.
	private static byte[] WrapAsBmp(byte[] dib) {
		var headerSize = BitConverter.ToInt32(dib, 0);
		var bitCount = BitConverter.ToUInt16(dib, 14);
		var compression = BitConverter.ToUInt32(dib, 16);
		var colorsUsed = BitConverter.ToInt32(dib, 32);

		var palette = colorsUsed > 0 ? colorsUsed * 4 : bitCount <= 8 ? (1 << bitCount) * 4 : 0;
		var masks = compression == 3 && headerSize == 40 ? 12 : 0;
		var pixelsAt = 14 + headerSize + palette + masks;

		var file = new byte[14 + dib.Length];
		file[0] = (byte)'B';
		file[1] = (byte)'M';
		BitConverter.GetBytes(file.Length).CopyTo(file, 2);
		BitConverter.GetBytes(pixelsAt).CopyTo(file, 10);
		dib.CopyTo(file, 14);
		return file;
	}

	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool OpenClipboard(IntPtr owner);

	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CloseClipboard();

	[DllImport("user32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool IsClipboardFormatAvailable(uint format);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern uint RegisterClipboardFormat(string name);

	[DllImport("user32.dll")]
	private static extern IntPtr GetClipboardData(uint format);

	[DllImport("kernel32.dll")]
	private static extern IntPtr GlobalLock(IntPtr handle);

	[DllImport("kernel32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GlobalUnlock(IntPtr handle);

	[DllImport("kernel32.dll")]
	private static extern UIntPtr GlobalSize(IntPtr handle);
}
