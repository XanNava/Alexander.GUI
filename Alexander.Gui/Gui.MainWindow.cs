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
internal sealed class MainWindow : IWorkbench {
	private readonly Window window = new() { Title = "Alexander" };
	private readonly Grid root = new();
	private readonly DockManager dock;
	private readonly MenuFlyoutSubItem serviceViewsMenu = new() { Text = "Service views" };
	private readonly MenuFlyoutSubItem panelsMenu = new() { Text = "Panels" };

	private readonly StyleWatcher styleWatcher;

	// Hot-loaded panels (Alexander.Gui.Panels): visuals and logic reload while running.
	private readonly PanelCatalog hotPanels = new(BuildDefaults.PanelsProject);

	// The phone app's gateway (stable) and its link to the hot PhoneApi; see Gui.Phone.Wiring.cs.
	private PhoneWiring? phone;

	private CommandPanel? lastActive;
	private bool layoutBuilt;
	private bool starting;

	// Sleep mode by itself: the last time the user typed, clicked, scrolled or moved the mouse in
	// Alexander, and whether the sleep now on is an automatic one (input ends it; see CheckAutoSleep).
	private ToggleButton? sleepButton;
	private RecordButton? recordButton;   // Record, left of the sleep button
	private DateTimeOffset lastInput = DateTimeOffset.Now;
	private bool autoSleeping;
	private bool resetLayout;
	private bool shuttingDown;
	private bool readyToClose;

	// Restarting to load a changed panel interface.
	private readonly TaskCompletionSource restartBlocker = new();   // set once the window can show dialogs
	private readonly RestartResult? lastRestart;
	private DateTime? declinedRestartFor;
	private bool offeringRestart;
	private bool restartAfterShutdown;
	private InterfaceChange? restartFor;

	private readonly StateRequests stateRequests;
	private readonly RestartRequests restartRequests;   // restart-request: Rebuild and restart GUI from outside
	private readonly LinkServer link;                   // link-request: other programs' keys, and the port they talk to
	private DateTime lastProblemSnapshot;

	// Restarting the Shells when their sources change (ShellUpdates).
	private readonly ShellUpdates shellUpdates = new();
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
	private readonly Dictionary<string, DateTimeOffset> refreshedAt = new(StringComparer.Ordinal);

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

		var rebuild = MenuEntry(hotPanels.IsBuilding ? "Rebuilding…" : "Rebuild panels", () => hotPanels.RebuildAsync().Forget("Rebuilding panels"));
		rebuild.IsEnabled = !hotPanels.IsBuilding;
		panelsMenu.Items.Add(rebuild);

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

	// --- restarting for a changed panel interface ---------------------------

	// How long the sources must sit unchanged before a restart builds them:
	// a change is usually several files saved one after another.
	private static readonly TimeSpan SourcesSettle = TimeSpan.FromSeconds(5);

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

	private async Task<RestartAnswer> CountdownAsync(InterfaceChange change, DateTime checkedFrom) {
		const int seconds = 10;
		var left = seconds;
		var text = new TextBlock { TextWrapping = TextWrapping.Wrap };

		void Describe() => text.Text =
			$"{change.File} (part of the shared panel interface) changed after Alexander started, so the panels can't be rebuilt until the GUI is. "
			+ "A trial build of the GUI with the change worked.\n\n"
			+ $"Alexander will save your layout, close, rebuild and open again in {left} s. "
			+ "Running commands and workers will stop; your windows come back as they are.";

		Describe();

		var dialog = new ContentDialog {
			Title = "Restart to load the panel changes",
			Content = text,
			PrimaryButtonText = "Restart now",
			CloseButtonText = "Not now",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = root.XamlRoot
		};

		var timedOut = false;
		var changed = false;
		var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

		timer.Tick += (_, _) => {
			if (GuiRestart.NewestSourceUtc() > checkedFrom) {
				timer.Stop();
				changed = true;
				dialog.Hide();
				return;
			}

			left--;
			Describe();

			if (left <= 0) {
				timer.Stop();
				timedOut = true;
				dialog.Hide();
			}
		};

		dialog.Opened += (_, _) => timer.Start();
		var answer = await Diagnostics.ShowDialogAsync(dialog);
		timer.Stop();

		return changed ? RestartAnswer.SourcesChanged
			: answer == ContentDialogResult.Primary || timedOut ? RestartAnswer.Restart
			: RestartAnswer.NotNow;
	}

