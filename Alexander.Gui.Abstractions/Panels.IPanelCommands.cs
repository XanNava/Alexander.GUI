namespace Alexander.Gui.Panels;

// A panel's commands: what it does is a terminal command of its package (the panel's Commands
// project), and the GUI calls them here, the same way a terminal or a script would. Every call
// is logged to the panel's action log and shown in its output pane. A command that only
// concerns the panel's view comes back to the panel's logic as OnGuiCommandAsync.
public interface IPanelCommands {
	// "repo --path=C:\x --json": the line as typed in a terminal, without the program's name.
	Task<PanelCommandOutput> RunAsync(string line, CancellationToken cancellationToken = default);

	// The same already split, so a value needs no quoting.
	Task<PanelCommandOutput> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default);
}

// What a command printed, and how it ended: 0 ok, 1 failed, 2 rejected (a bad command or flag),
// 3 not delivered (a panel-only command with no window open).
public sealed record PanelCommandOutput(int ExitCode, string Text) {
	public bool Succeeded => ExitCode == 0;
}
