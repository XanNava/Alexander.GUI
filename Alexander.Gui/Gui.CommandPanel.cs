using Alexander.Gui.Panels;
using Alexander.Hosting;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Windows.ApplicationModel.DataTransfer;

using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace Alexander.Gui;

// A command window: the front end for one Shell process. The Shell does
// the work - builds and loads Core, runs commands, handles /rebuild - and
// this keeps what has to outlive any reload: the Shell session, the output
// so far, the command history, and the loading bar (while a Shell that is
// already running rebuilds / reloads Core the window is greyed out and takes no
// input: Gate). A Shell STARTING (the window opening, Restart) is not gated: the
// window shows at once and fills in as the Shell reports (its start-up lines, the
// panel's "…initializing" line), and what is typed meanwhile waits in RunAsync
// until the Shell is ready.
//
// What you see and type into is a hot panel (Alexander.Gui.Panels,
// Command/CommandWindowPanel - [Panel] id "command"), shown inside this
// one: it reads and drives this window through ICommandSession, so its
// look and behaviour reload while the GUI (and the Shell) keep running.
//
// Never blocks the UI thread: every Shell interaction is awaited, and
// output is passed on in batches at low priority so a flood of lines (a
// build log) can't starve typing.
internal sealed class CommandPanel : UserControl, IPanel, ICommandSession, IPanelTools, IGatedPanel, IOutputPanel {
	public const string ViewId = "command";

	private readonly IWorkbench workbench;
	private readonly Grid root = new();
	private readonly HotPanel view;
	private readonly PanelOutputPane outputPane;   // its output log (the terminal panel inside writes to it too)
	private readonly PanelLoadingLayer layer;
	private PanelGateLoad? coreLoad;   // open while the Shell starts or Core builds / loads
	private bool coreFailed;   // the last build failed (until Core's ready again)

	// The output (oldest first, trimmed to the settings' limit), and lines
	// waiting to be passed on in the next batch.
	private readonly List<CommandLine> lines = [];
	private readonly List<CommandLine> pendingLines = [];
	private bool flushScheduled;

	private readonly List<string> history;

	private readonly string launchFolder;
	private string? restoreFolder;
	private string? restoreLayer;
	private string status = "Starting the Shell…";
	private int running;
	private bool disposed;

	public CommandPanel(IWorkbench workbench, PanelState? restore, string? folder) {
		this.workbench = workbench;

		ContentId = restore?.ContentId ?? $"{PanelKinds.Command}:{Guid.NewGuid():N}";
		history = restore?.History.ToList() ?? [];
		restoreFolder = folder ?? restore?.Folder;
		restoreLayer = restore?.Layer;

		launchFolder = workbench.Settings.StartFolder is { } start && Directory.Exists(start)
			? start
			: Environment.CurrentDirectory;

		Session = CreateSession();

		// Before the terminal panel inside is made: it asks for this window's output log as it attaches.
		outputPane = new PanelOutputPane(workbench, "output:" + ViewId);
		outputPane.OpenChanged += () => PanelTools.RaiseChanged(this);

		view = new HotPanel(workbench, workbench.HotPanels, ViewId, restore: null, owner: this, session: this);

		// The loading bar over the whole window while the Shell starts, or builds or loads Core
		// (starting up, /rebuild, or a saved source change). The terminal is in a control of its
		// own: disabling it while that goes on takes away the keyboard as well (the layer takes the
		// pointer). The terminal inside shares this gate, so its own loads show in this bar too.
		var contents = new UserControl {
			Content = view,
			IsTabStop = false,
			HorizontalContentAlignment = HorizontalAlignment.Stretch,
			VerticalContentAlignment = VerticalAlignment.Stretch
		};

		layer = new PanelLoadingLayer(Gate, contents);
		root.Children.Add(contents);
		root.Children.Add(layer);
		Content = outputPane.Wrap(root);

		ApplySettings(workbench.Settings, workbench.Theme);

		// A folder dropped anywhere on the window becomes a /cd.
		AllowDrop = true;
		DragOver += OnDragOver;
		Drop += OnDrop;

		GotFocus += (_, _) => workbench.PanelFocused(this);
	}

	public ShellSession Session { get; private set; }