	private static async Task WaitForSourcesToSettleAsync() {
		while (DateTime.UtcNow - await Task.Run(GuiRestart.NewestSourceUtc) < SourcesSettle) {
			await Task.Delay(TimeSpan.FromSeconds(1));
		}
	}

	// Builds the whole GUI into a scratch folder (GuiRestart.TrialBuildAsync).
	// A failure's errors are also shown on the panels until a build works.
	// Throws OperationCanceledException when cancelled.
	private async Task<(bool Succeeded, string Errors)> TrialBuildAsync(CancellationToken cancellation) {
		(bool Succeeded, string Errors) result;

		try {
			result = await hotPanels.WhileNotBuildingAsync(() => Task.Run(() => GuiRestart.TrialBuildAsync(cancellation), cancellation));
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) {
			result = (false, $"Couldn't run the trial build: {exception.Message}");
		}

		hotPanels.SetRestartProblem(result.Succeeded ? null : result.Errors);
		return result;
	}

	private static void ShowTrialFailure(string errors) {
		Diagnostics.ShowAsync(
			"The GUI doesn't build",
			$"Alexander is still running and wasn't closed - a trial build of the GUI failed:\n\n{errors}\n\nFix the errors, then use View > Panels > Rebuild and restart GUI.")
			.Forget("Showing the build errors");
	}

	// From the menu: checks the GUI builds first (with a dialog to wait in),
	// and stays open, showing the errors, when it doesn't.
	private async Task RestartWithRebuildAsync(InterfaceChange? change, bool alreadyChecked = false) {
		if (GuiRestart.Unavailable is { } reason) {
			await Diagnostics.ShowAsync("Rebuild and restart", reason);
			return;
		}

		if (!alreadyChecked && !await CheckWithProgressAsync()) {
			return;
		}

		// Normally: the new GUI starts first, and this one closes only once it says it's up.
		if (GuiHandover.BuiltExe is not null) {
			await HandOverAsync();
			return;
		}

		restartAfterShutdown = true;
		restartFor = change;
		await ShutdownAsync();
	}

	// Set while a new GUI is starting: no second restart meanwhile.
	private bool handingOver;

	// Set once the new GUI is up: closing doesn't save the layout over its.
	private bool handedOver;

	// Saves the layout, starts the new GUI (from the trial build) and waits
	// for it to say it's up; then closes. Still no answer after
	// GuiHandover.Timeout (or it closed): this one stays open and usable.
	private async Task HandOverAsync() {
		if (handingOver || shuttingDown) {
			return;
		}

		handingOver = true;
		var title = window.Title;

		try {
			try {
				await SaveAllAsync();
			}
			catch (Exception exception) {
				Diagnostics.Report("Saving the layout", exception, quiet: true);
			}

			window.Title = "Alexander - starting the new window…";
			RestartRequests.Say($"starting the new GUI from {GuiHandover.NextBuildFolder} - this one stays open until it answers");

			var (ok, message, processId) = await GuiHandover.StartAndWaitAsync(GuiHandover.Timeout, CancellationToken.None);

			if (ok) {
				RestartRequests.Say($"restarted: handed over to process {processId} ({message})");
				handedOver = true;
				await ShutdownAsync();
				return;
			}

			window.Title = title;
			RestartRequests.Say($"not restarted: {message} - this GUI stays open");
			Diagnostics.ShowAsync(
				"The new window didn't start",
				$"Alexander tried to open the rebuilt GUI before closing this one, but {message}.\n\nThis window stays open - nothing was lost. Try again from View > Panels > Rebuild and restart GUI.")
				.Forget("Reporting the restart");
		}
		finally {
			handingOver = false;
		}
	}

