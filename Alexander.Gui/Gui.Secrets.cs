using System.Text.RegularExpressions;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui;

// The GUI's copy of SecretFlags (Alexander/Platform/Contracts/IDT.SecretFlags.cs),
// which it doesn't reference - keep the two patterns the same. An --api-key
// value is never echoed, kept in history or put in a state snapshot; a bare
// --api-key is asked for in a hidden box, then filled in for the Shell.
internal static class SecretFlags {
	public const string Hidden = "(hidden)";

	private static readonly Regex WithValue = new(
		"""(?<flag>--api-key)(?![\w-])(?<sep>=|\s+)(?!--)(?<value>"(?:\\"|[^"])*"|'(?:\\'|[^'])*'|[^\s"']+)""",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	private static readonly Regex Bare = new(
		"""--api-key(?![\w=-])(?=\s+--|\s*$)""",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	public static string Redact(string text) {
		return string.IsNullOrEmpty(text) ? text : WithValue.Replace(text, match =>
			match.Groups["value"].Value == Hidden ? match.Value : $"{match.Groups["flag"].Value}={Hidden}");
	}

	public static bool NeedsPrompt(string text) {
		return !string.IsNullOrEmpty(text) && Bare.IsMatch(text);
	}

	public static string Fill(string text, string secret) {
		var quoted = "\"" + secret.Trim().Replace("\"", "\\\"") + "\"";
		return Bare.Replace(text, $"--api-key={quoted}", 1);
	}

	// The hidden box; null if cancelled or left empty. UI thread.
	public static async Task<string?> AskAsync(XamlRoot root, string command) {
		var box = new PasswordBox {
			PlaceholderText = "Paste the API key",
			HorizontalAlignment = HorizontalAlignment.Stretch
		};

		var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
		panel.Children.Add(new TextBlock {
			Text = $"For: {Redact(command)}",
			TextWrapping = TextWrapping.Wrap,
			Opacity = 0.7
		});
		panel.Children.Add(box);
		panel.Children.Add(new TextBlock {
			Text = "It's sent to the Shell for this command only: not shown, not kept in history or any log. " +
				"/ai set saves it encrypted for your Windows account.",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 11,
			Opacity = 0.6
		});

		var dialog = new ContentDialog {
			Title = "API key",
			Content = panel,
			PrimaryButtonText = "Use this key",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = root
		};

		dialog.Opened += (_, _) => box.Focus(FocusState.Programmatic);
		var answer = await Diagnostics.ShowDialogAsync(dialog);
		var secret = box.Password;
		box.Password = "";

		return answer == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(secret) ? secret : null;
	}
}
