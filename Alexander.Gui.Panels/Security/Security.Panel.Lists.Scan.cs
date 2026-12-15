using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Security;

public sealed partial class SecurityPanel
{
	// --- lists ---------------------------------------------------------------------

	private static IEnumerable<string> ListFiles() {
		return Directory.Exists(ListsFolder) ? Directory.EnumerateFiles(ListsFolder).OrderBy(file => file, StringComparer.OrdinalIgnoreCase) : [];
	}

	private static int CountEntries(string file) {
		try {
			return File.ReadLines(file).Count(line => TryParseEntry(line, out _, out _, out _));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return 0;
		}
	}

	private void ShowLists() {
		var shown = ListFiles().Select(file => new ListEntry(file, $"{ListLabel(file)}   ({CountEntries(file):N0} entries)")).ToList();
		lists.ItemsSource = shown;

		listsNote.Text = shown.Count == 0
			? $"No lists yet: add a text file with one IP address or CIDR range per line (a blocklist, or a country's ranges). They're kept in {ListsFolder}."
			: $"{shown.Count:N0} list{(shown.Count == 1 ? "" : "s")} in {ListsFolder}. Nothing is downloaded for you: add only lists you trust.";
	}

	private async Task AddListFileAsync() {
		if (await FilePicker.PickFilesAsync("Add a threat list (text file: one IP or CIDR range per line)") is not { Count: > 0 } picked) {
			return;
		}

		Directory.CreateDirectory(ListsFolder);

		foreach (var file in picked) {
			File.Copy(file, Path.Combine(ListsFolder, Path.GetFileName(file)), overwrite: true);
		}

		ShowLists();
	}

	private async Task PasteListAsync() {
		var name = new TextBox { PlaceholderText = "Name, e.g. blocklist", MinWidth = 380 };
		var text = new TextBox { PlaceholderText = "One IP address or CIDR range per line", AcceptsReturn = true, MinHeight = 200, MaxHeight = 320, TextWrapping = TextWrapping.NoWrap };
		var content = new StackPanel { Spacing = 8 };
		content.Children.Add(name);
		content.Children.Add(text);

		var dialog = new ContentDialog { Title = "Paste a list", Content = content, PrimaryButtonText = "Add", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };

		if (await Host.ShowDialogAsync(dialog) != ContentDialogResult.Primary) {
			return;
		}

		var invalid = Path.GetInvalidFileNameChars();
		var file = string.Concat(name.Text.Trim().Select(letter => invalid.Contains(letter) ? '_' : letter));

		if (file.Length == 0 || text.Text.Trim().Length == 0) {
			Host.Report("A list needs a name and some entries.", isError: true);
			return;
		}

		Directory.CreateDirectory(ListsFolder);
		await File.WriteAllTextAsync(Path.Combine(ListsFolder, file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? file : file + ".txt"), text.Text);
		ShowLists();
	}

	private async Task RemoveListAsync() {
		if (lists.SelectedItem is not ListEntry entry) {
			return;
		}

		var dialog = new ContentDialog {
			Title = $"Remove {Path.GetFileName(entry.File)}?",
			Content = "The list file is deleted from the lists folder.",
			PrimaryButtonText = "Remove",
			CloseButtonText = "Cancel"
		};

		if (await Host.ShowDialogAsync(dialog) == ContentDialogResult.Primary) {
			File.Delete(entry.File);
			ShowLists();
		}
	}

	// --- country lists -------------------------------------------------------------
	// Blocking a country = its IP ranges as a list (country-xx.txt in the lists folder), so the
	// scan matches them like any other list. The ranges come from ipdeny.com, on a button press.

	private sealed record CountryChoice(string Code, string Name) {
		public override string ToString() => $"{Name} ({Code.ToUpperInvariant()})";
	}

	[GeneratedRegex(@"^country-([a-z]{2})\.txt$", RegexOptions.IgnoreCase)]
	private static partial Regex CountryFile();