	private async Task<bool> CheckWithProgressAsync() {
		using var cancel = new CancellationTokenSource();

		var dialog = new ContentDialog {
			Title = "Rebuild and restart",
			Content = new StackPanel {
				Spacing = 12,
				Children = {
					// A bar, not a ProgressRing: the ring needs Lottie (a Uno feature this project doesn't use) and
					// draws as an "unsupported control" box instead.
					new ProgressBar { IsIndeterminate = true, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch },
					new TextBlock {
						Text = "Checking that the GUI builds before closing it. Alexander keeps running if it doesn't.",
						TextWrapping = TextWrapping.Wrap
					}
				}
			},
			CloseButtonText = "Cancel",
			XamlRoot = root.XamlRoot
		};

		var build = TrialBuildAsync(cancel.Token);

		// Closes the dialog when the build ends - also if it ended before
		// the dialog got to open.
		dialog.Opened += (_, _) => {
			if (build.IsCompleted) {
				dialog.Hide();
			}
		};

		_ = build.ContinueWith(_ => UiThread.Post(dialog.Hide), TaskScheduler.Default);

		var cancelled = false;
		dialog.CloseButtonClick += (_, _) => cancelled = true;
		await Diagnostics.ShowDialogAsync(dialog);

		// "Cancel": stop the build and stay as we are, even if it had just finished.
		if (cancelled) {
			cancel.Cancel();
		}

		try {
			var (succeeded, errors) = await build;

			if (cancelled) {
				lastCheckProblem = "cancelled";
				return false;
			}

			if (!succeeded) {
				lastCheckProblem = $"the GUI doesn't build:{Environment.NewLine}{errors}";
				ShowTrialFailure(errors);
			}

			return succeeded;
		}
		catch (OperationCanceledException) {
			lastCheckProblem = "cancelled";
			return false;
		}
	}

	// Why the last CheckWithProgressAsync said no (for restart-status.txt).
	private string? lastCheckProblem;

	// restart-request (RestartRequests): the menu's Rebuild and restart GUI,
	// saying how it went in restart-status.txt.
	private async Task RestartOnRequestAsync(string reason) {
		if (shuttingDown || offeringRestart || handingOver) {
			RestartRequests.Say("not restarted: already closing, restarting or offering to restart");
			return;
		}

		if (GuiRestart.Unavailable is { } why) {
			RestartRequests.Say($"not restarted: {why}");
			return;
		}

		RestartRequests.Say($"checking that the GUI builds ({reason})");
		lastCheckProblem = null;

		if (!await CheckWithProgressAsync()) {
			RestartRequests.Say($"not restarted: {lastCheckProblem ?? "the check stopped"}");
			return;
		}

		RestartRequests.Say("restarting");
		await RestartWithRebuildAsync(hotPanels.InterfaceChangedSinceStart(), alreadyChecked: true);
	}

	// After a relaunch: a failed rebuild is worth seeing (this is still the
	// old GUI); a good one needs no message.
	private void ReportLastRestart() {
		if (lastRestart is not { Succeeded: false } failed) {
			return;
		}

		// Just the compiler errors when there are some, else the end of it all.
		var shown = DotnetBuild.Errors(failed.Output, GuiRestart.SourceRoot, limit: 12);

		Diagnostics.ShowAsync(
			"Rebuilding the GUI failed",
			$"Alexander reopened without the changes - this is the previous build.\n\n{shown}\n\nFix the errors, then use View > Panels > Rebuild and restart GUI.")
			.Forget("Reporting the rebuild");
	}

	// A file to the service that handles its extension (the registry is the
	// panels' [Panel(Documents = ...)]): that service's window for the file is
	// brought forward, or a new one opens in its group of tabs.
	public bool OpenDocument(string path) {
		string full;

		try {
			full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			return false;
		}

		if (hotPanels.FindDocumentHandler(full) is not { } service) {
			return false;
		}

		var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
		var windows = dock.Panels.OfType<HotPanel>().Where(panel => string.Equals(panel.Id, service.Id, StringComparison.OrdinalIgnoreCase)).ToList();

		if (windows.FirstOrDefault(panel => string.Equals(panel.DocumentPath, full, comparison)) is { } open) {
			dock.Activate(open);
			return true;
		}

		var panelForFile = new HotPanel(this, hotPanels, service.Id, restore: null, documentPath: full);
		dock.AddToService(panelForFile, windows.LastOrDefault(), service.Title);
		return true;
	}

