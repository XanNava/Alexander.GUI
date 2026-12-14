using System.Diagnostics.CodeAnalysis;

using Microsoft.UI.Xaml;

namespace Alexander.Gui.Panels;

// What the GUI gives a panel's logic. One per attached PanelLogic; when
// that logic is replaced (a reload), the host stops raising events to it.
public interface IPanelHost {
	// Values every panel can post and read - how panels talk to each
	// other. Kept by the GUI, so they outlive any panel and any reload.
	ISharedValues Shared { get; }

	// The command window this panel is shown inside (the "command" panel,
	// one per command window); null for every other panel.
	ICommandSession? CommandSession { get; }

	// Opens the panel with this [Panel] id (or brings it forward).
	void ShowPanel(string id);

	// Opens a file in the document service registered for its extension
	// ([Panel(Documents = ".txt;.log")]): a window of its own for that file,
	// in that service's group of tabs (or the open one, brought forward).
	// False when no service handles the extension.
	bool OpenDocument(string path);

	// For a document window: the file it was opened for; null for any other panel.
	string? DocumentPath { get; }

	// More visuals: a .xaml file (path relative to the Panels project, like
	// [Panel].Xaml), loaded fresh - e.g. one row of a list, built per item.
	// Saving that file reloads this panel too. Throws with the parser's
	// message when the file is broken.
	FrameworkElement LoadVisual(string path);

	// The current folder of the active command window - the one most
	// recently focused - or null when none is open (or it isn't ready).
	string? ActiveFolder { get; }

	// The active command window's running service workers.
	IReadOnlyList<ServiceWorker> ServiceWorkers { get; }

	// Raised on the UI thread when anything above may have changed: another
	// command window got focus, its folder changed, a worker started or stopped.
	event Action? Changed;

	// Runs a command in the active command window, as if typed there (it's
	// echoed, and its output appears there). Opens a window if none is.
	Task RunCommandAsync(string command);

	// A line in the panel's status bar (the GUI's own, under the visuals).
	void Report(string message, bool isError = false);

	// The panel's output log: text and logs the panel sends, in a pane at the bottom of the panel
	// that its ☰ button in the tab bar shows or hides (every panel has one). See IPanelOutput.
	IPanelOutput Output { get; }

	// The commands of this panel's package (its Commands project): what the panel does, run the way
	// a terminal runs them, and logged. Null for a panel that has no package.
	IPanelCommands? Commands { get; }

	// Asks the default AI client (/ai use), through the active command
	// window's Shell: an instruction, and optionally input to work from
	// (a previous step's output). Held to Alexander's limits and the
	// provider's, and never retried - throws InvalidOperationException
	// with the reason when anything stops it, or when no command window
	// is ready.
	Task<AiAnswer> AskAiAsync(string prompt, string? input, string? folder, CancellationToken cancellationToken);

	// A named Core call through the active command window's Shell: JSON in,
	// JSON out (null for none). The general way to reach anything Core can
	// do - a new capability is a Core handler (ICallHandler), so this
	// interface, the GUI and the Shell never change (or restart) for it.
	// "calls.list" returns the names Core answers. Throws
	// InvalidOperationException with the reason (unknown name, refused,
	// no command window ready).
	Task<string?> CallAsync(string name, string? payloadJson, CancellationToken cancellationToken);

	// --- command windows ---------------------------------------------------
	// By id (CommandWindow.Id). Changed is raised when they open, close, get
	// focus, or change title or folder.

	IReadOnlyList<CommandWindow> CommandWindows { get; }

	// The most recently focused one, or null when none is open.
	string? ActiveCommandWindowId { get; }

	// A new command window, optionally starting in folder; its id.
	string OpenCommandWindow(string? folder = null);

	// Brings it forward. Unknown ids are ignored.
	void ActivateCommandWindow(string id);

	// Completes once its Shell is ready for commands.
	Task WhenReadyAsync(string id);

	// Makes folder its current folder (/cd).
	Task SetFolderAsync(string id, string folder);

	// Runs command there (echoed, as if typed), optionally in folder first.
	Task RunInWindowAsync(string id, string command, string? folder = null);

	// The GUI's "Ask AI" dialog for folder, through that window's Shell:
	// the commands the user accepted (none when cancelled).
	Task<IReadOnlyList<string>> AskAiForCommandsAsync(string id, string folder);

	// --- look and settings ---------------------------------------------------

	// The colors in use (settings' dark/light plus theme.json's overrides).
	PanelTheme Theme { get; }

	// theme.json - or one section of it ("files", "folders", ...) - read
	// into the panel's own type, matched by property name (case ignored).
	// Defaults fill anything the file leaves out. A type of the panel's own
	// is fine: nothing of it is kept.
	T Style<T>(string? section = null) where T : new();

	// settings.json (ShowHiddenFolders, ExplorerCommand, ...), the same way.
	T Settings<T>() where T : new();

