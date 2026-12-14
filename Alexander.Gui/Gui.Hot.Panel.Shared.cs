using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;

using Alexander.Gui.Panels;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

using G = Alexander.Graphics;
using PC = Alexander.Panels.Commands;

namespace Alexander.Gui;

// A dock panel showing one hot-loaded panel: its visuals, its logic
// attached to them, and a status line for build and XAML errors. Any
// reload - visuals or logic - rebuilds the whole thing; a broken .xaml
// leaves the last good one on screen.
//
// While it loads (the panels building, or what its logic began through
// IPanelHost.Loading) the panel is greyed out, takes no input and shows a
// loading bar in the middle: Gate / PanelLoadingLayer, the same for every panel.
//
// A reload doesn't show the new panel until it has loaded. The new view is
// built and its logic attached at once, but hidden (viewHost, opacity 0)
// while the last state stays on screen (previousHost: the old view, left as
// its logic drew it, taking no input). When what the new logic began loading
// has ended (Gate), one step shows the new view and drops the old: the two
// are never on screen together and neither is ever missing. The loading bar
// is the gate's, over both, so a slow load still shows it.
internal sealed class HotPanel : UserControl, IPanel, IPanelTools, IPanelClosing, IGatedPanel {
	private readonly IWorkbench workbench;
	private readonly PanelCatalog catalog;
	private readonly Grid root = new();
	private readonly Grid stage = new();                // viewHost, with previousHost over it
	private readonly Border viewHost = new();           // the current view; hidden while the target loads
	private readonly Border previousHost = new();       // the last state, held until the target has loaded
	private bool holding;                               // previousHost shows the last state and viewHost waits
	private bool settled;                               // the target had one pass to lay out
	private int settleGeneration;                       // which Load a pending Settle belongs to
	private readonly TextBlock status = new();
	private readonly Grid statusRow = new();      // the status line, and Copy at its end (errors)
	private readonly Button copyStatus = new();
	private readonly PanelLoadingLayer? loadingLayer;   // the loading bar (null inside a command window: its own draws it)
	private PanelGateLoad? buildLoad;                   // open while the panels build
	private readonly SettingsSurface settingsSurface;
	private readonly PanelOutputPane? outputPane;       // its output log (null inside a command window: that window's)
	private string? lastLoggedProblem;
	private bool refreshing;
	private PanelLogic? logic;
	private PanelHost? host;
	private string? problem;
	private string? report;
	private bool reportIsError;
	private string? lastTitle;
	private readonly IPanel? owner;