	// One of each: showing it again brings the open one forward.
	public void ShowHotPanel(string id) {
		var existing = dock.Panels.OfType<HotPanel>().FirstOrDefault(panel => string.Equals(panel.Id, id, StringComparison.OrdinalIgnoreCase));

		if (existing is not null) {
			dock.Activate(existing);
			return;
		}

		var panel = new HotPanel(this, hotPanels, id, restore: null);
		var info = hotPanels.Find(id);

		if (!panel.IsTool) {
			dock.AddDocument(panel);
			return;
		}

		// [Panel(Below = ...)]: under that panel when it's open.
		var above = info?.Below is { } below
			? dock.Panels.OfType<HotPanel>().FirstOrDefault(open => string.Equals(open.Id, below, StringComparison.OrdinalIgnoreCase))
			: null;

		if (above is not null) {
			dock.AddBeside(panel, above, DockZone.Bottom);
			return;
		}

		dock.AddTool(panel, info?.Dock?.ToLowerInvariant() switch {
			"left" => DockZone.Left,
			"bottom" => DockZone.Bottom,
			_ => DockZone.Right
		});
	}

	// Every Shell stops before any starts: they all run from one build
	// output, which "dotnet run" can't rebuild while one still uses it. The
	// starts then queue (one build at a time) and each window goes back to
	// its folder and layer, keeping its output.
	private async Task RestartAllShellsAsync() {
		var panels = CommandPanels;

		if (panels.Count == 0) {
			await Diagnostics.ShowAsync("Restart all Shells", "There are no command windows open.");
			return;
		}

		await Task.WhenAll(panels.Select(panel => panel.StopForRestartAsync()));

		foreach (var panel in panels) {
			panel.Start();
		}
	}

	// --- restarting the Shells for their own changes ---------------------------

	// A source of the Shell's (Core, a service, the Shell, Hosting, Contracts)
	// was saved. Once saving stops, a trial build checks it - quietly: a
	// change that doesn't build yet is just reported, once, in the command
	// windows, and the Shells keep running. One that builds waits until
	// nothing is running (no command, no worker or AI step), then counts
	// down and restarts every Shell - rebuilt, in their folders, keeping
	// their output. Not again for a change you said "Not now" to; saving
	// again starts the check over.
	private async Task OfferShellRestartAsync() {
		await restartBlocker.Task;

		if (offeringShellRestart || shuttingDown || offeringRestart) {
			return;
		}

		offeringShellRestart = true;

		try {
			while (!shuttingDown) {
				// Wait for saving to stop.
				while (DateTime.UtcNow - (await Task.Run(ShellUpdates.NewestSource)).SavedUtc < SourcesSettle) {
					await Task.Delay(TimeSpan.FromSeconds(1));
				}

				var (changedUtc, changedFile) = await Task.Run(ShellUpdates.NewestSource);

				// Every Shell already has it (started after the save), or you said not now.
				if (!CommandPanels.Any(panel => panel.Session.StartedUtc is not { } started || started < changedUtc)
					|| declinedShellRestartFor >= changedUtc) {
					return;
				}

				var (succeeded, errors) = await ShellUpdates.TrialBuildAsync(CancellationToken.None);

				// Saved again while it was building: check that version instead.
				if ((await Task.Run(ShellUpdates.NewestSource)).SavedUtc > changedUtc) {
					continue;
				}

				if (!succeeded) {
					if (reportedShellBuildFailureFor != changedUtc) {
						reportedShellBuildFailureFor = changedUtc;
						ReportToShells($"The Shell's code changed ({Path.GetFileName(changedFile)}) but doesn't build yet - the Shells keep running the version they have:\n{errors}", isError: true);
					}

					return;
				}

				// Nothing must be cut short: wait for commands and workers to finish.
				if (ShellsBusy()) {
					if (reportedShellWaitFor != changedUtc) {
						reportedShellWaitFor = changedUtc;
						ReportToShells($"The Shell's code changed ({Path.GetFileName(changedFile)}) and builds - the Shells restart to load it once nothing is running.");
					}

					while (ShellsBusy() && !shuttingDown) {
						await Task.Delay(TimeSpan.FromSeconds(2));
					}

					// Changed meanwhile? Check the new version.
					if ((await Task.Run(ShellUpdates.NewestSource)).SavedUtc > changedUtc) {
						continue;
					}
				}

				switch (await ShellCountdownAsync(changedFile, changedUtc)) {
					case RestartAnswer.Restart:
						await RestartAllShellsAsync();
						return;

					case RestartAnswer.NotNow:
						declinedShellRestartFor = changedUtc;
						ReportToShells("Not restarted: View > Restart all Shells loads the change when you're ready.");
						return;
				}

				// RestartAnswer.SourcesChanged: round again.
			}
		}
		finally {
			offeringShellRestart = false;
		}
	}

