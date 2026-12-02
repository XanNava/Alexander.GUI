using System.Runtime.InteropServices;

namespace Alexander.Gui.Panels;

// The standard Windows "Open" dialog, for picking files to attach. It runs on
// a thread of its own (an STA one, as the dialog needs), so the window stays
// responsive while it's open. Elsewhere than Windows: none (null).
internal static class FilePicker {
	// The picked files' full paths (empty when cancelled; null where there's no dialog).
	public static Task<List<string>?> PickFilesAsync(string title, string? startFolder = null) {
		if (!OperatingSystem.IsWindows()) {
			return Task.FromResult<List<string>?>(null);
		}

		var done = new TaskCompletionSource<List<string>?>();

		var thread = new Thread(() => {
			try {
				done.SetResult(Show(title, startFolder));
			}
			catch (Exception exception) {
				done.SetException(exception);
			}
		}) { IsBackground = true, Name = "File picker" };

		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		return done.Task;
	}

	private const int MaxBuffer = 64 * 1024;
	private const int AllowMultiSelect = 0x00000200;
	private const int Explorer = 0x00080000;
	private const int FileMustExist = 0x00001000;
	private const int PathMustExist = 0x00000800;
	private const int NoChangeDir = 0x00000008;

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct OpenFileName {
		public int StructSize;
		public IntPtr Owner;
		public IntPtr Instance;
		public string? Filter;
		public IntPtr CustomFilter;
		public int MaxCustomFilter;
		public int FilterIndex;
		public IntPtr File;
		public int MaxFile;
		public IntPtr FileTitle;
		public int MaxFileTitle;
		public string? InitialDir;
		public string? Title;
		public int Flags;
		public short FileOffset;
		public short FileExtension;
		public string? DefaultExtension;
		public IntPtr CustomData;
		public IntPtr Hook;
		public string? TemplateName;
		public IntPtr Reserved;
		public int ReservedNumber;
		public int FlagsEx;
	}

	[DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool GetOpenFileNameW(ref OpenFileName dialog);

	private static List<string> Show(string title, string? startFolder) {
		var buffer = Marshal.AllocHGlobal(MaxBuffer * sizeof(char));

		try {
			Marshal.WriteInt16(buffer, 0);

			var dialog = new OpenFileName {
				StructSize = Marshal.SizeOf<OpenFileName>(),
				Filter = "All files\0*.*\0\0",
				FilterIndex = 1,
				File = buffer,
				MaxFile = MaxBuffer,
				InitialDir = startFolder is not null && Directory.Exists(startFolder) ? startFolder : null,
				Title = title,
				Flags = AllowMultiSelect | Explorer | FileMustExist | PathMustExist | NoChangeDir
			};

			if (!GetOpenFileNameW(ref dialog)) {
				return [];
			}

			// One file: its full path. Several: the folder, then each name, NUL-separated.
			var parts = new List<string>();
			var at = buffer;

			while (true) {
				var part = Marshal.PtrToStringUni(at);

				if (string.IsNullOrEmpty(part)) {
					break;
				}

				parts.Add(part);
				at += (part.Length + 1) * sizeof(char);
			}

			return parts.Count switch {
				0 => [],
				1 => [parts[0]],
				_ => parts.Skip(1).Select(name => Path.Combine(parts[0], name)).ToList()
			};
		}
		finally {
			Marshal.FreeHGlobal(buffer);
		}
	}
}
