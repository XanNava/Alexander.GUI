using Alexander.Hosting;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using SkiaSharp;

using Uno.WinUI.Graphics2DSK;

using Windows.System;

using G = Alexander.Graphics;

namespace Alexander.Gui;

// A dockable window showing one service's custom view. The view itself
// lives in the owning command window's Shell, next to Core; it renders
// there into a display list, which arrives here as a frame and is
// replayed with Skia. Input goes the other way.
//
// It stays open while its Shell is away (restarting, rebuilding Core,
// stopped): it says it's waiting and opens the view again on the owner's
// next Shell - so it's still in the layout that's saved, and comes back with
// it. Only closing it, or the command window that owns it, removes it.
internal sealed class ServiceViewPanel : UserControl, IPanel, IPanelTools {
	private static long nextInstance;

	private readonly IWorkbench workbench;
	private readonly RemoteViewCanvas canvas;

	// The owner's Shell the view is open on; null while there's none (waiting).
	private ShellSession? session;

	// A Shell that said it doesn't have the view: not asked again (the next one is).
	private ShellSession? refused;
	private bool opening;
	private readonly Grid surface = new();
	private readonly PanelOutputPane outputPane;   // its output log
	private string title;
	private bool closed;
	private int resizeVersion;

	// The loading bar while it waits for a Shell, or the Shell is opening the view. "Stop waiting"
	// (PanelGate.Release) is respected: not begun again for the same message.
	private readonly PanelLoadingLayer layer;
	private PanelGateLoad? waiting;
	private string? waitingMessage;

	// Pointer moves are coalesced: at most one in flight, newest wins.
	private Windows.Foundation.Point? pendingMove;
	private bool moveInFlight;
	private G.KeyModifiers heldKeys;

	public ServiceViewPanel(IWorkbench workbench, CommandPanel owner, string viewId, string? title, string? contentId) {
		this.workbench = workbench;
		this.title = title ?? viewId;

		Owner = owner;
		ViewId = viewId;
		ContentId = contentId ?? $"{PanelKinds.View}:{Guid.NewGuid():N}";
		Instance = Interlocked.Increment(ref nextInstance);
		canvas = new RemoteViewCanvas(workbench);

		// The grid (with a background) takes the input, so the whole area
		// is hit-testable however the canvas element handles it.
		surface.Background = workbench.Theme.Background;
		surface.Children.Add(canvas);

		// The surface sits in a control of its own, with the loading bar over it: disabling that
		// while it loads takes away the input, and the layer takes the pointer.
		var contents = new UserControl {
			Content = surface,
			IsTabStop = false,
			HorizontalContentAlignment = HorizontalAlignment.Stretch,
			VerticalContentAlignment = VerticalAlignment.Stretch
		};

		layer = new PanelLoadingLayer(Gate, contents);
		layer.ApplyTheme(workbench.Theme);
		var outer = new Grid();
		outer.Children.Add(contents);
		outer.Children.Add(layer);
		outputPane = new PanelOutputPane(workbench, "output:view:" + viewId);
		outputPane.OpenChanged += () => PanelTools.RaiseChanged(this);
		Content = outputPane.Wrap(outer);
		IsTabStop = true;
		SyncLoading();

		owner.StateChanged += Follow;

		surface.SizeChanged += (_, _) => ResizeSoonAsync().Forget("Resizing a view");
		surface.PointerMoved += (_, e) => {
			pendingMove = e.GetCurrentPoint(surface).Position;
			SendMovesAsync().Forget("Sending pointer input");
		};

		surface.PointerPressed += (_, e) => {
			Focus(FocusState.Pointer);
			surface.CapturePointer(e.Pointer);
			Send(ViewInputKinds.Down, e);
			e.Handled = true;
		};

		surface.PointerReleased += (_, e) => {
			surface.ReleasePointerCapture(e.Pointer);
			Send(ViewInputKinds.Up, e);
			e.Handled = true;
		};

		surface.PointerExited += (_, e) => {
			pendingMove = null;
			Send(ViewInputKinds.Leave, e);
		};

		surface.PointerWheelChanged += (_, e) => {
			var point = e.GetCurrentPoint(surface);
			e.Handled = true;

			if (session is not { } live) {
				return;
			}

			live
				.ViewInputAsync(Instance, ViewInputKinds.Wheel, point.Position.X, point.Position.Y, null,
					point.Properties.MouseWheelDelta / 120.0, null, Modifiers(e.KeyModifiers))
				.Forget("Sending wheel input");
		};

		KeyDown += (_, e) => {
			// Loading takes no input (this panel itself isn't inside the disabled contents).
			if (Gate.IsBlocked) {
				e.Handled = true;
				return;
			}

			heldKeys |= ModifierFor(e.Key);
			session?
				.ViewInputAsync(Instance, ViewInputKinds.Key, 0, 0, null, 0, e.Key.ToString(), heldKeys)
				.Forget("Sending key input");
		};

		KeyUp += (_, e) => heldKeys &= ~ModifierFor(e.Key);
		GotFocus += (_, _) => workbench.PanelFocused(this);
		Loaded += (_, _) => FollowFromStartAsync().Forget("Opening a service view");
	}

