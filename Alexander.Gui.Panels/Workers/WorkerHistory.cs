using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Windows.ApplicationModel.DataTransfer;

namespace Alexander.Gui.Panels.Workers;

// History: everything a log kept, cleared or not, oldest first - shown in a
// read-only box, with Copy all. The box shows the last part of a huge log;
// Copy all copies every bit of it.
public static class WorkerHistory {
	private const int MaxShown = 300_000;

	public static string Text(IEnumerable<WorkerLogEntry> entries) {
		return string.Join(Environment.NewLine + Environment.NewLine, entries.Select(entry => entry.Describe()));
	}

	public static async Task ShowAsync(XamlRoot? root, string title, IReadOnlyList<WorkerLogEntry> entries) {
		if (root is null) {
			return;
		}

		var text = Text(entries);
		var shown = text.Length <= MaxShown ? text : $"(the first {text.Length - MaxShown:N0} characters aren't shown here - Copy all copies them)\n\n" + text[^MaxShown..];

		var box = new TextBox {
			Text = entries.Count == 0 ? "Nothing logged yet." : shown,
			IsReadOnly = true,
			AcceptsReturn = true,
			TextWrapping = TextWrapping.NoWrap,
			FontFamily = new FontFamily("Consolas"),
			FontSize = 12,
			MinWidth = 720,
			Height = 460
		};

		ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
		ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);

		var panel = new StackPanel { Spacing = 6 };
		panel.Children.Add(new TextBlock {
			Text = $"{entries.Count:N0} entr{(entries.Count == 1 ? "y" : "ies")}, oldest first - including what Clear hid.",
			Opacity = 0.7,
			FontSize = 12
		});
		panel.Children.Add(box);

		var dialog = new ContentDialog {
			Title = title,
			Content = panel,
			PrimaryButtonText = entries.Count == 0 ? "" : "Copy all",
			CloseButtonText = "Close",
			XamlRoot = root
		};

		// The end is the newest: start there.
		dialog.Opened += (_, _) => box.Select(box.Text.Length, 0);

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
}
