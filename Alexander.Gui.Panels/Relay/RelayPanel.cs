using System.Globalization;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Windows.ApplicationModel.DataTransfer;

namespace Alexander.Gui.Panels.Relay;

// Relay - logic. Where the phone app's cloud relays stand: which one the PC is working through, how close each is to its free
// limits (requests, data, CPU, awake time), whether it can be reached, what the agent did lately (the output pane).
// The agent itself (RelayAgent) lives in this assembly and is started by PhoneApi.Attach; this only shows it and turns things on and off:
//   * Turn on / off - the whole relay (off until you turn it on; nothing is sent anywhere while it is off);
//   * Copy pairing code - the text the phone app takes to pair (holds the phone keys and the signing secret: paste it into the phone only);
//   * New signing secret - every paired phone stops working until paired again;
//   * Users (RelayFriendsView, between the buttons and the servers) - tokens for other people: a label, who used it, which workers they see, revoke;
//   * for each server: use this one / choose by itself, turn off, the server's own request log (admin key), remove.
// Refreshes itself every 2 seconds, but only redraws when something changed; the ⟳ checks every server now.
[Panel("relay", "Relay", Xaml = "Relay/RelayPanel.xaml", Icon = 0xE753, Group = PanelGroup.System)]
public sealed class RelayPanel : PanelLogic {
	private Border banner = null!;
	private TextBlock bannerTitle = null!;
	private TextBlock bannerDetail = null!;
	private string lastBanner = "";
	private bool? lastPowerOn;
	private TextBlock summary = null!;
	private Button power = null!;
	private StackPanel sections = null!;
	private DispatcherTimer? timer;
	private RelayFriendsView? friendsView;
	private string lastKey = "";
	private string lastLog = "";

	protected override void OnAttached() {
		banner = Part<Border>("StatusBanner");
		bannerTitle = Part<TextBlock>("StatusTitle");
		bannerDetail = Part<TextBlock>("StatusDetail");
		summary = Part<TextBlock>("Summary");
		power = Part<Button>("Power");
		sections = Part<StackPanel>("Sections");

		power.Click += (_, _) => Safely(() => {
			if (RelayAgent.Current is { } agent) {
				agent.SetEnabled(!agent.Status().Enabled);
				Show(force: true);
			}
		});

		Part<Button>("CheckNow").Click += async (_, _) => await CheckAsync();
		Part<Button>("CopyCode").Click += (_, _) => CopyCode();
		Part<Button>("CopyWidget").Click += (_, _) => CopyWidgetCode();
		Part<Button>("NewSecret").Click += async (_, _) => await NewSecretAsync();
		friendsView = new RelayFriendsView(Part<StackPanel>("Friends"), Part<Border>("UsersBanner"), Part<TextBlock>("UsersTitle"), Part<TextBlock>("UsersDetail"), Part<Button>("AddFriend"), Host, () => sections.XamlRoot, ToneBrush);

		timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
		timer.Tick += (_, _) => Show(force: false);
		timer.Start();

		Show(force: true);
	}

	public override void Dispose() {
		timer?.Stop();
		base.Dispose();
	}

	public override bool CanRefresh => true;

	public override async Task RefreshAsync(CancellationToken cancellationToken) {
		if (RelayAgent.Current is { } agent) {
			await agent.ProbeAllAsync(cancellationToken);
			agent.RequestFriendProfiles();
		}

		Show(force: true);
	}

	// --- drawing ----------------------------------------------------------------------------------------------------

