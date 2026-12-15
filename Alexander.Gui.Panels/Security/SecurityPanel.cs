using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Security;

// What's kept between runs: which interface to record.
internal sealed class SecurityState {
	public string? Interface { get; set; }
	public bool Monitor { get; set; }
	public int MonitorSeconds { get; set; } = 60;

	// Start the monitor while Alexander is in sleep mode (and stop it when it ends).
	public bool ScanWhenSleeping { get; set; } = true;

	// The monitor now on was started by sleep mode (so waking stops it), and whether the capture was
	// already running then (if so, waking leaves it running).
	public bool AutoMonitor { get; set; }
	public bool CaptureWasRunning { get; set; }

	// The sub tab open: network, os or credentials.
	public string? Tab { get; set; }
}

// Security - logic. Records this PC's traffic to files with Wireshark's dumpcap
// and scans them for addresses on threat lists (tshark reads the files):
//   * Capture: pick an interface, Start / Stop. A ring of .pcapng files in
//     <data>\captures (50 MB or 10 minutes each, the last 100 kept). It runs as
//     its own process (pid in capture.pid), so it keeps going when this panel reloads.
//   * Lists: text files in <data>\lists, one IPv4 or IPv6 address or CIDR range per line
//     (# starts a comment). A country's ranges are a list like any other. Lists are
//     only downloaded when you ask for a country: add other files you trust yourself.
//   * Scan: every IPv4 and IPv6 address in the captures against the lists; the hits are
//     shown and written to <data>\reports\scan_<time>.csv.
//   * Country blocking: pick a country, its ranges are downloaded (ipdeny.com, on confirm) as
//     the list country-xx.txt.
//   * Saved list sets: the lists kept under a name in <data>\list-sets, loaded back later.
//   * Packets: capture N packets live (tshark), or show the last N in the capture files.
// <data> is C:\(Personal)\Tools\NetCapture when it exists, else %AppData%\Alexander\security.
// Needs Wireshark (with Npcap) in Program Files.
[Panel("security", "Security", Xaml = "Security/SecurityPanel.xaml", Icon = 0xEA18, Group = PanelGroup.System)]
public sealed partial class SecurityPanel : PanelLogic {

	private ComboBox interfaces = null!;
	private Button startCapture = null!;
	private Button stopCapture = null!;
	private TextBlock captureStatus = null!;
	private ListView lists = null!;
	private TextBlock listsNote = null!;
	private ComboBox countries = null!;
	private TextBlock countryNote = null!;
	private ComboBox listSets = null!;
	private TextBlock setsNote = null!;
	private TextBox packetCount = null!;
	private Button capturePackets = null!;
	private Button lastPackets = null!;
	private TextBlock packetStatus = null!;
	private TextBox packetResults = null!;

	private CheckBox scanWhenSleeping = null!;

	private CheckBox monitor = null!;
	private TextBox monitorSeconds = null!;
	private TextBlock monitorStatus = null!;

	private readonly HashSet<string> reported = [];
	private readonly Dictionary<string, (long Length, DateTime Written)> monitored = [];
	private readonly Dictionary<DependencyObject, string> lastLogged = [];
	private Button scan = null!;
	private TextBlock scanStatus = null!;
	private TextBox results = null!;

	private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

	private static readonly Lazy<List<CountryChoice>> CountryChoices = new(() => {
		var found = new Dictionary<string, string>();

		try {
			foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures)) {
				try {
					var region = new RegionInfo(culture.Name);
					var code = region.TwoLetterISORegionName.ToLowerInvariant();

					if (code.Length == 2 && code.All(char.IsAsciiLetterLower)) {
						found.TryAdd(code, region.EnglishName);
					}
				}
				catch (ArgumentException) {
				}
			}
		}
		catch (ArgumentException) {
		}

		if (found.Count == 0) {
			foreach (var (code, name) in new[] { ("us", "United States"), ("ru", "Russia"), ("cn", "China"), ("kp", "North Korea"), ("ir", "Iran"), ("de", "Germany"), ("gb", "United Kingdom"), ("fr", "France") }) {
				found[code] = name;
			}
		}

