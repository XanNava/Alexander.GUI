namespace Alexander.Panel.Git;

/// <include file="Docs/Git.xml" path="docs/member[@name='GitRepo']/*" />
public sealed record GitRepo(string Name, string Root, string? Branch, string? Remote, string? Commit = null) {
	public static GitRepo? Find(string folder) {
		for (var directory = new DirectoryInfo(folder); directory is not null; directory = directory.Parent) {
			var dotGit = Path.Combine(directory.FullName, ".git");
			var gitDir = Directory.Exists(dotGit) ? dotGit : File.Exists(dotGit) ? Pointed(dotGit, directory.FullName) : null;

			if (gitDir is null) {
				continue;
			}

			var common = File.Exists(Path.Combine(gitDir, "commondir"))
				? Path.GetFullPath(Path.Combine(gitDir, Read(Path.Combine(gitDir, "commondir"))?.Trim() ?? "."))
				: gitDir;

			var remote = ReadRemote(Path.Combine(common, "config"));
			var name = remote is not null && RepoName(remote) is { Length: > 0 } fromRemote ? fromRemote : directory.Name;
			return new GitRepo(name, directory.FullName, ReadBranch(Path.Combine(gitDir, "HEAD")), remote, ReadCommit(gitDir, common));
		}

		return null;
	}

	private static string? Pointed(string dotGitFile, string folder) {
		var line = Read(dotGitFile)?.Trim();

		if (line is null || !line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase)) {
			return null;
		}

		var path = line["gitdir:".Length..].Trim();
		var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(folder, path));
		return Directory.Exists(full) ? full : null;
	}

	private static string? ReadRemote(string configPath) {
		if (Read(configPath) is not { } config) {
			return null;
		}

		string? section = null;
		string? first = null;

		foreach (var raw in config.Split('\n')) {
			var line = raw.Trim();

			if (line.StartsWith('[')) {
				section = line;
				continue;
			}

			if (section is not null && section.StartsWith("[remote", StringComparison.OrdinalIgnoreCase)
				&& line.StartsWith("url", StringComparison.OrdinalIgnoreCase) && line.IndexOf('=') is var equals and > 0) {
				var url = line[(equals + 1)..].Trim();

				if (section.Contains("\"origin\"", StringComparison.OrdinalIgnoreCase)) {
					return url;
				}

				first ??= url;
			}
		}

		return first;
	}

	private static string RepoName(string url) {
		var last = url.TrimEnd('/', '\\').Split('/', '\\', ':').LastOrDefault() ?? "";
		return last.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? last[..^4] : last;
	}

	private static string? ReadBranch(string headPath) {
		var head = Read(headPath)?.Trim();

		return head switch {
			null or "" => null,
			_ when head.StartsWith("ref:", StringComparison.Ordinal) => head["ref:".Length..].Trim().Replace("refs/heads/", ""),
			_ => $"(detached at {head[..Math.Min(8, head.Length)]})"
		};
	}

	private static string? ReadCommit(string gitDir, string commonDir) {
		var head = Read(Path.Combine(gitDir, "HEAD"))?.Trim();

		if (string.IsNullOrEmpty(head)) {
			return null;
		}

		if (!head.StartsWith("ref:", StringComparison.Ordinal)) {
			return head[..Math.Min(8, head.Length)];
		}

		var reference = head["ref:".Length..].Trim();
		var id = (Read(Path.Combine(gitDir, reference)) ?? Read(Path.Combine(commonDir, reference)))?.Trim();

		if (string.IsNullOrEmpty(id) && Read(Path.Combine(commonDir, "packed-refs")) is { } packed) {
			id = packed.Split('\n')
				.Select(line => line.Trim().Split(' '))
				.FirstOrDefault(parts => parts.Length == 2 && parts[1] == reference)?[0];
		}

		return string.IsNullOrEmpty(id) ? null : id[..Math.Min(8, id.Length)];
	}

	private static string? Read(string path) {
		try {
			return File.Exists(path) ? File.ReadAllText(path) : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return null;
		}
	}
}