	// owner: shown inside that panel (a command window) rather than docked
	// on its own - focus and the title are the owner's. session: what the
	// logic gets as IPanelHost.CommandSession.
	public HotPanel(IWorkbench workbench, PanelCatalog catalog, string id, PanelState? restore,
		IPanel? owner = null, ICommandSession? session = null, string? documentPath = null) {

		this.workbench = workbench;
		DocumentPath = documentPath ?? restore?.DocumentPath;
		this.catalog = catalog;
		this.owner = owner;
		Session = session;
		Id = id;
		ContentId = restore?.ContentId ?? $"{PanelKinds.Hot}:{id}:{Guid.NewGuid():N}";

		status.TextWrapping = TextWrapping.Wrap;
		status.Margin = new Thickness(6, 2, 6, 4);
		status.IsTextSelectionEnabled = true;
		status.VerticalAlignment = VerticalAlignment.Center;

		// Copy, at the end of an error: the whole message, to paste elsewhere.
		copyStatus.Content = "Copy";
		copyStatus.FontSize = 11;
		copyStatus.Height = 22;
		copyStatus.MinHeight = 0;
		copyStatus.Padding = new Thickness(8, 0, 8, 1);
		copyStatus.Margin = new Thickness(0, 2, 6, 4);
		copyStatus.VerticalAlignment = VerticalAlignment.Center;
		copyStatus.Visibility = Visibility.Collapsed;
		ToolTipService.SetToolTip(copyStatus, "Copy this message");
		copyStatus.Click += async (_, _) => {
			var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
			package.SetText(status.Text);
			Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
			copyStatus.Content = "Copied ✓";
			await Task.Delay(1500);
			copyStatus.Content = "Copy";
		};

		statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(copyStatus, 1);
		statusRow.Children.Add(status);
		statusRow.Children.Add(copyStatus);

		// Its output log: a pane under the visuals, shown and hidden by the output button in the tab bar.
		// (A panel shown inside a command window writes to that window's.)
		if (owner is null) {
			outputPane = new PanelOutputPane(workbench, "output:" + id);
			outputPane.OpenChanged += RaiseToolsChanged;
		}

		root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

		if (outputPane is not null) {
			root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			Grid.SetRow(outputPane.Element, 1);
		}

		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Grid.SetRow(statusRow, outputPane is null ? 1 : 2);
		// The held last state sits over the current view, and takes no input.
		previousHost.IsHitTestVisible = false;
		previousHost.Visibility = Visibility.Collapsed;
		stage.Children.Add(viewHost);
		stage.Children.Add(previousHost);
		root.Children.Add(stage);

		if (outputPane is not null) {
			root.Children.Add(outputPane.Element);
		}

		root.Children.Add(statusRow);

		// Its settings (the gear in the tab bar), drawn over its visuals while open.
		settingsSurface = new SettingsSurface(workbench);
		root.Children.Add(settingsSurface);

		// The loading bar goes over the whole panel, from its own gate - or its owner's when it's
		// shown inside another panel (a command window), which draws the one bar for both.
		if (owner is IGatedPanel gated) {
			Gate = gated.Gate;
			Content = root;
		} else {
			Gate = new PanelGate();

			// The contents sit in a control of their own: disabling it while the panel loads takes
			// away keyboard input and focus (the layer over it takes the pointer).
			var contents = new UserControl {
				Content = root,
				IsTabStop = false,
				HorizontalContentAlignment = HorizontalAlignment.Stretch,
				VerticalContentAlignment = VerticalAlignment.Stretch
			};

			loadingLayer = new PanelLoadingLayer(Gate, contents);
			var outer = new Grid();
			outer.Children.Add(contents);
			outer.Children.Add(loadingLayer);
			Content = outer;
		}

		catalog.Reloaded += OnReloaded;
		catalog.PackagesChanged += OnPackagesChanged;
		catalog.ActionLogged += OnActionLogged;
		catalog.StatusChanged += OnCatalogStatus;
		catalog.XamlChanged += OnXamlChanged;
		Gate.Changed += OnGateChanged;
		GotFocus += (_, _) => workbench.PanelFocused(owner ?? this);

		ApplySettings(workbench.Settings, workbench.Theme);
		Load();
	}

	public ICommandSession? Session { get; }

	// What's loading in it and whether it takes input (PanelGate): the panels building, and
	// whatever its logic began through IPanelHost.Loading / holds with IPanelHost.Input.Block.
	public PanelGate Gate { get; }

	public string Id { get; }

	public string ContentId { get; }

	// A document panel's file: its tab says it (the logic reads it from
	// IPanelHost.DocumentPath).
	public string? DocumentPath { get; }

	public string Title => DocumentPath is { Length: > 0 } document ? Path.GetFileName(document) : catalog.Find(Id)?.Title ?? Id;

	// The icon in its tab, asked of the panel: its logic's TabIcon (it can change - RaiseTabChanged),
	// else the [Panel] attribute's Icon / Group; null for none. A logic that throws has none of its own.
	public PanelTabIcon? TabIcon {
		get {
			PanelTabIcon? own = null;

			try {
				own = logic?.TabIcon;
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				// Falls back to the attribute's.
			}

			if (own is not null) {
				return own.IsNone ? null : own;
			}

			return catalog.Find(Id) is { Icon: > 0 } info ? PanelTabIcon.Mdl2(info.Icon, info.Group) : null;
		}
	}

	// A logic's TabIcon changed: the tab (the owner's, inside a command window) draws it again.
	private void OnLogicTabChanged() {
		workbench.PanelIconChanged(owner ?? this);
	}

	// The tab's ✕ asks the logic first (unsaved changes): see DockManager.RequestClose.
	public Task<bool> CanCloseAsync() {
		return logic is { } current ? current.CanCloseAsync() : Task.FromResult(true);
	}

