using Alexander.Gui.Panels;

using Microsoft.UI.Xaml;

using G = Alexander.Graphics;

namespace Alexander.Gui;

// A dockable panel: command window, folder explorer, settings, or a
// service view.
// A panel that may refuse to close (unsaved changes): the tab's ✕ asks first.
internal interface IPanelClosing {
	Task<bool> CanCloseAsync();
}

internal interface IPanel : IPanelSaving, IAsyncDisposable {
	// Its id, title and how it's saved: IPanelSaving (Gui.PanelSaving).

	FrameworkElement Element { get; }

	// The icon in its tab - null for none. A hot panel's comes from the panel itself (its logic's
	// TabIcon, else [Panel(Icon, Group)]); a host panel gives its own. Read whenever the tab is
	// drawn; PanelIconChanged says it changed.
	PanelTabIcon? TabIcon => null;

	// Tool panels (explorer, settings) open at the sides; documents
	// (command windows, service views) open in the main area.
	bool IsTool { get; }

	void ApplySettings(GuiSettings settings, GuiTheme theme);
}

// What panels can ask of the main window, so they don't depend on it
// (or on each other) directly.
internal interface IWorkbench {
	GuiSettings Settings { get; }
	GuiTheme Theme { get; }
	GuiState State { get; }

	// Fonts for service views and command windows, and their measurements
	// for the Shell.
	FontSet Fonts { get; }
	G.TextMetrics Metrics { get; }

	IReadOnlyList<CommandPanel> CommandPanels { get; }

	// The most recently focused command window, if any is open.
	CommandPanel? ActiveCommandPanel { get; }

	// Command windows opened, closed, focused or retitled.
	event Action? CommandPanelsChanged;

	CommandPanel OpenCommandWindow(string? folder = null);
	void OpenServiceView(CommandPanel owner, string viewId, string? title);

	// A hot-loaded panel by its [Panel] id: opened, or brought forward.
	void ShowHotPanel(string id);

	// Opens a file in the document service that handles its extension (a
	// [Panel(Documents = ...)] panel): one window per file, in that service's
	// group of tabs. False when no service handles it.
	bool OpenDocument(string path);

	// The hot-loaded panels (command windows show theirs inside them).
	PanelCatalog HotPanels { get; }

	// The hot-loaded tab bar (the Alexander.Gui.Chrome project).
	ChromeCatalog HotChrome { get; }

	// A command window's Shell exited or was restarted: its views go too.
	void CloseViewsOf(CommandPanel owner);

	void Activate(IPanel panel);
	void ClosePanel(IPanel panel);
	void PanelTitleChanged(IPanel panel);

	// The panel's TabIcon changed: its tab draws it again.
	void PanelIconChanged(IPanel panel);
	void PanelFocused(IPanel panel);

	Task SaveSettingsAsync(GuiSettings settings);
	void ResetLayoutOnNextStart();
}

internal static class CommandText {
	// Quotes a path for a --flag="..." value. On Windows the command
	// tokenizer treats \" as an escaped quote, so a trailing backslash
	// ("C:\") would swallow the closing quote - "C:\." is the same folder.
	public static string Quote(string path) {
		return path.EndsWith('\\') ? $"\"{path}.\"" : $"\"{path}\"";
	}
}
