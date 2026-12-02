namespace Alexander.Gui.Panels.Workers;

// The project of a worker's AI steps. A Folder part names a directory: the AI steps may look at anything
// in it (it is one of their file tools' folders), but nothing there is changed. What they make goes under
// <project>\Alexander - an AI folder (the hidden mark), so their "internal" permissions reach it - and the
// whole new version of every file they change goes in <project>\Alexander\project, at the same relative path:
//   C:\Work\Game\Assets\Player.cs  ->  C:\Work\Game\Alexander\project\Assets\Player.cs
// For a step with a project the permissions are held to the AI folders whatever the worker's or the step's
// Permissions menu says (Clamp), so the originals stay as they were. The Claude app's window has its own
// file access: there the rules are only asked for in the prompt (Guidance), not enforced.
internal static class AiProject {
	public const string OutputName = "Alexander";
	public const string CopiesName = "project";

	// The same hidden file Core's AiFileTools.MarkerName is: a folder holding it is an AI folder.
	private const string Mark = ".alexander-ai";

	public static string OutputOf(string project) => Path.Combine(project, OutputName);

	public static string CopiesOf(string project) => Path.Combine(OutputOf(project), CopiesName);

	// The folder a Folder part names ({name} variables already put in; a relative one is taken from the
	// worker's folder): its full path, or why it can't be the project.
	public static (string? Folder, string? Problem) Resolve(string text, string workerFolder) {
		var named = text.Trim().Trim('"').Trim();

		if (named.Length == 0) {
			return (null, "the Folder part is empty");
		}

		string full;

		try {
			full = Path.GetFullPath(Path.IsPathRooted(named) ? named : Path.Combine(workerFolder, named));
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			return (null, $"\"{named}\" isn't a folder path");
		}

		var root = Path.GetPathRoot(full) ?? "";

		if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) {
			return (null, "a whole drive can't be the project - name a folder on it");
		}

		full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

		if (!Directory.Exists(full)) {
			return (null, $"the folder {full} doesn't exist");
		}

		// Inside an AI folder everything counts as internal: the AI could change all of it.
		if (InsideAiFolder(full) is { } inside) {
			return (null, $"{full} is inside an AI folder ({inside}), where the AI may change anything - name the project's own folder instead");
		}

		return (full, null);
	}

	// The nearest folder at or above path that holds the AI-folder mark, or null.
	private static string? InsideAiFolder(string path) {
		for (var directory = path; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory)) {
			if (File.Exists(Path.Combine(directory, Mark))) {
				return directory;
			}
		}

		return null;
	}

	// Makes <project>\Alexander, marked as an AI folder, when it isn't there yet. Null = ready, else why not.
	// A folder of that name that is the user's own (not marked, not empty) is left alone: the AI would
	// otherwise be allowed to change what's in it.
	public static string? Prepare(string project) {
		var output = OutputOf(project);

		try {
			if (File.Exists(Path.Combine(output, Mark))) {
				return null;
			}

			if (File.Exists(output)) {
				return $"{output} is a file - the AI's work for this project needs that name for a folder";
			}

			if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any()) {
				return $"{output} already exists and isn't an AI folder - rename or move it, so what the AI makes has a place of its own";
			}

			Directory.CreateDirectory(output);
			var marker = Path.Combine(output, Mark);
			File.WriteAllText(marker, $"An AI folder: made by Alexander for a worker's project (a Folder part) on {DateTime.Now:yyyy-MM-dd HH:mm}. Everything in it counts as internal for AI step permissions.\n");
			File.SetAttributes(marker, File.GetAttributes(marker) | System.IO.FileAttributes.Hidden);
			return null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return $"couldn't make {output}: {exception.Message}";
		}
	}

	// The permissions with nothing allowed outside AI folders (what's inside is as they say).
	public static AiPermissions Clamp(AiPermissions may) {
		var held = may.Copy();

		foreach (var (_, _, scope) in held.Settings) {
			scope.External = false;
		}

		return held;
	}

	// What the AI is told about the project, ahead of the listing of its folder.
	public static string Guidance(string project) {
		var output = OutputOf(project);
		var copies = CopiesOf(project);

		return $"\n\nThe project: {project}\n" +
			"This folder is what the step is about. You may read and search anything in it with your file tools, but the user's original files stay exactly as they are - " +
			"nothing outside AI folders may be changed in this step. So:\n" +
			$"- Anything new - notes, reports, new files, scripts, generated output - goes in {output} (the project's AI folder).\n" +
			$"- To change a project file, make the whole new version of it at the same relative path under {copies}: " +
			$"for {Path.Combine(project, "src", "Player.cs")} that is {Path.Combine(copies, "src", "Player.cs")}. " +
			"Use copy_path to copy the original there and edit_file on the copy, or write_file with the complete new content - always the whole file, never a fragment. " +
			$"The user finds the new full versions in {copies}.\n" +
			$"- Whatever is already in {output} was made by earlier steps: build on it, and read the newer version of a file from {copies} when there is one, not the original.\n";
	}
}
