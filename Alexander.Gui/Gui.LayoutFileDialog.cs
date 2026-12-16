using System.Runtime.InteropServices;

namespace Alexander.Gui;

// The standard Windows "Save as" and "Open" dialogs, for File > Export layout and Import layout. Each runs on a thread of
// its own (an STA one, as the dialog needs), so the window stays responsive while it is open. Elsewhere than Windows:
// null, and the caller asks for the path in a small dialog of its own (Gui.LayoutTransfer.cs).
internal static class LayoutFileDialog {
	// The chosen full path, or null when cancelled or where there is no dialog (see Available).
	public static Task<string?> SaveAsync(string title, string fileName, string? startFolder) {
		return RunAsync(() => Show(save: true, title, fileName, startFolder));
	}

	public static Task<string?> OpenAsync(string title, string? startFolder) {
		return RunAsync(() => Show(save: false, title, "", startFolder));
	}

	public static bool Available => OperatingSystem.IsWindows();

	private static Task<string?> RunAsync(Func<string?> show) {
		if (!OperatingSystem.IsWindows()) {
			return Task.FromResult<string?>(null);
		}

		var done = new TaskCompletionSource<string?>();

		var thread = new Thread(() => {
			try {
				done.SetResult(show());
			}
			catch (Exception exception) {
				done.SetException(exception);
			}
		}) { IsBackground = true, Name = "Layout file dialog" };

		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		return done.Task;
	}

	private const int MaxBuffer = 32 * 1024;
	private const int OverwritePrompt = 0x00000002;
	private const int NoChangeDir = 0x00000008;
	private const int PathMustExist = 0x00000800;
	private const int FileMustExist = 0x00001000;
	private const int Explorer = 0x00080000;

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

	[DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool GetSaveFileNameW(ref OpenFileName dialog);

	private static string? Show(bool save, string title, string fileName, string? startFolder) {
		var buffer = Marshal.AllocHGlobal(MaxBuffer * sizeof(char));

		try {
			// The buffer starts with the suggested name (Save) or empty (Open), NUL-ended.
			var initial = fileName.Length < MaxBuffer - 1 ? fileName : "";
			Marshal.Copy((initial + "\0").ToCharArray(), 0, buffer, initial.Length + 1);

			var dialog = new OpenFileName {
				StructSize = Marshal.SizeOf<OpenFileName>(),
				Filter = "Layout files (*.json)\0*.json\0All files\0*.*\0\0",
				FilterIndex = 1,
				File = buffer,
				MaxFile = MaxBuffer,
				InitialDir = startFolder is not null && Directory.Exists(startFolder) ? startFolder : null,
				Title = title,
				DefaultExtension = "json",
				Flags = Explorer | PathMustExist | NoChangeDir | (save ? OverwritePrompt : FileMustExist)
			};

			var chosen = save ? GetSaveFileNameW(ref dialog) : GetOpenFileNameW(ref dialog);
			return chosen ? Marshal.PtrToStringUni(buffer) : null;
		}
		finally {
			Marshal.FreeHGlobal(buffer);
		}
	}
}
