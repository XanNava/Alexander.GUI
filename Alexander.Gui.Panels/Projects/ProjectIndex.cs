using System.Text.Json;

using Alexander.Gui.Panels.Phone;

namespace Alexander.Gui.Panels.Projects;

// Which project files there are, for the code that shares them (PhoneFriends) - no UI, no Shell. A project file counts when
//   * the Projects panel was told about it (its saved state "projects": the files it opened or made - this is how a project that sits in a
//     folder nobody else knows is found), or
//   * it is in a folder the phone layer knows (the Folders filters and the folders a Workers list has an order for), up to 3 levels down - the
//     same places and limits as the workers, so "a project next to its workers" needs nothing set up.
// Read again only when the file changed; the list is kept for a few seconds. A file that isn't a project (damaged, another format) is left out.
internal sealed class ProjectIndex(PhoneContext context) {
	private const int MaxDepth = 3;
	private const int MaxFolders = 300;
	private const int MaxProjects = 60;

	private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);
	private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "bin", "obj", ".vs", ".idea", ".alexander" };

	private readonly object gate = new();
	private readonly Dictionary<string, (DateTime Written, long Length, ProjectData? Data)> parsed = new(StringComparer.OrdinalIgnoreCase);
	private IReadOnlyList<ProjectData> list = [];
	private DateTime listedAt = DateTime.MinValue;

	public async Task<IReadOnlyList<ProjectData>> ListAsync(CancellationToken token) {
		lock (gate) {
			if (DateTime.UtcNow - listedAt < Fresh) {
				return list;
			}
		}

		var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var registered in Registered(await context.ReadStateAsync(ProjectsState.Key, token).ConfigureAwait(false))) {
			files.Add(registered);
		}

		foreach (var project in await context.Projects.ListAsync(token).ConfigureAwait(false)) {
			foreach (var found in Scan(project.Folder)) {
				files.Add(found);
			}
		}

		var projects = files
			.Take(MaxProjects * 2)
			.Select(Load)
			.OfType<ProjectData>()
			.OrderBy(project => project.Title, StringComparer.OrdinalIgnoreCase)
			.ThenBy(project => project.File, StringComparer.OrdinalIgnoreCase)
			.Take(MaxProjects)
			.ToList();

		lock (gate) {
			list = projects;
			listedAt = DateTime.UtcNow;
			return list;
		}
	}

	// The project files the panel's saved state names (that still exist).
	internal static IEnumerable<string> Registered(string? json) {
		if (string.IsNullOrWhiteSpace(json)) {
			yield break;
		}

		JsonDocument? document = null;

		try {
			document = JsonDocument.Parse(json);
		}
		catch (JsonException) {
			// Not state we can read: nothing registered.
		}

		if (document is null) {
			yield break;
		}

		using (document) {
			if (PhoneJson.Prop(document.RootElement, "files") is not { ValueKind: JsonValueKind.Array } array) {
				yield break;
			}

			foreach (var item in array.EnumerateArray()) {
				if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text && ProjectFile.IsProjectPath(text)) {
					string? full = null;

					try {
						full = System.IO.Path.GetFullPath(text);
					}
					catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
						// Not a path.
					}

					if (full is not null && File.Exists(full)) {
						yield return full;
					}
				}
			}
		}
	}

	private static List<string> Scan(string root) {
		var found = new List<string>();
		var budget = MaxFolders;
		Walk(root, 0);
		return found;

		void Walk(string directory, int depth) {
			if (budget-- <= 0) {
				return;
			}

			try {
				// Windows' "*.apj" also matches longer extensions that start with it: the name has to end with it.
				found.AddRange(Directory.EnumerateFiles(directory, "*" + ProjectFile.Extension).Where(path => ProjectFile.IsProjectPath(path)));

				if (depth >= MaxDepth) {
					return;
				}

				foreach (var sub in Directory.EnumerateDirectories(directory).Order(StringComparer.OrdinalIgnoreCase)) {
					// Not into build output, repositories or links (a junction could lead anywhere).
					if (Skipped.Contains(System.IO.Path.GetFileName(sub)) || (File.GetAttributes(sub) & System.IO.FileAttributes.ReparsePoint) != 0) {
						continue;
					}

					Walk(sub, depth + 1);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// A folder that can't be read has no projects here.
			}
		}
	}

	private ProjectData? Load(string path) {
		try {
			var info = new FileInfo(path);

			lock (gate) {
				if (parsed.TryGetValue(path, out var kept) && kept.Written == info.LastWriteTimeUtc && kept.Length == info.Length) {
					return kept.Data;
				}
			}

			var data = ProjectFile.Read(path);

			lock (gate) {
				parsed[path] = (info.LastWriteTimeUtc, info.Length, data);

				if (parsed.Count > MaxProjects * 4) {
					parsed.Clear();
				}
			}

			return data;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return null;
		}
	}
}