	public FrameworkElement Element => this;

	public bool IsTool => catalog.Find(Id)?.IsTool ?? true;

	// Saved as: which hot panel (its [Panel] id).
	public string SavedKind => PanelKinds.Hot;

	public void SaveTo(PanelState state) {
		state.ViewId = Id;
		state.DocumentPath = DocumentPath;
	}

	public void ApplySettings(GuiSettings settings, GuiTheme theme) {
		RequestedTheme = theme.ElementTheme;
		root.Background = theme.Background;
		FontSize = theme.Style.FontSize;
		status.FontSize = theme.Style.SmallFontSize;
		StyleValues.ApplyToResources(Resources, theme.Style);
		loadingLayer?.ApplyTheme(theme);
		settingsSurface.ApplyTheme();
		outputPane?.ApplyTheme();
		ShowStatus();
		host?.RaiseThemeChanged();
	}

	// --- the tab bar's refresh and gear (PanelLogic's SettingsPage / RefreshAsync) ---

	// Every hot panel has both: ⟳ runs its logic's refresh, or reloads the
	// panel when it has none; the gear its page plus what every panel has.
	public bool CanRefresh => logic is not null;

	public bool IsRefreshing => refreshing;

	public bool HasSettings => logic is not null;

	public bool SettingsOpen => settingsSurface.IsOpen;

	public string SettingsScope => logic is { } current ? PanelTools.Scope(current) : "panel:" + Id;

	// The output button: every hot panel has an output log (a panel inside a command window shows the window's).
	public bool HasOutput => outputPane is not null;

	public bool OutputOpen => outputPane?.IsOpen == true;

	public void ToggleOutput() {
		outputPane?.Toggle();
	}

	// The lock beside the gear: its logic's (PanelLogic.IsLocked; the Files panel has one). A logic with none
	// - or one that throws - has no button.
	public bool HasLock => Lock() is not null;

	public bool IsLocked => Lock() == true;

	public string LockTip {
		get {
			try {
				return logic?.LockTip ?? "";
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				return "";
			}
		}
	}

	public void ToggleLock() {
		try {
			logic?.ToggleLock();
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			Report($"Lock: {exception.Message}", isError: true);
		}

		RaiseToolsChanged();
	}

	private bool? Lock() {
		try {
			return logic?.IsLocked;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			return null;
		}
	}

	// Where its logic's IPanelHost.Output goes: its own pane, or the command window's it's shown in.
	public PanelOutputPane? OutputPane => outputPane ?? (owner as IOutputPanel)?.OutputPane;

	public async void Refresh() {
		if (refreshing || logic is not { } current) {
			return;
		}

		// No refresh of its own: the panel loaded again (its visuals and a new logic).
		if (!current.CanRefresh) {
			Load();
			return;
		}

		refreshing = true;
		RaiseToolsChanged();

		try {
			await current.RefreshAsync(CancellationToken.None);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			Report($"Refresh failed: {exception.Message}", isError: true);
		}
		finally {
			refreshing = false;
			RaiseToolsChanged();
		}
	}

	public void ToggleSettings() {
		if (settingsSurface.IsOpen) {
			settingsSurface.Close();
		} else if (logic is { } current) {
			var scope = PanelTools.Scope(current);
			var page = PanelTools.WithCommon(Page() is { } own ? PanelTools.Convert(own) : PanelTools.DefaultPage(Title));

			settingsSurface.Open(page,
				key => key == PanelTools.AutoRefreshKey ? PanelTools.Common(scope, key) : current.SettingValue(key),
				(key, value) => {
					G.ViewSettingsStore.Set(scope, key, value);

					if (key != PanelTools.AutoRefreshKey) {
						current.UseSetting(key, value, notify: true);
					}
				});
		}

		RaiseToolsChanged();
	}

	// Its logic's settings page; a page that throws counts as none.
	private PanelSettingsPage? Page() {
		try {
			return logic?.SettingsPage;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			return null;
		}
	}