	// A command running in any window, or a worker (or its AI step) running.
	private bool ShellsBusy() {
		return CommandPanels.Any(panel => panel.IsBusy)
			|| hotPanels.Shared.TryRead("workers.activity", out var activity) && activity is System.Collections.ICollection { Count: > 0 };
	}

	private void ReportToShells(string text, bool isError = false) {
		foreach (var panel in CommandPanels) {
			panel.Report(text, isError);
		}
	}

	private async Task<RestartAnswer> ShellCountdownAsync(string? changedFile, DateTime checkedFrom) {
		const int seconds = 10;
		var left = seconds;
		var count = CommandPanels.Count;
		var text = new TextBlock { TextWrapping = TextWrapping.Wrap };

		void Describe() => text.Text =
			$"{Path.GetFileName(changedFile)} (the Shell's own code) changed after the Shells started, and a trial build with the change worked.\n\n"
			+ $"Alexander will restart {(count == 1 ? "the Shell" : $"all {count} Shells")} in {left} s to load it: each is rebuilt and goes back to its folder, keeping its output. "
			+ "Nothing is running now, so nothing is cut short. The GUI stays open.";

		Describe();

		var dialog = new ContentDialog {
			Title = "Restart the Shells to load the changes",
			Content = text,
			PrimaryButtonText = "Restart now",
			CloseButtonText = "Not now",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = root.XamlRoot
		};

		var timedOut = false;
		var changed = false;
		var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

		timer.Tick += (_, _) => {
			// Saved again, or something started running: not now - look again.
			if (ShellUpdates.NewestSource().SavedUtc > checkedFrom || ShellsBusy()) {
				timer.Stop();
				changed = true;
				dialog.Hide();
				return;
			}

			left--;
			Describe();

			if (left <= 0) {
				timer.Stop();
				timedOut = true;
				dialog.Hide();
			}
		};

		dialog.Opened += (_, _) => timer.Start();
		var answer = await Diagnostics.ShowDialogAsync(dialog);
		timer.Stop();

		return changed ? RestartAnswer.SourcesChanged
			: answer == ContentDialogResult.Primary || timedOut ? RestartAnswer.Restart
			: RestartAnswer.NotNow;
	}

	private void RaiseCommandPanelsChanged() {
		FillServiceViewsMenu();
		CommandPanelsChanged?.Invoke();
	}

	// The real console Shell in its own terminal window (not host mode),
	// for when you want the terminal itself.
	private void OpenConsoleShell() {
		if (Settings.EffectiveShellPath is not { } shellPath) {
			Diagnostics.ShowAsync("Open console Shell", "No Shell is configured. Set its path in Settings.").Forget();
			return;
		}

		var folder = ActiveCommandPanel?.Session.State?.Folder is { Length: > 0 } current
			? current
			: Environment.CurrentDirectory;

		var (fileName, arguments) = Path.GetExtension(shellPath).ToLowerInvariant() switch {
			".csproj" => ("dotnet", new[] { "run", "--project", shellPath }),
			".dll" => ("dotnet", new[] { shellPath }),
			_ => (shellPath, Array.Empty<string>())
		};

		Task.Run(() => PlatformShell.OpenInTerminal(fileName, arguments, folder)).Forget("Opening the console Shell");
	}

	// --- layout ----------------------------------------------------------

	private void BuildLayout() {
		var restored = false;

		if (Settings.RestoreLayout && State.Layout is { } layout && State.Panels.Count > 0) {
			try {
				restored = RestoreLayout(layout);
			}
			catch (Exception exception) {
				Diagnostics.Report("Restoring the saved layout", exception);
			}
		}

		if (!restored) {
			dock.BuildDefault(
				new HotPanel(this, hotPanels, HotPanelIds.Folders, restore: null),
				new HotPanel(this, hotPanels, HotPanelIds.Files, restore: null));
		}

		if (CommandPanels.Count == 0) {
			OpenCommandWindow();
		}
	}

