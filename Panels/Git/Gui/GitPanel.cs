using System.Text.Json;

using Alexander.Gui.Panels;

using Microsoft.UI.Xaml.Controls;

namespace Alexander.Panel.Git.Gui;

/// <include file="Docs/Git.Gui.xml" path="docs/member[@name='GitPanel']/*" />
[Panel("git", "Git repo", Xaml = "GitPanel.xaml", Icon = 0xE943, Group = PanelGroup.Application)]
public sealed class GitPanel : PanelLogic {
	private string? pinned;
	private string? asked;
	private int ticket;

	public override bool CanRefresh => true;

	public override Task RefreshAsync(CancellationToken cancellationToken) {
		Refresh(force: true);
		return Task.CompletedTask;
	}

	protected override void OnAttached() {
		Host.Changed += () => Refresh(force: false);

		Host.Shared.Posted += key => {
			if (key == SharedKeys.ExplorerFolder) {
				pinned = null;
				Refresh(force: false);
			}
		};

		Refresh(force: true);
	}

	public override Task<string?> OnGuiCommandAsync(string command, IReadOnlyDictionary<string, string> arguments) {
		if (!string.Equals(command, "show", StringComparison.OrdinalIgnoreCase)) {
			return base.OnGuiCommandAsync(command, arguments);
		}

		pinned = arguments.TryGetValue("path", out var path) && path.Length > 0 ? path : null;
		Refresh(force: true);
		return Task.FromResult<string?>(pinned);
	}

	private void Refresh(bool force) {
		var folder = pinned ?? (Host.Shared.Read<string>(SharedKeys.ExplorerFolder) is { Length: > 0 } picked ? picked : Host.ActiveFolder);
		Part<TextBlock>("Folder").Text = $"Folder: {folder ?? "(none picked)"}";

		if (!force && string.Equals(folder, asked, StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		asked = folder;

		if (folder is null || !Directory.Exists(folder)) {
			ticket++;
			Show(null, folder is null ? "" : $"There is no folder {folder}.");
			return;
		}

		Read(folder, ++ticket);
	}

	private async void Read(string folder, int mine) {
		try {
			var answer = Host.Commands is { } commands
				? await commands.RunAsync(["repo", $"--path={folder}", "--json"])
				: new PanelCommandOutput(1, "This panel has no commands.");

			if (mine == ticket) {
				Show(answer.Succeeded ? answer.Text : null, answer.Succeeded ? "" : answer.Text);
			}
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			if (mine == ticket) {
				Host.Report($"Git: {exception.Message}", isError: true);
			}
		}
	}

	private void Show(string? json, string detail) {
		using var document = json is null ? null : JsonDocument.Parse(json);

		string? Field(string name) {
			return document is not null && document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
		}

		var found = document is not null;
		var branch = Field("branch");
		var commit = Field("commit");
		var remote = Field("remote");

		Part<TextBlock>("RepoName").Text = $"Repo: {Field("name") ?? "None"}";

		if (OptionalPart<TextBlock>("RepoInfo") is { } info) {
			info.Text = found ? string.Join("  ", new[] { branch, commit }.Where(part => part is { Length: > 0 })) : "";
			ToolTipService.SetToolTip(info, found ? $"Branch: {branch ?? "(unknown)"}\nCommit: {commit ?? "(none yet)"}" : null);
		}

		if (OptionalPart<TextBlock>("RepoDetail") is { } text) {
			text.Text = found ? $"Root: {Field("root")}{(remote is null ? "" : $"\nRemote: {remote}")}" : detail;
		}
	}
}