	public CommandPanel Owner { get; }

	// What's loading here and whether it takes input (PanelGate).
	public PanelGate Gate { get; } = new();

	public string ViewId { get; }

	public long Instance { get; }

	public string ContentId { get; }

	public string Title => title;

	public FrameworkElement Element => this;

	public bool IsTool => false;

	// The icon in its tab: what the Shell said about this view (ServiceViewInfo.Icon / Group - learned
	// from its owner's state while its Shell is up, and kept while it restarts); a plain chart in the
	// Application's grey until then, or for a view that gives none.
	private Alexander.Gui.Panels.PanelTabIcon? learnedIcon;

	public Alexander.Gui.Panels.PanelTabIcon? TabIcon =>
		learnedIcon ?? Alexander.Gui.Panels.PanelTabIcon.Mdl2(0xE9D2, Alexander.Gui.Panels.PanelGroup.Application);

	private void LearnIcon() {
		if (Owner.Session.State?.Views?.FirstOrDefault(view => view.Id == ViewId) is not { Icon: > 0 } info) {
			return;
		}

		var group = info.Group switch {
			"system" => Alexander.Gui.Panels.PanelGroup.System,
			"automation" => Alexander.Gui.Panels.PanelGroup.Automation,
			_ => Alexander.Gui.Panels.PanelGroup.Application
		};

		var learned = Alexander.Gui.Panels.PanelTabIcon.Mdl2(info.Icon, group);

		if (learned != learnedIcon) {
			learnedIcon = learned;
			workbench.PanelIconChanged(this);
		}
	}

	// Saved as: which view, and which command window's Shell draws it.
	public string SavedKind => PanelKinds.View;

	public void SaveTo(PanelState state) {
		state.ViewId = ViewId;
		state.OwnerId = Owner.ContentId;
	}

	// The Shell re-renders every view when the owner sends it the new
	// theme; only the background shows before that frame arrives.
	public void ApplySettings(GuiSettings settings, GuiTheme theme) {
		surface.Background = theme.Background;
		layer.ApplyTheme(theme);
		outputPane.ApplyTheme();
		canvas.Invalidate();
	}

	public async ValueTask DisposeAsync() {
		closed = true;
		SyncLoading();
		layer.Detach();
		Owner.StateChanged -= Follow;

		if (session is { } live) {
			Detach(null);

			try {
				await live.CloseViewAsync(Instance);
			}
			catch {
				// The Shell may already be gone.
			}
		}
	}

	// --- following the owner's Shell ---------------------------------------------------

	// Shown: now, and again once the owner has started (a restored view is
	// created before its Shell is).
	private async Task FollowFromStartAsync() {
		Follow();

		try {
			await Owner.Ready;
		}
		catch (Exception) {
			// The command window says why its Shell didn't start; this waits on.
		}

		Follow();
	}

	// The owner's state changed (UI thread; often): let go of a Shell that's
	// gone or been replaced, and open the view on one that's ready.
	private void Follow() {
		if (closed) {
			return;
		}

		var current = Owner.Session;
		LearnIcon();

		if (session is not null && (session != current || !current.IsReady || !current.IsRunning)) {
			Detach("Waiting for the Shell…");
		}

		if (session is null && !opening && IsLoaded && current.IsReady && current.IsRunning && current != refused) {
			OpenOnAsync(current).Forget("Opening a service view");
		}

		SyncLoading();
	}

