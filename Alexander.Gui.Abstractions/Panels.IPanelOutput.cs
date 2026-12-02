namespace Alexander.Gui.Panels;

// A panel's output log: the text and logs a panel sends, shown in a pane at the bottom of the panel.
// Every panel has one (the GUI draws it): the ☰ button at the right of its tab bar - next to ⟳ and the
// gear - shows or hides it, a bar on top of the pane resizes it, and it has Copy and Clear. Whether it's
// open and how tall is remembered for each kind of panel.
//
// The log belongs to the panel, not to its logic: what was written is still there after the panel is
// reloaded (hot reload, a rebuild). Errors a panel reports (IPanelHost.Report with isError) and its
// build problems are written to it by the GUI. A file path in the text that exists is a link that
// opens it in the Text editor.
//
// Safe to call from any thread, except AddButton and IsOpen (UI thread).
public interface IPanelOutput {
	// Everything in the log (the oldest lines go when it passes about 300 000 characters).
	string Text { get; }

	// Adds text as it is: no line end, no time.
	void Write(string text);

	// Adds a line: the text and a line end, after "[hh:mm:ss] " when timestamp.
	void WriteLine(string line = "", bool timestamp = false);

	// Replaces all of it, for a panel that keeps its own log and shows it as it grows. The pane keeps
	// following the end if it was at the end.
	void Replace(string text);

	// Empties it (the panel's own doing: Cleared isn't raised).
	void Clear();

	// Whether the pane shows. Set to show or hide it (the ☰ button does the same).
	bool IsOpen { get; set; }

	// Shows the pane (the same as IsOpen = true).
	void Show();

	// The user pressed the pane's Clear (it's already empty when this is raised): a panel that keeps
	// more than the log - what Clear should also forget - does that here. Dropped with the logic.
	event Action? Cleared;

	// A button in the pane's header, after Copy and Clear (a History button, say). Removed by
	// disposing what's returned - and by itself when the logic is replaced.
	IDisposable AddButton(string label, string? tooltip, Action click);
}
