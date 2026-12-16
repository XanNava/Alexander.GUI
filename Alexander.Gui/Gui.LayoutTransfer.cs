using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui;

// File > Export layout and File > Import layout: the dialogs around the layout bundle (Gui.LayoutBundle.cs holds the
// logic). Export saves the layout first, so the file is what is on screen, then writes one file anywhere you choose.
// Import reads it, says what it holds, and stages it; it is loaded the next time the app starts (ApplyPendingAtStart,
// called by Program.Main before anything reads the settings), with the files it replaces kept in Gui\layout-backups.
internal static class LayoutTransfer {
	// What this app calls itself, and its state database: another app's paths are pointed at these on import.
	private const string AppName = "Alexander";
	private const string StateDb = "Alexander.adb";

	// %AppData%\Alexander: the folder above Gui.
	public static string DataFolder => Path.GetDirectoryName(GuiStore.Folder) ?? GuiStore.Folder;

	// First thing in Program.Main: a layout staged by the last import takes its place, before any file is read.
	public static void ApplyPendingAtStart() {
		try {
			var (applied, failed) = LayoutBundle.ApplyPending(DataFolder);

			if (failed > 0) {
				Diagnostics.Report("Importing the layout", new IOException($"{applied} file(s) were put in place and {failed} could not be (a file was in use). They are tried again at the next start."), quiet: true);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Diagnostics.Report("Importing the layout", exception, quiet: true);
		}
	}

	public static async Task ExportAsync(XamlRoot? root, Func<Task> saveNow) {
		// The file on disk is only as new as the last save: save, so the export is what is on screen now.
		await saveNow();

		var path = await ChooseSaveAsync(root, $"{AppName}-layout-{DateTime.Now:yyyy-MM-dd}.json");

		if (path is null) {
			return;
		}

		LayoutBundle.Exported result;

		try {
			result = await Task.Run(() => {
				var made = LayoutBundle.Export(DataFolder, AppName, StateDb, DateTimeOffset.Now);
				var temporary = path + ".tmp";
				File.WriteAllText(temporary, made.Text);
				File.Move(temporary, path, overwrite: true);
				return made;
			});
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			await Diagnostics.ShowAsync("The layout could not be saved", exception.Message);
			return;
		}

		var text = result.Included.Count == 0
			? $"Nothing was found to export, so {path} holds no layout."
			: $"Saved to {path}\n\nIt holds: {string.Join(", ", result.Included.Select(Describe))}.\n\nIn the other app, use File > Import layout and pick this file.";

		if (result.Skipped.Count > 0) {
			text += $"\n\nLeft out: {string.Join(", ", result.Skipped)}.";
		}

		await Diagnostics.ShowAsync("Layout exported", text);
	}

	public static async Task ImportAsync(XamlRoot? root, Func<Task> closeApp) {
		var path = await ChooseOpenAsync(root);

		if (path is null) {
			return;
		}

		var (bundle, error) = await Task.Run(() => LayoutBundle.Read(path));

		if (bundle is null) {
			await Diagnostics.ShowAsync("This layout cannot be imported", error ?? "The file could not be read.");
			return;
		}

		var exportedOn = bundle.ExportedAt is { } at && DateTimeOffset.TryParse(at, out var parsed) ? $" on {parsed.LocalDateTime:yyyy-MM-dd HH:mm}" : "";
		var text = $"Made by {bundle.App}{exportedOn}. It holds: {string.Join(", ", bundle.Files.Keys.Select(Describe))}.\n\n"
			+ "They replace the ones you have now the next time the app starts. The ones they replace are kept in "
			+ $"{LayoutBundle.BackupsOf(DataFolder)}.";

		if (!string.Equals(bundle.App, AppName, StringComparison.OrdinalIgnoreCase)) {
			text += $"\n\nPaths into {bundle.App}'s data folder are pointed at this app's.";
		}

		if (bundle.Ignored.Count > 0) {
			text += $"\n\nIgnored (not part of a layout): {string.Join(", ", bundle.Ignored)}.";
		}

		var ask = new ContentDialog {
			Title = "Import this layout?",
			Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
			PrimaryButtonText = "Import",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Close,
			XamlRoot = root
		};

		if (await Diagnostics.ShowDialogAsync(ask) != ContentDialogResult.Primary) {
			return;
		}

		try {
			await Task.Run(() => LayoutBundle.Stage(DataFolder, bundle, StateDb));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			await Diagnostics.ShowAsync("The layout could not be imported", exception.Message);
			return;
		}

		var done = new ContentDialog {
			Title = "Layout imported",
			Content = new TextBlock {
				Text = "It is loaded the next time the app starts. Close it now and open it again to see it.",
				TextWrapping = TextWrapping.Wrap
			},
			PrimaryButtonText = $"Close {AppName}",
			CloseButtonText = "Later",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = root
		};

		if (await Diagnostics.ShowDialogAsync(done) == ContentDialogResult.Primary) {
			await closeApp();
		}
	}

	private static string Describe(string key) {
		return key switch {
			"Gui/state.json" => "windows and tabs",
			"Gui/settings.json" => "settings",
			"Gui/theme.json" => "theme",
			"view-settings.json" => "panel settings",
			_ => key
		};
	}

	private static string Documents => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

	private static async Task<string?> ChooseSaveAsync(XamlRoot? root, string fileName) {
		if (LayoutFileDialog.Available) {
			return await LayoutFileDialog.SaveAsync("Export layout", fileName, Documents);
		}

		return await AskPathAsync(root, "Export layout", "Save the layout to this file:", Path.Combine(Documents, fileName));
	}

	private static async Task<string?> ChooseOpenAsync(XamlRoot? root) {
		if (LayoutFileDialog.Available) {
			return await LayoutFileDialog.OpenAsync("Import layout", Documents);
		}

		return await AskPathAsync(root, "Import layout", "Read the layout from this file:", Documents + Path.DirectorySeparatorChar);
	}

	// Where there is no system file dialog: the path, typed.
	private static async Task<string?> AskPathAsync(XamlRoot? root, string title, string prompt, string suggested) {
		var box = new TextBox { Text = suggested, MinWidth = 420 };
		var body = new StackPanel { Spacing = 8 };
		body.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
		body.Children.Add(box);

		var dialog = new ContentDialog {
			Title = title,
			Content = body,
			PrimaryButtonText = "OK",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = root
		};

		return await Diagnostics.ShowDialogAsync(dialog) == ContentDialogResult.Primary && box.Text.Trim() is { Length: > 0 } path ? path : null;
	}
}