	// The loading bar: while it waits for a Shell, or the Shell is opening the view.
	private void SyncLoading() {
		var message = closed ? null : session is null ? "Waiting for the Shell…" : opening ? "Opening the view…" : null;

		if (message is null) {
			waiting?.Dispose();
			waiting = null;
			waitingMessage = null;
			return;
		}

		// "Stop waiting" was pressed: not blocked again for the same thing.
		if (waiting is { Ended: true } && message == waitingMessage) {
			return;
		}

		waitingMessage = message;

		if (waiting is null || waiting.Ended) {
			waiting = Gate.Begin(message);
		} else {
			waiting.Report(message);
		}
	}

	// Asks that Shell for the view at the current size.
	private async Task OpenOnAsync(ShellSession shell) {
		opening = true;
		session = shell;
		SyncLoading();
		shell.Frame += OnFrame;
		shell.ViewClosed += OnViewClosed;
		shell.ViewTools += OnViewTools;

		try {
			await shell.OpenViewAsync(Instance, ViewId, surface.ActualWidth, surface.ActualHeight);
		}
		catch (Exception exception) when (exception is InvalidOperationException or IOException or ObjectDisposedException) {
			// It went away meanwhile: wait for the next one.
			if (session == shell) {
				Detach("Waiting for the Shell…");
			}
		}
		finally {
			opening = false;
			SyncLoading();
		}

		PanelTools.RaiseChanged(this);

		// What changed while it was opening.
		Follow();
	}

	// No Shell under it any more: the last frame goes, message shows instead.
	private void Detach(string? message) {
		if (session is { } old) {
			old.Frame -= OnFrame;
			old.ViewClosed -= OnViewClosed;
			old.ViewTools -= OnViewTools;
			session = null;
		}

		tools = 0;
		toolsShown = false;
		pendingMove = null;

		if (message is not null) {
			canvas.ShowMessage(message);
			PanelTools.RaiseChanged(this);
		}
	}

	// Resizes are batched: dragging a splitter shouldn't send dozens.
	private async Task ResizeSoonAsync() {
		var version = ++resizeVersion;
		await Task.Delay(120);

		if (version == resizeVersion && !closed && session is { IsReady: true, IsRunning: true } live) {
			await live.ResizeViewAsync(Instance, surface.ActualWidth, surface.ActualHeight);
		}
	}

	private void OnFrame(long instance, string? frameTitle, IReadOnlyList<G.DrawOp> ops) {
		if (instance != Instance || closed) {
			return;
		}

		canvas.Show(ops);

		if (!string.IsNullOrEmpty(frameTitle) && frameTitle != title) {
			title = frameTitle;
			workbench.PanelTitleChanged(this);
		}
	}

	// --- the tab bar's refresh and gear: the view (in its Shell) does them ---

	private ViewToolFlags tools;

	// A view without settings of its own: the gear opens what every panel has, drawn here.
	private SettingsSurface? ownSettings;

	public bool CanRefresh => session is not null && !closed;

	public bool IsRefreshing => tools.HasFlag(ViewToolFlags.Refreshing);

	public bool HasSettings => session is not null && !closed;

	public bool SettingsOpen => tools.HasFlag(ViewToolFlags.SettingsOpen) || ownSettings?.IsOpen == true;

	public string SettingsScope => "view:" + ViewId;

	// The output log every panel has (what this view's Shell reports about it goes here).
	public bool HasOutput => true;

	public bool OutputOpen => outputPane.IsOpen;

	public void ToggleOutput() {
		outputPane.Toggle();
	}

	public void Refresh() {
		SendTool(ViewInputKinds.Refresh);
	}

	public void ToggleSettings() {
		if (tools.HasFlag(ViewToolFlags.HasSettings)) {
			SendTool(ViewInputKinds.Settings);
			return;
		}

		if (ownSettings is null) {
			ownSettings = new SettingsSurface(workbench);
			surface.Children.Add(ownSettings);
		}

		if (ownSettings.IsOpen) {
			ownSettings.Close();
		} else {
			PanelTools.OpenDefault(ownSettings, title, SettingsScope);
		}

		PanelTools.RaiseChanged(this);
	}