	private void Show(bool force) {
		var agent = RelayAgent.Current;

		if (agent is null) {
			ShowBanner("off", "Starting...", "The relay agent isn't running yet (the panels are loading).");
			summary.Text = "";
			power.IsEnabled = false;

			if (force || lastKey != "none") {
				sections.Children.Clear();
				lastKey = "none";
			}

			return;
		}

		var status = agent.Status();
		power.IsEnabled = true;
		power.Content = status.Enabled ? "Turn off" : "Turn on";

		// Green while pressing it would turn the relay on, red while it would turn it off.
		if (lastPowerOn != !status.Enabled) {
			lastPowerOn = !status.Enabled;
			ColourPower(power, willTurnOn: !status.Enabled);
		}

		var (tone, title, detail) = Headline(status);
		ShowBanner(tone, title, detail);

		summary.Text = !status.Enabled
			? $"{status.Targets.Count} server{(status.Targets.Count == 1 ? "" : "s")} set up. Nothing is sent anywhere while it is off."
			: $"{status.CommandsDone} command{(status.CommandsDone == 1 ? "" : "s")} done, {status.CommandsRefused} refused{(status.LastPush is { } push ? $"; state last sent {Local(push)}" : "")}.";

		if (status.Enabled && !status.HasSign) {
			summary.Text += " No signing secret yet: it is made as soon as there is a server.";
		}

		ShowLog(agent);
		friendsView?.Show(agent, force);

		// Rebuilding under the pointer would eat a click: only when something that is drawn changed.
		var key = string.Join("|", status.Targets.Select(target =>
			$"{target.Name}/{target.State}/{target.Level}/{target.Enabled}/{target.AgentOnline}/{target.Error}/{target.RetryAt}/{string.Join(',', target.Meters.Select(meter => (int)meter.Percent))}")) + $"/{status.Active}/{status.Pinned}/{status.Enabled}";

		if (!force && key == lastKey) {
			return;
		}

		lastKey = key;
		sections.Children.Clear();

		if (status.Targets.Count == 0) {
			sections.Children.Add(new TextBlock {
				Text = "No server yet. Run one of the Deploy-*.ps1 scripts in Alexander.ProxyServer\\deploy (or Tools\\Relay.ps1) to set one up: it drops the new server's keys in the relay folder and they show up here by themselves.",
				TextWrapping = TextWrapping.Wrap,
				FontSize = 12,
				Opacity = 0.7
			});
			return;
		}

		foreach (var target in status.Targets) {
			sections.Children.Add(Card(agent, status, target));
		}
	}

	private void ShowLog(RelayAgent agent) {
		var text = string.Join("\n", agent.LogLines());

		if (text != lastLog) {
			lastLog = text;
			Host.Output.Replace(text);
		}
	}

