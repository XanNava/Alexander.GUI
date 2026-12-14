using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Alexander.Gui.Panels.Hardware;

// Hardware / Audio / Playback and Recording - the sound settings (what Windows' Sound dialog has on its Playback and
// Recording tabs) in the table style of the database and workers tables (group look "hardware", Shared\GroupLooks.cs):
// a row for each device - its default marks, volume, mute, status - that opens to a row for each of its values
// (volume, mute, default device, sample rate, ...).
//
//   * Double-click a value to change it: a number is typed in the cell (Enter keeps it, Esc leaves it), an on/off
//     value flips, a choice (a Linux port) opens its list. Double-click Default, Volume or Mute on a device's own row
//     for the quick ones. Right-click a device: make it the default, mute it, copy its name.
//   * A change goes to the operating system at once, through its own command line tool (AudioBackend*.cs: Windows
//     PowerShell + Core Audio, Linux pactl, macOS osascript) - and what the system says is read back, so the table
//     always shows the system's truth. It looks again every few seconds while the panel is showing (so the volume
//     keys and the Sound settings show up here), and the tab bar's refresh button looks now.
//   * Every value is also a row in hardware-audio.adb (AudioDb.cs). Change that row's `value` in the Database panel and
//     the next look sets it on the system; when the system changes, the row follows. Read-only values (the sample
//     rate) are rows too, only the sync writes them.
//
// Both panels are this one class; they differ only by the kind of device.
public abstract class AudioPanelBase : PanelLogic {
	protected abstract bool IsRecording { get; }

	private const string Group = "hardware";

	// How often it looks while it's showing.
	private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

	private readonly CancellationTokenSource lifetime = new();
	private readonly IAudioBackend backend = AudioBackends.Current;
	private Border tableHost = null!;
	private TextBlock note = null!;
	private TableView? view;
	private TableLook look = null!;
	private AudioDb db = null!;
	private DispatcherTimer? timer;
	private IReadOnlyList<AudioDevice> devices = [];
	private string signature = "";
	private string dbText = "";
	private bool dbProblem;
	private string? readError;
	private bool busy;
	private bool again;

	// Column widths dragged by the user, kept between runs.
	private AudioPanelState state = new();

	private AudioKind Kind => IsRecording ? AudioKind.Recording : AudioKind.Playback;

	private string StateKey => "hardware.audio." + (IsRecording ? "recording" : "playback");

	protected override void OnAttached() {
		tableHost = Part<Border>("TableHost");
		note = Part<TextBlock>("Note");
		state = Host.LoadState<AudioPanelState>(StateKey);
		db = new AudioDb(() => Host.CommandWindows.Any(window => window.IsReady), (name, json, token) => Host.CallAsync(name, json, token));

		Build();
		Host.ThemeChanged += () => {
			Build();
			Show(force: true);
		};

		timer = new DispatcherTimer { Interval = Every };
		timer.Tick += (_, _) => Run(() => LookAsync(background: true));
		timer.Start();

		Run(FirstLookAsync);
	}

	// The first read of the devices (on Windows it can take a few seconds): the panel is in its loading state - greyed
	// out, no input, the GUI's loading bar in the middle - until the devices are there.
	private async Task FirstLookAsync() {
		using var load = Host.Loading.Begin(OperatingSystem.IsWindows()
			? "Reading the audio devices (the first time takes a few seconds)..."
			: "Reading the audio devices...");

		await LookAsync(background: false);
	}

	public override void Dispose() {
		timer?.Stop();
		lifetime.Cancel();

		base.Dispose();
	}

	public override bool CanRefresh => true;

	public override Task RefreshAsync(CancellationToken cancellationToken) => LookAsync(background: false);

	// --- the table -------------------------------------------------------------------------------------------

	private void Build() {
		look = GroupLooks.For(Host, Group);

		view = new TableView(look) {
			Mode = TableSelect.Single,
			Expandable = true,
			Widths = state.Widths
		};

		view.RowOpened += ShowDetail;
		view.WidthsChanged += SaveState;
		view.CellDoubleTapped += hit => Run(() => QuickChangeAsync(hit));
		view.ContextRequested += hit => {
			if (hit.Row?.Tag is AudioDevice device) {
				DeviceMenu(device).ShowAt(hit.Cell, hit.Position);
			}
		};

		tableHost.Child = view;
		signature = "";
	}

