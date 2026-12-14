using System.Text.Json;

using Alexander.Panels.Commands;

namespace Alexander.Panel.Git;

/// <include file="Docs/Git.xml" path="docs/member[@name='GitCommands']/*" />
public sealed class GitCommands : PanelCommandApp {
	public override string Name {
		get {
			return "git";
		}
	}

	public override string Description {
		get {
			return "Finds which git repository a folder is in.";
		}
	}

	protected override void Define(PanelCommandBuilder commands) {
		commands
			.Run("repo", "Shows the repository a folder is in: name, root, branch, commit and remote.", RepoAsync,
				PanelFlag.Value("--path", "Folder to look from; defaults to the current folder."),
				PanelFlag.Switch("--json", "Print the answer as JSON."))
			.Gui("show", "Points the Git panel at a folder.",
				PanelFlag.Value("--path", "Folder to show."));
	}

	private static Task<PanelCommandResult> RepoAsync(PanelCommandContext context, CancellationToken cancellationToken) {
		var folder = Path.GetFullPath(context.Value("--path", Directory.GetCurrentDirectory()));

		if (!Directory.Exists(folder)) {
			return Task.FromResult(PanelCommandResult.Fail($"There is no folder {folder}."));
		}

		var repo = GitRepo.Find(folder);

		if (repo is null) {
			return Task.FromResult(PanelCommandResult.Fail("No .git folder here or in any folder above it."));
		}

		if (context.Switch("--json")) {
			var fields = new Dictionary<string, string?> { ["name"] = repo.Name, ["root"] = repo.Root, ["branch"] = repo.Branch, ["remote"] = repo.Remote, ["commit"] = repo.Commit };
			return Task.FromResult(PanelCommandResult.Ok(JsonSerializer.Serialize(fields)));
		}

		var lines = new List<string> {
			$"Repo: {repo.Name}",
			$"Root: {repo.Root}",
			$"Branch: {repo.Branch ?? "(unknown)"}",
			$"Commit: {repo.Commit ?? "(none yet)"}"
		};

		if (repo.Remote is { } remote) {
			lines.Add($"Remote: {remote}");
		}

		return Task.FromResult(PanelCommandResult.Ok(string.Join(Environment.NewLine, lines)));
	}
}