	private bool RestoreLayout(DockLayoutState layout) {
		var saved = State.Panels
			.Where(panel => panel.ContentId.Length > 0)
			.GroupBy(panel => panel.ContentId)
			.ToDictionary(group => group.Key, group => group.First());

		// Command windows first, so service views can attach to their
		// owner while the layout is rebuilt. (Their Shells start after.)
		var commands = saved.Values
			.Where(panel => panel.Kind == PanelKinds.Command)
			.Select(panel => new CommandPanel(this, panel, folder: null))
			.ToDictionary(panel => panel.ContentId);

		IPanel? Resolve(string id) {
			if (!saved.TryGetValue(id, out var panelState)) {
				return null;
			}

			return panelState.Kind switch {
				PanelKinds.Command => commands.GetValueOrDefault(id),
				PanelKinds.Explorer => new HotPanel(this, hotPanels, HotPanelIds.Folders, panelState),
				PanelKinds.Files => new HotPanel(this, hotPanels, HotPanelIds.Files, panelState),
				PanelKinds.Settings => new SettingsPanel(this, panelState),
				PanelKinds.Hot when panelState.ViewId is { } panelId => new HotPanel(this, hotPanels, panelId, panelState),

				// Opens once its owner's Shell is ready, and waits (open) while
				// it isn't. Its command window gone from the saved ones: the
				// first that is there draws it instead.
				PanelKinds.View when panelState.ViewId is { } viewId
					&& (commands.GetValueOrDefault(panelState.OwnerId ?? "") ?? commands.Values.FirstOrDefault()) is { } owner =>
					new ServiceViewPanel(this, owner, viewId, panelState.Title, panelState.ContentId),

				_ => null
			};
		}

		var placed = dock.Restore(layout, Resolve);

		// A command window that didn't make it into the layout still gets a tab.
		foreach (var command in commands.Values.Where(command => !placed.Contains(command))) {
			dock.AddDocument(command);
		}

		// Shells start one at a time (ShellSession queues them), so each
		// builds Core without competing with the others.
		foreach (var command in commands.Values) {
			command.Start();
		}

		RaiseCommandPanelsChanged();
		return dock.Panels.Any();
	}

	// Settings is a single-instance tool panel; Folders and Files are hot panels.
	private void ShowTool(string kind) {
		if (kind == PanelKinds.Explorer) {
			ShowHotPanel(HotPanelIds.Folders);
			return;
		}

		if (kind == PanelKinds.Files) {
			ShowHotPanel(HotPanelIds.Files);
			return;
		}

		if (dock.Panels.OfType<SettingsPanel>().FirstOrDefault() is { } existing) {
			dock.Activate(existing);
			return;
		}

		dock.AddTool(new SettingsPanel(this, restore: null), DockZone.Right);
	}

	private void OnPanelClosed(IPanel panel) {
		if (panel is CommandPanel command) {
			if (lastActive == command) {
				lastActive = null;
			}

			// A view can't outlive the Shell it draws from.
			CloseViewsOf(command);
			RaiseCommandPanelsChanged();
		}

		// Stopping a Shell can take a moment; never wait for it here.
		panel.DisposeAsync().AsTask().Forget($"Closing '{panel.Title}'");
	}

	// --- theme and shutdown ----------------------------------------------

	private void ApplyTheme() {
		root.RequestedTheme = Theme.ElementTheme;
		root.Background = Theme.Background;
		ApplyBackdrop();
		ApplyGlassLayer();
	}

	private string? appliedBackdrop;

	private readonly Grid glass = new();
	private readonly Border glassTint = new();
	private readonly Image glassGrain = new();

	// Fine grey noise, stretched over the window (soft, so it reads as grain / dithering).
	private static Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap MakeGrain() {
		const int size = 256;
		var bitmap = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(size, size);
		var bytes = new byte[size * size * 4];
		var random = new Random(7);

		for (var index = 0; index < size * size; index++) {
			var value = (byte)random.Next(256);
			bytes[index * 4] = value;
			bytes[index * 4 + 1] = value;
			bytes[index * 4 + 2] = value;
			bytes[index * 4 + 3] = 255;
		}

		using (var stream = bitmap.PixelBuffer.AsStream()) {
			stream.Write(bytes, 0, bytes.Length);
		}

		bitmap.Invalidate();
		return bitmap;
	}

