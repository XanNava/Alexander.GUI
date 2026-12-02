namespace Alexander.Gui.Panels;

// A panel's loading state - the same for every panel.
//
// While anything is loading, the GUI greys the panel's contents, takes no user input for it
// (see IPanelInput) and shows a loading bar in the middle of the panel with what's loading.
// The GUI puts a panel in this state itself while it restores the saved layout, while the
// panels rebuild and while a command window's Shell starts; a panel adds its own for its
// own work (a folder tree reading, a file opening):
//
//     using var load = Host.Loading.Begin("Reading the folders…");
//     await ReadAsync();
//
// or, with a count, load.Report("Reading the folders…", done / (double)total).
//
// Everything runs on the UI thread. Several loads can be open together: the bar shows the
// latest message and goes when the last one ends. A load the panel's logic left open is
// ended by the GUI when that logic is replaced (a reload), so a panel can't stay greyed out.
public interface IPanelLoading {
	// Anything loading now - the GUI's own loads (restoring, rebuilding) count too.
	bool IsLoading { get; }

	// Starts a load. message says what's loading. progress is 0 - 1, or null when it isn't
	// known how far it is (the bar moves back and forth). Dispose the result when it's done.
	IPanelLoad Begin(string message, double? progress = null);
}

// One load in a panel. Dispose it (once; again does nothing) when the work is over, whether it
// worked or not - a using / try-finally.
public interface IPanelLoad : IDisposable {
	// Changes what the bar shows: a new message and / or how far it is (0 - 1). Null keeps
	// what is shown now.
	void Report(string? message = null, double? progress = null);

	// Back to "working, don't know how far".
	void Indeterminate(string? message = null);
}
