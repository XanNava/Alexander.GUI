using System.Runtime.InteropServices.WindowsRuntime;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

using Windows.Graphics;

using G = Alexander.Graphics;

namespace Alexander.Gui;

// The main window: a menu bar over the dock area. Every panel can be
// dragged to any edge of any group, tabbed with others, floated into a
// window of its own, or resized with the bars between groups. Command
// windows and service views open as documents; the folder explorer and
// settings open as tool panels at the sides.
//
// Each command window is backed by its own Shell process (ShellSession),
// which owns Core entirely - building, loading, /rebuild. The GUI only
// displays and forwards, and never blocks its UI thread on any of it.
internal sealed partial class MainWindow : IWorkbench {
	private readonly Window window = new() { Title = "Alexander" };
	private readonly Grid root = new();

	private readonly MenuFlyoutSubItem serviceViewsMenu = new() { Text = "Service views" };
	private readonly MenuFlyoutSubItem panelsMenu = new() { Text = "Panels" };

	// Hot-loaded panels (Alexander.Gui.Panels): visuals and logic reload while running.
	private readonly PanelCatalog hotPanels = new(BuildDefaults.PanelsProject);

	private DateTimeOffset lastInput = DateTimeOffset.Now;

	// Restarting to load a changed panel interface.
	private readonly TaskCompletionSource restartBlocker = new();   // set once the window can show dialogs

	// Restarting the Shells when their sources change (ShellUpdates).
	private readonly ShellUpdates shellUpdates = new();

	private readonly Dictionary<string, DateTimeOffset> refreshedAt = new(StringComparer.Ordinal);

	// --- restarting for a changed panel interface ---------------------------

	// How long the sources must sit unchanged before a restart builds them:
	// a change is usually several files saved one after another.
	private static readonly TimeSpan SourcesSettle = TimeSpan.FromSeconds(5);

	private readonly Grid glass = new();
	private readonly Border glassTint = new();
	private readonly Image glassGrain = new();

	private readonly DockManager dock;

	private readonly StyleWatcher styleWatcher;

	// The hot-loaded tab bar (Alexander.Gui.Chrome): the strip of tabs, the group bar, the list of tabs.
	// Saving its code reloads the tab bars, not the panels. Made in the constructor (it asks the panels' catalog).
	private readonly ChromeCatalog hotChrome;

	// The phone app's gateway (stable) and its link to the hot PhoneApi; see Gui.Phone.Wiring.cs.
	private PhoneWiring? phone;

	private CommandPanel? lastActive;
	private bool layoutBuilt;
	private bool starting;

	// Sleep mode by itself: the last time the user typed, clicked, scrolled or moved the mouse in
	// Alexander, and whether the sleep now on is an automatic one (input ends it; see CheckAutoSleep).
	private ToggleButton? sleepButton;
	private RecordButton? recordButton;   // Record, left of the sleep button

	private bool autoSleeping;
	private bool resetLayout;
	private bool shuttingDown;
	private bool readyToClose;

	private readonly RestartResult? lastRestart;
	private DateTime? declinedRestartFor;
	private bool offeringRestart;
	private bool restartAfterShutdown;
	private InterfaceChange? restartFor;

	private readonly StateRequests stateRequests;
	private readonly RestartRequests restartRequests;   // restart-request: Rebuild and restart GUI from outside
	private readonly LinkServer link;                   // link-request: other programs' keys, and the port they talk to
	private DateTime lastProblemSnapshot;

	private bool offeringShellRestart;
	private DateTime? declinedShellRestartFor;
	private DateTime? reportedShellBuildFailureFor;
	private DateTime? reportedShellWaitFor;