	// What's kept for each of its settings, given to a new logic before it's attached.
	private static void LoadSettings(PanelLogic fresh) {
		try {
			if (fresh.SettingsPage is not { } page) {
				return;
			}

			var scope = PanelTools.Scope(fresh);

			foreach (var setting in PanelTools.All(page)) {
				if (G.ViewSettingsStore.Get(scope, setting.Key) is { } kept && setting.Choices.Any(choice => choice.Value == kept)) {
					fresh.UseSetting(setting.Key, kept, notify: false);
				}
			}
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			// No settings, then: its defaults.
		}
	}

	private void RaiseToolsChanged() {
		PanelTools.RaiseChanged(owner ?? this);
	}

	public ValueTask DisposeAsync() {
		catalog.Reloaded -= OnReloaded;
		catalog.PackagesChanged -= OnPackagesChanged;
		catalog.ActionLogged -= OnActionLogged;
		catalog.StatusChanged -= OnCatalogStatus;
		catalog.XamlChanged -= OnXamlChanged;
		Gate.Changed -= OnGateChanged;
		Detach();
		DropHeldState();
		buildLoad?.Dispose();
		buildLoad = null;
		loadingLayer?.Detach();
		return ValueTask.CompletedTask;
	}

	// From the logic, through IPanelHost.Report.
	public void Report(string message, bool isError) {
		report = message;
		reportIsError = isError;
		ShowStatus();

		// An error is kept in the output log too: the status line shows only the latest.
		if (isError) {
			OutputPane?.Log.WriteLine("! " + message, timestamp: true);
		}
	}

	// Building the panels is a load: the bar and the grey-out while it runs. How it went is
	// the status line's (a failed build says why there, in red).
	private void SyncBuildLoad() {
		if (catalog.BuildingFor(Id)) {
			buildLoad ??= Gate.Begin(logic is null ? "Building panels…" : "Rebuilding panels…");
		} else if (buildLoad is not null) {
			buildLoad.Dispose();
			buildLoad = null;
		}
	}

	// The panels project reloaded: its panels do too; a package's panel reloads on its own (OnPackagesChanged).
	private void OnReloaded() {
		if (!catalog.IsPackagePanel(Id)) {
			Load();
		}
	}

	private void OnPackagesChanged(IReadOnlyCollection<string> ids) {
		if (ids.Contains(Id, StringComparer.OrdinalIgnoreCase)) {
			Load();
		}
	}

	// A command of this panel's package ran: a line in its output pane.
	private void OnActionLogged(PC.PanelActionRecord record) {
		if (catalog.OwnsAction(Id, record)) {
			OutputPane?.Log.WriteLine((record.Outcome == PC.ActionOutcome.Ok ? "" : "! ") + PC.ActionLines.Format(record), timestamp: false);
		}
	}

	// A command of the panel's package that only concerns its view (PanelLogic.OnGuiCommandAsync).
	public async Task<string?> DeliverAsync(string command, IReadOnlyDictionary<string, string> arguments) {
		return logic is { } current
			? await current.OnGuiCommandAsync(command, arguments)
			: throw new InvalidOperationException($"The {Id} panel isn't loaded.");
	}

	private void OnCatalogStatus() {
		SyncBuildLoad();

		// The first build finishing brings in a panel that wasn't there.
		if (logic is null && catalog.Find(Id) is not null) {
			Load();
			return;
		}

		ShowStatus();
	}

	// Its own visuals, or any it loaded with LoadVisual.
	private void OnXamlChanged(string path) {
		if (catalog.Find(Id) is { } info
			&& (string.Equals(info.XamlPath, path, StringComparison.OrdinalIgnoreCase) || host?.UsesVisual(path) == true)) {

			Load();
		}
	}