	private static string ListLabel(string file) {
		var name = Path.GetFileName(file);

		if (CountryFile().Match(name) is { Success: true } match) {
			var code = match.Groups[1].Value.ToLowerInvariant();
			return $"Country: {CountryChoices.Value.FirstOrDefault(choice => choice.Code == code)?.Name ?? code.ToUpperInvariant()} ({code.ToUpperInvariant()})";
		}

		return name;
	}

	private async Task AddCountryAsync() {
		if (countries.SelectedItem is not CountryChoice choice) {
			countryNote.Text = "Pick a country first.";
			return;
		}

		var dialog = new ContentDialog {
			Title = $"Add {choice.Name}?",
			Content = $"Downloads {choice.Name}'s IP ranges (one small text file) from ipdeny.com and saves them as country-{choice.Code}.txt in the lists. "
				+ "The scan then flags any address in those ranges - which also covers ordinary sites and services hosted there.",
			PrimaryButtonText = "Download",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		if (await Host.ShowDialogAsync(dialog) != ContentDialogResult.Primary) {
			return;
		}

		countryNote.Text = "Downloading…";
		string text;

		try {
			text = await Http.GetStringAsync($"https://www.ipdeny.com/ipblocks/data/aggregated/{choice.Code}-aggregated.zone");
		}
		catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException) {
			countryNote.Text = $"Couldn't download {choice.Name}: {exception.Message}";
			return;
		}

		if (disposed) {
			return;
		}

		var entries = text.Split('\n').Count(line => TryParseEntry(line, out _, out _, out _));

		if (entries == 0) {
			countryNote.Text = $"The download for {choice.Name} had no ranges in it, so nothing was saved.";
			return;
		}

		Directory.CreateDirectory(ListsFolder);
		await File.WriteAllTextAsync(Path.Combine(ListsFolder, $"country-{choice.Code}.txt"), $"# {choice.Name} - ranges from ipdeny.com, {DateTime.Now:yyyy-MM-dd}\n{text}");
		ShowLists();
		countryNote.Text = $"{choice.Name}: {entries:N0} ranges added.";
	}

	// --- saved list sets -----------------------------------------------------------
	// The lists as they are now, kept under a name in <data>\list-sets\<name>, and brought back
	// later. Loading first keeps the current lists in list-sets\_before-load-<time>.

	private sealed record SetEntry(string Folder, string Name, int Lists) {
		public override string ToString() => $"{Name}   ({Lists:N0} list{(Lists == 1 ? "" : "s")})";
	}

	private static string SetsFolder => Path.Combine(DataFolder, "list-sets");