	private void SendTool(string kind) {
		if (!closed && session is { } live) {
			live.ViewInputAsync(Instance, kind, 0, 0, null, 0, null, G.KeyModifiers.None).Forget("Sending a tab-bar button");
		}
	}

	// With each frame: the first one shows the buttons (refresh needs the
	// view open), later ones only when they changed.
	private bool toolsShown;

	private void OnViewTools(long instance, ViewToolFlags flags) {
		if (instance == Instance && !closed && (!toolsShown || flags != tools)) {
			tools = flags;
			toolsShown = true;
			PanelTools.RaiseChanged(this);
		}
	}

	private void OnViewClosed(long instance, string? reason) {
		if (instance != Instance || closed) {
			return;
		}

		// That Shell doesn't have it (or it failed there). It stays open and
		// says so; the owner's next Shell is asked again.
		Owner.Report($"Service view '{title}' closed: {reason}", isError: true);
		outputPane.Log.WriteLine($"! closed: {reason}", timestamp: true);
		refused = session;
		Detach($"'{title}' isn't showing: {(string.IsNullOrWhiteSpace(reason) ? "its Shell closed it" : reason)}\nIt's opened again when this command window's Shell restarts.");
	}

	private async Task SendMovesAsync() {
		if (moveInFlight) {
			return;
		}

		moveInFlight = true;

		try {
			while (pendingMove is { } position && session is { } live) {
				pendingMove = null;
				await live.ViewInputAsync(Instance, ViewInputKinds.Move, position.X, position.Y, null, 0, null, heldKeys);
			}
		}
		finally {
			moveInFlight = false;
		}
	}

	private void Send(string kind, PointerRoutedEventArgs e) {
		var point = e.GetCurrentPoint(surface);

		var button = point.Properties.PointerUpdateKind switch {
			PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => nameof(G.PointerButton.Left),
			PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => nameof(G.PointerButton.Right),
			PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => nameof(G.PointerButton.Middle),
			_ => null
		};

		session?
			.ViewInputAsync(Instance, kind, point.Position.X, point.Position.Y, button, 0, null, Modifiers(e.KeyModifiers))
			.Forget("Sending pointer input");
	}

	private static G.KeyModifiers Modifiers(VirtualKeyModifiers keys) {
		var modifiers = G.KeyModifiers.None;

		if (keys.HasFlag(VirtualKeyModifiers.Shift)) {
			modifiers |= G.KeyModifiers.Shift;
		}

		if (keys.HasFlag(VirtualKeyModifiers.Control)) {
			modifiers |= G.KeyModifiers.Control;
		}

		if (keys.HasFlag(VirtualKeyModifiers.Menu)) {
			modifiers |= G.KeyModifiers.Alt;
		}

		return modifiers;
	}

	private static G.KeyModifiers ModifierFor(VirtualKey key) {
		return key switch {
			VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift => G.KeyModifiers.Shift,
			VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl => G.KeyModifiers.Control,
			VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu => G.KeyModifiers.Alt,
			_ => G.KeyModifiers.None
		};
	}
}

// Replays the latest frame with Skia, drawing straight onto the canvas
// Uno renders the window with.
internal sealed class RemoteViewCanvas(IWorkbench workbench) : SKCanvasElement {
	private IReadOnlyList<G.DrawOp> ops = [];

	// Shown while there's no frame: why (waiting for the Shell, by default).
	private string message = "Waiting for the Shell…";

	public void Show(IReadOnlyList<G.DrawOp> frame) {
		ops = frame;
		Invalidate();
	}

	// The frame goes; this shows in its place until the next one.
	public void ShowMessage(string text) {
		ops = [];
		message = text;
		Invalidate();
	}

	protected override void RenderOverride(SKCanvas canvas, Windows.Foundation.Size area) {
		var theme = workbench.Theme.View;
		var graphics = new SkiaGraphics(canvas, new G.Size(area.Width, area.Height), theme, workbench.Fonts);

		try {
			graphics.Clear(theme.Background);

			if (ops.Count == 0) {
				var y = 12.0;

				foreach (var line in message.Split('\n')) {
					graphics.DrawText(line, new G.Point(12, y), theme.MutedText);
					y += 20;
				}
			} else {
				G.DisplayList.Replay(ops, graphics);
			}
		}
		finally {
			graphics.Finish();
		}
	}
}
