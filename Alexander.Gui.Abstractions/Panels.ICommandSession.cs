namespace Alexander.Gui.Panels;

// One command window, as the panel showing it sees it (IPanelHost.
// CommandSession). The GUI keeps everything here - the Shell, the output
// so far, the history, what's typed - so the panel can reload (its .xaml
// or its code saved) while the Shell keeps running and nothing is lost.
//
// Everything is raised and called on the UI thread. The events aren't
// dropped by themselves when the panel reloads: unhook them in Dispose.
public interface ICommandSession {
	// The output so far, oldest first; the oldest are dropped past the
	// settings' "Output lines kept".
	IReadOnlyList<CommandLine> Lines { get; }

	// New lines (a batch), then how many of the oldest were dropped from
	// the front of Lines to make room (Lines already reflects both).
	event Action<IReadOnlyList<CommandLine>, int>? LinesAdded;

	// Clear was used: Lines is empty.
	event Action? LinesCleared;

	void ClearLines();

	// The header line (folder · layer · status), the prompt ("(Personal)>"),
	// whether the Shell is ready, and whether Restart is worth showing (it's
	// starting, stopped or Core failed). StateChanged when any may change.
	string Header { get; }
	string Prompt { get; }
	bool IsReady { get; }
	bool CanRestart { get; }
	event Action? StateChanged;

	// Settings' font size for the output and input.
	double OutputFontSize { get; }

	// What's typed but not sent - kept here so a reload doesn't lose it.
	string Draft { get; set; }

	// Commands sent, oldest first (a typed --api-key value as "(hidden)").
	IReadOnlyList<string> History { get; }

	// Typed and Enter: added to History, echoed, run.
	void Submit(string text);

	// The Shell's suggestions for what's typed so far.
	Task<IReadOnlyList<string>> CompleteAsync(string typed);

	// Stops this window's Shell and starts a new one where it was.
	void Restart();

	// The Shell's service views, and opening one (a tab of its own).
	IReadOnlyList<CommandViewInfo> Views { get; }

	void OpenView(string id);
}

public enum CommandLineKind { Output, Error, Echo, Notice }

public sealed record CommandLine(string Text, CommandLineKind Kind) {
	// When it arrived (was made): the time between lines is how long each
	// step of a command took.
	public DateTimeOffset At { get; init; } = DateTimeOffset.Now;

	// A command you sent (its echo): when it finished. Null while it runs,
	// and on lines that aren't one.
	public DateTimeOffset? Ended { get; set; }

	// Equal by text and kind, as before (when it came doesn't count).
	public bool Equals(CommandLine? other) {
		return other is not null && Text == other.Text && Kind == other.Kind;
	}

	public override int GetHashCode() {
		return HashCode.Combine(Text, Kind);
	}
}

public sealed record CommandViewInfo(string Id, string Title, string Description);