	// What's loading in this window (the Shell, Core, the terminal's own loads) and whether it
	// takes user input (PanelGate). Commands sent by other panels (RunAsync) still go through.
	public PanelGate Gate { get; } = new();

	// A command is running in this window (a restart of its Shell waits).
	public bool IsBusy => running > 0;

	public string ContentId { get; }

	public FrameworkElement Element => this;

	public bool IsTool => false;

	// The tab's icon: the terminal panel's (inside it) - it gives its own, like its refresh and gear.
	public PanelTabIcon? TabIcon => view.TabIcon;

	// The tab bar's refresh and gear: the terminal panel's (inside it).
	public bool CanRefresh => view.CanRefresh;

	public bool IsRefreshing => view.IsRefreshing;

	public bool HasSettings => view.HasSettings;

	public bool SettingsOpen => view.SettingsOpen;

	public string SettingsScope => view.SettingsScope;

	// The output log every panel has: this window's, under the terminal.
	public bool HasOutput => true;

	public bool OutputOpen => outputPane.IsOpen;

	public PanelOutputPane OutputPane => outputPane;

	public void ToggleOutput() {
		outputPane.Toggle();
	}

	public void Refresh() {
		view.Refresh();
	}

	public void ToggleSettings() {
		view.ToggleSettings();
	}

	public string Title {
		get {
			var name = Session.State?.Prompt is { Length: > 0 } label ? label : "Command";
			return running > 0 || !Session.IsReady ? $"{name} …" : name;
		}
	}

	// Completes once the Shell is ready (or failed) and the window's
	// folder/layer have been restored.
	public Task Ready { get; private set; } = Task.CompletedTask;

	public void Start() {
		Ready = StartAsync();
		Ready.Forget("Starting a command window");
	}

	// Runs a command as if typed (echoed, added to the output). The Shell
	// runs one command at a time, so these queue there, not here.
	public async Task RunAsync(string text, bool echo = true) {
		// "--api-key" with no value: ask for it in a hidden box, so it never
		// goes on the command line, the echo or the history (SecretFlags).
		var sent = text;

		if (SecretFlags.NeedsPrompt(text)) {
			if (XamlRoot is null || await SecretFlags.AskAsync(XamlRoot, text) is not { } secret) {
				Append(EchoOf(text), CommandLineKind.Echo);
				Append("Cancelled - no key entered, nothing changed.", CommandLineKind.Notice);
				return;
			}

			sent = SecretFlags.Fill(text, secret);
		}

		// Its echo gets when it finished (CommandLine.Ended): how long it ran.
		var echoed = echo ? Append(EchoOf(text), CommandLineKind.Echo) : null;

		// Sent while the Shell is still starting: held until it's ready (and
		// back in its folder), then run - in the order they were typed. Start
		// itself only runs commands once the Shell is ready, so never waits here.
		if (!Session.IsReady && !Ready.IsCompleted) {
			Append("Waiting for the Shell to start - this runs once it's ready.", CommandLineKind.Notice);

			try {
				await Ready;
			}
			catch (Exception) {
				// Start reports its own failure; the check below says what's left.
			}
		}

		if (!Session.IsReady) {
			Append(
				Session.IsRunning ? "The Shell is still starting - try again in a moment." : "The Shell isn't running. Use Restart.",
				CommandLineKind.Notice);

			return;
		}

		running++;
		StateUpdated();

		try {
			var result = await Session.RunAsync(sent);

			if (!string.IsNullOrEmpty(result.Message)) {
				var isError = result.Failed || result.Message.StartsWith("Error:", StringComparison.Ordinal);
				Append(result.Message, isError ? CommandLineKind.Error : CommandLineKind.Notice);
			}

			// "rebuild" needs nothing here: the Shell rebuilds and reports
			// progress like it does at startup.
			if (result.Action == "exit") {
				workbench.ClosePanel(this);
			}
		}
		catch (OperationCanceledException) {
			// Closing.
		}
		catch (Exception exception) {
			Append($"Error: {exception.Message}", CommandLineKind.Error);
		}
		finally {
			running--;

			if (echoed is not null) {
				echoed.Ended = DateTimeOffset.Now;
			}

			StateUpdated();
		}
	}