	public MainWindow(GuiSettings settings, GuiState state) {
		Settings = settings;
		State = state;
		State.MovePanelData();
		var (style, styleText) = GuiStore.LoadStyle();
		StyleValues.ApplyTextScale(style);
		Theme = GuiTheme.From(settings, style);
		Fonts = new FontSet(settings.FontFamily);
		Metrics = Fonts.CreateMetrics();

		hotChrome = new ChromeCatalog(BuildDefaults.ChromeProject, () => hotPanels.InterfaceChangedSinceStart() is not null);
		dock = new DockManager(this, window);
		dock.PanelClosed += OnPanelClosed;
		dock.PanelFocused += PanelFocused;

		var menu = BuildMenu();
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		Grid.SetRow(dock.Main, 1);

		// The menu, with Record and sleep mode at its top right.
		var top = new Grid();
		top.Children.Add(menu);

		recordButton = new RecordButton(() => Theme, ShowCreatedFiles, ShowFolderInFiles);
		var sleep = BuildSleepButton();
		sleep.HorizontalAlignment = HorizontalAlignment.Right;
		sleep.Margin = new Thickness(0);

		top.Children.Add(new StackPanel {
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center,
			Spacing = 6,
			Margin = new Thickness(0, 0, 10, 0),
			Children = { recordButton.Element, sleep }
		});
		// Behind everything: the glass's frosting and grain (Settings > Diffuse).
		glass.IsHitTestVisible = false;
		Grid.SetRowSpan(glass, 2);
		glassGrain.Source = MakeGrain();
		glassGrain.Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill;
		glassGrain.Opacity = 0;
		glass.Children.Add(glassTint);
		glass.Children.Add(glassGrain);
		root.Children.Add(glass);
		root.Children.Add(top);
		root.Children.Add(dock.Main);
		window.Content = root;

		// Any input in the window counts as the user being here (handled events too).
		root.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) => UserInput(e.OriginalSource)), true);
		root.AddHandler(UIElement.PointerMovedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) => UserInput(e.OriginalSource)), true);
		root.AddHandler(UIElement.PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) => UserInput(e.OriginalSource)), true);
		root.AddHandler(UIElement.KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, e) => UserInput(e.OriginalSource)), true);

		// What the user does, for the screen recorder's input log (floating windows attach themselves).
		InputTap.Attach(root);

		ApplyTheme();
		Diagnostics.DialogRoot = () => root.XamlRoot;

		// With a see-through window the bars between panels didn't show until the settings were
		// changed once (that applies the theme to everything again): do it once, a moment after
		// the layout is up.
		if (Settings.Backdrop != "none") {
			var again = window.DispatcherQueue.CreateTimer();
			again.Interval = TimeSpan.FromMilliseconds(1200);
			again.IsRepeating = false;
			again.Tick += (_, _) => ApplyToAll();
			again.Start();
		}

		// Refresh by itself (every panel's gear): one timer for them all.
		autoRefresh = window.DispatcherQueue.CreateTimer();
		autoRefresh.Interval = TimeSpan.FromSeconds(20);
		autoRefresh.Tick += (_, _) => {
			AutoRefreshPanels();
			UsageLog.Beat();   // usage time (the User panel)
			CheckAutoSleep();
		};
		autoRefresh.Start();
		UsageLog.Beat(final: true);

		// theme.json edits apply while running.
		styleWatcher = new StyleWatcher(styleText, ApplyStyle);

		// What a "rebuild and restart" left for us, if it relaunched this GUI.
		lastRestart = GuiRestart.TakeResult();

		// The whole app state on request (state-request -> app-state.json),
		// and by itself when an error is shown - at most every 10 s.
		stateRequests = new StateRequests(SaveAppState);
		restartRequests = new RestartRequests(RestartOnRequestAsync);
		link = new LinkServer(
			() => LinkTab.From(dock),
			id => {
				if (dock.Panels.FirstOrDefault(panel => panel.ContentId == id) is not { } panel) {
					return false;
				}

				dock.Activate(panel);
				return true;
			});
		Diagnostics.ProblemShown = context => {
			if (DateTime.UtcNow - lastProblemSnapshot > TimeSpan.FromSeconds(10)) {
				lastProblemSnapshot = DateTime.UtcNow;
				SaveAppState($"error shown: {context}");
			}
		};

		// The folder picked in the Folders panel (a hot panel posts it): the
		// Files panel follows it, and it's remembered for next time.
		hotPanels.Shared.Post(Alexander.Gui.Panels.SharedKeys.ExplorerFolder, State.ExplorerPath);
		hotPanels.Shared.Changed += key => {
			if (key == Alexander.Gui.Panels.SharedKeys.ExplorerFolder
				&& hotPanels.Shared.TryRead(key, out var value) && value is string { Length: > 0 } folder) {

				State.ExplorerPath = folder;
			}
		};

		hotPanels.Reloaded += FillPanelsMenu;
		hotPanels.StatusChanged += FillPanelsMenu;
		hotPanels.InterfaceChanged += change => OfferRestartAsync(change).Forget("Offering to restart");
		hotPanels.Start();

		// The tab bar: loaded now (the first bars are made from it), and every bar made again when its code reloads.
		hotChrome.Reloaded += dock.ChromeReloaded;
		hotChrome.Reloaded += FillPanelsMenu;
		hotChrome.StatusChanged += FillPanelsMenu;
		hotChrome.Start();

		phone = new PhoneWiring(this, hotPanels);

		// A Shell source saved: rebuild-check, then restart the Shells when idle.
		shellUpdates.Changed += () => OfferShellRestartAsync().Forget("Offering to restart the Shells");
		FillPanelsMenu();

		root.Loaded += (_, _) => {
			if (!layoutBuilt && !starting) {
				starting = true;
				StartAsync().Forget("Starting Alexander");
			}
		};

		// Closing waits for every Shell to stop cleanly - without blocking.
		try {
			window.AppWindow.Closing += (_, e) => {
				if (readyToClose) {
					return;
				}

				e.Cancel = true;
				ShutdownAsync().Forget("Closing Alexander");
			};
		}
		catch {
			// No AppWindow on this host: the Closed fallback below applies.
		}

		// Fallback where Closing isn't raised: save what we can. Shells
		// stop by themselves when the GUI's end of their pipe closes.
		window.Closed += (_, _) => {
			if (!shuttingDown) {
				SaveAllAsync().Forget("Saving on close");
			}
		};

		try {
			window.AppWindow.Resize(new SizeInt32 {
				Width = (int)state.Window.Width,
				Height = (int)state.Window.Height
			});
		}
		catch {
			// Not supported on every desktop host; the default size is fine.
		}
	}

	// The window's first job, once it's up: the license notice. Nothing else starts (no layout, no
	// Shell) until it's agreed to; "Exit" closes Alexander, and the saved layout is left alone
	// (SaveAllAsync saves nothing before the layout is built).
	private async Task StartAsync() {
		var agreed = true;

		try {
			agreed = await LicenseNotice.EnsureAcceptedAsync(root.XamlRoot);
		}
		catch (Exception exception) {
			// A notice that can't be shown mustn't leave an empty window.
			Diagnostics.Report("Showing the license notice", exception, quiet: true);
		}

		if (!agreed) {
			await ShutdownAsync();
			return;
		}

		layoutBuilt = true;
		BuildLayout();
		ReportLastRestart();
		restartBlocker.TrySetResult();

		// Started by a restart's handover: tell the old GUI we're up.
		GuiHandover.SignalReady();
	}

	public GuiSettings Settings { get; private set; }

	public GuiTheme Theme { get; private set; }

	public GuiState State { get; }

	public FontSet Fonts { get; private set; }

	public G.TextMetrics Metrics { get; private set; }

	public event Action? CommandPanelsChanged;

	public IReadOnlyList<CommandPanel> CommandPanels => dock.Panels.OfType<CommandPanel>().ToList();

	public PanelCatalog HotPanels => hotPanels;

	public ChromeCatalog HotChrome => hotChrome;

	public CommandPanel? ActiveCommandPanel =>
		lastActive is not null && CommandPanels.Contains(lastActive)
			? lastActive
			: CommandPanels.FirstOrDefault();

	public void Activate() {
		window.Activate();

		// Out of screenshots and recordings from the start (and kept so).
		CaptureGuard.Start(Settings.AllowScreenCapture);
	}

	// --- IWorkbench ------------------------------------------------------

	public CommandPanel OpenCommandWindow(string? folder = null) {
		var panel = new CommandPanel(this, restore: null, folder);
		dock.AddDocument(panel);
		panel.Start();
		RaiseCommandPanelsChanged();
		return panel;
	}

	public void OpenServiceView(CommandPanel owner, string viewId, string? title) {
		dock.AddDocument(new ServiceViewPanel(this, owner, viewId, title, contentId: null));
	}

	public void CloseViewsOf(CommandPanel owner) {
		foreach (var view in dock.Panels.OfType<ServiceViewPanel>().Where(view => view.Owner == owner).ToList()) {
			dock.Close(view);
		}
	}

	public void Activate(IPanel panel) {
		dock.Activate(panel);
	}

	public void ClosePanel(IPanel panel) {
		dock.Close(panel);
	}

	public void PanelTitleChanged(IPanel panel) {
		dock.UpdateTitle(panel);

		if (panel is CommandPanel) {
			RaiseCommandPanelsChanged();
		}
	}

	public void PanelIconChanged(IPanel panel) {
		dock.UpdateIcon(panel);
	}

	public void PanelFocused(IPanel panel) {
		if (panel is CommandPanel command && command != lastActive) {
			lastActive = command;
			RaiseCommandPanelsChanged();
		}
	}

	public async Task SaveSettingsAsync(GuiSettings settings) {
		if (settings.FontFamily != Settings.FontFamily) {
			Fonts = new FontSet(settings.FontFamily);
			Metrics = Fonts.CreateMetrics();
		}

		Settings = settings;
		Theme = GuiTheme.From(settings, Theme.Style);
		ApplyToAll();
		CaptureGuard.Set(settings.AllowScreenCapture);

		await GuiStore.SaveSettingsAsync(settings);
	}

	// theme.json changed on disk (UI thread).
	private void ApplyStyle(GuiStyle style) {
		StyleValues.ApplyTextScale(style);
		Theme = GuiTheme.From(Settings, style);
		ApplyToAll();
	}

	private void ApplyToAll() {
		ApplyTheme();
		recordButton?.ApplyTheme();
		dock.RenderAll();

		// Each command window also forwards the new theme and metrics to
		// its Shell, which re-renders its service views.
		foreach (var panel in dock.Panels.ToList()) {
			panel.ApplySettings(Settings, Theme);
		}
	}

	public void ResetLayoutOnNextStart() {
		resetLayout = true;
	}

	// --- menu ------------------------------------------------------------

	// Each panel whose gear says "Refresh by itself": its ⟳ when that long
	// has gone by (counted from when it was first seen with it on).
	private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer autoRefresh;

	private void AutoRefreshPanels() {
		var now = DateTimeOffset.Now;

		foreach (var panel in dock.Panels.ToList()) {
			if (panel is not IPanelTools { CanRefresh: true } tools || PanelTools.AutoRefreshEvery(tools.SettingsScope) is not { } every) {
				refreshedAt.Remove(panel.ContentId);
				continue;
			}

			if (!refreshedAt.TryGetValue(panel.ContentId, out var at)) {
				refreshedAt[panel.ContentId] = now;
			} else if (now - at >= every && !tools.IsRefreshing) {
				refreshedAt[panel.ContentId] = now;

				try {
					tools.Refresh();
				}
				catch (Exception exception) when (exception is not OutOfMemoryException) {
					Diagnostics.Report($"Refreshing {panel.Title} by itself", exception, quiet: true);
				}
			}
		}
	}

	// --- files made by the GUI, shown in Files -----------------------------------------------------
	// "explorer.created" (string[] of paths) is what the Files panels take to show new files: an unlocked one
	// goes to their folder and picks and tints them (Panels\Explorer\FilesPanel). "explorer.created.at" (UTC
	// ticks, posted first) lets a Files panel that was closed - and is opened now - tell it is still news.
	// Any code can post them for any file it makes; the recorder does, for its video, playlist and input log.
	internal const string CreatedKey = "explorer.created";
	internal const string CreatedAtKey = "explorer.created.at";

	private void ShowCreatedFiles(IReadOnlyList<string> files) {
		if (shuttingDown || files.Count == 0) {
			return;
		}

		hotPanels.Shared.Post(CreatedAtKey, DateTime.UtcNow.Ticks);
		hotPanels.Shared.Post(CreatedKey, files.ToArray());
		ShowHotPanel(HotPanelIds.Files);
	}

	// The folder as the one every unlocked Files panel shows (what the Folders panel's pick does).
	private void ShowFolderInFiles(string folder) {
		try {
			Directory.CreateDirectory(folder);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Diagnostics.Report("Showing the recordings folder", exception, quiet: true);
			return;
		}

		hotPanels.Shared.Post(Alexander.Gui.Panels.SharedKeys.ExplorerFolder, folder);
		ShowHotPanel(HotPanelIds.Files);
	}

	// Sleep mode (SleepMode): on, working time stops being counted.
	private ToggleButton BuildSleepButton() {
		var sleeping = SleepMode.IsSleeping;

		autoSleeping = sleeping && SleepMode.IsAutoSleeping;

		var button = new ToggleButton {
			IsChecked = sleeping,
			Content = sleeping ? "☾ Sleeping" : "☾ Sleep",
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0, 0, 10, 0),
			Padding = new Thickness(10, 2, 10, 3),
			MinHeight = 0,
			FontSize = 12
		};

		ToolTipService.SetToolTip(button, "Sleep mode: while it's on, working time isn't counted - not commands, not worker runs, not the time between them.");

		button.Click += (_, _) => {
			var on = button.IsChecked == true;

			if (!SleepMode.Set(on)) {
				button.IsChecked = !on;
				return;
			}

			autoSleeping = false;   // by hand: input doesn't end it
			button.Content = on ? "☾ Sleeping" : "☾ Sleep";
			hotPanels.Shared.Post(SleepMode.SharedKey, on);
		};

		sleepButton = button;
		return button;
	}

	// --- sleep mode by itself ---------------------------------------------------------
	// Nothing typed, clicked or moved in Alexander for GuiSettings.AutoSleepMinutes (60): sleep
	// mode starts (back-dated to the last input) and posts SleepMode.SharedKey, which the panels
	// act on (the Security panel scans while it's on). The next input ends a sleep that started
	// this way - never one set with the button.

	private void UserInput(object? source) {
		lastInput = DateTimeOffset.Now;

		// Pressing the sleep button itself is handled by the button (it would flip back).
		if (autoSleeping && !IsInside(source as DependencyObject, sleepButton)) {
			WakeFromAutoSleep();
		}
	}

	private static bool IsInside(DependencyObject? node, DependencyObject? ancestor) {
		for (; node is not null; node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node)) {
			if (ReferenceEquals(node, ancestor)) {
				return true;
			}
		}

		return false;
	}

	private void ShowSleep(bool on) {
		if (sleepButton is { } button) {
			button.IsChecked = on;
			button.Content = on ? "☾ Sleeping" : "☾ Sleep";
		}

		hotPanels.Shared.Post(SleepMode.SharedKey, on);
	}

	private void WakeFromAutoSleep() {
		if (SleepMode.Set(false)) {
			autoSleeping = false;
			ShowSleep(false);
		}
	}

	private void CheckAutoSleep() {
		var sleeping = SleepMode.IsSleeping;
		autoSleeping = sleeping && SleepMode.IsAutoSleeping;

		if (Settings.AutoSleepMinutes <= 0 || sleeping || DateTimeOffset.Now - lastInput < TimeSpan.FromMinutes(Settings.AutoSleepMinutes)) {
			return;
		}

		if (SleepMode.Set(true, auto: true, from: lastInput)) {
			autoSleeping = true;
			ShowSleep(true);
		}
	}

	private MenuBar BuildMenu() {
		var file = new MenuBarItem { Title = "File" };
		file.Items.Add(MenuEntry("New command window", () => OpenCommandWindow()));
		file.Items.Add(new MenuFlyoutSeparator());
		file.Items.Add(MenuEntry("Rebuild Core in this window", () => WithActive(panel => panel.RunAsync("/rebuild --confirm").Forget("Rebuilding Core"))));
		file.Items.Add(MenuEntry("Restart this window's Shell", () => WithActive(panel => panel.RestartAsync().Forget("Restarting the Shell"))));
		file.Items.Add(MenuEntry("Open console Shell", OpenConsoleShell));
		file.Items.Add(new MenuFlyoutSeparator());
		file.Items.Add(MenuEntry("Save layout now", () => SaveAllAsync().Forget("Saving the layout")));
		file.Items.Add(MenuEntry("Export layout\u2026", () => LayoutTransfer.ExportAsync(root.XamlRoot, SaveAllAsync).Forget("Exporting the layout")));
		file.Items.Add(MenuEntry("Import layout\u2026", () => LayoutTransfer.ImportAsync(root.XamlRoot, ShutdownAsync).Forget("Importing the layout")));
		file.Items.Add(MenuEntry("License", () => LicenseNotice.ViewAsync(root.XamlRoot).Forget("Showing the license")));
		file.Items.Add(new MenuFlyoutSeparator());
		file.Items.Add(MenuEntry("Exit", () => ShutdownAsync().Forget("Closing Alexander")));

		var view = new MenuBarItem { Title = "View" };
		view.Items.Add(MenuEntry("Files", () => ShowTool(PanelKinds.Files)));

		// Hardware > Storage: the drives, their fill and their folders (the Folders panel, titled Storage).
		var hardware = new MenuBarItem { Title = "Hardware" };
		hardware.Items.Add(MenuEntry("Storage", () => ShowTool(PanelKinds.Explorer)));

		// Hardware > Audio > Playback / Recording: the sound devices and their values (hot panels, Panels\Hardware\AudioPanel.cs).
		var audio = new MenuFlyoutSubItem { Text = "Audio" };
		audio.Items.Add(MenuEntry("Playback", () => ShowHotPanel("hardware.audio.playback")));
		audio.Items.Add(MenuEntry("Recording", () => ShowHotPanel("hardware.audio.recording")));
		hardware.Items.Add(audio);

		view.Items.Add(serviceViewsMenu);
		view.Items.Add(panelsMenu);

		var restartShells = MenuEntry("Restart all Shells (rebuilds them)", () => RestartAllShellsAsync().Forget("Restarting the Shells"));
		ToolTipService.SetToolTip(restartShells,
			"Stops every command window's Shell, then starts each again in its folder: rebuilt (Shell, Core, services) " +
			"and with Windows' environment variables as they are now. The GUI keeps running.");
		view.Items.Add(restartShells);

		view.Items.Add(new MenuFlyoutSeparator());
		view.Items.Add(MenuEntry("Settings", () => ShowTool(PanelKinds.Settings)));
		view.Items.Add(MenuEntry("Edit theme file", () =>
			Task.Run(() => PlatformShell.OpenPath(GuiStore.StyleFile)).Forget("Opening theme.json")));
		view.Items.Add(new MenuFlyoutSeparator());

		var saveState = MenuEntry("Save app state (for debugging)", () => {
			SaveAppState("saved from the View menu");
			Diagnostics.ShowAsync("App state saved", $"Everything the GUI holds right now is in\n{StateDump.OutputFile}\n\nAsk Claude to read it.").Forget();
		});
		ToolTipService.SetToolTip(saveState, "Writes the whole state of every window and panel to app-state.json.");
		view.Items.Add(saveState);

		FillServiceViewsMenu();

		var menu = new MenuBar();
		menu.Items.Add(file);
		menu.Items.Add(view);
		menu.Items.Add(hardware);
		return menu;
	}

	private static MenuFlyoutItem MenuEntry(string text, Action action) {
		var item = new MenuFlyoutItem { Text = text };
		item.Click += (_, _) => action();
		return item;
	}

	private void WithActive(Action<CommandPanel> action) {
		if (ActiveCommandPanel is { } panel) {
			action(panel);
		}
	}

	// Kept current as command windows come, go, get focus or change state,
	// since a sub-menu has no "about to open" moment to fill it in.
	private void FillServiceViewsMenu() {
		serviceViewsMenu.Items.Clear();

		if (ActiveCommandPanel is not { } owner) {
			serviceViewsMenu.Items.Add(new MenuFlyoutItem { Text = "Open a command window first", IsEnabled = false });
			return;
		}

		var views = owner.Session.IsReady ? owner.Session.State?.Views ?? [] : [];

		if (views.Count == 0) {
			serviceViewsMenu.Items.Add(new MenuFlyoutItem {
				Text = owner.Session.IsReady ? "No service views" : "Waiting for the Shell…",
				IsEnabled = false
			});
		}

		foreach (var info in views) {
			var item = MenuEntry(info.Title, () => OpenServiceView(owner, info.Id, info.Title));
			ToolTipService.SetToolTip(item, $"{info.Description} (Shell: {owner.Title})");
			serviceViewsMenu.Items.Add(item);
		}
	}

	// Whatever the Panels project offers right now, plus a manual rebuild.
	private void FillPanelsMenu() {
		panelsMenu.Items.Clear();

		// Not the ones only shown inside something else (a command window's).
		foreach (var info in hotPanels.Panels.Where(info => info.Listed).OrderBy(info => info.Title, StringComparer.CurrentCultureIgnoreCase)) {
			panelsMenu.Items.Add(MenuEntry(info.Title, () => ShowHotPanel(info.Id)));
		}

		if (hotPanels.Panels.Count == 0) {
			panelsMenu.Items.Add(new MenuFlyoutItem {
				Text = hotPanels.IsBuilding ? "Building panels…" : "No panels yet",
				IsEnabled = false
			});
		}

		panelsMenu.Items.Add(new MenuFlyoutSeparator());

		var rebuild = MenuEntry(hotPanels.IsBuilding ? "Rebuilding…" : "Rebuild panels", () => hotPanels.RebuildAllAsync().Forget("Rebuilding panels"));
		rebuild.IsEnabled = !hotPanels.IsBuilding;
		panelsMenu.Items.Add(rebuild);

		// The tab bar (Alexander.Gui.Chrome) reloads on its own like the panels; when it won't build, why is
		// on this entry's tooltip (and under hotChrome in the state snapshot), and the last good one stays.
		var rebuildBar = MenuEntry(
			hotChrome.IsBuilding ? "Rebuilding tab bar…" : hotChrome.Error is null ? "Rebuild tab bar" : "Rebuild tab bar (the last build failed)",
			() => hotChrome.RebuildAsync().Forget("Rebuilding the tab bar"));
		rebuildBar.IsEnabled = !hotChrome.IsBuilding;
		ToolTipService.SetToolTip(rebuildBar, hotChrome.Error ?? (hotChrome.Factory is null ? "No tab bar loaded: the plain tabs are showing." : "The tab bar is loaded; this builds it again."));
		panelsMenu.Items.Add(rebuildBar);

		// The whole GUI, for what a panel rebuild can't reach (Abstractions).
		var restart = MenuEntry("Rebuild and restart GUI", () => RestartWithRebuildAsync(hotPanels.InterfaceChangedSinceStart()).Forget("Restarting"));
		restart.IsEnabled = GuiRestart.Unavailable is null && !shuttingDown;
		ToolTipService.SetToolTip(restart, GuiRestart.Unavailable ?? "Saves the layout, closes, rebuilds the GUI with dotnet build, and opens it again.");
		panelsMenu.Items.Add(restart);
	}

	// UI thread. Never throws: a snapshot that fails is only logged.
	private void SaveAppState(string reason) {
		try {
			StateDump.Save(this, reason);
		}
		catch (Exception exception) {
			Diagnostics.Report("Saving the app state", exception, quiet: true);
		}
	}

	// Asks once per change, and restarts by itself after a countdown - but
	// only once the sources have stopped changing and a trial build of the
	// whole GUI works, so it never closes for files that are halfway through
	// an edit. A trial that fails leaves the GUI running, shows the errors on
	// the panels, and the next save tries again. Saving during the countdown
	// starts the check over. Not again for a change you said "Not now" to, or
	// one whose rebuild already failed with nothing saved since (that would
	// loop) - the menu item is there for those.
	private async Task OfferRestartAsync(InterfaceChange change) {
		await restartBlocker.Task;

		if (offeringRestart || shuttingDown || GuiRestart.Unavailable is not null
			|| declinedRestartFor >= change.SavedUtc
			|| lastRestart is { Succeeded: false, AttemptedForUtc: { } failedFor } failed
				&& failedFor >= change.SavedUtc
				&& GuiRestart.NewestSourceUtc() <= failed.StartedUtc) {
			return;
		}

		offeringRestart = true;

		try {
			while (!shuttingDown) {
				await WaitForSourcesToSettleAsync();

				var checkedFrom = GuiRestart.NewestSourceUtc();

				// Quietly: you may still be editing. The panels show why.
				if (!(await TrialBuildAsync(CancellationToken.None)).Succeeded) {
					return;
				}

				// Saved again while it was building: check that version instead.
				if (GuiRestart.NewestSourceUtc() > checkedFrom) {
					continue;
				}

				switch (await CountdownAsync(change, checkedFrom)) {
					case RestartAnswer.Restart:
						await RestartWithRebuildAsync(change, alreadyChecked: true);
						return;

					case RestartAnswer.NotNow:
						declinedRestartFor = change.SavedUtc;
						return;
				}

				// RestartAnswer.SourcesChanged: round again.
			}
		}
		finally {
			offeringRestart = false;
		}
	}

	private enum RestartAnswer { Restart, NotNow, SourcesChanged }
}