	private UIElement Card(RelayAgent agent, RelayStatus status, RelayTargetStatus target) {
		var panel = new StackPanel { Spacing = 3 };

		var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		head.Children.Add(new TextBlock { Text = target.Name, FontWeight = FontWeights.SemiBold });
		head.Children.Add(new TextBlock { Text = StateText(target.State), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = ToneBrush(StateTone(target.State)), VerticalAlignment = VerticalAlignment.Center });
		panel.Children.Add(head);
		panel.Children.Add(new TextBlock { Text = $"{target.Kind} · {target.Host}", FontSize = 11, Opacity = 0.6 });

		foreach (var line in Lines(status, target)) {
			panel.Children.Add(new TextBlock { Text = line, FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 });
		}

		foreach (var meter in target.Meters.Where(item => item.Limit > 0)) {
			panel.Children.Add(new TextBlock { Text = $"{MeterName(meter.Name)}: {MeterValue(meter.Name, meter.Used)} of {MeterValue(meter.Name, meter.Limit)} ({meter.Percent:0}%)", FontSize = 11, Opacity = 0.7 });
			panel.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = Math.Min(100, meter.Percent), Height = 4 });
		}

		var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };

		if (target.Enabled) {
			var pinned = status.Pinned && status.Active == target.Name;
			buttons.Children.Add(MakeButton(pinned ? "Choose by itself" : "Use this one", () => Safely(() => {
				agent.Pin(pinned ? null : target.Name);
				Show(force: true);
			})));
		}

		var toggle = MakeButton(target.Enabled ? "Turn off" : "Turn on", () => Safely(() => {
			agent.SetTargetEnabled(target.Name, !target.Enabled);
			Show(force: true);
		}));

		ColourPower(toggle, willTurnOn: !target.Enabled);
		buttons.Children.Add(toggle);
		buttons.Children.Add(MakeButton("Server log", async () => await ServerLogAsync(agent, target.Name)));
		buttons.Children.Add(MakeButton("Remove", async () => {
			if (await ConfirmAsync($"Remove {target.Name}?", "The PC forgets this server and its keys. The server itself keeps running; delete it at the cloud provider (the Deploy script's -Remove does that).", "Remove")) {
				Safely(() => {
					agent.RemoveTarget(target.Name);
					Show(force: true);
				});
			}
		}));
		panel.Children.Add(buttons);

		return new Border {
			Child = panel,
			Padding = new Thickness(10, 8, 10, 8),
			CornerRadius = new CornerRadius(4),
			BorderThickness = new Thickness(1),
			BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 128, 128, 128))
		};
	}

	private static Button MakeButton(string label, Action click) {
		var button = new Button { Content = label, Height = 26, MinHeight = 0, Padding = new Thickness(10, 0, 10, 0), FontSize = 12 };
		button.Click += (_, _) => click();
		return button;
	}

	private static IEnumerable<string> Lines(RelayStatus status, RelayTargetStatus target) {
		if (!target.Enabled) {
			yield return "Turned off here: the PC doesn't use or look at it.";
			yield break;
		}

		if (status.Active == target.Name) {
			yield return "The PC is connected here: this is where the phone's commands arrive.";
		}
		else if (target.AgentOnline == true) {
			yield return "The relay says a PC is connected here too.";
		}

		if (target.Error is { Length: > 0 } error) {
			yield return $"{error}{(target.RetryAt is { } retry ? $"; trying again {Local(retry)}" : "")}.";
		}

		if (target.LatencyMs is { } latency) {
			yield return $"Answers in {latency} ms{(target.LastOk is { } ok ? $" (last good {Local(ok)})" : "")}.";
		}

		if (target.Level is "near" or "over" && target.Worst is { Length: > 0 } worst) {
			yield return $"{(target.Level == "over" ? "At" : "Near")} its limit for {MeterName(worst).ToLowerInvariant()}{(target.ResetAt is { } reset ? $"; counts start over {Local(reset)}" : "")}.";
		}
	}

	// --- the status header and the colours ---------------------------------------------------------------------------
	// Tones: good (green) | warn (amber) | bad (red) | off (grey).

	// How things stand, in one word, and the server in use: what the header at the top shows.
	private static (string Tone, string Title, string Detail) Headline(RelayStatus status) {
		if (status.Targets.Count == 0) {
			return ("off", "No server set up", "Run one of the Deploy-*.ps1 scripts to set one up.");
		}

		if (!status.Enabled) {
			return ("off", "Relay off", "Nothing is sent anywhere. Turn it on to let the phone reach this PC.");
		}

		var current = status.Active is { } name ? status.Targets.FirstOrDefault(target => target.Name == name) : null;

		if (current is null) {
			var broken = status.Targets.Where(target => target.Enabled && target.State is "down" or "rejected" or "over").ToList();
			var why = status.Problem ?? (broken.Count > 0 ? string.Join("; ", broken.Select(target => $"{target.Name}: {StateText(target.State)[2..]}")) : "looking for a server");
			return (broken.Count > 0 ? "bad" : "warn", broken.Count > 0 ? "Not connected" : "Connecting...", $"{why}.");
		}

		var parts = new List<string> { $"Working through {current.Name} ({current.Kind}){(status.Pinned ? ", chosen by you" : "")}" };

		if (current.LatencyMs is { } latency) {
			parts.Add($"answers in {latency} ms");
		}

		if (current.LastOk is { } ok) {
			parts.Add($"last good {Local(ok)}");
		}

		if (current.Level is "near" or "over" && current.Worst is { Length: > 0 } worst) {
			parts.Add($"{(current.Level == "over" ? "at" : "near")} its limit for {MeterName(worst).ToLowerInvariant()}");
		}

		if (current.Error is { Length: > 0 } error) {
			parts.Add($"last call failed: {error}");
		}

		var tone = current.Level == "over" ? "bad" : current.Level == "near" || current.Error is { Length: > 0 } ? "warn" : "good";

		var title = current.Level == "over" ? "Connected - at a limit"
			: current.Level == "near" ? "Connected - near a limit"
			: current.Error is { Length: > 0 } ? "Connected - last call failed"
			: "Connected";

		return (tone, title, string.Join(" · ", parts) + ".");
	}

	// Redrawn only when it changes (the panel looks again every 2 seconds).
	private void ShowBanner(string tone, string title, string detail) {
		var key = $"{tone}|{title}|{detail}";

		if (key == lastBanner) {
			return;
		}

		lastBanner = key;
		banner.Background = ToneBrush(tone, 0x2E);
		banner.BorderBrush = ToneBrush(tone);
		bannerTitle.Text = $"● {title}";
		bannerTitle.Foreground = ToneBrush(tone);
		bannerDetail.Text = detail;
	}

	private static string StateTone(string state) => state switch {
		"active" => "good",
		"near" => "warn",
		"over" or "down" or "rejected" => "bad",
		_ => "off"
	};

	private Windows.UI.Color ToneColor(string tone) => tone switch {
		"good" => ColorOf(Host.Theme.Success, 0x3F, 0xB9, 0x50),
		"bad" => ColorOf(Host.Theme.Danger, 0xF8, 0x51, 0x49),
		"warn" => Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xA5, 0x3B),
		_ => Windows.UI.Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)
	};

	private static Windows.UI.Color ColorOf(Brush brush, byte red, byte green, byte blue) =>
		brush is SolidColorBrush solid ? solid.Color : Windows.UI.Color.FromArgb(0xFF, red, green, blue);

	private SolidColorBrush ToneBrush(string tone, byte alpha = 0xFF) {
		var color = ToneColor(tone);
		return new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, color.R, color.G, color.B));
	}

	// The run / stop button: "Turn on" green, "Turn off" red, with a lighter and a darker shade for the pointer over it and pressed.
	// Set as the button template's own colour resources too, because the template swaps in its theme colours for those two states
	// and would turn a plain Background grey the moment the pointer moves onto it.
	private static readonly SolidColorBrush OnNormal = Solid(0x2E, 0xA0, 0x43), OnHover = Solid(0x3F, 0xB9, 0x50), OnPressed = Solid(0x23, 0x86, 0x36);
	private static readonly SolidColorBrush OffNormal = Solid(0xDA, 0x36, 0x33), OffHover = Solid(0xF8, 0x51, 0x49), OffPressed = Solid(0xB6, 0x23, 0x24);
	private static readonly SolidColorBrush White = Solid(0xFF, 0xFF, 0xFF);

	private static SolidColorBrush Solid(byte red, byte green, byte blue) => new(Windows.UI.Color.FromArgb(0xFF, red, green, blue));

	private static void ColourPower(Button button, bool willTurnOn) {
		var (normal, hover, pressed) = willTurnOn ? (OnNormal, OnHover, OnPressed) : (OffNormal, OffHover, OffPressed);

		button.Background = normal;
		button.BorderBrush = normal;
		button.Foreground = White;

		var resources = button.Resources;
		resources["ButtonBackground"] = normal;
		resources["ButtonBackgroundPointerOver"] = hover;
		resources["ButtonBackgroundPressed"] = pressed;
		resources["ButtonBorderBrush"] = normal;
		resources["ButtonBorderBrushPointerOver"] = hover;
		resources["ButtonBorderBrushPressed"] = pressed;
		resources["ButtonForeground"] = White;
		resources["ButtonForegroundPointerOver"] = White;
		resources["ButtonForegroundPressed"] = White;
	}

	private static string StateText(string state) => state switch {
		"active" => "● working through it",
		"standby" => "○ standby",
		"near" => "◐ near a limit",
		"over" => "✕ at a limit",
		"down" => "✕ can't be reached",
		"rejected" => "✕ key refused",
		"off" => "– off",
		_ => "? not checked yet"
	};

	private static string MeterName(string name) => name switch {
		"requests" => "Requests",
		"bytesOut" => "Data sent",
		"cpuSeconds" => "CPU time",
		"awakeSeconds" => "Awake time",
		_ => name
	};

	private static string MeterValue(string name, double value) => name switch {
		"bytesOut" => value >= 1e9 ? $"{value / 1e9:0.00} GB" : $"{value / 1e6:0.0} MB",
		"cpuSeconds" or "awakeSeconds" => value >= 3600 ? $"{value / 3600:0.0} h" : $"{value / 60:0} min",
		_ => value.ToString("N0", CultureInfo.CurrentCulture)
	};

	private static string Local(string iso) => DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? Local(at) : iso;

	private static string Local(DateTimeOffset at) {
		var local = at.ToLocalTime();
		return local.Date == DateTime.Today ? local.ToString("HH:mm:ss", CultureInfo.CurrentCulture) : local.ToString("MMM d HH:mm", CultureInfo.CurrentCulture);
	}

	// --- doing ------------------------------------------------------------------------------------------------------

	private void Safely(Action work) {
		try {
			work();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException) {
			Host.Report($"Relay: {exception.Message}", isError: true);
		}
	}

	private async Task CheckAsync() {
		if (RelayAgent.Current is { } agent) {
			await agent.ProbeAllAsync(CancellationToken.None);
			Show(force: true);
		}
	}

	private void CopyCode() {
		if (RelayAgent.Current is not { } agent) {
			return;
		}

		var code = agent.PairingText(out var why);

		if (code is null) {
			Host.Report($"No pairing code: {why}.", isError: true);
			return;
		}

		try {
			var package = new DataPackage();
			package.SetText(code);
			Clipboard.SetContent(package);
			Host.Report("Pairing code copied. It holds the phone keys and the signing secret: paste it into the phone app, then clear the clipboard.", isError: false);
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			Host.Report("Couldn't reach the clipboard.", isError: true);
		}
	}

	// The home-screen widget's code: the same idea as the pairing code, but it holds only read-only keys (no signing secret), so the widget can look and never send.
	private void CopyWidgetCode() {
		if (RelayAgent.Current is not { } agent) {
			return;
		}

		var code = agent.WidgetPairingText(out var why);

		if (code is null) {
			Host.Report($"No widget code: {why}.", isError: true);
			return;
		}

		try {
			var package = new DataPackage();
			package.SetText(code);
			Clipboard.SetContent(package);
			Host.Report("Widget code copied. It holds a read-only key: paste it into the widget app on the phone, then clear the clipboard.", isError: false);
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			Host.Report("Couldn't reach the clipboard.", isError: true);
		}
	}

	private async Task NewSecretAsync() {
		if (RelayAgent.Current is { } agent && await ConfirmAsync("Make a new signing secret?", "Every phone paired so far stops working until it is paired again with a new pairing code. Do this if a code leaked or a phone was lost.", "Make it")) {
			Safely(() => {
				agent.NewSignSecret();
				Host.Report("New signing secret made: pair the phone again.", isError: false);
				Show(force: true);
			});
		}
	}

	private async Task ServerLogAsync(RelayAgent agent, string name) {
		var text = await agent.ServerLogAsync(name, CancellationToken.None);

		var box = new TextBox {
			Text = text.Length == 0 ? "Nothing logged yet." : text,
			IsReadOnly = true,
			AcceptsReturn = true,
			TextWrapping = TextWrapping.NoWrap,
			FontFamily = new FontFamily("Consolas"),
			FontSize = 12,
			MinWidth = 720,
			Height = 420
		};

		ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
		ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);

		var dialog = new ContentDialog {
			Title = $"{name}: the server's request log",
			Content = box,
			PrimaryButtonText = "Copy all",
			CloseButtonText = "Close",
			XamlRoot = sections.XamlRoot
		};

		try {
			if (await dialog.ShowAsync() == ContentDialogResult.Primary) {
				var package = new DataPackage();
				package.SetText(text);
				Clipboard.SetContent(package);
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			// Another dialog is open.
		}
	}

	private async Task<bool> ConfirmAsync(string title, string text, string ok) {
		var dialog = new ContentDialog {
			Title = title,
			Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
			PrimaryButtonText = ok,
			CloseButtonText = "Cancel",
			XamlRoot = sections.XamlRoot
		};

		try {
			return await dialog.ShowAsync() == ContentDialogResult.Primary;
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			return false;
		}
	}
}
