using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels;

// The "Create > Image" popup (Workers list, terminal output): type or browse
// to an image file, or paste one from the clipboard (saved as a file in
// <folder>\.alexander\images). Returns the image file's path, or null.
internal static class ImagePicker {
	public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff"];

	public static bool IsImage(string path) {
		return File.Exists(path) && ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
	}

	public static async Task<string?> AskAsync(IPanelHost host, string folder, string title, string okText) {
		var box = new TextBox { PlaceholderText = "Image file path", MinWidth = 380 };
		var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
		var browse = new Button { Content = "Browse…" };
		var paste = new Button { Content = "Paste from clipboard" };

		browse.Click += async (_, _) => {
			try {
				if (await FilePicker.PickFilesAsync("Pick an image", folder) is { Count: > 0 } picked) {
					box.Text = picked[0];
				}
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				note.Text = $"Couldn't open the file dialog: {exception.Message}";
			}
		};

		paste.Click += async (_, _) => {
			try {
				var saved = await SaveClipboardImageAsync(folder);

				if (saved is null) {
					note.Text = "No image on the clipboard (copy one, or copy an image file, first).";
				} else {
					box.Text = saved;
					note.Text = saved.StartsWith(Path.Combine(folder, ".alexander"), StringComparison.OrdinalIgnoreCase)
						? "Pasted - saved in this folder's .alexander\\images."
						: "Copied file picked up.";
				}
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				note.Text = $"Couldn't read the clipboard image: {exception.Message}";
			}
		};

		var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		buttons.Children.Add(browse);
		buttons.Children.Add(paste);

		var content = new StackPanel { Spacing = 8 };
		content.Children.Add(box);
		content.Children.Add(buttons);
		content.Children.Add(note);

		var dialog = new ContentDialog {
			Title = title,
			Content = content,
			PrimaryButtonText = okText,
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		if (await host.ShowDialogAsync(dialog) != ContentDialogResult.Primary) {
			return null;
		}

		var image = box.Text.Trim().Trim('"');

		if (!IsImage(image)) {
			host.Report(image.Length == 0 ? "No image given." : $"Not an image file that exists: {image}", isError: true);
			return null;
		}

		return image;
	}

	// The clipboard's picture, saved as a file; or the first image file copied in
	// the file manager (its own path). Null when there's neither.
	private static async Task<string?> SaveClipboardImageAsync(string folder) {
		// A copied image file (in the file manager): its own path.
		try {
			var view = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();

			if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) {
				var items = await view.GetStorageItemsAsync();

				if (items.FirstOrDefault(item => item.IsOfType(Windows.Storage.StorageItemTypes.File)
					&& ImageExtensions.Contains(Path.GetExtension(item.Path), StringComparer.OrdinalIgnoreCase)) is { } file) {
					return file.Path;
				}
			}
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			// No file list to read: try the picture.
		}

		if (ClipboardImage.Read() is not var (bytes, extension)) {
			return null;
		}

		var directory = Path.Combine(folder, ".alexander", "images");
		Directory.CreateDirectory(directory);
		var target = Path.Combine(directory, $"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}{extension}");
		await File.WriteAllBytesAsync(target, bytes);
		return target;
	}
}