	// A command as echoed in the output: "cmd> " marks it as one you (or a
	// panel) sent - the folder is in the header - with any --api-key hidden.
	private static string EchoOf(string text) {
		return $"cmd> {SecretFlags.Redact(text)}";
	}

	// What the folder explorer (and drag-and-drop) calls.
	public Task SetFolderAsync(string path) {
		return RunAsync($"/cd --path={CommandText.Quote(path)}");
	}

	public async Task RunInFolderAsync(string path, string command) {
		await SetFolderAsync(path);
		await RunAsync(command);
	}

	// Lines from outside the Shell (status messages from the GUI itself).
	public void Report(string text, bool isError = false) {
		Append(text, isError ? CommandLineKind.Error : CommandLineKind.Notice);
	}

	// Stops this window's Shell (if still running) and starts a fresh one
	// in the same folder and layer. The fresh one is rebuilt ("dotnet run")
	// and gets the Windows environment variables as they are now.
	public async Task RestartAsync() {
		await StopForRestartAsync();
		Start();
	}

	// The first half of a restart: remember where it was, stop the Shell.
	// Restart all Shells stops every one of them before any starts - they
	// share one build output, which can't be rebuilt while one still runs.
	public async Task StopForRestartAsync() {
		restoreFolder = Session.State?.Folder is { Length: > 0 } folder ? folder : restoreFolder;
		restoreLayer = Session.State?.Layer ?? restoreLayer;

		// Its service views stay open: they wait, and reopen on the new Shell
		// (ServiceViewPanel follows StateChanged).
		var old = Session;
		Session = CreateSession();
		status = "Restarting the Shell…";
		SetLoading(status);
		StateUpdated();

		await old.DisposeAsync();
		Append("— restarted —", CommandLineKind.Notice);
	}

	// Saved as: where its session was, and what was typed.
	public string SavedKind => PanelKinds.Command;

	public void SaveTo(PanelState saved) {
		var state = Session.State;
		saved.Folder = state?.Folder is { Length: > 0 } folder ? folder : restoreFolder;
		saved.Layer = state is not null ? state.Layer : restoreLayer;
		saved.History = history.TakeLast(workbench.Settings.HistorySize).ToList();
	}

	public void ApplySettings(GuiSettings settings, GuiTheme theme) {
		RequestedTheme = theme.ElementTheme;
		Background = theme.Background;
		layer.ApplyTheme(theme);
		outputPane.ApplyTheme();

		// The view recolours itself (IPanelHost.ThemeChanged).
		view.ApplySettings(settings, theme);

		// The Shell lays service views out with these.
		Session.SendInitAsync(workbench.Metrics, settings.Theme).Forget("Updating the Shell's theme");
	}

	public async ValueTask DisposeAsync() {
		disposed = true;
		SetLoading(null);
		await view.DisposeAsync();
		layer.Detach();
		await Session.DisposeAsync();
	}

	// --- ICommandSession: what the view reads and drives ----------------------

	public IReadOnlyList<CommandLine> Lines => lines;

	public event Action<IReadOnlyList<CommandLine>, int>? LinesAdded;

	public event Action? LinesCleared;

	public event Action? StateChanged;

	public void ClearLines() {
		lines.Clear();
		pendingLines.Clear();
		LinesCleared?.Invoke();
	}

	public string Header {
		get {
			var state = Session.State;
			var folder = state?.Folder is { Length: > 0 } current ? current : restoreFolder ?? launchFolder;
			var parts = new List<string> { folder };

			if (state?.Layer is { } layer) {
				parts.Add($"{layer} layer (/exit to leave)");
			}

			if (status.Length > 0) {
				parts.Add(status);
			}

			return string.Join("   ·   ", parts);
		}
	}

	public string Prompt => $"{Session.State?.Prompt ?? ""}>";

	public bool IsReady => Session.IsReady;

	public bool CanRestart => !(Session.IsRunning && Session.IsReady && status.Length == 0);

	public double OutputFontSize => workbench.Settings.FontSize;

	public string Draft { get; set; } = "";

	public IReadOnlyList<string> History => history;

