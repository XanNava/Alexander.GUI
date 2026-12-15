using System.Diagnostics;
using System.Text.Json;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui;

// The Record button at the top right of the main window (left of ☾ Sleep): a drop-down with two ways to
// record - the program (Alexander's main window) or a box around the mouse - and, while one runs, a Stop
// button with the time. The picture and the input log are ScreenRecorder's, the input InputTap's; this is the
// button, the menu and what happens when a recording ends: its files are handed on (created) to be shown,
// highlighted, in the Files panel.
internal sealed class RecordButton {
	// Pixels each side of the mouse for "around the mouse": the choices, and the one used at first.
	private static readonly int[] Radii = [100, 150, 200, 300, 400];
	private const int DefaultRadius = 200;

	private sealed class RecorderSettings {
		public int Radius { get; set; } = DefaultRadius;
	}

	private static string SettingsFile => Path.Combine(GuiStore.Folder, "recorder.json");

	private readonly Button button;
	private readonly MenuFlyout menu = new();
	private readonly ScreenRecorder recorder = new();
	private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
	private readonly Func<GuiTheme> theme;
	private readonly Action<IReadOnlyList<string>> created;
	private readonly Action<string> showFolder;
	private int radius;
	private bool saving;

	// created: the files a recording made (to show them); showFolder: show a folder in the Files panel.
	public RecordButton(Func<GuiTheme> theme, Action<IReadOnlyList<string>> created, Action<string> showFolder) {
		this.theme = theme;
		this.created = created;
		this.showFolder = showFolder;
		radius = LoadRadius();

		button = new Button {
			Flyout = menu,
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center,
			Padding = new Thickness(10, 2, 10, 3),
			MinHeight = 0,
			FontSize = 12
		};

		ToolTipService.SetToolTip(button, "Record: the whole program, or a box around the mouse. Saved as a video (.m3u8 + .ts) with a log of the mouse and input.");

		// With the menu closed (idle) the button opens it by itself; while recording its Flyout is gone, so this stops.
		button.Click += (_, _) => {
			if (recorder.IsRecording) {
				StopAsync().Forget("Stopping the recording");
			}
		};

		timer.Tick += (_, _) => Refresh();
		BuildMenu();
		Refresh();
	}

	public FrameworkElement Element => button;

	public bool IsRecording => recorder.IsRecording;

	// The look changed (theme): the colours of the button again.
	public void ApplyTheme() {
		Refresh();
	}

	private void BuildMenu() {
		menu.Items.Clear();

		menu.Items.Add(Entry("Record program", "Records Alexander's window (the main one) until you press Stop.", () => Start(RecordMode.Program)));
		menu.Items.Add(Entry($"Capture around the mouse ({radius * 2} × {radius * 2} px)", "Records a box that follows the mouse, wherever it goes on the screen, until you press Stop.", () => Start(RecordMode.AroundMouse)));
		menu.Items.Add(new MenuFlyoutSeparator());

		var size = new MenuFlyoutSubItem { Text = "Capture size (each side of the mouse)" };

		foreach (var each in Radii) {
			var item = new ToggleMenuFlyoutItem { Text = $"{each} px  ({each * 2} × {each * 2})", IsChecked = each == radius };

			item.Click += (_, _) => {
				radius = each;
				SaveRadius();
				BuildMenu();
			};

			size.Items.Add(item);
		}

		menu.Items.Add(size);
		menu.Items.Add(Entry("Show recordings in Files", "Shows the folder the recordings are saved in.", () => showFolder(ScreenRecorder.Folder)));
	}

	private static MenuFlyoutItem Entry(string text, string tip, Action action) {
		var item = new MenuFlyoutItem { Text = text };
		ToolTipService.SetToolTip(item, tip);
		item.Click += (_, _) => action();
		return item;
	}

	private void Start(RecordMode mode) {
		if (saving || recorder.IsRecording) {
			return;
		}

		var why = recorder.Start(mode, radius, MainWindowHandle());

		if (why is not null) {
			Diagnostics.ShowAsync("Can't record", why).Forget("Showing a message");
			return;
		}

		InputTap.Recorder = recorder;
		button.Flyout = null;
		timer.Start();
		Refresh();
	}

	public async Task StopAsync() {
		if (saving || !recorder.IsRecording) {
			return;
		}

		saving = true;
		Refresh();
		RecordingResult? result = null;

		try {
			result = await recorder.StopAsync();
		}
		finally {
			InputTap.Recorder = null;
			timer.Stop();
			saving = false;
			button.Flyout = menu;
			Refresh();
		}

		if (result.Files.Count > 0) {
			created(result.Files);
		}

		if (!result.Ok) {
			await Diagnostics.ShowAsync("Recording", result.Message);
		}
	}

	private void Refresh() {
		if (saving) {
			button.Content = "Saving…";
			button.IsEnabled = false;
			return;
		}

		button.IsEnabled = true;

		if (recorder.IsRecording) {
			var elapsed = recorder.Elapsed;
			button.Content = $"■ Stop {(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
			button.Foreground = theme().Danger;
			ToolTipService.SetToolTip(button, "Stop recording and save it.");
		} else {
			button.Content = "● Record ▾";
			button.ClearValue(Microsoft.UI.Xaml.Controls.Control.ForegroundProperty);
			ToolTipService.SetToolTip(button, "Record: the whole program, or a box around the mouse. Saved as a video (.m3u8 + .ts) with a log of the mouse and input.");
		}
	}

	// Alexander's main window, for the program recording.
	private static IntPtr MainWindowHandle() {
		using var process = Process.GetCurrentProcess();
		var handle = process.MainWindowHandle;
		return handle != IntPtr.Zero ? handle : NativeWindows.Find("Alexander");
	}

	private static int LoadRadius() {
		try {
			if (File.Exists(SettingsFile)
				&& JsonSerializer.Deserialize<RecorderSettings>(File.ReadAllText(SettingsFile), GuiStore.JsonOptions) is { } saved
				&& Radii.Contains(saved.Radius)) {

				return saved.Radius;
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// The default, then.
		}

		return DefaultRadius;
	}

	private void SaveRadius() {
		try {
			GuiStore.EnsureFolder();
			File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new RecorderSettings { Radius = radius }, GuiStore.JsonOptions));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Diagnostics.Report("Keeping the capture size", exception, quiet: true);
		}
	}
}
