using Microsoft.UI.Xaml;

namespace Alexander.Gui.Panels;

// Marks a panel's logic class and names its visuals. Xaml is relative to
// the Alexander.Gui.Panels project folder; it's read from there (not from
// the build output), so saving it shows at once.
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PanelAttribute(string id, string title) : Attribute {
	// Stable: the saved layout refers to the panel by it.
	public string Id { get; } = id;
	public string Title { get; } = title;

	public string Xaml { get; init; } = "";

	// Tool panels dock at the sides; documents in the main area.
	public bool IsTool { get; init; } = true;

	// Where a tool panel opens: "left", "right" or "bottom".
	public string Dock { get; init; } = "right";

	// Opens under this panel (by [Panel] id) when that one's open.
	public string? Below { get; init; }

	// In View > Panels. False for one only shown inside something else
	// (the command window's view, inside each command window).
	public bool Listed { get; init; } = true;

	// The icon in the panel's tab: a glyph of Segoe MDL2 Assets by its code point (0xEA18 is the
	// shield; 0 = none), coloured by Group. A panel whose icon changes gives it from
	// PanelLogic.TabIcon instead (which wins over this).
	public int Icon { get; init; }

	// Colours the icon: System (blue), Application (grey), Automation (purple).
	public PanelGroup Group { get; init; } = PanelGroup.Application;

	// A document service: the file extensions this panel opens, ";"-separated
	// (".txt;.log;.md"), or "*" for any file. Registers it for
	// IPanelHost.OpenDocument: each file opens as its own window of this
	// panel, in this panel's group of tabs.
	public string? Documents { get; init; }
}

// A panel's functionality. The GUI loads the panel's .xaml (its visuals),
// creates this class, and calls Attach with the loaded root. Whenever the
// visuals or the logic change on disk, this instance is disposed and a
// fresh one attached to freshly loaded visuals - so keep nothing here
// that has to survive a reload.
//
// Everything runs on the UI thread.
public abstract class PanelLogic : IDisposable {
	private FrameworkElement? view;
	private IPanelHost? host;

	// The root of the panel's .xaml.
	protected FrameworkElement View => view ?? throw new InvalidOperationException("Not attached yet.");

	protected IPanelHost Host => host ?? throw new InvalidOperationException("Not attached yet.");

	public void Attach(FrameworkElement root, IPanelHost panelHost) {
		view = root;
		host = panelHost;
		OnAttached();
	}

	// Find parts (Part<T>), fill them, hook events. Host events need no
	// unhooking: the host drops them when this instance is replaced.
	protected abstract void OnAttached();

	public virtual void Dispose() {
		GC.SuppressFinalize(this);
	}

	// An element the .xaml names with x:Name. Missing (or of another type)
	// means the visuals and the logic disagree: the GUI shows the message.
	protected T Part<T>(string name) where T : class {
		return View.FindName(name) as T
			?? throw new InvalidOperationException($"The panel's XAML has no {typeof(T).Name} named '{name}'.");
	}

	// For parts the visuals may leave out.
	protected T? OptionalPart<T>(string name) where T : class {
		return View.FindName(name) as T;
	}

	// A named part of other visuals - one loaded with IPanelHost.LoadVisual.
	protected static T PartOf<T>(FrameworkElement root, string name) where T : class {
		return root.FindName(name) as T
			?? throw new InvalidOperationException($"That XAML has no {typeof(T).Name} named '{name}'.");
	}

	// A command of the panel's package that is only for its view (its Commands project declares it
	// with Gui(...)): "view", with its flags by name, no dashes. Already logged. Return what to
	// tell the caller, or null; throw to say it couldn't be done. Not handling it is an error.
	public virtual Task<string?> OnGuiCommandAsync(string command, IReadOnlyDictionary<string, string> arguments) {
		throw new NotSupportedException($"The {GetType().Name} panel doesn't handle '{command}'.");
	}

	// --- loading and user input ----------------------------------------------------