	// Typed and Enter: remembered (a typed --api-key value as "(hidden)":
	// history is saved to disk), then run.
	public void Submit(string text) {
		text = text.Trim();

		if (text.Length == 0) {
			return;
		}

		var remembered = SecretFlags.Redact(text);

		if (history.Count == 0 || history[^1] != remembered) {
			history.Add(remembered);

			if (history.Count > workbench.Settings.HistorySize) {
				history.RemoveRange(0, history.Count - workbench.Settings.HistorySize);
			}
		}

		RunAsync(text).Forget("Running a command");
	}

	public Task<IReadOnlyList<string>> CompleteAsync(string typed) {
		return Session.CompleteAsync(typed);
	}

	public void Restart() {
		RestartAsync().Forget("Restarting the Shell");
	}

	public IReadOnlyList<CommandViewInfo> Views =>
		Session.IsReady
			? (Session.State?.Views ?? []).Select(view => new CommandViewInfo(view.Id, view.Title, view.Description)).ToList()
			: [];

	public void OpenView(string id) {
		if (Session.State?.Views?.FirstOrDefault(view => view.Id == id) is { } found) {
			workbench.OpenServiceView(this, found.Id, found.Title);
		}
	}

	// --- session ---------------------------------------------------------

	private ShellSession CreateSession() {
		var session = new ShellSession();

		// Handlers ignore a session that's been replaced by a restart.
		session.Output += (text, isError) => {
			if (session == Session) {
				Append(text, isError ? CommandLineKind.Error : CommandLineKind.Output);
			}
		};

		session.Progress += (stage, text, isError) => {
			if (session != Session) {
				return;
			}

			if (!string.IsNullOrEmpty(text)) {
				Append(text, isError ? CommandLineKind.Error : CommandLineKind.Notice);
			}

			status = stage switch {
				HostStages.Building => "Building Core…",
				HostStages.Loading => "Loading Core…",
				HostStages.Failed => "Core failed - see above",
				HostStages.Ready => "",
				_ => status
			};

			// The loading bar: a running Shell's Core building or loading, until it's ready or failed. A Shell
			// starting for the first time (not ready yet) doesn't dim the window: the panel shows it.
			switch (stage) {
				case HostStages.Building:
					if (session.IsReady) {
						SetLoading(text is { Length: > 0 } && text.StartsWith("Waiting", StringComparison.Ordinal) ? text : "Rebuilding Core…");
					}

					break;
				case HostStages.Loading:
					if (session.IsReady) {
						SetLoading("Loading Core…");
					}

					break;
				case HostStages.Failed:
					// The lines above say why (and the header: "Core failed - see above").
					coreFailed = true;
					SetLoading(null);
					break;
				case HostStages.Ready:
					// After a failed build the old Core is still running: say so.
					if (coreFailed) {
						Append("Core didn't rebuild - the old one's still running.", CommandLineKind.Notice);
					}

					coreFailed = false;
					SetLoading(null);
					break;
			}

			StateUpdated();
		};

		session.Echo += text => {
			if (session == Session) {
				Append(EchoOf(text), CommandLineKind.Echo);
			}
		};

		session.StateChanged += _ => {
			if (session == Session) {
				StateUpdated();
			}
		};

		session.Exited += code => {
			if (session != Session || disposed) {
				return;
			}

			Append($"The Shell exited{(code is { } exitCode ? $" (code {exitCode})" : "")}. Use Restart to start a new one.", CommandLineKind.Error);
			status = "Shell stopped";
			SetLoading(null);
			StateUpdated();
		};

		return session;
	}

	// The window's loading bar (Gate): a message while the Shell starts or Core builds or loads,
	// null when it's over. One load, its message changing.
	private void SetLoading(string? message) {
		if (message is null) {
			coreLoad?.Dispose();
			coreLoad = null;
			return;
		}

		if (coreLoad is null || coreLoad.Ended) {
			coreLoad = Gate.Begin(message);
		} else {
			coreLoad.Report(message);
		}
	}

