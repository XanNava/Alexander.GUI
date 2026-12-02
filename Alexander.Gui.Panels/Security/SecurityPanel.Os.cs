using System.Diagnostics;
using System.Globalization;
using System.Text;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Security;

// Security - sub tabs and the OS tab (the rest of the panel is SecurityPanel.cs, the Network tab).
//   * Tabs: Network, OS, Credentials (blank for now). The one open is remembered.
//   * Windows Security: links that open the Windows Security app / its Virus & threat protection page,
//     and a Defender quick scan (MpCmdRun.exe, from Program Files).
//   * Logins: who logged in over the last N days, with a Where column (Local / Network). From the Security
//     log when this process may read it (4624 / 4625); otherwise from the session log
//     (TerminalServices-LocalSessionManager, readable by any user: console and remote sessions).
//   * Running applications: every running program and Windows service - name, publisher, signature, path -
//     read on this PC (no command lines). "Ask AI about them" sends that list to the default AI client.
public sealed partial class SecurityPanel {
	private const int MaxLoginRows = 500;
	private const int MaxAiCharacters = 60_000;

	private Border tabNetwork = null!;
	private Border tabOs = null!;
	private Border tabCredentials = null!;
	private FrameworkElement networkPage = null!;
	private FrameworkElement osPage = null!;
	private FrameworkElement credentialsPage = null!;
	private string currentTab = "network";
	private bool tabsReady;

	private TextBlock defenderStatus = null!;
	private Button quickScan = null!;
	private TextBox loginDays = null!;
	private CheckBox loginSystem = null!;
	private Button showLogins = null!;
	private TextBlock loginStatus = null!;
	private TextBox loginResults = null!;
	private Button scanApps = null!;
	private Button askAiApps = null!;
	private TextBlock appsStatus = null!;
	private TextBox appsResults = null!;
	private TextBlock aiStatus = null!;
	private TextBox aiResults = null!;
	private string scannedApps = "";
	private bool askingAi;

	private void AttachTabs(string? saved) {
		tabNetwork = Part<Border>("TabNetwork");
		tabOs = Part<Border>("TabOs");
		tabCredentials = Part<Border>("TabCredentials");
		networkPage = Part<FrameworkElement>("NetworkPage");
		osPage = Part<FrameworkElement>("OsPage");
		credentialsPage = Part<FrameworkElement>("CredentialsPage");

		tabNetwork.Tapped += (_, _) => ShowTab("network");
		tabOs.Tapped += (_, _) => ShowTab("os");
		tabCredentials.Tapped += (_, _) => ShowTab("credentials");
		Host.ThemeChanged += StyleSubTabs;
		ShowTab(saved is "os" or "credentials" ? saved : "network");
		tabsReady = true;

		defenderStatus = Part<TextBlock>("DefenderStatus");
		quickScan = Part<Button>("QuickScan");
		loginDays = Part<TextBox>("LoginDays");
		loginSystem = Part<CheckBox>("LoginSystem");
		showLogins = Part<Button>("ShowLogins");
		loginStatus = Part<TextBlock>("LoginStatus");
		loginResults = Part<TextBox>("LoginResults");
		scanApps = Part<Button>("ScanApps");
		askAiApps = Part<Button>("AskAiApps");
		appsStatus = Part<TextBlock>("AppsStatus");
		appsResults = Part<TextBox>("AppsResults");
		aiStatus = Part<TextBlock>("AiStatus");
		aiResults = Part<TextBox>("AiResults");

		Part<Button>("OpenDefender").Click += (_, _) => OpenLink("windowsdefender:", "Windows Security");
		Part<Button>("OpenThreats").Click += (_, _) => OpenLink("windowsdefender://threat", "Virus & threat protection");
		quickScan.Click += (_, _) => QuickScanAsync().Forget(Host, "Running the quick scan");
		showLogins.Click += (_, _) => ShowLoginsAsync().Forget(Host, "Reading the logins");
		scanApps.Click += (_, _) => ScanAppsAsync().Forget(Host, "Scanning the running applications");
		askAiApps.Click += (_, _) => AskAiAboutAppsAsync().Forget(Host, "Asking the AI");

		// Statuses and results go to the Output too, in order (as the Network tab's do).
		Follow(defenderStatus, TextBlock.TextProperty, "Defender");
		Follow(loginStatus, TextBlock.TextProperty, "Logins");
		Follow(loginResults, TextBox.TextProperty, "Logins");
		Follow(appsStatus, TextBlock.TextProperty, "Applications");
		Follow(appsResults, TextBox.TextProperty, "Applications");
		Follow(aiStatus, TextBlock.TextProperty, "AI");
		Follow(aiResults, TextBox.TextProperty, "AI");
	}