	private void SaveState() => Host.SaveState(StateKey, state);

	private IReadOnlyList<TableColumn> Columns() {
		double Fit(string header, IEnumerable<string> texts, double min = 70, double max = 320) => TableView.WidthFor(header, texts, min, max);

		return [
			new TableColumn { Key = "device", Header = "Device", Width = Fit("Device", devices.Select(device => device.Title), 150), Tip = "The device, as the sound settings name it. The arrow opens its values." },
			new TableColumn { Key = "description", Header = "Description", Width = Fit("Description", devices.Select(device => device.Description), 110), Muted = true },
			new TableColumn { Key = "default", Header = "Default", Width = 120, Tip = "Double-click to make this the default device." },
			new TableColumn { Key = "volume", Header = "Volume", Width = 76, Right = true, Tip = "Double-click to type a volume." },
			new TableColumn { Key = "mute", Header = "Mute", Width = 64, Tip = "Double-click to mute or unmute." },
			new TableColumn { Key = "status", Header = "Status", Width = 110 }
		];
	}

	private TableRow RowOf(AudioDevice device) {
		var marks = new List<string>();

		if (device.IsDefault) {
			marks.Add("default");
		}

		if (device.Find(AudioKeys.DefaultComm)?.Value == "true") {
			marks.Add("communications");
		}

		var volume = device.Find(AudioKeys.Volume);
		var mute = device.Find(AudioKeys.Mute);
		var ready = device.Status is "Ready" or "Running" or "Idle" or "Suspended";

		return new TableRow(device.Id, [
			new TableCell(device.Title),
			new TableCell(device.Description, Muted: true),
			new TableCell(string.Join(", ", marks)),
			new TableCell(volume?.Shown ?? "-", Muted: volume is null),
			new TableCell(mute?.Value == "true" ? "muted" : ""),
			new TableCell(device.Status, Muted: !ready)
		]) {
			Tag = device,
			OpenTip = $"Open {device.Title}: its values (double-click one to change it)"
		};
	}

	// Draws the devices. When nothing about them changed since the last drawing it leaves the table alone, so an
	// open row, a box being typed in and the scroll position stay as they are.
	private void Show(bool force) {
		if (view is null) {
			return;
		}

		var now = string.Join('\n', devices.Select(device => $"{device.Id}|{device.Name}|{device.Status}|{string.Join(',', device.Values.Select(value => $"{value.Key}={value.Value}{(value.Writable ? "w" : "")}"))}"));

		if (force || now != signature) {
			signature = now;
			view.Set(Columns(), devices.Select(RowOf).ToList(), keepState: true);

			foreach (var open in view.OpenRows.ToList()) {
				ShowDetail(open);
			}
		}

		ShowNote();
	}

	private void ShowNote() {
		var count = devices.Count;
		var what = IsRecording ? "recording" : "playback";

		if (readError is not null) {
			note.Text = readError;
			note.Foreground = look.Theme.Danger;
			return;
		}

		var summary = count == 0 ? $"No {what} devices found." : $"{count} {what} device{(count == 1 ? "" : "s")}.";
		note.Text = $"{backend.Name}. {summary} {dbText}".Trim();
		note.Foreground = dbProblem ? look.Theme.Danger : look.Theme.Muted;
	}

	// An open device: a row for each of its values.
	private void ShowDetail(TableRow row) {
		if (row.Tag is not AudioDevice device) {
			return;
		}

		var grid = new TableView(look, scrolls: false) { Widths = state.ValueWidths };

		grid.Set([
			new TableColumn { Key = "setting", Header = "Setting", Width = 200 },
			new TableColumn { Key = "value", Header = "Value", Width = 120, Right = true, Tip = "Double-click to change it." },
			new TableColumn { Key = "range", Header = "Can be", Width = 140, Muted = true },
			new TableColumn { Key = "access", Header = "", Width = 90, Muted = true }
		], device.Values.Select(value => new TableRow(value.Key, [
			new TableCell(value.Label, Tip: value.Note),
			new TableCell(value.Shown, Tip: value.Note),
			new TableCell(value.Writable ? value.Range : "", Muted: true),
			new TableCell(value.Writable ? "" : "read-only", Muted: true, Tip: value.Note)
		]) { Tag = value }).ToList(), keepState: false);

		grid.CellDoubleTapped += hit => {
			if (hit.Row?.Tag is AudioValue value) {
				Run(() => EditAsync(grid, device, value, hit));
			}
		};

		grid.WidthsChanged += SaveState;
		grid.ContentWidthChanged += () => row.SetDetailWidth(grid.ContentWidth);

		var hint = new TextBlock {
			Text = $"Double-click a value to change it. It changes the system's own setting and is kept in {AudioDb.FileName}.",
			FontFamily = look.Font,
			FontSize = look.Size - 1,
			Foreground = look.Theme.Muted,
			TextWrapping = TextWrapping.Wrap,
			Margin = new Thickness(2, 4, 0, 6)
		};

		var content = new StackPanel { Spacing = 0 };
		content.Children.Add(grid);
		content.Children.Add(hint);
		row.SetDetail(content, Math.Max(grid.ContentWidth, 420));
	}