	// Diffuse 0 - 1 (with a backdrop on): a fine grain behind the panels at up to 8%, and with
	// the theme colour behind the panels at up to 35%. 0 adds nothing.
	private void ApplyGlassLayer() {
		var amount = Settings.Backdrop == "none" ? 0 : Settings.Diffuse;
		glass.Visibility = amount > 0 ? Visibility.Visible : Visibility.Collapsed;
		glassGrain.Opacity = amount * 0.08;
		var frost = Theme.View.Background;
		glassTint.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb((byte)Math.Round(255 * 0.35 * amount), frost.R, frost.G, frost.B));

	}

	// The window's see-through look (Settings.Backdrop): Mica or acrylic behind
	// the panels, whose backgrounds are made see-through by Settings.Opacity
	// (GuiTheme). Windows 11; elsewhere it's ignored. Only touched when it changes.
	private void ApplyBackdrop() {
		if (appliedBackdrop == Settings.Backdrop) {
			return;
		}

		try {
			window.SystemBackdrop = Settings.Backdrop switch {
				"mica" => new Microsoft.UI.Xaml.Media.MicaBackdrop(),
				"acrylic" => new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop(),
				"clear" => new ClearAcrylicBackdrop(),
				_ => null
			};

			appliedBackdrop = Settings.Backdrop;
		}
		catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException) {
			appliedBackdrop = Settings.Backdrop;
		}
	}

	// Snapshots on the UI thread (it reads controls), writes asynchronously.
	private async Task SaveAllAsync() {
		// Closed before the layout was built (the license notice, a failed start): nothing to
		// save, and saving the empty dock would wipe the real layout.
		if (!layoutBuilt) {
			return;
		}

		var bounds = window.Bounds;

		if (bounds.Width > 0 && bounds.Height > 0) {
			State.Window = new WindowPlacement { Width = bounds.Width, Height = bounds.Height };
		}

		// Each panel says how it's saved (IPanelSaving).
		State.Panels = dock.Panels.Where(panel => panel.IsSaved).Select(panel => panel.Capture()).ToList();
		State.Layout = resetLayout ? null : dock.Capture();

		await GuiStore.SaveStateAsync(State);
	}

	// Saves state, then asks every Shell to stop (each disposes Core and
	// its services cleanly) - views first, then all Shells in parallel -
	// and only then exits. The window stays responsive throughout.
	private async Task ShutdownAsync() {
		if (shuttingDown) {
			return;
		}

		shuttingDown = true;
		window.Title = "Alexander - closing…";
		autoRefresh.Stop();
		UsageLog.Beat(final: true);

		// A recording still running is finished (its playlist closed) before the window goes - but not waited for long.
		if (recordButton is { IsRecording: true } recording) {
			await Task.WhenAny(recording.StopAsync(), Task.Delay(TimeSpan.FromSeconds(10)));
		}

		styleWatcher.Dispose();
		stateRequests.Dispose();
		restartRequests.Dispose();
		phone?.Dispose();
		link.Dispose();
		shellUpdates.Dispose();
		hotPanels.Dispose();

		// Handed over: the new GUI has the layout (saved before it started), and may have changed it since.
		if (!handedOver) {
			try {
				await SaveAllAsync();
			}
			catch (Exception exception) {
				Diagnostics.Report("Saving the layout", exception, quiet: true);
			}
		}

		var panels = dock.Panels.ToList();
		dock.CloseFloatingWindows();

		await DisposeAllAsync(panels.Where(panel => panel is not CommandPanel));
		await DisposeAllAsync(panels.OfType<CommandPanel>());

		// Last of all: the helper waits for this process to end, then builds.
		if (restartAfterShutdown) {
			try {
				GuiRestart.Launch(restartFor);
			}
			catch (Exception exception) {
				Diagnostics.Report("Starting the rebuild", exception, quiet: true);
			}
		}

		readyToClose = true;
		Application.Current.Exit();
	}

	private static async Task DisposeAllAsync(IEnumerable<IPanel> panels) {
		await Task.WhenAll(panels.Select(async panel => {
			try {
				await panel.DisposeAsync();
			}
			catch (Exception exception) {
				Diagnostics.Report($"Closing '{panel.Title}'", exception, quiet: true);
			}
		}));
	}
}
