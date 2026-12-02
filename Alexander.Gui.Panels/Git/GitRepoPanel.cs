using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Git;

// Git repo - logic. Which git repository the folder picked in Folders is
// in (else the active command window's folder): its name, from the
// "origin" remote's address, else the repository folder's name. Read from
// the .git folder itself - no git program needed.
[Panel("git", "Git repo", Xaml = "Git/GitRepoPanel.xaml", Icon = 0xE943, Group = PanelGroup.Application)]
public sealed class GitRepoPanel : PanelLogic {
	protected override void OnAttached() {
		Host.Changed += Show;
		Host.Shared.Posted += key => {
			if (key == SharedKeys.ExplorerFolder) {
				Show();
			}
		};

		Show();
	}

	// Repo: name (branch and commit at the right), then Folder, then the rest.
	private void Show() {
		var folder = Host.Shared.Read<string>(SharedKeys.ExplorerFolder) is { Length: > 0 } picked ? picked : Host.ActiveFolder;
		Part<TextBlock>("Folder").Text = $"Folder: {folder ?? "(none picked)"}";

		var repo = folder is not null && Directory.Exists(folder) ? GitRepo.Find(folder) : null;
		Part<TextBlock>("RepoName").Text = $"Repo: {repo?.Name ?? "None"}";

		if (OptionalPart<TextBlock>("RepoInfo") is { } info) {
			info.Text = repo is null ? "" : string.Join("  ", new[] { repo.Branch, repo.Commit }.Where(part => part is { Length: > 0 }));
			ToolTipService.SetToolTip(info, repo is null ? null : $"Branch: {repo.Branch ?? "(unknown)"}\nCommit: {repo.Commit ?? "(none yet)"}");
		}

		if (OptionalPart<TextBlock>("RepoDetail") is { } detail) {
			detail.Text = repo is null
				? folder is null ? "" : "No .git folder here or in any folder above it."
				: $"Root: {repo.Root}{(repo.Remote is { } remote ? $"\nRemote: {remote}" : "")}";
		}
	}
}

// A repository found from a folder inside it. Commit: HEAD's short id.
internal sealed record GitRepo(string Name, string Root, string? Branch, string? Remote, string? Commit = null) {
	// The nearest folder at or above folder with a .git folder (or a .git
	// file, as worktrees and submodules have); null when there's none.
	public static GitRepo? Find(string folder) {
		for (var directory = new DirectoryInfo(folder); directory is not null; directory = directory.Parent) {
			var dotGit = Path.Combine(directory.FullName, ".git");
			var gitDir = Directory.Exists(dotGit) ? dotGit : File.Exists(dotGit) ? Pointed(dotGit, directory.FullName) : null;

			if (gitDir is null) {
				continue;
			}

			// A worktree's config lives in the main repository's folder (commondir).
			var common = File.Exists(Path.Combine(gitDir, "commondir"))
				? Path.GetFullPath(Path.Combine(gitDir, Read(Path.Combine(gitDir, "commondir"))?.Trim() ?? "."))
				: gitDir;

			var remote = ReadRemote(Path.Combine(common, "config"));
			var name = remote is not null && RepoName(remote) is { Length: > 0 } fromRemote ? fromRemote : directory.Name;
			return new GitRepo(name, directory.FullName, ReadBranch(Path.Combine(gitDir, "HEAD")), remote, ReadCommit(gitDir, common));
		}

		return null;
	}

	// "gitdir: ..\.git\worktrees\x" in a .git file.
	private static string? Pointed(string dotGitFile, string folder) {
		var line = Read(dotGitFile)?.Trim();

		if (line is null || !line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase)) {
			return null;
		}

		var path = line["gitdir:".Length..].Trim();
		var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(folder, path));
		return Directory.Exists(full) ? full : null;
	}

	// The "origin" remote's url, else the first remote's.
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

	// "https://github.com/me/Alexander.git" or "git@github.com:me/Alexander.git" -> "Alexander".
	private static string RepoName(string url) {
		var last = url.TrimEnd('/', '\\').Split('/', '\\', ':').LastOrDefault() ?? "";
		return last.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? last[..^4] : last;
	}

	// "ref: refs/heads/main" -> "main"; a detached HEAD -> its short id.
	private static string? ReadBranch(string headPath) {
		var head = Read(headPath)?.Trim();

		return head switch {
			null or "" => null,
			_ when head.StartsWith("ref:", StringComparison.Ordinal) => head["ref:".Length..].Trim().Replace("refs/heads/", ""),
			_ => $"(detached at {head[..Math.Min(8, head.Length)]})"
		};
	}

	// HEAD's commit, short: a detached id as it is, else the branch's ref
	// (its file, or packed-refs). Null for a new repository with no commits.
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
