using System.Diagnostics;
using System.Text;

namespace Alexander.Gui;

// The notepad button at the right of every panel's tab bar: a plain text file of to do's and requests for that
// kind of panel, opened in the Text editor (as a note: the Format view, the caret on its last line).
//
// One file per kind of panel - the Workers panel's is %AppData%\Alexander\notes\workers.txt, every command window
// shares command.txt, a service view's is view-<its id>.txt - made the first time its button is pressed. They live
// under %AppData%, not in a repository: both repositories are public and a snapshot of them is pushed, and these
// are the user's own words. The Text editor (Panels\Editor\LiveFormat.IsNote) knows the folder.
internal static class PanelNotes {
	public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "notes");

	// What the file is called: the panel's own id (a Text editor window of some file is still "editor").
	public static string KeyOf(IPanel panel) {
		var key = panel switch {
			HotPanel hot => hot.Id,
			CommandPanel => CommandPanel.ViewId,
			ServiceViewPanel view => "view-" + view.ViewId,
			SettingsPanel => "settings",
			_ => panel.Title
		};

		var clean = string.Concat(key.Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.' ? char.ToLowerInvariant(character) : '-')).Trim('-', '.');
		return clean.Length == 0 ? "panel" : clean;
	}

	// For the tip and the file's first line.
	public static string NameOf(IPanel panel) {
		return panel is HotPanel { DocumentPath.Length: > 0 } hot ? hot.Id : panel.Title;
	}

	public static string PathOf(IPanel panel) {
		return Path.Combine(Folder, KeyOf(panel) + ".txt");
	}

	// The note's file, made with a first line and an empty item to type in when it isn't there yet.
	public static string Ensure(IPanel panel) {
		var path = PathOf(panel);

		if (!File.Exists(path)) {
			Directory.CreateDirectory(Folder);

			File.WriteAllText(
				path,
				$"# {NameOf(panel)} - to do and requests\r\n\r\nWhat this panel needs, one line each. Enter starts the next one; Ctrl+Enter ticks one off.\r\n\r\n- [ ] ",
				new UTF8Encoding(false));
		}

		return path;
	}

	public static void Open(DockManager manager, IPanel panel) {
		try {
			var path = Ensure(panel);

			// No service for it (the panels are still building): the system's text editor.
			if (!manager.OpenDocument(path)) {
				Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) {
			Debug.WriteLine($"Notepad button: {exception.Message}");
		}
	}
}
