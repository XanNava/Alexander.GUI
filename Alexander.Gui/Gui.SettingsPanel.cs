using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui;

// Edits GuiSettings. Save applies immediately to every open panel (and
// every Shell, for service views) and writes settings.json.
internal sealed class SettingsPanel : UserControl, IPanel, IPanelTools {
	// GuiSettings.TabOverflow "menu" / "rows", as the form shows them.
	private const string DropDownChoice = "Drop-down list";
	private const string RowsChoice = "Extra rows";

	private readonly IWorkbench workbench;
	private readonly ComboBox theme = new() { ItemsSource = new[] { "dark", "light" }, HorizontalAlignment = HorizontalAlignment.Stretch };
	private readonly ComboBox backdrop = new() { ItemsSource = new[] { "none", "mica", "acrylic", "clear" }, HorizontalAlignment = HorizontalAlignment.Stretch };
	private readonly ComboBox opacity = new() { ItemsSource = new[] { "100%", "75%", "50%", "30%", "20%", "10%", "7.5%", "5%", "2.5%", "1%", "0%" }, HorizontalAlignment = HorizontalAlignment.Stretch };
	private readonly ComboBox diffuse = new() { ItemsSource = new[] { "0", "0.1", "0.2", "0.3", "0.4", "0.5", "0.6", "0.7", "0.8", "0.9", "1" }, HorizontalAlignment = HorizontalAlignment.Stretch };
	private readonly ComboBox tabOverflow = new() { ItemsSource = new[] { DropDownChoice, RowsChoice }, HorizontalAlignment = HorizontalAlignment.Stretch };
	private readonly TextBox fontFamily = new();
	private readonly TextBox fontSize = new();
	private readonly TextBox maxOutputLines = new();
	private readonly TextBox historySize = new();
	private readonly TextBox startFolder = new();
	private readonly TextBox explorerCommand = new();
	private readonly TextBox shellPath = new();
	private readonly CheckBox restoreLayout = new() { Content = "Reopen panels and layout on start" };
	private readonly CheckBox showHidden = new() { Content = "Show hidden folders" };
	private readonly CheckBox allowCapture = new() { Content = "Let Alexander be captured (screenshots, recordings, screen sharing)" };
	private readonly Button saveButton = new() { Content = "Save" };
	private readonly TextBlock status = new() { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
	private readonly Grid grid = new() { Margin = new Thickness(12), ColumnSpacing = 12, RowSpacing = 6 };
	private readonly ScrollViewer scroller = new();
	private readonly PanelOutputPane outputPane;

	public SettingsPanel(IWorkbench workbench, PanelState? restore) {
		this.workbench = workbench;
		ContentId = restore?.ContentId ?? $"{PanelKinds.Settings}:{Guid.NewGuid():N}";

		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

		AddRow("Theme", theme);
		AddRow("See-through", backdrop);
		AddRow("Panel opacity", opacity);
		AddRow("Diffuse", diffuse);
		AddHint("Windows 11. See-through: none, mica (the wallpaper, softly blurred) or acrylic (what's behind Alexander, blurred like frosted glass - the diffuse look) or clear (acrylic without its dark tint - an experiment). " +
			"Panel opacity: how solid the panels are over it - lower shows more of the glass, 0% is clear glass. Diffuse (0 - 1): a light frosting and fine grain behind the panels. Neither has an effect with none.");
		AddRow("Fonts", fontFamily);
		AddHint("Monospace preferences, first installed one is used.");
		AddRow("Font size", fontSize);
		AddRow("Output lines kept", maxOutputLines);
		AddRow("History size", historySize);
		AddRow("Start folder", startFolder);
		AddRow("Explorer run command", explorerCommand);
		AddRow("", restoreLayout);
		AddRow("", showHidden);
		AddRow("", allowCapture);
		AddHint(CaptureGuard.Supported
			? "Off: Alexander's windows are left out of anything that captures the screen (they show as missing or black). Applies as soon as it's saved."
			: "This operating system can't keep a window out of screen captures, so Alexander can always be captured here.");

		AddRow("Tabs that don't fit", tabOverflow);
		AddHint("Drop-down list: the tabs scroll, and a button at the end of the tab bar lists every tab. Extra rows: they wrap onto more rows; " +
			"while a tab group is open, the rows under its own are hidden so its tabs come right after it (the button then lists the hidden ones).");

		AddHeading("Shell");
		AddRow("Shell", shellPath);
		AddHint("The Shell executable, its .dll, or its .csproj (started with \"dotnet run\" - slower). " +
			"Empty uses the default from Directory.Build.props. Applies to command windows opened or " +
			"restarted after saving. The Shell builds and loads Core itself.");

		// Opacity only shows over a backdrop: lowering it with "none" picks acrylic (the frosted glass).
		opacity.SelectionChanged += (_, _) => {
			if (opacity.SelectedItem is string chosen && chosen != "100%" && backdrop.SelectedItem as string == "none") {
				backdrop.SelectedItem = "acrylic";
			}

			ApplyGlass();
		};

		backdrop.SelectionChanged += (_, _) => ApplyGlass();
		diffuse.SelectionChanged += (_, _) => ApplyGlass();

		saveButton.Click += (_, _) => SaveAsync().Forget("Saving settings");

		var resetLayout = new Button { Content = "Reset layout", Margin = new Thickness(6, 0, 0, 0) };
		ToolTipService.SetToolTip(resetLayout, "Start with the default panel arrangement next time");
		resetLayout.Click += (_, _) => {
			workbench.ResetLayoutOnNextStart();
			status.Text = "The default layout will be used next time Alexander starts.";
		};

		var openFolder = new Button { Content = "Open settings folder", Margin = new Thickness(6, 0, 0, 0) };
		openFolder.Click += (_, _) => Task.Run(() => {
			GuiStore.EnsureFolder();
			PlatformShell.RevealFolder(GuiStore.Folder);
		}).Forget("Opening the settings folder");

		var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
		buttons.Children.Add(saveButton);
		buttons.Children.Add(resetLayout);
		buttons.Children.Add(openFolder);
		AddRow("", buttons);
		AddRow("", status);

		scroller.Content = grid;

		// Its gear's page (what every panel has) is drawn over it.
		settingsSurface = new SettingsSurface(workbench);
		var layers = new Grid();
		layers.Children.Add(scroller);
		layers.Children.Add(settingsSurface);
		outputPane = new PanelOutputPane(workbench, "output:settings");
		outputPane.OpenChanged += () => PanelTools.RaiseChanged(this);
		Content = outputPane.Wrap(layers);

		Load(workbench.Settings);
		ApplySettings(workbench.Settings, workbench.Theme);

		GotFocus += (_, _) => workbench.PanelFocused(this);
	}

	public string ContentId { get; }

	public string Title => "Settings";

	// --- the tab bar's ⟳ and gear ---

	private readonly SettingsSurface settingsSurface;

	public bool CanRefresh => true;

	public bool IsRefreshing => false;

	public bool HasSettings => true;

	public bool SettingsOpen => settingsSurface.IsOpen;

	public string SettingsScope => "panel:Settings";

	// The output log every panel has.
	public bool HasOutput => true;

	public bool OutputOpen => outputPane.IsOpen;

	public void ToggleOutput() {
		outputPane.Toggle();
	}

	// ⟳: the saved settings shown again (anything typed but not saved goes).
	public void Refresh() {
		Load(workbench.Settings);
		status.Text = "Showing the saved settings.";
	}

	public void ToggleSettings() {
		if (settingsSurface.IsOpen) {
			settingsSurface.Close();
		} else {
			PanelTools.OpenDefault(settingsSurface, Title, SettingsScope);
		}

		PanelTools.RaiseChanged(this);
	}

	public FrameworkElement Element => this;

	// The gear - Alexander's own, so System.
	public Alexander.Gui.Panels.PanelTabIcon? TabIcon => Alexander.Gui.Panels.PanelTabIcon.Mdl2(0xE713, Alexander.Gui.Panels.PanelGroup.System);

	public bool IsTool => true;

	// Saved the default way: nothing of its own.
	public string SavedKind => PanelKinds.Settings;

	public void ApplySettings(GuiSettings settings, GuiTheme guiTheme) {
		RequestedTheme = guiTheme.ElementTheme;
		scroller.Background = guiTheme.Background;
		status.Foreground = guiTheme.Muted;
		outputPane?.ApplyTheme();
	}

	public ValueTask DisposeAsync() {
		return ValueTask.CompletedTask;
	}

	private void AddHeading(string text) {
		var row = NextRow();
		var heading = new TextBlock {
			Text = text,
			FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
			Margin = new Thickness(0, 14, 0, 0)
		};

		Grid.SetRow(heading, row);
		Grid.SetColumnSpan(heading, 2);
		grid.Children.Add(heading);
	}

	private void AddHint(string text) {
		AddRow("", new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });
	}