	// The theme, theme.json or settings changed (UI thread).
	event Action? ThemeChanged;

	// --- loading and user input ----------------------------------------------------

	// This panel's loading state: while anything is loading its contents are greyed out, it
	// takes no input, and a loading bar shows in its middle. The GUI loads panels itself
	// (restoring the layout, rebuilding the panels); a panel adds its own with Begin.
	IPanelLoading Loading { get; }

	// The pipe the user's input reaches this panel's logic through (and can be stopped,
	// watched, changed or made up in): see IPanelInput. Hook elements with Input.On.
	IPanelInput Input { get; }

	// --- saved state -----------------------------------------------------------
	// Kept in state.json between runs (and across reloads), as JSON under
	// key: the panel's own type in, the panel's own type out. A key never
	// saved gives a new T.

	T LoadState<T>(string key) where T : new();

	void SaveState<T>(string key, T value);

	// --- the desktop -------------------------------------------------------------

	// Opens a file or folder with its default app.
	void OpenPath(string path);

	// Shows a folder in the OS file manager, named by FileManagerName.
	void RevealInFileManager(string folder);

	string FileManagerName { get; }

	// Paths compare this way here (case-insensitive but on Linux).
	StringComparison PathComparison { get; }

	void CopyText(string text);

	// The shell's icon for a file or folder, at size pixels; ready is
	// called on the UI thread. False when icons aren't available here.
	bool IconsSupported { get; }

	void RequestIcon(string path, bool isFolder, int size, CancellationToken cancellationToken, Action<Microsoft.UI.Xaml.Media.ImageSource> ready);

	// Shows a dialog - one at a time across the GUI (two at once is an
	// error). XamlRoot and the theme are filled in when left unset.
	Task<Microsoft.UI.Xaml.Controls.ContentDialogResult> ShowDialogAsync(Microsoft.UI.Xaml.Controls.ContentDialog dialog);
}

// One command window. Folder is null until its Shell has reported one.
public sealed record CommandWindow(string Id, string Title, string? Folder, bool IsReady);

// The GUI's colors for panels to use in code (their .xaml can use
// {ThemeResource ...} as usual).
public sealed record PanelTheme(
	bool IsDark,
	Microsoft.UI.Xaml.Media.Brush Background,
	Microsoft.UI.Xaml.Media.Brush Surface,
	Microsoft.UI.Xaml.Media.Brush Border,
	Microsoft.UI.Xaml.Media.Brush Text,
	Microsoft.UI.Xaml.Media.Brush Muted,
	Microsoft.UI.Xaml.Media.Brush Accent,
	Microsoft.UI.Xaml.Media.Brush Danger,
	Microsoft.UI.Xaml.Media.Brush Success,
	Microsoft.UI.Xaml.Media.Brush Transparent,
	string MonoFont) {
	public ElementTheme ElementTheme => IsDark ? ElementTheme.Dark : ElementTheme.Light;
}

// Well-known shared values (ISharedValues) the GUI itself reads or posts.
public static class SharedKeys {
	// string: the folder picked in the Folders panel. The GUI remembers it
	// between runs and posts the remembered one at start.
	public const string ExplorerFolder = "explorer.folder";
}

// An AI answer, with what it used. Tokens are estimates when Estimated;
// Cost is null when the model has no price (ai-prices.json).
public sealed record AiAnswer(
	string Text,
	string ProfileId,
	string Model,
	int InputTokens,
	int OutputTokens,
	bool Estimated,
	decimal? Cost);

// The panels' shared values: post any value under a key, read it from
// any panel. Keys are just strings; namespace them by panel
// ("workers.selected"). Posting null keeps the key with no value.
//
// Values of types the GUI also knows (strings, numbers, bool, records
// and collections of those, ServiceWorker) live as long as the GUI.
// A value of a type defined in the Panels project is dropped when that
// project is rebuilt: the new code has new types and couldn't use it.
public interface ISharedValues {
	IReadOnlyCollection<string> Keys { get; }

	void Post(string key, object? value);

	// The value, when there is one of type T; default otherwise.
	T? Read<T>(string key);

	bool TryRead<T>(string key, [MaybeNullWhen(false)] out T value);

	// Raised on the UI thread after any panel posts (this one included),
	// with the key. Dropped with the host, like Changed.
	event Action<string>? Posted;
}

// One running service worker. Public, with plain properties, so .xaml
// templates can {Binding} to it.
public sealed record ServiceWorker(string Name, string Type, string Folder, string Status) {
	public bool IsRunning => Status == "Running";

	// For a status dot: full when running, faded otherwise.
	public double StatusOpacity => IsRunning ? 1 : 0.35;

	public string Detail => Folder.Length > 0 ? $"{Type} · {Status} · {Folder}" : $"{Type} · {Status}";
}