	// --- looking at the system ---------------------------------------------------------------------------------

	// Reads the devices, brings the database and the system in step, and draws. background: the timer's look - it
	// is skipped while the panel isn't showing or a box is being typed in, so it costs nothing then.
	private async Task LookAsync(bool background) {
		if (background && !Showing()) {
			return;
		}

		if (busy) {
			again = true;
			return;
		}

		busy = true;
		var token = lifetime.Token;

		try {
			do {
				again = false;
				await ReadAsync(token);
			}
			while (again && !token.IsCancellationRequested);
		}
		finally {
			busy = false;
		}
	}

	private async Task ReadAsync(CancellationToken token) {
		IReadOnlyList<AudioDevice> read;

		try {
			read = await backend.ListAsync(Kind, token);
			readError = null;
		}
		catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException) {
			readError = exception.Message;
			devices = [];
			Show(force: true);
			return;
		}

		if (!db.Available) {
			dbText = "Not kept in the database yet: no command window is ready.";
			dbProblem = false;
		}
		else {
			try {
				var result = await db.SyncAsync(Kind, backend.Name, read, (device, value, wanted) => backend.SetAsync(Kind, device.Id, value.Key, wanted, token), token);

				if (result.Applied > 0) {
					Host.Report($"Applied {result.Applied} change{(result.Applied == 1 ? "" : "s")} made in the database.", isError: false);
					read = await backend.ListAsync(Kind, token);
				}

				dbProblem = result.Problems.Count > 0;
				dbText = dbProblem
					? result.Problems[0] + (result.Problems.Count > 1 ? $" (and {result.Problems.Count - 1} more)" : "")
					: $"Kept in {AudioDb.FileName}: change a value there and it is set here.";
			}
			catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
				dbProblem = true;
				dbText = $"The database isn't in step: {exception.Message}";
			}
		}

		devices = read;
		Show(force: false);
	}

	// Whether the panel is on the screen (a tab behind another isn't) and not in the middle of being typed in.
	private bool Showing() {
		if (!View.IsLoaded || View.XamlRoot is not { } root || View.ActualWidth <= 0 || View.ActualHeight <= 0) {
			return false;
		}

		return FocusManager.GetFocusedElement(root) is not TextBox;
	}

	// --- changing a value --------------------------------------------------------------------------------------

	// What was typed or chosen, set on the system, then read back.
	private async Task ChangeAsync(AudioDevice device, AudioValue value, string typed) {
		string wanted;

		try {
			wanted = value.Canon(typed);
		}
		catch (FormatException exception) {
			Host.Report(exception.Message, isError: true);
			return;
		}

		if (wanted == value.Value) {
			return;
		}

		try {
			await backend.SetAsync(Kind, device.Id, value.Key, wanted, lifetime.Token);

			var shown = (value with { Value = wanted }).Shown;
			Host.Report($"{device.Title}: {value.Label} is now {shown}.", isError: false);
		}
		catch (InvalidOperationException exception) {
			Host.Report($"{device.Title} - {value.Label}: {exception.Message}", isError: true);
		}

		await LookAsync(background: false);
	}

	// A double-click on a value of an open device.
	private async Task EditAsync(TableView grid, AudioDevice device, AudioValue value, TableHit hit) {
		if (!value.Writable) {
			Host.Report($"{value.Label} can't be changed here{(string.IsNullOrEmpty(value.Note) ? "." : ": " + value.Note)}", isError: false);
			return;
		}

		switch (value.Type) {
			case AudioType.Toggle:
				await ChangeAsync(device, value, value.Value == "true" ? "false" : "true");
				return;

			case AudioType.Choice:
				var menu = new MenuFlyout();

				foreach (var option in value.Choices ?? []) {
					var item = new MenuFlyoutItem { Text = option };
					item.Click += (_, _) => Run(() => ChangeAsync(device, value, option));
					menu.Items.Add(item);
				}

				menu.ShowAt(hit.Cell, hit.Position);
				return;

			default:
				if (hit.Column != 1) {
					Host.Report("Double-click the value to change it.", isError: false);
					return;
				}

				grid.BeginEdit(hit, text => Run(() => ChangeAsync(device, value, text)));
				await Task.CompletedTask;
				return;
		}
	}

	// A double-click on a device's own row: Default, Volume and Mute are the quick ones.
	private async Task QuickChangeAsync(TableHit hit) {
		if (hit.Row?.Tag is not AudioDevice device || view is null) {
			return;
		}

		switch (hit.Column) {
			case 2 when device.Find(AudioKeys.Default) is { } isDefault:
				if (isDefault.Value == "true") {
					Host.Report($"{device.Title} is the default device already.", isError: false);
				}
				else if (!isDefault.Writable) {
					Host.Report($"{device.Title} can't be made the default here{(string.IsNullOrEmpty(isDefault.Note) ? "." : ": " + isDefault.Note)}", isError: false);
				}
				else {
					await ChangeAsync(device, isDefault, "true");
				}

				break;

			case 3 when device.Find(AudioKeys.Volume) is { Writable: true } volume:
				view.BeginEdit(hit, text => Run(() => ChangeAsync(device, volume, text)));
				break;

			case 4 when device.Find(AudioKeys.Mute) is { Writable: true } mute:
				await ChangeAsync(device, mute, mute.Value == "true" ? "false" : "true");
				break;
		}
	}

	private MenuFlyout DeviceMenu(AudioDevice device) {
		var menu = new MenuFlyout();

		void Add(string text, bool enabled, Action action) {
			var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
			item.Click += (_, _) => action();
			menu.Items.Add(item);
		}

		var isDefault = device.Find(AudioKeys.Default);
		var comm = device.Find(AudioKeys.DefaultComm);
		var mute = device.Find(AudioKeys.Mute);

		Add("Make this the default device", isDefault is { Writable: true, Value: "false" }, () => Run(() => ChangeAsync(device, isDefault!, "true")));

		if (comm is not null) {
			Add("Make this the default communications device", comm is { Writable: true, Value: "false" }, () => Run(() => ChangeAsync(device, comm, "true")));
		}

		if (mute is not null) {
			Add(mute.Value == "true" ? "Unmute" : "Mute", mute.Writable, () => Run(() => ChangeAsync(device, mute, mute.Value == "true" ? "false" : "true")));
		}

		menu.Items.Add(new MenuFlyoutSeparator());
		Add("Copy the name", true, () => Host.CopyText(device.Title));
		Add("Copy the system's id", true, () => Host.CopyText(device.Id));
		return menu;
	}

	// --- plumbing ------------------------------------------------------------------------------------------------

	// Starts work from an event: what goes wrong is said in the panel's status line, never thrown into the UI.
	private async void Run(Func<Task> work) {
		try {
			await work();
		}
		catch (OperationCanceledException) {
			// The panel was closed or reloaded.
		}
		catch (Exception exception) {
			Host.Report(exception.Message, isError: true);
		}
	}
}

internal sealed class AudioPanelState {
	public Dictionary<string, double> Widths { get; set; } = [];
	public Dictionary<string, double> ValueWidths { get; set; } = [];
}

[Panel("hardware.audio.playback", "Audio playback", Xaml = "Hardware/AudioPanel.xaml", Icon = 0xE767, Group = PanelGroup.System)]
public sealed class AudioPlaybackPanel : AudioPanelBase {
	protected override bool IsRecording => false;
}

[Panel("hardware.audio.recording", "Audio recording", Xaml = "Hardware/AudioPanel.xaml", Icon = 0xE720, Group = PanelGroup.System)]
public sealed class AudioRecordingPanel : AudioPanelBase {
	protected override bool IsRecording => true;
}