	private async Task StartAsync() {
		var session = Session;
		status = "Starting the Shell…";

		// Ends the bar a restart's stop phase put up: the new Shell starts with the window usable.
		SetLoading(null);
		StateUpdated();

		if (workbench.Settings.EffectiveShellPath is not { } shellPath) {
			Append("No Shell is configured. Set its path in Settings.", CommandLineKind.Error);
			status = "No Shell configured";
			SetLoading(null);
			StateUpdated();
			return;
		}

		try {
			await session.StartAsync(shellPath, launchFolder, workbench.Metrics, workbench.Settings.Theme);
		}
		catch (Exception exception) {
			Append(exception.Message, CommandLineKind.Error);
			status = "Shell didn't start";

			if (session == Session) {
				SetLoading(null);
			}

			StateUpdated();
			return;
		}

		if (session != Session || !session.IsReady) {
			// A newer Shell has taken over (it keeps the bar); otherwise this one is over, ready or not.
			if (session == Session) {
				SetLoading(null);
			}

			StateUpdated();
			return;
		}

		SetLoading(null);

		// Put the session back where it was (or where it was sent).
		if (restoreFolder is { } folder && await Task.Run(() => Directory.Exists(folder))) {
			await RunAsync($"/cd --path={CommandText.Quote(folder)}", echo: false);
		}

		if (!string.IsNullOrEmpty(restoreLayer)) {
			await RunAsync($"/{restoreLayer}", echo: false);
		}

		StateUpdated();
	}

	// The header, prompt or title may have changed.
	private void StateUpdated() {
		workbench.PanelTitleChanged(this);

		try {
			StateChanged?.Invoke();
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			view.Report($"{exception.GetType().Name}: {exception.Message}", isError: true);
		}
	}

	// --- output ----------------------------------------------------------

	// Lines arrive one event at a time; they're passed on in batches at low
	// priority, so input and rendering always get a turn.
	private CommandLine Append(string text, CommandLineKind kind) {
		// Made now: CommandLine.At is when it arrived.
		var line = new CommandLine(text, kind);
		pendingLines.Add(line);

		if (!flushScheduled) {
			flushScheduled = true;
			UiThread.Post(FlushLines, DispatcherQueuePriority.Low);
		}

		return line;
	}

	private void FlushLines() {
		flushScheduled = false;

		if (pendingLines.Count == 0) {
			return;
		}

		var limit = workbench.Settings.MaxOutputLines;

		// Lines that would be trimmed straight away aren't worth adding.
		var batch = pendingLines.Skip(Math.Max(0, pendingLines.Count - limit)).ToList();
		pendingLines.Clear();
		lines.AddRange(batch);

		var trimmed = Math.Max(0, lines.Count - limit);

		if (trimmed > 0) {
			lines.RemoveRange(0, trimmed);
		}

		try {
			LinesAdded?.Invoke(batch, trimmed);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			view.Report($"{exception.GetType().Name}: {exception.Message}", isError: true);
		}
	}

	// --- drag-and-drop ----------------------------------------------------

	private void OnDragOver(object sender, DragEventArgs e) {
		// Loading: no input - a drop isn't taken either.
		if (Gate.IsBlocked) {
			e.AcceptedOperation = DataPackageOperation.None;
			return;
		}

		if (e.DataView.Contains(StandardDataFormats.Text) || e.DataView.Contains(StandardDataFormats.StorageItems)) {
			e.AcceptedOperation = DataPackageOperation.Copy;
			e.Handled = true;
		}
	}

	private async void OnDrop(object sender, DragEventArgs e) {
		if (Gate.IsBlocked) {
			return;
		}

		var deferral = e.GetDeferral();
		string? path = null;

		try {
			if (e.DataView.Contains(StandardDataFormats.StorageItems)) {
				var items = await e.DataView.GetStorageItemsAsync();
				path = items.FirstOrDefault()?.Path;
			} else if (e.DataView.Contains(StandardDataFormats.Text)) {
				path = (await e.DataView.GetTextAsync()).Trim();
			}
		}
		catch (Exception exception) {
			Append($"Error: couldn't read the dropped item ({exception.Message})", CommandLineKind.Error);
		}
		finally {
			deferral.Complete();
		}

		if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) {
			return;
		}

		try {
			// A file means its folder. Checked off the UI thread: the
			// path may be on a slow or disconnected drive.
			var folder = await Task.Run(() =>
				File.Exists(path) ? Path.GetDirectoryName(path)
				: Directory.Exists(path) ? path
				: null);

			if (folder is not null) {
				await SetFolderAsync(folder);
			}
		}
		catch (Exception exception) {
			Append($"Error: {exception.Message}", CommandLineKind.Error);
		}
	}
}