		return found.Select(pair => new CountryChoice(pair.Key, pair.Value)).OrderBy(choice => choice.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
	});

	private const string StateKey = "security";
	private const int FileMegabytes = 50;
	private const int FileMinutes = 10;
	private const int KeepFiles = 100;
	private const int MaxShownHits = 300;

	private static string WiresharkFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Wireshark");
	private static string Dumpcap => Path.Combine(WiresharkFolder, "dumpcap.exe");
	private static string Tshark => Path.Combine(WiresharkFolder, "tshark.exe");

	private static string DataFolder {
		get {
			const string personal = @"C:\(Personal)\Tools\NetCapture";
			return Directory.Exists(personal) ? personal : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "security");
		}
	}

	private static string Captures => Path.Combine(DataFolder, "captures");
	private static string ListsFolder => Path.Combine(DataFolder, "lists");
	private static string Reports => Path.Combine(DataFolder, "reports");
	private static string PidFile => Path.Combine(DataFolder, "capture.pid");

	private sealed record InterfaceChoice(string Number, string Name) {
		public override string ToString() => $"{Number}. {Name}";
	}

	private sealed record ListEntry(string File, string Label) {
		public override string ToString() => Label;
	}

	// A list entry as a range: an IPv4 address is held in the low 32 bits (V6 false).
	private sealed record Range(string List, bool V6, UInt128 Start, UInt128 Mask);

	[GeneratedRegex(@"^(\d+)\.\s+\S+(?:\s+\((.+)\))?\s*$")]
	private static partial Regex InterfaceLine();

	private static UInt128 ToNumber(IPAddress address) {
		UInt128 number = 0;

		foreach (var part in address.GetAddressBytes()) {
			number = (number << 8) | part;
		}

		return number;
	}

	// One list line: an IPv4 or IPv6 address, or a CIDR range of either (# starts a comment).
	private static bool TryParseEntry(string line, out bool v6, out UInt128 start, out UInt128 mask) {
		v6 = false;
		start = mask = 0;
		var text = Regex.Replace(line, "[#;].*$", "").Trim();   // # or ; starts a comment (Spamhaus uses ;)
		var slash = text.IndexOf('/');
		var address = slash < 0 ? text : text[..slash];

		if (address.Length == 0 || address.Contains('%') || !(address.Contains('.') || address.Contains(':')) || !IPAddress.TryParse(address, out var ip)) {
			return false;
		}

		v6 = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
		var total = v6 ? 128 : 32;
		var bits = total;

		if (slash >= 0 && (!int.TryParse(text[(slash + 1)..], out bits) || bits < 0 || bits > total)) {
			return false;
		}

		mask = bits == 0 ? 0 : v6 ? UInt128.MaxValue << (128 - bits) : (UInt128)(uint.MaxValue << (32 - bits));
		start = ToNumber(ip) & mask;
		return true;
	}

	private bool readingPackets;

	private bool autoMonitor;
	private bool captureWasRunning;
	private bool syncing;

	private DispatcherTimer? monitorTimer;
	private bool monitorBusy;

	private DispatcherTimer? timer;
	private bool scanning;
	private bool disposed;

	protected override void OnAttached() {
		interfaces = Part<ComboBox>("Interfaces");
		startCapture = Part<Button>("StartCapture");
		stopCapture = Part<Button>("StopCapture");
		captureStatus = Part<TextBlock>("CaptureStatus");
		lists = Part<ListView>("Lists");
		listsNote = Part<TextBlock>("ListsNote");
		scan = Part<Button>("Scan");
		scanStatus = Part<TextBlock>("ScanStatus");
		results = Part<TextBox>("Results");
		countries = Part<ComboBox>("Countries");
		countryNote = Part<TextBlock>("CountryNote");
		listSets = Part<ComboBox>("ListSets");
		setsNote = Part<TextBlock>("SetsNote");
		packetCount = Part<TextBox>("PacketCount");
		capturePackets = Part<Button>("CapturePackets");
		lastPackets = Part<Button>("LastPackets");
		packetStatus = Part<TextBlock>("PacketStatus");
		packetResults = Part<TextBox>("PacketResults");

		monitor = Part<CheckBox>("Monitor");
		monitorSeconds = Part<TextBox>("MonitorSeconds");
		monitorStatus = Part<TextBlock>("MonitorStatus");
		var saved = Host.LoadState<SecurityState>(StateKey);
		monitorSeconds.Text = Math.Max(15, saved.MonitorSeconds).ToString();
		scanWhenSleeping = Part<CheckBox>("ScanWhenSleeping");
		scanWhenSleeping.IsChecked = saved.ScanWhenSleeping;
		scanWhenSleeping.Click += (_, _) => { SaveSettings(); SyncWithSleep(); };
		autoMonitor = saved.AutoMonitor;
		captureWasRunning = saved.CaptureWasRunning;
		Host.Shared.Posted += key => {
			if (key == SleepLog.SharedKey) {
				SyncWithSleep();
			}
		};
		monitorSeconds.LostFocus += (_, _) => { SaveSettings(); RestartMonitorTimer(); };
		monitor.Checked += (_, _) => StartMonitor();
		monitor.Unchecked += (_, _) => StopMonitor();
		// Whatever a status line or a results box shows is also added to the Output (every panel's output pane:
		// the output button in the tab bar), in order.
		Follow(countryNote, TextBlock.TextProperty, "Country");
		Follow(setsNote, TextBlock.TextProperty, "Sets");
		Follow(packetStatus, TextBlock.TextProperty, "Packets");
		Follow(packetResults, TextBox.TextProperty, "Packets");
		Follow(scanStatus, TextBlock.TextProperty, "Scan");
		Follow(results, TextBox.TextProperty, "Scan");

		countries.ItemsSource = CountryChoices.Value;
		Part<Button>("AddCountry").Click += (_, _) => AddCountryAsync().Forget(Host, "Adding a country list");
		Part<Button>("SaveSet").Click += (_, _) => SaveSetAsync().Forget(Host, "Saving the lists");
		Part<Button>("LoadSet").Click += (_, _) => LoadSetAsync().Forget(Host, "Loading the lists");
		Part<Button>("DeleteSet").Click += (_, _) => DeleteSetAsync().Forget(Host, "Deleting the set");
		capturePackets.Click += (_, _) => ShowPacketsAsync(live: true).Forget(Host, "Capturing packets");
		lastPackets.Click += (_, _) => ShowPacketsAsync(live: false).Forget(Host, "Reading packets");

		startCapture.Click += (_, _) => StartCapture();
		stopCapture.Click += (_, _) => StopCapture();
		Part<Button>("AddListFile").Click += (_, _) => AddListFileAsync().Forget(Host, "Adding a list");
		Part<Button>("PasteList").Click += (_, _) => PasteListAsync().Forget(Host, "Adding a list");
		Part<Button>("RemoveList").Click += (_, _) => RemoveListAsync().Forget(Host, "Removing a list");
		Part<Button>("OpenFolder").Click += (_, _) => {
			Directory.CreateDirectory(DataFolder);
			Host.OpenPath(DataFolder);
		};

		scan.Click += (_, _) => ScanAsync().Forget(Host, "Scanning");
		interfaces.SelectionChanged += (_, _) => {
			SaveSettings();
		};

		timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
		timer.Tick += (_, _) => {
			ShowCapture();
			SyncWithSleep();
		};
		timer.Start();

		if (!File.Exists(Dumpcap) || !File.Exists(Tshark)) {
			captureStatus.Text = $"Wireshark isn't in {WiresharkFolder}: install it (with Npcap) to capture and scan.";
			startCapture.IsEnabled = stopCapture.IsEnabled = scan.IsEnabled = false;
		} else {
			LoadInterfacesAsync().Forget(Host, "Reading the interfaces");
		}

		ShowLists();
		ShowSets();
		ShowCapture();

		// A reload of the panel carries on monitoring (the capture itself never stopped).
		if (saved.Monitor) {
			monitor.IsChecked = true;
		}

		AttachTabs(saved.Tab);
		SyncWithSleep();
	}

	public override void Dispose() {
		disposed = true;
		Host.ThemeChanged -= StyleSubTabs;
		timer?.Stop();
		monitorTimer?.Stop();
		base.Dispose();
	}

	// --- output --------------------------------------------------------------------

	private void Follow(DependencyObject box, DependencyProperty property, string area) {
		box.RegisterPropertyChangedCallback(property, (_, _) => {
			var text = (box as TextBlock)?.Text ?? (box as TextBox)?.Text ?? "";

			// Skip blanks and a status that was only set again (a refresh).
			if (disposed || text.Length == 0 || (lastLogged.TryGetValue(box, out var last) && last == text)) {
				return;
			}

			lastLogged[box] = text;
			AddLog(area, text);
		});
	}

	private void AddLog(string area, string text) {
		var line = text.Contains('\n') ? $"{Environment.NewLine}{text.TrimEnd()}" : text;
		Host.Output.WriteLine($"{area}: {line}", timestamp: true);
	}

	// --- monitor -------------------------------------------------------------------
	// While on: the capture is kept running (restarted if it stops) and, every N seconds, the capture
	// files that are new or have grown are scanned. Each address + list match is reported once per
	// monitoring session: in the Output, as a toast, and appended to <data>\reports\monitor.csv.

	// What was already reported (address | list | capture file), kept in <data>\reports\monitor-seen.txt,
	// so a panel reload or a restart of the monitor doesn't report the same capture again.
	private static string SeenFile => Path.Combine(Reports, "monitor-seen.txt");

	private void LoadSeen() {
		try {
			if (File.Exists(SeenFile)) {
				reported.UnionWith(File.ReadLines(SeenFile).Where(line => line.Length > 0));
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	private static void SaveSeen(IEnumerable<string> keys) {
		try {
			Directory.CreateDirectory(Reports);
			File.AppendAllLines(SeenFile, keys);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	private int MonitorSeconds => int.TryParse(monitorSeconds.Text.Trim(), out var seconds) ? Math.Max(15, seconds) : 60;

	private void SaveSettings() {
		var interfaceNumber = (interfaces.SelectedItem as InterfaceChoice)?.Number ?? Host.LoadState<SecurityState>(StateKey).Interface;
		Host.SaveState(StateKey, new SecurityState {
			Interface = interfaceNumber,
			Monitor = monitor.IsChecked == true,
			MonitorSeconds = MonitorSeconds,
			ScanWhenSleeping = scanWhenSleeping.IsChecked == true,
			AutoMonitor = autoMonitor,
			CaptureWasRunning = captureWasRunning,
			Tab = currentTab
		});
	}

	// Sleep mode (SleepLog, set by the GUI: the moon button, or by itself after an idle hour): on, the
	// monitor starts if it wasn't already; when it ends, a monitor that sleep started is stopped again
	// (and the capture too, unless it was already running). A monitor you started yourself stays.
	private void SyncWithSleep() {
		if (disposed || syncing || scanWhenSleeping.IsChecked != true) {
			return;
		}

		var sleeping = SleepLog.Sleeping;

		if (sleeping && !autoMonitor && monitor.IsChecked != true) {
			syncing = true;

			try {
				autoMonitor = true;
				captureWasRunning = RunningCapture() is not null;
				AddLog("Sleep", "Sleep mode is on: capturing and scanning.");
				monitor.IsChecked = true;
			}
			finally {
				syncing = false;
			}
		} else if (!sleeping && autoMonitor) {
			syncing = true;

			try {
				autoMonitor = false;
				monitor.IsChecked = false;

				if (!captureWasRunning) {
					StopCapture();
				}

				AddLog("Sleep", "Awake: monitoring stopped" + (captureWasRunning ? " (the capture was already running, so it carries on)." : "."));
				SaveSettings();
			}
			finally {
				syncing = false;
			}
		}
	}

	private void RestartMonitorTimer() {
		monitorTimer?.Stop();

		if (monitor.IsChecked == true && !disposed) {
			monitorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(MonitorSeconds) };
			monitorTimer.Tick += (_, _) => MonitorTickAsync().Forget(Host, "Monitoring");
			monitorTimer.Start();
		}
	}

	private void StartMonitor() {
		SaveSettings();
		monitored.Clear();
		LoadSeen();
		AddLog("Monitor", $"Started: scanning every {MonitorSeconds} seconds.");
		RestartMonitorTimer();
		MonitorTickAsync().Forget(Host, "Monitoring");
	}

	private void StopMonitor() {
		monitorTimer?.Stop();

		if (!syncing) {
			autoMonitor = false;   // turned off by hand: sleep mode no longer owns it
		}

		SaveSettings();

		if (!disposed) {
			monitorStatus.Text = "Monitor off. The capture, if running, carries on until you press Stop.";
			AddLog("Monitor", "Stopped.");
		}
	}

	private async Task MonitorTickAsync() {
		if (monitorBusy || disposed || monitor.IsChecked != true) {
			return;
		}

		monitorBusy = true;

		try {
			if (RunningCapture() is null && interfaces.SelectedItem is InterfaceChoice && File.Exists(Dumpcap)) {
				StartCapture();
			}

			var ranges = LoadRanges();

			if (ranges.Count == 0) {
				monitorStatus.Text = "No list entries loaded: add a list first.";
				return;
			}

			var changed = (Directory.Exists(Captures) ? new DirectoryInfo(Captures).GetFiles("*.pcap*") : [])
				.Where(file => !monitored.TryGetValue(file.Name, out var known) || known != (file.Length, file.LastWriteTimeUtc))
				.OrderBy(file => file.LastWriteTimeUtc)
				.ToList();

			if (changed.Count == 0) {
				monitorStatus.Text = $"{DateTime.Now:HH:mm:ss}: nothing new to scan. {reported.Count:N0} match{(reported.Count == 1 ? "" : "es")} so far.";
				return;
			}

			var (distinct, hits, error) = await Task.Run(() => ScanFiles(changed, ranges, _ => { }));

			if (disposed) {
				return;
			}

			if (error is not null) {
				monitorStatus.Text = $"{DateTime.Now:HH:mm:ss}: couldn't scan: {error}";
				return;
			}

			foreach (var file in changed) {
				monitored[file.Name] = (file.Length, file.LastWriteTimeUtc);
			}

			var fresh = hits.Where(hit => reported.Add($"{hit.Address}|{hit.List}|{hit.File}")).ToList();

			if (fresh.Count > 0) {
				SaveSeen(fresh.Select(hit => $"{hit.Address}|{hit.List}|{hit.File}"));
			}

			monitorStatus.Text = $"{DateTime.Now:HH:mm:ss}: scanned {changed.Count:N0} file{(changed.Count == 1 ? "" : "s")}, {distinct:N0} addresses, {fresh.Count:N0} new match{(fresh.Count == 1 ? "" : "es")}. {reported.Count:N0} so far.";

			if (fresh.Count == 0) {
				return;
			}

			foreach (var hit in fresh) {
				AddLog("MATCH", $"{hit.Address}  {hit.Count:N0} packets  {hit.List}  ({hit.File})");
			}

			Host.Report($"Security monitor: {fresh.Count:N0} new match{(fresh.Count == 1 ? "" : "es")}, first {fresh[0].Address} ({fresh[0].List}).", isError: true);

			try {
				Directory.CreateDirectory(Reports);
				var path = Path.Combine(Reports, "monitor.csv");
				var csv = new StringBuilder(File.Exists(path) ? "" : "Time,Address,List,Packets,File\r\n");

				foreach (var hit in fresh) {
					csv.Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss},{hit.Address},{hit.List},{hit.Count},{hit.File}\r\n");
				}

				await File.AppendAllTextAsync(path, csv.ToString());
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			}
		}
		finally {
			monitorBusy = false;
		}
	}

	public override bool CanRefresh => true;

	public override Task RefreshAsync(CancellationToken cancellationToken) {
		ShowLists();
		ShowSets();
		ShowCapture();
		return Task.CompletedTask;
	}

	// --- capture -------------------------------------------------------------------

	private async Task LoadInterfacesAsync() {
		var found = await Task.Run(() => {
			var choices = new List<InterfaceChoice>();

			try {
				using var process = Process.Start(new ProcessStartInfo(Dumpcap, "-D") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });

				if (process is null) {
					return choices;
				}

				var text = process.StandardOutput.ReadToEnd();
				process.WaitForExit(10_000);

				foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
					if (InterfaceLine().Match(line.TrimEnd('\r')) is { Success: true } match) {
						choices.Add(new InterfaceChoice(match.Groups[1].Value, match.Groups[2].Success ? match.Groups[2].Value : $"Interface {match.Groups[1].Value}"));
					}
				}
			}
			catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) {
			}

			return choices;
		});

		if (disposed) {
			return;
		}

		interfaces.ItemsSource = found;
		var wanted = Host.LoadState<SecurityState>(StateKey).Interface;
		interfaces.SelectedItem = found.FirstOrDefault(choice => choice.Number == wanted)
			?? found.FirstOrDefault(choice => choice.Name.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase))
			?? found.FirstOrDefault();
	}

	// The capture started from here (its pid is kept in a file, so a reload finds it).
	private static Process? RunningCapture() {
		try {
			if (File.Exists(PidFile) && int.TryParse(File.ReadAllText(PidFile).Trim(), out var pid)) {
				var process = Process.GetProcessById(pid);

				if (!process.HasExited && process.ProcessName.Equals("dumpcap", StringComparison.OrdinalIgnoreCase)) {
					return process;
				}
			}
		}
		catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception) {
		}

		return null;
	}

	private void StartCapture() {
		if (RunningCapture() is not null) {
			return;
		}

		if (interfaces.SelectedItem is not InterfaceChoice choice) {
			Host.Report("Pick an interface to capture on.", isError: true);
			return;
		}

		try {
			Directory.CreateDirectory(Captures);

			var start = new ProcessStartInfo(Dumpcap) { UseShellExecute = false, CreateNoWindow = true };

			foreach (var argument in new[] {
				"-i", choice.Number, "-q", "-w", Path.Combine(Captures, "capture.pcapng"),
				"-b", $"filesize:{FileMegabytes * 1024}", "-b", $"duration:{FileMinutes * 60}", "-b", $"files:{KeepFiles}" }) {

				start.ArgumentList.Add(argument);
			}

			using var process = Process.Start(start);

			if (process is not null) {
				File.WriteAllText(PidFile, process.Id.ToString());
			}
		}
		catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) {
			Host.Report($"Couldn't start the capture: {exception.Message}", isError: true);
		}

		ShowCapture();
	}

	private void StopCapture() {
		try {
			RunningCapture()?.Kill();
			File.Delete(PidFile);
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't stop the capture: {exception.Message}", isError: true);
		}

		ShowCapture();
	}

	private void ShowCapture() {
		if (disposed) {
			return;
		}

		var running = RunningCapture() is not null;
		startCapture.IsEnabled = !running && File.Exists(Dumpcap);
		stopCapture.IsEnabled = running;
		interfaces.IsEnabled = !running;

		var files = Directory.Exists(Captures) ? new DirectoryInfo(Captures).GetFiles("*.pcap*") : [];
		var size = files.Sum(file => file.Length);

		captureStatus.Text = (running ? "Capturing. " : "Not capturing. ")
			+ (files.Length == 0 ? "No capture files yet." : $"{files.Length:N0} file{(files.Length == 1 ? "" : "s")}, {size / 1_048_576.0:N1} MB in {Captures}");
	}
}
