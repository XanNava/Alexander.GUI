using System.Runtime.InteropServices.WindowsRuntime;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

using Windows.Graphics;

using G = Alexander.Graphics;

namespace Alexander.Gui;

internal sealed partial class MainWindow
{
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
			// Neither the panels nor the tab bar may be building meanwhile: all three write their obj folders.
			result = await hotPanels.WhileNotBuildingAsync(() => hotChrome.WhileNotBuildingAsync(() => Task.Run(() => GuiRestart.TrialBuildAsync(cancellation), cancellation)));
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
		hotChrome.Dispose();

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