	private static List<SetEntry> SavedSets() {
		if (!Directory.Exists(SetsFolder)) {
			return [];
		}

		return Directory.EnumerateDirectories(SetsFolder)
			.Where(folder => !Path.GetFileName(folder).StartsWith('_'))
			.OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase)
			.Select(folder => new SetEntry(folder, Path.GetFileName(folder), Directory.GetFiles(folder).Length))
			.ToList();
	}

	private void ShowSets() {
		var shown = SavedSets();
		var wanted = (listSets.SelectedItem as SetEntry)?.Name;
		listSets.ItemsSource = shown;
		listSets.SelectedItem = shown.FirstOrDefault(entry => entry.Name == wanted);
		setsNote.Text = $"{shown.Count:N0} saved set{(shown.Count == 1 ? "" : "s")} in {SetsFolder}.";
	}

	private static void CopyFiles(IEnumerable<string> files, string destination) {
		Directory.CreateDirectory(destination);

		foreach (var file in files) {
			File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
		}
	}

	private async Task SaveSetAsync() {
		var current = ListFiles().ToList();

		if (current.Count == 0) {
			setsNote.Text = "There are no lists to save.";
			return;
		}

		var name = new TextBox { PlaceholderText = "Name, e.g. work laptop", MinWidth = 380, Text = (listSets.SelectedItem as SetEntry)?.Name ?? "" };
		var content = new StackPanel { Spacing = 8 };
		content.Children.Add(new TextBlock { Text = $"Saves the {current.Count:N0} list{(current.Count == 1 ? "" : "s")} now in the lists folder. A set with the same name is replaced.", TextWrapping = TextWrapping.Wrap });
		content.Children.Add(name);

		var dialog = new ContentDialog { Title = "Save lists", Content = content, PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };

		if (await Host.ShowDialogAsync(dialog) != ContentDialogResult.Primary) {
			return;
		}

		var invalid = Path.GetInvalidFileNameChars();
		var setName = string.Concat(name.Text.Trim().Select(letter => invalid.Contains(letter) ? '_' : letter)).TrimStart('_');

		if (setName.Length == 0) {
			Host.Report("A saved set needs a name.", isError: true);
			return;
		}

		var folder = Path.Combine(SetsFolder, setName);

		if (Directory.Exists(folder)) {
			Directory.Delete(folder, recursive: true);
		}

		CopyFiles(current, folder);
		ShowSets();
		listSets.SelectedItem = SavedSets().FirstOrDefault(entry => entry.Name == setName);
		setsNote.Text = $"Saved {current.Count:N0} list{(current.Count == 1 ? "" : "s")} as {setName}.";
	}

	private async Task LoadSetAsync() {
		if (listSets.SelectedItem is not SetEntry entry) {
			setsNote.Text = "Pick a saved set first.";
			return;
		}

		var dialog = new ContentDialog {
			Title = $"Load {entry.Name}?",
			Content = "The lists now in the lists folder are replaced by this set. They're kept first in list-sets\\_before-load-<time>, so nothing is lost.",
			PrimaryButtonText = "Load",
			CloseButtonText = "Cancel"
		};

		if (await Host.ShowDialogAsync(dialog) != ContentDialogResult.Primary) {
			return;
		}

		var current = ListFiles().ToList();

		if (current.Count > 0) {
			CopyFiles(current, Path.Combine(SetsFolder, $"_before-load-{DateTime.Now:yyyyMMdd_HHmmss}"));

			foreach (var file in current) {
				File.Delete(file);
			}
		}

		CopyFiles(Directory.GetFiles(entry.Folder), ListsFolder);
		ShowLists();
		setsNote.Text = $"Loaded {entry.Name}" + (current.Count > 0 ? "; the earlier lists are kept in list-sets." : ".");
	}

	private async Task DeleteSetAsync() {
		if (listSets.SelectedItem is not SetEntry entry) {
			setsNote.Text = "Pick a saved set first.";
			return;
		}

		var dialog = new ContentDialog {
			Title = $"Delete the set {entry.Name}?",
			Content = "The saved copy is deleted. The lists now in use are not touched.",
			PrimaryButtonText = "Delete",
			CloseButtonText = "Cancel"
		};

		if (await Host.ShowDialogAsync(dialog) == ContentDialogResult.Primary) {
			Directory.Delete(entry.Folder, recursive: true);
			ShowSets();
		}
	}

	// --- packets -------------------------------------------------------------------
	// Capture packets: tshark live on the chosen interface (stops at the count or after LiveSeconds).
	// Show last from files: the last packets already saved in the capture files (newest file first).

	private const int MaxPackets = 2000;
	private const int LiveSeconds = 15;

	private static void RunTshark(IEnumerable<string> arguments, Action<string> onLine) {
		var start = new ProcessStartInfo(Tshark) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, UseShellExecute = false, CreateNoWindow = true };

		foreach (var argument in arguments) {
			start.ArgumentList.Add(argument);
		}

		using var process = Process.Start(start) ?? throw new InvalidOperationException("tshark didn't start.");
		process.ErrorDataReceived += (_, _) => { };
		process.BeginErrorReadLine();

		while (process.StandardOutput.ReadLine() is { } line) {
			onLine(line);
		}

		process.WaitForExit();
	}

	private static (List<string> Lines, string? Error) CaptureLive(string number, int count) {
		var lines = new List<string>();

		try {
			RunTshark(["-i", number, "-c", count.ToString(), "-a", $"duration:{LiveSeconds}", "-n", "-t", "ad", "-l"], lines.Add);
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) {
			return (lines, exception.Message);
		}

		return (lines, null);
	}

	private static (List<string> Lines, string? Error) ReadLast(List<FileInfo> newestFirst, int count) {
		var collected = new List<string>();

		try {
			foreach (var file in newestFirst) {
				var wanted = count - collected.Count;
				var tail = new Queue<string>();

				RunTshark(["-r", file.FullName, "-n", "-t", "ad"], line => {
					tail.Enqueue(line);

					if (tail.Count > wanted) {
						tail.Dequeue();
					}
				});

				collected.InsertRange(0, tail);

				if (collected.Count >= count) {
					break;
				}
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) {
			return (collected, exception.Message);
		}

		return (collected, null);
	}

	private async Task ShowPacketsAsync(bool live) {
		if (readingPackets) {
			return;
		}

		if (!int.TryParse(packetCount.Text.Trim(), out var count) || count < 1) {
			packetStatus.Text = $"Enter how many packets to show (1 - {MaxPackets:N0}).";
			return;
		}

		count = Math.Min(count, MaxPackets);
		string? number = null;
		var files = new List<FileInfo>();

		if (live) {
			if (interfaces.SelectedItem is not InterfaceChoice choice) {
				packetStatus.Text = "Pick an interface to capture on.";
				return;
			}

			number = choice.Number;
		} else {
			files = Directory.Exists(Captures) ? new DirectoryInfo(Captures).GetFiles("*.pcap*").OrderByDescending(file => file.LastWriteTimeUtc).ToList() : [];

			if (files.Count == 0) {
				packetStatus.Text = "No capture files yet: start a capture, or use Capture packets.";
				return;
			}
		}

		readingPackets = true;
		capturePackets.IsEnabled = lastPackets.IsEnabled = false;
		packetResults.Text = "";
		packetStatus.Text = live ? $"Capturing {count:N0} packets (up to {LiveSeconds} seconds)…" : "Reading the capture files…";

		var (lines, error) = await Task.Run(() => live ? CaptureLive(number!, count) : ReadLast(files, count));

		readingPackets = false;

		if (disposed) {
			return;
		}

		capturePackets.IsEnabled = lastPackets.IsEnabled = File.Exists(Tshark);

		if (error is not null) {
			packetStatus.Text = $"Couldn't read packets: {error}";
		} else if (lines.Count == 0) {
			packetStatus.Text = live ? $"No packets seen in {LiveSeconds} seconds." : "The capture files have no packets in them yet.";
		} else {
			packetStatus.Text = live ? $"{lines.Count:N0} packet{(lines.Count == 1 ? "" : "s")} captured live (not saved to the capture files)." : $"The last {lines.Count:N0} packet{(lines.Count == 1 ? "" : "s")} in the capture files.";
		}

		packetResults.Text = string.Join(Environment.NewLine, lines);
	}

	// --- scan ----------------------------------------------------------------------

	private static List<Range> LoadRanges() {
		var ranges = new List<Range>();

		foreach (var file in ListFiles()) {
			try {
				foreach (var line in File.ReadLines(file)) {
					if (TryParseEntry(line, out var v6, out var start, out var mask)) {
						ranges.Add(new Range(Path.GetFileName(file), v6, start, mask));
					}
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			}
		}

		return ranges;
	}

	// Reads each file with tshark and matches every IPv4 / IPv6 address in it against the ranges.
	private static (int Distinct, List<(string Address, string List, int Count, string File)> Hits, string? Error) ScanFiles(List<FileInfo> files, List<Range> ranges, Action<string> say) {
		var packets = new Dictionary<string, (int Count, string File)>();
		var found = new List<(string Address, string List, int Count, string File)>();

		try {
			for (var index = 0; index < files.Count; index++) {
				say($"Scanning {files[index].Name} ({index + 1} of {files.Count})…");

				var start = new ProcessStartInfo(Tshark) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };

				foreach (var argument in new[] { "-r", files[index].FullName, "-T", "fields", "-e", "ip.src", "-e", "ip.dst", "-e", "ipv6.src", "-e", "ipv6.dst", "-E", "separator=," }) {
					start.ArgumentList.Add(argument);
				}

				using var process = Process.Start(start)!;

				while (process.StandardOutput.ReadLine() is { } line) {
					foreach (var address in line.Split(',')) {
						if (address.Length < 3 || !(address.Contains('.') || address.Contains(':'))) {
							continue;
						}

						packets[address] = packets.TryGetValue(address, out var known) ? (known.Count + 1, known.File) : (1, files[index].Name);
					}
				}

				process.WaitForExit();
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) {
			return (packets.Count, found, exception.Message);
		}

		foreach (var (address, info) in packets) {
			if (!IPAddress.TryParse(address, out var ip)) {
				continue;
			}

			var v6 = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
			var number = ToNumber(ip);

			foreach (var range in ranges.Where(range => range.V6 == v6 && (number & range.Mask) == range.Start)) {
				found.Add((address, range.List, info.Count, info.File));
			}
		}

		return (packets.Count, found.OrderByDescending(hit => hit.Count).ToList(), (string?)null);
	}

	private async Task ScanAsync() {
		if (scanning) {
			return;
		}

		var files = Directory.Exists(Captures) ? new DirectoryInfo(Captures).GetFiles("*.pcap*").OrderBy(file => file.LastWriteTimeUtc).ToList() : [];

		if (files.Count == 0) {
			scanStatus.Text = "No capture files to scan: start a capture first.";
			return;
		}

		var ranges = LoadRanges();

		if (ranges.Count == 0) {
			scanStatus.Text = "No list entries loaded: add a list first.";
			return;
		}

		scanning = true;
		scan.IsEnabled = false;
		results.Text = "";

		void Say(string text) => View.DispatcherQueue.TryEnqueue(() => {
			if (!disposed) {
				scanStatus.Text = text;
			}
		});

		var (distinct, hits, error) = await Task.Run(() => ScanFiles(files, ranges, Say));

		scanning = false;

		if (disposed) {
			return;
		}

		scan.IsEnabled = true;

		if (error is not null) {
			scanStatus.Text = $"Couldn't scan: {error}";
			return;
		}

		string? report = null;

		try {
			Directory.CreateDirectory(Reports);
			report = Path.Combine(Reports, $"scan_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
			var csv = new StringBuilder("Address,List,Packets,FirstFile\r\n");

			foreach (var hit in hits) {
				csv.Append($"{hit.Address},{hit.List},{hit.Count},{hit.File}\r\n");
			}

			await File.WriteAllTextAsync(report, csv.ToString());
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			report = null;
		}

		scanStatus.Text = $"{files.Count:N0} file{(files.Count == 1 ? "" : "s")}, {distinct:N0} distinct addresses (IPv4 and IPv6), {hits.Count:N0} match{(hits.Count == 1 ? "" : "es")}."
			+ (report is not null ? $" Report: {report}" : "");

		results.Text = hits.Count == 0
			? "No address in the captures is on a list."
			: string.Join(Environment.NewLine, hits.Take(MaxShownHits).Select(hit => $"{hit.Address,-16} {hit.Count,8:N0} packets  {hit.List}  ({hit.File})"))
				+ (hits.Count > MaxShownHits ? $"{Environment.NewLine}… {hits.Count - MaxShownHits:N0} more in the report." : "");
	}
}