	private void ShowTab(string tab) {
		currentTab = tab;
		StyleSubTabs();
		networkPage.Visibility = tab == "network" ? Visibility.Visible : Visibility.Collapsed;
		osPage.Visibility = tab == "os" ? Visibility.Visible : Visibility.Collapsed;
		credentialsPage.Visibility = tab == "credentials" ? Visibility.Visible : Visibility.Collapsed;

		// Not at startup (the parts aren't all found yet): the choice is kept the next time anything saves.
		if (tabsReady) {
			SaveSettings();
		}
	}

	// Like the dock's tabs: the open one has the panel colour and an accent underline, the others the surface colour.
	private void StyleSubTabs() {
		var theme = Host.Theme;

		foreach (var (tab, name) in new[] { (tabNetwork, "network"), (tabOs, "os"), (tabCredentials, "credentials") }) {
			var open = currentTab == name;
			tab.Background = open ? theme.Background : theme.Surface;
			tab.BorderBrush = open ? theme.Accent : theme.Transparent;
		}
	}

	// --- Windows Security ---------------------------------------------------------------

	private void OpenLink(string uri, string what) {
		try {
			Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
			defenderStatus.Text = $"Opened {what}.";
		}
		catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException) {
			defenderStatus.Text = $"Couldn't open {what}: {exception.Message}";
		}
	}

	private async Task QuickScanAsync() {
		var tool = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");

		if (!File.Exists(tool)) {
			defenderStatus.Text = "Microsoft Defender's MpCmdRun.exe isn't in Program Files\\Windows Defender (another antivirus may be in charge): use Open Windows Security.";
			return;
		}

		quickScan.IsEnabled = false;
		defenderStatus.Text = "Quick scan running (it can take a few minutes)…";

		try {
			var (exit, output) = await Task.Run(() => RunProcess(tool, "-Scan -ScanType 1", TimeSpan.FromMinutes(30)));
			var last = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
			defenderStatus.Text = exit == 0 ? $"Quick scan finished: nothing found. {last}" : $"Quick scan ended with code {exit}: {last} (a threat found, or Defender couldn't scan: see Open Windows Security).";
		}
		finally {
			quickScan.IsEnabled = true;
		}
	}

	// --- Logins --------------------------------------------------------------------------

	private sealed record Login(DateTime At, string Event, string Account, string Where, string Type, string From);

	private async Task ShowLoginsAsync() {
		var days = int.TryParse(loginDays.Text.Trim(), out var typed) ? Math.Clamp(typed, 1, 365) : 7;
		var system = loginSystem.IsChecked == true;
		showLogins.IsEnabled = false;
		loginStatus.Text = $"Reading the logins of the last {days} day{(days == 1 ? "" : "s")}…";

		try {
			var (exit, text) = await Task.Run(() => RunPowerShell(LoginScript(days), TimeSpan.FromSeconds(90)));

			if (exit != 0 && !text.Contains("SRC\t", StringComparison.Ordinal)) {
				loginStatus.Text = $"Couldn't read the logins: {text.Trim()}";
				return;
			}

			var fromSecurity = text.Contains("SRC\tSecurity", StringComparison.Ordinal);
			var rows = fromSecurity ? ParseSecurityLogins(text, system) : ParseSessionLogins(text, days);
			rows = rows.OrderByDescending(row => row.At).ToList();
			var shown = rows.Take(MaxLoginRows).ToList();

			var builder = new StringBuilder();
			builder.AppendLine($"{"Time",-19}  {"Event",-8}  {"Account",-28}  {"Where",-8}  {"Type",-18}  From");

			foreach (var row in shown) {
				builder.AppendLine($"{row.At:yyyy-MM-dd HH:mm:ss}  {row.Event,-8}  {Cut(row.Account, 28),-28}  {row.Where,-8}  {Cut(row.Type, 18),-18}  {row.From}");
			}

			var network = rows.Count(row => row.Where == "Network");
			var failed = rows.Count(row => row.Event == "Failed");
			loginResults.Text = shown.Count == 0 ? "No logins in that time." : builder.ToString();

			loginStatus.Text = $"{rows.Count} login event{(rows.Count == 1 ? "" : "s")} in {days} day{(days == 1 ? "" : "s")} ({network} network, {rows.Count - network} local"
				+ (failed > 0 ? $", {failed} failed" : "") + (rows.Count > shown.Count ? $"; the newest {shown.Count} shown" : "") + "). "
				+ (fromSecurity
					? "From the Security log."
					: "From the session log: console and remote desktop sessions only. Network logins (file shares, failed attempts) are in the Security log, which needs Alexander run as administrator.");
		}
		finally {
			showLogins.IsEnabled = true;
		}
	}

	private static string Cut(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

	// Security log first; when it can't be read (not elevated), the session log.
	private static string LoginScript(int days) => $$"""
		$ErrorActionPreference = 'Stop'
		[Console]::OutputEncoding = [Text.Encoding]::UTF8
		$since = (Get-Date).AddDays(-{{days}})
		$security = $true
		$events = @()
		try {
		  # A filtered read of an unreadable log just finds nothing, so ask for one plain event first.
		  Get-WinEvent -LogName Security -MaxEvents 1 | Out-Null
		  $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Security'; Id = 4624, 4625; StartTime = $since } -MaxEvents 20000)
		} catch {
		  if ($_.Exception.Message -notmatch 'No events were found') { $security = $false }
		}
		if ($security) {
		  "SRC`tSecurity"
		  foreach ($e in $events) {
		    $p = $e.Properties
		    if ($e.Id -eq 4624) { "L`t{0:s}`t4624`t{1}`t{2}`t{3}`t{4}" -f $e.TimeCreated, $p[5].Value, $p[6].Value, $p[8].Value, $p[18].Value }
		    else { "L`t{0:s}`t4625`t{1}`t{2}`t{3}`t{4}" -f $e.TimeCreated, $p[5].Value, $p[6].Value, $p[10].Value, $p[19].Value }
		  }
		} else {
		  "SRC`tSessions"
		  try {
		    $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Microsoft-Windows-TerminalServices-LocalSessionManager/Operational'; Id = 21, 23, 24, 25; StartTime = $since.AddDays(-30) } -MaxEvents 20000)
		  } catch { $events = @() }
		  foreach ($e in $events) {
		    $d = ([xml]$e.ToXml()).Event.UserData.EventXML
		    "S`t{0:s}`t{1}`t{2}`t{3}`t{4}" -f $e.TimeCreated, $e.Id, $d.User, $d.SessionID, $d.Address
		  }
		}
		""";

	private static string LogonType(string number) => number switch {
		"2" => "Interactive",
		"3" => "Network",
		"4" => "Batch",
		"5" => "Service",
		"7" => "Unlock",
		"8" => "Network (clear text)",
		"9" => "New credentials",
		"10" => "Remote desktop",
		"11" => "Cached interactive",
		_ => $"Type {number}"
	};

	// Network: a logon over the network or a remote desktop session; the rest happened at this PC.
	private static string WhereOf(string number) => number is "3" or "8" or "10" ? "Network" : "Local";

	private static List<Login> ParseSecurityLogins(string text, bool system) {
		var rows = new List<Login>();

		foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
			var parts = line.Split('\t');

			if (parts.Length < 7 || parts[0] != "L" || !DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) {
				continue;
			}

			var account = parts[3];
			var domain = parts[4];
			var type = parts[5];
			var from = parts[6] is "" or "-" or "::1" or "127.0.0.1" ? "" : parts[6];

			var isSystem = account.EndsWith('$') || account.StartsWith("DWM-", StringComparison.OrdinalIgnoreCase) || account.StartsWith("UMFD-", StringComparison.OrdinalIgnoreCase)
				|| account is "SYSTEM" or "LOCAL SERVICE" or "NETWORK SERVICE" || type is "4" or "5";

			if (isSystem && !system) {
				continue;
			}

			rows.Add(new Login(at, parts[2] == "4625" ? "Failed" : "Success", domain.Length > 0 && domain != "-" ? $"{domain}\\{account}" : account, WhereOf(type), LogonType(type), from));
		}

		return rows;
	}

	private static List<Login> ParseSessionLogins(string text, int days) {
		var events = new List<(DateTime At, string Id, string User, string Session, string Address)>();

		foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
			var parts = line.Split('\t');

			if (parts.Length >= 5 && parts[0] == "S" && DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) {
				events.Add((at, parts[2], parts[3], parts[4], parts.Length > 5 ? parts[5] : ""));
			}
		}

		// Logoff events carry no address: the session's logon one is used.
		var addressOfSession = new Dictionary<string, string>();
		var rows = new List<Login>();

		foreach (var item in events.OrderBy(item => item.At)) {
			if (item.Address.Length > 0) {
				addressOfSession[item.Session] = item.Address;
			}

			var address = item.Address.Length > 0 ? item.Address : addressOfSession.GetValueOrDefault(item.Session, "");
			var local = address is "" or "LOCAL";

			// The earlier month was read only to know each session's address.
			if (item.At < DateTime.Now.AddDays(-days)) {
				continue;
			}

			var kind = item.Id switch { "21" => "Logon", "25" => "Reconnect", "23" => "Logoff", "24" => "Disconnect", _ => item.Id };
			rows.Add(new Login(item.At, kind, item.User, local ? "Local" : "Network", $"Session {item.Session}", local ? "" : address));
		}

		return rows;
	}

	// --- Running applications ---------------------------------------------------------------

	private async Task ScanAppsAsync() {
		scanApps.IsEnabled = false;
		askAiApps.IsEnabled = false;
		appsStatus.Text = "Reading the running programs and services, and checking their signatures (this can take half a minute)…";

		try {
			var (exit, text) = await Task.Run(() => RunPowerShell(AppsScript, TimeSpan.FromMinutes(3)));

			if (exit != 0 && !text.Contains("P\t", StringComparison.Ordinal)) {
				appsStatus.Text = $"Couldn't scan: {text.Trim()}";
				return;
			}

			var programs = new List<string[]>();
			var services = new List<string[]>();

			foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
				var parts = line.Split('\t');

				if (parts[0] == "P" && parts.Length >= 6) {
					programs.Add(parts);
				} else if (parts[0] == "S" && parts.Length >= 7) {
					services.Add(parts);
				}
			}

			var report = new StringBuilder();
			report.AppendLine($"PROGRAMS ({programs.Count} distinct, name / copies / publisher / signature / path)");

			foreach (var part in programs.OrderBy(part => part[1], StringComparer.OrdinalIgnoreCase)) {
				report.AppendLine($"{Cut(part[1], 32),-32}  x{part[2],-3}  {Cut(part[3], 28),-28}  {part[4],-12}  {part[5]}");
			}

			report.AppendLine();
			report.AppendLine($"SERVICES ({services.Count} running, name / start / publisher / signature / path)");

			foreach (var part in services.OrderBy(part => part[1], StringComparer.OrdinalIgnoreCase)) {
				report.AppendLine($"{Cut(part[1], 32),-32}  {part[3],-8}  {Cut(part[4], 28),-28}  {part[5],-12}  {part[6]}");
			}

			scannedApps = report.ToString();
			appsResults.Text = scannedApps;
			var unsigned = programs.Count(part => part[4] is not ("Valid" or "-")) + services.Count(part => part[5] is not ("Valid" or "-"));
			appsStatus.Text = $"{programs.Count} programs and {services.Count} services ({unsigned} without a valid signature: many are normal, e.g. a game or an in-house tool). Nothing was sent anywhere.";
			askAiApps.IsEnabled = true;
		}
		finally {
			scanApps.IsEnabled = true;
		}
	}

	// P: name, copies, publisher, signature, path   S: name, display name, start mode, publisher, signature, path.
	// Only the program's own file is read (no command lines: they can hold secrets).
	private const string AppsScript = """
		$ErrorActionPreference = 'SilentlyContinue'
		[Console]::OutputEncoding = [Text.Encoding]::UTF8
		$cache = @{}
		function Info($path) {
		  if (-not $path) { return @('', '-') }
		  if (-not $cache.ContainsKey($path)) {
		    $company = ''
		    try { $company = (Get-Item -LiteralPath $path).VersionInfo.CompanyName } catch {}
		    $status = 'unknown'
		    try { $status = (Get-AuthenticodeSignature -LiteralPath $path).Status.ToString() } catch {}
		    $cache[$path] = @(($company -replace '[\t\r\n]', ' '), $status)
		  }
		  return $cache[$path]
		}
		$procs = Get-CimInstance Win32_Process | Group-Object { if ($_.ExecutablePath) { $_.ExecutablePath } else { '(' + $_.Name + ')' } }
		foreach ($g in $procs) {
		  $path = $g.Group[0].ExecutablePath
		  $i = Info $path
		  "P`t{0}`t{1}`t{2}`t{3}`t{4}" -f $g.Group[0].Name, $g.Count, $i[0], $i[1], $(if ($path) { $path } else { '' })
		}
		foreach ($s in (Get-CimInstance Win32_Service | Where-Object { $_.State -eq 'Running' })) {
		  $path = ''
		  if ($s.PathName -match '^\s*"([^"]+)"') { $path = $Matches[1] } elseif ($s.PathName -match '^\s*(\S+?\.exe)') { $path = $Matches[1] } else { $path = $s.PathName }
		  $i = Info $path
		  "S`t{0}`t{1}`t{2}`t{3}`t{4}`t{5}" -f $s.Name, ($s.DisplayName -replace '[\t\r\n]', ' '), $s.StartMode, $i[0], $i[1], $path
		}
		""";

	private async Task AskAiAboutAppsAsync() {
		if (scannedApps.Length == 0 || askingAi) {
			return;
		}

		askingAi = true;
		askAiApps.IsEnabled = false;
		aiStatus.Text = "Asking the AI (one request)…";
		aiResults.Text = "";

		try {
			var list = scannedApps.Length > MaxAiCharacters ? scannedApps[..MaxAiCharacters] + "\n(list cut here)" : scannedApps;

			const string prompt = "Below are the programs and Windows services running on a Windows PC: name, publisher, digital signature status, and file path. "
				+ "Point out anything that looks suspicious or worth a second look - unsigned programs from odd places (Temp, AppData, Downloads, the Public folder), "
				+ "names that imitate system files, remote-access or hacking tools, miners, programs with no publisher - and say why in one short line each, most worrying first. "
				+ "Don't list the ordinary ones; end with one sentence on the overall picture. Say plainly when you're unsure, and don't claim anything is malware without evidence.";

			var answer = await Host.AskAiAsync(prompt, list, null, CancellationToken.None);
			aiResults.Text = answer.Text.Trim();
			aiStatus.Text = $"AI answer ({answer.Model}, {answer.InputTokens:N0} in / {answer.OutputTokens:N0} out tokens{(answer.Cost is { } cost ? $", ${cost:0.####}" : "")}). A hint, not a verdict.";
		}
		catch (InvalidOperationException exception) {
			aiStatus.Text = $"The AI request didn't go through: {exception.Message}";
		}
		finally {
			askingAi = false;
			askAiApps.IsEnabled = scannedApps.Length > 0;
		}
	}

	// --- running things ----------------------------------------------------------------------

	private static (int Exit, string Output) RunPowerShell(string script, TimeSpan limit) {
		var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
		return RunProcess("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", limit);
	}

	private static (int Exit, string Output) RunProcess(string file, string arguments, TimeSpan limit) {
		var info = new ProcessStartInfo(file, arguments) {
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8,
			UseShellExecute = false,
			CreateNoWindow = true
		};

		using var process = Process.Start(info) ?? throw new InvalidOperationException($"{file} didn't start");
		var errors = process.StandardError.ReadToEndAsync();
		var output = process.StandardOutput.ReadToEndAsync();

		if (!process.WaitForExit(limit)) {
			try {
				process.Kill(entireProcessTree: true);
			}
			catch (InvalidOperationException) {
			}

			return (-1, "timed out");
		}

		var text = output.GetAwaiter().GetResult();
		var error = errors.GetAwaiter().GetResult();
		return (process.ExitCode, text.Length > 0 || error.Length == 0 ? text : error);
	}
}