	// Visuals from disk, then a fresh logic instance attached to them.
	private void Load() {
		// The build is over when the new logic arrives (the panels reloaded): enabled again
		// before it attaches, so what it focuses takes the focus.
		SyncBuildLoad();

		if (owner is null && Title != lastTitle) {
			lastTitle = Title;
			workbench.PanelTitleChanged(this);
		}

		if (catalog.Find(Id) is not { } info) {
			Detach();
			DropHeldState();
			viewHost.Child = null;
			problem = catalog.BuildingFor(Id) || catalog.ErrorFor(Id) is not null ? null : $"No panel named '{Id}' in the panels project.";
			ShowStatus();
			return;
		}

		FrameworkElement view;

		try {
			view = XamlReader.Load(File.ReadAllText(info.XamlPath)) as FrameworkElement
				?? throw new InvalidOperationException("The root element isn't a FrameworkElement.");
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			// Keep what's on screen; say what's wrong with the file.
			problem = $"{Path.GetFileName(info.XamlPath)}: {exception.Message}";
			ShowStatus();
			return;
		}

		// Past this point the new view is going in. A panel that was working keeps its last state on
		// screen while the new one loads (HoldLastState); nothing may show the new one before it is
		// ready, so what the old logic's teardown ends (its loads) is not a reason to (OnGateChanged).
		var hadState = logic is not null;
		settled = false;
		var generation = ++settleGeneration;
		Detach();
		problem = null;
		report = null;
		HoldLastState(hadState);
		viewHost.Child = view;
		view.Loaded += (_, _) => StyleValues.CompactListsIn(view);

		try {
			var panelHost = new PanelHost(workbench, catalog, this);
			host = panelHost;

			// The logic's own hooks on its elements (button.Click += ..., woven into PanelInputHooks.Add as
			// the panels loaded) go through its pipe: this is the one in reach while it's made and attached,
			// and for what it starts.
			using (PanelInputHooks.Enter(panelHost.InputHooks)) {
				logic = (PanelLogic)Activator.CreateInstance(info.LogicType)!;
				LoadSettings(logic);
				logic.Attach(view, panelHost);
			}

			logic.TabChanged += OnLogicTabChanged;
			logic.ToolsChanged += RaiseToolsChanged;
			catalog.Register(this);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			var cause = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
			problem = $"{info.LogicType.Name}: {cause.Message}";
			Detach();
		}

		if (logic is null) {
			// It didn't attach: nothing is loading in it, so show what there is (the problem is on the status line).
			DropHeldState();
		} else if (holding) {
			Settle(generation);
		}

		ShowStatus();

		// A new logic: its settings closed, its buttons (it may have gained or lost them), its
		// tab icon (it may give another).
		settingsSurface.Close();
		RaiseToolsChanged();
		workbench.PanelIconChanged(owner ?? this);
	}

	// The last state stays on screen while the target loads: the view showing now moves, as it is, to
	// previousHost (over the current view, taking no input) and the new one is built hidden under it.
	// The old logic is gone by now (it saved what it keeps before the new one reads it); only what it drew is
	// held. Nothing is held for a panel that wasn't working (the first load, or one that failed), and a
	// reload before the last one finished keeps holding the state that was last on screen.
	private void HoldLastState(bool hadState) {
		if (holding || !hadState || viewHost.Child is not FrameworkElement shown) {
			return;
		}

		viewHost.Child = null;
		previousHost.Child = shown;
		previousHost.Visibility = Visibility.Visible;
		viewHost.Opacity = 0;
		holding = true;
	}

	// Once the new view has had a pass to lay out (a hidden view is laid out like any other), it shows
	// when nothing is loading in the panel; if something is, OnGateChanged shows it when that ends.
	// Both happen on the UI thread, and the gate's bar goes in the same step.
	private void Settle(int generation) {
		void Done() {
			if (generation != settleGeneration || !holding) {
				return;
			}

			settled = true;

			if (!Gate.IsLoading) {
				DropHeldState();
			}
		}

		if (DispatcherQueue is { } queue && queue.TryEnqueue(DispatcherQueuePriority.Low, Done)) {
			return;
		}

		Done();
	}

	// What the new logic began loading (or the owner's, in a command window) ended, or "Stop waiting" was pressed.
	private void OnGateChanged() {
		if (holding && settled && !Gate.IsLoading) {
			DropHeldState();
		}
	}

	// One step: the current view shows and the held last state goes. Nothing held: nothing to do.
	private void DropHeldState() {
		holding = false;
		settled = false;
		previousHost.Child = null;
		previousHost.Visibility = Visibility.Collapsed;
		viewHost.Opacity = 1;
	}

	private void Detach() {
		catalog.Unregister(this);

		if (logic is not null) {
			logic.TabChanged -= OnLogicTabChanged;
			logic.ToolsChanged -= RaiseToolsChanged;
		}

		host?.Dispose();
		host = null;

		try {
			logic?.Dispose();
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			Diagnostics.Report($"Closing panel '{Id}'", exception, quiet: true);
		}

		logic = null;
	}

