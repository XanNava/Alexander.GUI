using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui;

// The license notice. Shown before anything else starts (no layout, no Shell) the first time
// Alexander runs, and again whenever the license version changes. It shows the full text of
// LICENSE.md, which is embedded in this build (Alexander.Gui.csproj), so it is always the text
// this build was released with. "I agree" is remembered in license-accepted.json beside
// settings.json; "Exit" closes Alexander. File > License shows the text again, read-only.
//
// Agreeing here is not a license to use Alexander: that is granted by the author on request
// (LICENSE.md, section 3). The notice only makes sure the terms are read first.
internal static class LicenseNotice {
	private const string ResourceName = "Alexander.Gui.LICENSE.md";

	private const string Summary =
		"Alexander is proprietary, source-available software, not open source. Using it needs a paid yearly "
		+ "license that the author grants per person on request. No AI use on the code, no reverse engineering, "
		+ "no educational use, and no warranty or security guarantee. The full license is below.";

	public static string AcceptedFile => Path.Combine(GuiStore.Folder, "license-accepted.json");

	// True when this license version was already agreed to, or it is now. False: the user said no.
	public static async Task<bool> EnsureAcceptedAsync(XamlRoot? root) {
		var license = Load();

		if (IsAccepted(license.Version)) {
			return true;
		}

		if (!await ShowAsync(root, license, mustAgree: true)) {
			return false;
		}

		Remember(license.Version);
		return true;
	}

	// File > License: the same text, nothing to agree to.
	public static async Task ViewAsync(XamlRoot? root) {
		await ShowAsync(root, Load(), mustAgree: false);
	}

	private static async Task<bool> ShowAsync(XamlRoot? root, LicenseText license, bool mustAgree) {
		var body = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
		body.Children.Add(new TextBlock { Text = Summary, TextWrapping = TextWrapping.Wrap });
		body.Children.Add(new ScrollViewer {
			Height = 340,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
			Padding = new Thickness(0, 0, 12, 0),
			Content = new TextBlock { Text = license.Shown, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
		});

		var dialog = new ContentDialog {
			Title = mustAgree ? "Read the license before you use Alexander" : $"Alexander license (version {license.Version})",
			Content = body,
			PrimaryButtonText = mustAgree ? "I have read it and agree" : "",
			CloseButtonText = mustAgree ? "Exit Alexander" : "Close",

			// Enter must not agree for you.
			DefaultButton = mustAgree ? ContentDialogButton.None : ContentDialogButton.Close,
			XamlRoot = root
		};

		// A dialog stops at 548 wide, which clipped the text on the right. The body now fills the dialog,
		// and the dialog may grow to read the license in (it still shrinks to a narrow window).
		dialog.Resources["ContentDialogMaxWidth"] = 720.0;

		return await Diagnostics.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
	}

	// The embedded LICENSE.md: its version, and the text with the markdown marks taken out.
	internal static LicenseText Load() {
		string? markdown = null;

		try {
			using var stream = typeof(LicenseNotice).Assembly.GetManifestResourceStream(ResourceName);

			if (stream is not null) {
				using var reader = new StreamReader(stream, Encoding.UTF8);
				markdown = reader.ReadToEnd();
			}
		}
		catch (Exception exception) when (exception is IOException or InvalidOperationException) {
			Diagnostics.Report("Reading the license", exception, quiet: true);
		}

		if (string.IsNullOrWhiteSpace(markdown)) {
			return new LicenseText("unknown", "The license text is not included in this build. Read LICENSE.md in the repository before you use Alexander.");
		}

		var match = Regex.Match(markdown, @"License Version\s+(\d+(?:\.\d+)*)");
		return new LicenseText(match.Success ? match.Groups[1].Value : "unknown", Plain(markdown));
	}

	// Headings, bold, code marks, quote marks and tables read badly as raw text: tidy them.
	internal static string Plain(string markdown) {
		var lines = new List<string>();

		foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n')) {
			var line = raw.TrimEnd();

			if (line.StartsWith('|')) {
				var cells = line.Trim('|').Split('|').Select(cell => cell.Trim()).ToList();

				// The ---|--- row under a table's header.
				if (cells.All(cell => cell.All(c => c is '-' or ':'))) {
					continue;
				}

				line = string.Join("  ·  ", cells.Where(cell => cell.Length > 0));
			}

			if (line == "---") {
				line = "";
			}

			line = Regex.Replace(line, @"^\s*>\s?", "");
			line = Regex.Replace(line, @"^#{1,6}\s+", "");
			line = line.Replace("**", "").Replace("`", "");
			line = Regex.Replace(line, @"\*([^*\s][^*]*)\*", "$1");
			lines.Add(line);
		}

		// No runs of blank lines.
		var text = Regex.Replace(string.Join("\n", lines), @"\n{3,}", "\n\n");
		return text.Trim();
	}

	internal static bool IsAccepted(string version) {
		try {
			return File.Exists(AcceptedFile)
				&& JsonSerializer.Deserialize<Acceptance>(File.ReadAllText(AcceptedFile), GuiStore.JsonOptions) is { } record
				&& string.Equals(record.Version, version, StringComparison.Ordinal);
		}
		catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) {
			// Unreadable counts as not agreed: ask again.
			return false;
		}
	}

	private static void Remember(string version) {
		try {
			GuiStore.EnsureFolder();
			var text = JsonSerializer.Serialize(new Acceptance { Version = version, AcceptedAt = DateTimeOffset.Now }, GuiStore.JsonOptions);
			var temporary = AcceptedFile + ".tmp";
			File.WriteAllText(temporary, text);
			File.Move(temporary, AcceptedFile, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Asked again next start, which is better than not saying so.
			Diagnostics.Report("Saving the license acceptance", exception, quiet: true);
		}
	}

	internal sealed record LicenseText(string Version, string Shown);

	internal sealed class Acceptance {
		public string Version { get; set; } = "";

		public DateTimeOffset AcceptedAt { get; set; }
	}
}