	// The panel's loading state (IPanelLoading): Loading.Begin("what", progress) greys the
	// panel out, stops its input and shows the loading bar until the result is disposed.
	protected IPanelLoading Loading => Host.Loading;

	// The pipe user input comes through (IPanelInput).
	protected IPanelInput Input => Host.Input;

	// Loading shown while work runs; the bar goes when it ends, however it ends.
	protected async Task WhileLoadingAsync(string message, Func<IPanelLoad, Task> work) {
		using var load = Host.Loading.Begin(message);
		await work(load);
	}

	// handler runs when the element is clicked, if the click gets through the pipe.
	protected IDisposable OnClick(FrameworkElement element, Action handler) {
		return Host.Input.On(element, PanelInputKind.Click, _ => handler());
	}

	// --- the tab's icon ------------------------------------------------------------
	//
	// Every panel's tab shows an icon, and the GUI asks the panel for it - it isn't
	// kept anywhere else. [Panel(Icon, Group)] gives one that never changes; override
	// TabIcon for one that does (a different glyph, or another group) and call
	// RaiseTabChanged when it has. Null: nothing of its own - the attribute's is used.
	// PanelTabIcon.None: no icon, whatever the attribute says. Read whenever the tab is drawn:
	// keep it cheap.

	public virtual PanelTabIcon? TabIcon => null;

	// Raised when TabIcon has changed: the GUI redraws the tab.
	public event Action? TabChanged;

	protected void RaiseTabChanged() {
		TabChanged?.Invoke();
	}

	// --- the tab bar: refresh and settings ---------------------------------------
	//
	// Every panel's tab bar has, at its far right, a refresh button (when
	// CanRefresh) and a gear (when SettingsPage isn't null). The gear opens
	// the settings in place of the panel's content, drawn by the GUI the same
	// as every window's; picking a choice keeps it (for every panel of this
	// kind) and calls OnSettingChanged. Read a value with Setting(key).

	// The panel's settings: null for none (then there's no gear).
	public virtual PanelSettingsPage? SettingsPage => null;

	// Which settings it shares: every panel of this kind (by default its type).
	public virtual string SettingsKey => GetType().Name;

	// Whether the refresh button shows, and what it does.
	public virtual bool CanRefresh => false;

	public virtual Task RefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	// --- the tab bar's lock -------------------------------------------------------
	//
	// A panel that follows something shared (the Files panel follows the folder picked in Folders) can be
	// pinned where it is: a lock beside the gear. IsLocked: null = this panel has no lock (no button), true =
	// locked (the button is lit), false = unlocked. ToggleLock is the click. RaiseToolsChanged when IsLocked
	// changed by itself: the GUI draws the tab bar's buttons again.

	public virtual bool? IsLocked => null;

	public virtual string LockTip => IsLocked == true ? "Locked - click to unlock" : "Unlocked - click to lock";

	public virtual void ToggleLock() { }

	public event Action? ToolsChanged;

	protected void RaiseToolsChanged() {
		ToolsChanged?.Invoke();
	}

	// A document window's tab ✕ asks this first: false keeps it open (unsaved
	// changes the user cancelled). Save or ask in here.
	public virtual Task<bool> CanCloseAsync() => Task.FromResult(true);

	// A setting picked (its value is already Setting(key)).
	protected virtual void OnSettingChanged(string key) { }

	private readonly Dictionary<string, string> settingValues = new(StringComparer.Ordinal);

	// A setting's value: the one kept, else its default.
	protected string Setting(string key) {
		return SettingValue(key);
	}

	public string SettingValue(string key) {
		return settingValues.TryGetValue(key, out var value) ? value : SettingsPage?.Find(key)?.Default ?? "";
	}

	// From the GUI: a kept value (before OnAttached), or one just picked (notify).
	public void UseSetting(string key, string value, bool notify) {
		settingValues[key] = value;

		if (notify) {
			OnSettingChanged(key);
		}
	}
}
