using System.Text;

namespace Alexander.Gui.Panels;

// Text onto the clipboard - or, when it's too long to paste anywhere useful (a chat box, an editor), into
// a .txt file in Alexander's clipboard folder (%AppData%\Alexander\clipboard), with the file's path on
// the clipboard instead.
internal static class ClipboardFile {
	// Over this many characters the text goes into a file, unless the setting says otherwise.
	public const int DefaultLimit = 50_000;

	private static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

	public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "clipboard");

	// The setting's value ("50000", "off") as a limit; 0 means no limit.
	public static int LimitOf(string? setting) {
		if (setting == "off") {
			return 0;
		}

		return int.TryParse(setting, out var limit) && limit > 0 ? limit : DefaultLimit;
	}

	// The text onto the clipboard, or - longer than limit - into a file, and its path onto the clipboard.
	// Returns the file; null when the text itself was copied (short, or the file couldn't be written).
	public static string? Copy(IPanelHost host, string text, string name, int limit) {
		if (limit > 0 && text.Length > limit) {
			try {
				var file = Save(text, name);
				host.CopyText(file);
				return file;
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				host.Report($"Couldn't save {text.Length:N0} characters to {Folder}: {exception.Message} - copied them as text.", isError: true);
			}
		}

		host.CopyText(text);
		return null;
	}

	// The text as <clipboard folder>\<time>-<name>.txt; files older than a week there are cleared first.
	public static string Save(string text, string name) {
		Directory.CreateDirectory(Folder);
		Prune();

		var stem = $"{DateTime.Now:yyyyMMdd-HHmmss}-{SafeName(name)}";
		var path = Path.Combine(Folder, stem + ".txt");

		for (var number = 2; File.Exists(path); number++) {
			path = Path.Combine(Folder, $"{stem} ({number}).txt");
		}

		File.WriteAllText(path, text, new UTF8Encoding(false));
		return path;
	}

	private static string SafeName(string name) {
		var clean = new string([.. name.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)]).Trim();

		if (clean.Length > 40) {
			clean = clean[..40].TrimEnd();
		}

		return clean.Length == 0 ? "copy" : clean;
	}

	private static void Prune() {
		try {
			foreach (var old in new DirectoryInfo(Folder).EnumerateFiles("*.txt").Where(file => DateTime.UtcNow - file.LastWriteTimeUtc > KeepFor)) {
				old.Delete();
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}
}