	private void AddRow(string label, FrameworkElement control) {
		var row = NextRow();

		if (label.Length > 0) {
			var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
			Grid.SetRow(text, row);
			grid.Children.Add(text);
		}

		Grid.SetRow(control, row);
		Grid.SetColumn(control, 1);
		grid.Children.Add(control);
	}

	private int NextRow() {
		grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		return grid.RowDefinitions.Count - 1;
	}

	// See-through and Panel opacity apply (and are kept) as soon as they're picked, so the
	// glass can be tried without Save; every other setting in the form is left as saved.
	private bool loading;

	private static bool ParsePercent(string? text, out double percent) {
		return double.TryParse(text?.TrimEnd('%'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out percent);
	}

	private void ApplyGlass() {
		if (loading || backdrop.SelectedItem is not string kind || !ParsePercent(opacity.SelectedItem as string, out var percent) || !ParsePercent(diffuse.SelectedItem as string, out var grain)) {
			return;
		}

		var current = workbench.Settings;

		if (current.Backdrop == kind && current.Opacity == percent && current.Diffuse == grain) {
			return;
		}

		var updated = System.Text.Json.JsonSerializer.Deserialize<GuiSettings>(System.Text.Json.JsonSerializer.Serialize(current)) ?? new GuiSettings();
		updated.Backdrop = kind;
		updated.Opacity = percent;
		updated.Diffuse = grain;
		workbench.SaveSettingsAsync(updated.Normalize()).Forget("Applying the glass");
	}

	private void Load(GuiSettings settings) {
		loading = true;
		theme.SelectedItem = settings.Theme;
		backdrop.SelectedItem = settings.Backdrop;
		tabOverflow.SelectedItem = settings.TabOverflow == "rows" ? RowsChoice : DropDownChoice;
		diffuse.SelectedItem = ((string[])diffuse.ItemsSource).MinBy(item => Math.Abs(double.Parse(item, System.Globalization.CultureInfo.InvariantCulture) - settings.Diffuse));
		opacity.SelectedItem = ((string[])opacity.ItemsSource).MinBy(item => Math.Abs(double.Parse(item.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture) - settings.Opacity));
		fontFamily.Text = settings.FontFamily;
		fontSize.Text = settings.FontSize.ToString(System.Globalization.CultureInfo.CurrentCulture);
		maxOutputLines.Text = settings.MaxOutputLines.ToString(System.Globalization.CultureInfo.CurrentCulture);
		historySize.Text = settings.HistorySize.ToString(System.Globalization.CultureInfo.CurrentCulture);
		startFolder.Text = settings.StartFolder ?? "";
		explorerCommand.Text = settings.ExplorerCommand;
		shellPath.Text = settings.ShellPath ?? "";
		shellPath.PlaceholderText = BuildDefaults.ShellProject ?? "(no default)";
		restoreLayout.IsChecked = settings.RestoreLayout;
		showHidden.IsChecked = settings.ShowHiddenFolders;
		allowCapture.IsChecked = settings.AllowScreenCapture;
		loading = false;
	}

	private async Task SaveAsync() {
		if (!double.TryParse(fontSize.Text, out var size)
			|| !int.TryParse(maxOutputLines.Text, out var lines)
			|| !int.TryParse(historySize.Text, out var history)) {

			status.Text = "Font size, output lines and history size must be numbers.";
			return;
		}

		var folder = startFolder.Text.Trim().Trim('"');
		var shell = shellPath.Text.Trim().Trim('"');

		saveButton.IsEnabled = false;
		status.Text = "Checking…";

		try {
			// Path checks off the UI thread (slow or network drives).
			var (folderOk, shellOk) = await Task.Run(() => (
				folder.Length == 0 || Directory.Exists(folder),
				shell.Length == 0 || File.Exists(shell)));

			if (!folderOk) {
				status.Text = $"Start folder doesn't exist: {folder}";
				return;
			}

			if (!shellOk) {
				status.Text = $"Shell not found: {shell}";
				return;
			}

			var updated = new GuiSettings {
				Theme = theme.SelectedItem as string ?? "dark",
				Backdrop = backdrop.SelectedItem as string ?? "none",
				Opacity = ParsePercent(opacity.SelectedItem as string, out var percent) ? percent : 100,
				Diffuse = ParsePercent(diffuse.SelectedItem as string, out var grain) ? grain : 0,
				FontFamily = fontFamily.Text.Trim(),
				FontSize = size,
				MaxOutputLines = lines,
				HistorySize = history,
				StartFolder = folder.Length > 0 ? folder : null,
				ExplorerCommand = explorerCommand.Text.Trim(),
				AutoSleepMinutes = workbench.Settings.AutoSleepMinutes,
				TabOverflow = tabOverflow.SelectedItem as string == RowsChoice ? "rows" : "menu",
				RestoreLayout = restoreLayout.IsChecked == true,
				ShowHiddenFolders = showHidden.IsChecked == true,
				AllowScreenCapture = allowCapture.IsChecked == true,
				ShellPath = shell.Length > 0 ? shell : null
			}.Normalize();

			await workbench.SaveSettingsAsync(updated);
			Load(updated);
			status.Text = $"Saved to {GuiStore.SettingsFile}.";
		}
		catch (Exception exception) {
			status.Text = $"Couldn't save: {exception.Message}";
		}
		finally {
			saveButton.IsEnabled = true;
		}
	}
}