	// Most urgent first: this panel's own problem, the build, the logic's report.
	private void ShowStatus() {
		var theme = workbench.Theme;

		var (text, isError) =
			problem is not null ? (problem, true)
			: catalog.BuildingFor(Id) ? ("Building panel logic…", false)
			: catalog.ErrorFor(Id) is { } error ? (error, true)
			: report is not null ? (report, reportIsError)
			: ("", false);

		// A build or XAML problem is written to the output log once (each time it changes).
		var found = problem ?? (catalog.BuildingFor(Id) ? null : catalog.ErrorFor(Id));

		if (found is not null && found != lastLoggedProblem) {
			lastLoggedProblem = found;
			OutputPane?.Log.WriteLine("! " + found, timestamp: true);
		} else if (found is null) {
			lastLoggedProblem = null;
		}

		status.Text = text;
		status.Foreground = isError ? GuiTheme.Brush(theme.View.Danger) : theme.Muted;
		status.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
		copyStatus.Visibility = isError && text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
	}
}

// The values panels share (ISharedValues), one store for the whole GUI.
// Safe from any thread; Changed is raised on the UI thread, after the post
// (never inside it), so a handler can post in turn.
internal sealed class SharedValues {
	private readonly object gate = new();
	private readonly Dictionary<string, object?> values = new(StringComparer.Ordinal);

	public event Action<string>? Changed;

	public IReadOnlyCollection<string> Keys {
		get {
			lock (gate) {
				return values.Keys.ToList();
			}
		}
	}

	public void Post(string key, object? value) {
		lock (gate) {
			values[key] = value;
		}

		UiThread.Post(() => Changed?.Invoke(key));
	}

	public bool TryRead(string key, out object? value) {
		lock (gate) {
			return values.TryGetValue(key, out value);
		}
	}

	// A panels rebuild: values whose type (or any type inside it, e.g. a
	// List<OldType>) came from the old generation would keep it in memory
	// and fail every cast in the new one.
	public void DropCollectible() {
		List<string> dropped;

		lock (gate) {
			dropped = values.Where(pair => pair.Value is { } value && FromCollectible(value.GetType())).Select(pair => pair.Key).ToList();

			foreach (var key in dropped) {
				values.Remove(key);
			}
		}

		foreach (var key in dropped) {
			UiThread.Post(() => Changed?.Invoke(key));
		}
	}

	private static bool FromCollectible(Type type) {
		if (AssemblyLoadContext.GetLoadContext(type.Assembly)?.IsCollectible == true) {
			return true;
		}

		return (type.HasElementType && type.GetElementType() is { } element && FromCollectible(element))
			|| (type.IsGenericType && type.GetGenericArguments().Any(FromCollectible));
	}
}

// One panel logic's view of the shared values: its Posted handlers go
// when the logic is replaced, and a failing handler is that panel's
// problem (its status line), not the GUI's.
internal sealed class ScopedSharedValues : ISharedValues, IDisposable {
	private readonly SharedValues store;
	private readonly HotPanel panel;
	private bool disposed;

	public ScopedSharedValues(SharedValues store, HotPanel panel) {
		this.store = store;
		this.panel = panel;
		store.Changed += OnChanged;
	}

	public event Action<string>? Posted;

	public IReadOnlyCollection<string> Keys => store.Keys;

	public void Post(string key, object? value) {
		store.Post(key, value);
	}

	public T? Read<T>(string key) {
		return TryRead<T>(key, out var value) ? value : default;
	}

	public bool TryRead<T>(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T value) {
		if (store.TryRead(key, out var stored) && stored is T typed) {
			value = typed;
			return true;
		}

		value = default;
		return false;
	}

	public void Dispose() {
		disposed = true;
		Posted = null;
		store.Changed -= OnChanged;
	}

	private void OnChanged(string key) {
		if (disposed) {
			return;
		}

		try {
			Posted?.Invoke(key);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			panel.Report($"{exception.GetType().Name}: {exception.Message}", isError: true);
		}
	}
}
