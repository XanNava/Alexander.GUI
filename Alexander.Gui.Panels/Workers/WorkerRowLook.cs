using System.Security.Cryptography;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Alexander.Gui.Panels.Workers;

// A worker's own look in the Workers list: a colour of its own, a banner picture behind its row and/or an icon.
// Kept in the panel's saved state ("workers.looks", beside "workers.collapsed": the worker's full path,
// lower case, to its look), NOT in the .wrk - so the file's format is untouched and older versions read it
// as before. A banner picture is copied into %AppData%\Alexander\worker-banners (WorkerLooks) and only its
// file name is kept, so the original can move or go.
internal sealed class WorkerLooksState {
	public Dictionary<string, WorkerRowLook> Workers { get; set; } = [];
}

// Public: the list's row item (WorkerListItem, for {Binding}) holds one.
public sealed class WorkerRowLook {
	public const string FitFill = "fill";       // UniformToFill: covers the row, crops what is over
	public const string FitFit = "fit";         // Uniform: the whole picture, bars where it does not fill
	public const string FitStretch = "stretch"; // Fill: squeezed to the row's shape
	public const string FitNone = "none";       // the picture's own size

	// "#RRGGBB" or "#AARRGGBB"; null = none.
	public string? Color { get; set; }

	// The banner picture's file name in the banners folder; null = none.
	public string? Image { get; set; }

	public string Fit { get; set; } = FitFill;

	// 1 = as the fit puts it. 0.25 - 4.
	public double Zoom { get; set; } = 1;

	// Where the picture sits in the room it has left over (like CSS background-position): 0 = left / top,
	// 0.5 = centred, 1 = right / bottom.
	public double X { get; set; } = 0.5;
	public double Y { get; set; } = 0.5;

	// How much black goes over the picture so the text reads: 0 - 0.9.
	public double Dim { get; set; } = 0.35;

	// The worker's icon (WorkerIcons): null = none of its own (a sub-worker then takes its parent's), IconNone =
	// none at all (a sub-worker that doesn't want its parent's), IconImage = a picture of its own (IconFile, kept
	// in the banners folder like the banner picture), else the name of a theme whose icon.html draws it from
	// IconSeed - the worker's name when the theme was picked, kept so a renamed worker keeps its picture.
	public const string IconNone = "none";
	public const string IconImage = "image";
	public string? Icon { get; set; }
	public string? IconSeed { get; set; }
	public string? IconFile { get; set; }

	// Also the icon of the folder the worker's .wrk is in, in the Storage panel's tree.
	public bool IconForFolder { get; set; } = true;

	public WorkerRowLook Copy() {
		return (WorkerRowLook)MemberwiseClone();
	}

	// No colour, no picture, no icon: the worker has no look of its own (and nothing is kept for it).
	public bool IsPlain() {
		return string.IsNullOrWhiteSpace(Color) && string.IsNullOrEmpty(Image) && string.IsNullOrEmpty(Icon);
	}

	public static bool Same(WorkerRowLook? first, WorkerRowLook? second) {
		if ((first is null || first.IsPlain()) && (second is null || second.IsPlain())) {
			return true;
		}

		return first is not null && second is not null
			&& string.Equals(first.Color, second.Color, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(first.Image, second.Image, StringComparison.OrdinalIgnoreCase)
			&& first.Fit == second.Fit && first.Zoom == second.Zoom && first.X == second.X && first.Y == second.Y && first.Dim == second.Dim
			&& first.Icon == second.Icon && first.IconSeed == second.IconSeed && first.IconForFolder == second.IconForFolder
			&& string.Equals(first.IconFile, second.IconFile, StringComparison.OrdinalIgnoreCase);
	}
}

// Where the banner pictures live, and the colours offered.
internal static class WorkerLooks {
	// A picture over this many bytes is refused (it is decoded in full for every row that shows it).
	public const long MaxBytes = 12 * 1024 * 1024;

	public static readonly (string Name, string Hex)[] Palette = [
		("Red", "#B03A2E"),
		("Orange", "#C46A12"),
		("Amber", "#B8860B"),
		("Green", "#2E7D4F"),
		("Teal", "#16807C"),
		("Blue", "#2F5FB3"),
		("Indigo", "#4B4DB8"),
		("Purple", "#7A3FA8"),
		("Pink", "#B03A76"),
		("Brown", "#7A5238"),
		("Slate", "#3E4A5E"),
		("Grey", "#6B6F78")
	];

	// %AppData%\Alexander\worker-banners
	public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "worker-banners");

	public static string KeyOf(string workerPath) {
		return Path.GetFullPath(workerPath).ToLowerInvariant();
	}

	// The kept picture (never a path outside the folder: only the name counts).
	public static string PathOf(string fileName) {
		return Path.Combine(Folder, Path.GetFileName(fileName));
	}

	// The look's picture, when it has one and the file is still there.
	public static string? ExistingImage(WorkerRowLook? look) {
		if (look?.Image is not { Length: > 0 } name) {
			return null;
		}

		var path = PathOf(name);
		return File.Exists(path) ? path : null;
	}

	// Copies a picture into the banners folder as <first 16 hex of its SHA-256><extension> (the same picture
	// twice is one file) and returns that file name. Throws IOException for a missing or too big file.
	public static string Import(string source) {
		var info = new FileInfo(source);

		if (!info.Exists) {
			throw new IOException($"{source} isn't there.");
		}

		if (info.Length > MaxBytes) {
			throw new IOException($"{info.Length / 1024.0 / 1024.0:0.#} MB is too big for a banner (the limit is {MaxBytes / 1024 / 1024} MB) - shrink the picture first.");
		}

		var bytes = File.ReadAllBytes(source);
		var name = Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant() + Path.GetExtension(source).ToLowerInvariant();
		var target = Path.Combine(Folder, name);

		if (!File.Exists(target)) {
			Directory.CreateDirectory(Folder);
			var temporary = target + ".tmp";
			File.WriteAllBytes(temporary, bytes);
			File.Move(temporary, target, overwrite: true);
		}

		return name;
	}

	// A picture no worker uses any more (as a banner or as an icon) goes (only that file: a failure to read the
	// state must never clear the folder).
	public static void Release(string fileName, WorkerLooksState state) {
		if (state.Workers.Values.Any(look => string.Equals(look.Image, fileName, StringComparison.OrdinalIgnoreCase)
			|| string.Equals(look.IconFile, fileName, StringComparison.OrdinalIgnoreCase))) {
			return;
		}

		try {
			File.Delete(PathOf(fileName));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Still open somewhere: it stays, harmlessly.
		}
	}

	public static string HexOf(Windows.UI.Color color) {
		return color.A == 255 ? $"#{color.R:X2}{color.G:X2}{color.B:X2}" : $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
	}
}

// The visuals under a row or a dialog preview.
internal static class WorkerRowVisuals {
	// The first element under parent whose Tag is tag (a template's parts are found by what they are marked
	// with: ContentTemplateRoot isn't always set when a row is made).
	public static FrameworkElement? FindTagged(DependencyObject parent, string tag) {
		var pending = new Queue<DependencyObject>([parent]);

		while (pending.TryDequeue(out var current)) {
			if (!ReferenceEquals(current, parent) && current is FrameworkElement { Tag: string found } element && found == tag) {
				return element;
			}

			for (var index = 0; index < VisualTreeHelper.GetChildrenCount(current); index++) {
				pending.Enqueue(VisualTreeHelper.GetChild(current, index));
			}
		}

		return null;
	}
}

// The picture behind a row, laid out by hand: the fit, the zoom and where the picture sits in the room it
// has left over, clipped to the row. A Canvas, so it asks the row for no room at all (a big picture must not
// make its row tall); it takes the whole cell it is put in. Used by the list's rows and by the dialog's
// preview, so what the dialog shows is what the row gets.
internal sealed class BannerView : Canvas {
	private readonly Image image = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
	private string? shown;
	private WorkerRowLook look = new();
	private double naturalWidth;
	private double naturalHeight;
	private bool triedBytes;
	private Action<string>? report;

	public BannerView() {
		IsHitTestVisible = false;
		Children.Add(image);
		SizeChanged += (_, _) => Place();
		image.ImageOpened += (_, _) => Opened();
		image.ImageFailed += (_, e) => Failed(e.ErrorMessage);
	}

	// "none", "loading", "loaded 640x360", "failed: ..." - the Workers list keeps it for the debug snapshot.
	public string Status { get; private set; } = "none";

	// path null = no picture (the layer hides).
	public void Show(string? path, WorkerRowLook? style, bool faded, Action<string>? reportTo = null) {
		look = style ?? new WorkerRowLook();
		report = reportTo;
		Opacity = faded ? 0.45 : 1;

		if (path is null) {
			shown = null;
			image.Source = null;
			Visibility = Visibility.Collapsed;
			SetStatus("none");
			return;
		}

		Visibility = Visibility.Visible;

		if (!string.Equals(shown, path, StringComparison.OrdinalIgnoreCase)) {
			Open(path);
		} else {
			report?.Invoke(Status);
		}

		Place();
	}

	private void Open(string path) {
		shown = path;
		triedBytes = false;
		naturalWidth = 0;
		naturalHeight = 0;
		SetStatus("loading");

		try {
			var info = new FileInfo(path);

			if (!info.Exists || info.Length > WorkerLooks.MaxBytes) {
				image.Source = null;
				SetStatus(info.Exists ? "failed: too big" : "failed: file missing");
				return;
			}

			(naturalWidth, naturalHeight) = ImageHeader.Size(File.ReadAllBytes(path));
			image.Source = new BitmapImage(new Uri(path));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or UriFormatException) {
			image.Source = null;
			SetStatus($"failed: {exception.Message}");
		}
	}

	private void Opened() {
		if (naturalWidth <= 0 && image.Source is BitmapImage { PixelWidth: > 0 } bitmap) {
			naturalWidth = bitmap.PixelWidth;
			naturalHeight = bitmap.PixelHeight;
		}

		SetStatus(naturalWidth > 0 ? $"loaded {naturalWidth:0}x{naturalHeight:0}" : "loaded (size unknown)");
		Place();
	}

	// The file Uri didn't work: hand the bytes over instead, once.
	private void Failed(string message) {
		if (!triedBytes && shown is { } path) {
			triedBytes = true;
			LoadBytesAsync(path).ContinueWith(_ => { }, TaskScheduler.Default);
			return;
		}

		SetStatus($"failed: {message}");
	}

	private async Task LoadBytesAsync(string path) {
		try {
			var bytes = await File.ReadAllBytesAsync(path);
			var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();

			using (var writer = new Windows.Storage.Streams.DataWriter(stream)) {
				writer.WriteBytes(bytes);
				await writer.StoreAsync();
				writer.DetachStream();
			}

			stream.Seek(0);
			var bitmap = new BitmapImage();
			await bitmap.SetSourceAsync(stream);

			if (string.Equals(shown, path, StringComparison.OrdinalIgnoreCase)) {
				image.Source = bitmap;
				Opened();
			}
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			SetStatus($"failed: {exception.Message}");
		}
	}

	private void SetStatus(string status) {
		Status = status;
		report?.Invoke(status);
	}

	private void Place() {
		var width = ActualWidth;
		var height = ActualHeight;

		if (width <= 0 || height <= 0 || shown is null) {
			return;
		}

		Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, width, height) };

		// Size unknown (an unusual format): the picture covers the row, no zoom or position.
		if (naturalWidth <= 0 || naturalHeight <= 0) {
			image.Stretch = Stretch.UniformToFill;
			image.Width = width;
			image.Height = height;
			SetLeft(image, 0);
			SetTop(image, 0);
			return;
		}

		image.Stretch = Stretch.Fill;
		double across;
		double down;

		switch (look.Fit) {
			case WorkerRowLook.FitFit:
				across = down = Math.Min(width / naturalWidth, height / naturalHeight);
				break;
			case WorkerRowLook.FitStretch:
				across = width / naturalWidth;
				down = height / naturalHeight;
				break;
			case WorkerRowLook.FitNone:
				across = down = 1;
				break;
			default:
				across = down = Math.Max(width / naturalWidth, height / naturalHeight);
				break;
		}

		var zoom = Math.Clamp(look.Zoom, 0.1, 8);
		var pictureWidth = naturalWidth * across * zoom;
		var pictureHeight = naturalHeight * down * zoom;
		image.Width = pictureWidth;
		image.Height = pictureHeight;
		SetLeft(image, (width - pictureWidth) * Math.Clamp(look.X, 0, 1));
		SetTop(image, (height - pictureHeight) * Math.Clamp(look.Y, 0, 1));
	}
}

// A picture's size from its first bytes (PNG, JPEG, GIF, BMP, WebP), so a row can be laid out before the
// picture has been decoded. (0, 0) when it isn't one of those.
internal static class ImageHeader {
	public static (double Width, double Height) Size(byte[] bytes) {
		try {
			if (bytes.Length > 24 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) {
				return (Big32(bytes, 16), Big32(bytes, 20));
			}

			if (bytes.Length > 10 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F') {
				return (Little16(bytes, 6), Little16(bytes, 8));
			}

			if (bytes.Length > 26 && bytes[0] == 'B' && bytes[1] == 'M') {
				return Little32(bytes, 14) == 12
					? (Little16(bytes, 18), Little16(bytes, 20))
					: (Math.Abs((int)Little32(bytes, 18)), Math.Abs((int)Little32(bytes, 22)));
			}

			if (bytes.Length > 4 && bytes[0] == 0xFF && bytes[1] == 0xD8) {
				return Jpeg(bytes);
			}

			if (bytes.Length >= 30 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') {
				return WebP(bytes);
			}
		}
		catch (IndexOutOfRangeException) {
			// Cut short: not known.
		}

		return (0, 0);
	}

	private static (double, double) Jpeg(byte[] bytes) {
		var at = 2;

		while (at + 9 < bytes.Length) {
			if (bytes[at] != 0xFF) {
				at++;
				continue;
			}

			var marker = bytes[at + 1];

			if (marker == 0xFF) {
				at++;
				continue;
			}

			if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) {
				at += 2;
				continue;
			}

			if (marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF)) {
				return (Big16(bytes, at + 7), Big16(bytes, at + 5));
			}

			at += 2 + Big16(bytes, at + 2);
		}

		return (0, 0);
	}

	private static (double, double) WebP(byte[] bytes) {
		var kind = (char)bytes[12] + "" + (char)bytes[13] + (char)bytes[14] + (char)bytes[15];

		return kind switch {
			"VP8 " => (Little16(bytes, 26) & 0x3FFF, Little16(bytes, 28) & 0x3FFF),
			"VP8L" => (1 + (bytes[21] | ((bytes[22] & 0x3F) << 8)), 1 + ((bytes[22] >> 6) | (bytes[23] << 2) | ((bytes[24] & 0x0F) << 10))),
			"VP8X" => (1 + (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)), 1 + (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16))),
			_ => (0, 0)
		};
	}

	private static int Big16(byte[] bytes, int at) {
		return (bytes[at] << 8) | bytes[at + 1];
	}

	private static int Big32(byte[] bytes, int at) {
		return (bytes[at] << 24) | (bytes[at + 1] << 16) | (bytes[at + 2] << 8) | bytes[at + 3];
	}

	private static int Little16(byte[] bytes, int at) {
		return bytes[at] | (bytes[at + 1] << 8);
	}

	private static uint Little32(byte[] bytes, int at) {
		return (uint)(bytes[at] | (bytes[at + 1] << 8) | (bytes[at + 2] << 16) | (bytes[at + 3] << 24));
	}
}

// One row as the list draws it, built in code for the dialog's preview: the same layers, in the same order,
// from the same brushes (a WorkerListItem painted for it).
internal sealed class WorkerRowPreview : Border {
	private readonly BannerView banner = new();
	private readonly Border shade = new() { IsHitTestVisible = false, CornerRadius = new CornerRadius(2) };
	private readonly Border tint = new() { IsHitTestVisible = false, CornerRadius = new CornerRadius(2) };
	private readonly TextBlock eye = new() { FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(26, 0, 0, 0) };
	private readonly TextBlock title = new() { TextTrimming = TextTrimming.CharacterEllipsis };
	private readonly TextBlock detail = new() { FontSize = 11, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };

	public WorkerRowPreview(double width, double height) {
		Width = width;
		Height = height;
		BorderThickness = new Thickness(2);
		CornerRadius = new CornerRadius(4);

		var texts = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
		texts.Children.Add(title);
		texts.Children.Add(detail);
		Grid.SetColumn(texts, 1);

		var content = new Grid { ColumnSpacing = 2, Padding = new Thickness(2, 1, 4, 1) };
		content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		content.Children.Add(eye);
		content.Children.Add(texts);

		var body = new Grid();
		body.Children.Add(banner);
		body.Children.Add(shade);
		body.Children.Add(tint);
		body.Children.Add(content);
		Child = body;
	}

	public void Show(WorkerListItem sample) {
		Background = sample.RowBackground;
		BorderBrush = sample.RowBorder;
		shade.Background = sample.BannerShade;
		tint.Background = sample.RowTint;
		title.Text = sample.DisplayName;
		title.Foreground = sample.RowForeground;
		detail.Text = sample.Detail;
		detail.Foreground = sample.RowForeground;
		eye.Text = sample.EyeGlyph;
		eye.Foreground = sample.RowForeground;
		title.Opacity = sample.NameOpacity;
		banner.Show(sample.BannerFile, sample.Style, sample.Disabled);
	}
}

// "Row look..." - the dialog for one worker: its colour, its banner picture (choose it, fit it, zoom it,
// move it, dim it) and a live preview of the row, in the list's own width, normal and picked.
internal static class WorkerLookDialog {
	private static readonly (string Label, string Key)[] Fits = [
		("Fill - cover the row (crops what is over)", WorkerRowLook.FitFill),
		("Fit - the whole picture (bars where it is short)", WorkerRowLook.FitFit),
		("Stretch - squeeze it to the row's shape", WorkerRowLook.FitStretch),
		("Actual size", WorkerRowLook.FitNone)
	];

	// The look the user applied (an empty one for "Clear look"), or null when cancelled.
	public static async Task<WorkerRowLook?> AskAsync(IPanelHost host, WorkerColors colors, WorkerListItem item, WorkerRowLook start, double rowWidth, double rowHeight) {
		var theme = host.Theme;
		var working = start.Copy();
		string? source = null;   // a picture picked now, not yet copied into the banners folder
		var loading = true;

		var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85, FontSize = 12 };
		var width = Math.Clamp(rowWidth, 320, 640);

		var normal = new WorkerRowPreview(width, Math.Max(rowHeight, 40));
		var picked = new WorkerRowPreview(width, Math.Max(rowHeight, 40));
		var stage = new StackPanel { Spacing = 6 };
		stage.Children.Add(normal);
		stage.Children.Add(picked);

		var backdrop = new Border {
			Background = theme.Background,
			BorderBrush = theme.Border,
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(4),
			Padding = new Thickness(8),
			Child = stage
		};

		// --- colour ---
		var hex = new TextBox { PlaceholderText = "#RRGGBB or #AARRGGBB", Width = 190, Text = start.Color ?? "" };
		var noColour = new Button { Content = "No colour" };
		var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };

		foreach (var (name, code) in WorkerLooks.Palette) {
			var swatch = new Button {
				Width = 26,
				Height = 26,
				MinWidth = 0,
				MinHeight = 0,
				Padding = new Thickness(0),
				CornerRadius = new CornerRadius(4),
				Background = new SolidColorBrush(WorkerColors.Parse(code)!.Value),
				BorderBrush = theme.Border,
				BorderThickness = new Thickness(1)
			};

			ToolTipService.SetToolTip(swatch, name);
			swatch.Click += (_, _) => hex.Text = code;
			swatches.Children.Add(swatch);
		}

		noColour.Click += (_, _) => hex.Text = "";

		// --- picture ---
		var imageName = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center };
		var choose = new Button { Content = "Choose image…" };
		var remove = new Button { Content = "Remove image" };
		var fit = new ComboBox { MinWidth = 300 };

		foreach (var (label, _) in Fits) {
			fit.Items.Add(label);
		}

		fit.SelectedIndex = Math.Max(0, Array.FindIndex(Fits, entry => entry.Key == start.Fit));

		(Slider Slider, TextBlock Value, Grid Row) Slide(string label, double minimum, double maximum, double value) {
			var slider = new Slider { Minimum = minimum, Maximum = maximum, Value = Math.Clamp(value, minimum, maximum), StepFrequency = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
			var readout = new TextBlock { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12 };
			var row = new Grid { ColumnSpacing = 8 };
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });

			var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
			Grid.SetColumn(slider, 1);
			Grid.SetColumn(readout, 2);
			row.Children.Add(text);
			row.Children.Add(slider);
			row.Children.Add(readout);
			return (slider, readout, row);
		}

		var zoom = Slide("Zoom", 25, 400, start.Zoom * 100);
		var across = Slide("Left - right", 0, 100, start.X * 100);
		var down = Slide("Up - down", 0, 100, start.Y * 100);
		var dim = Slide("Dim (for the text)", 0, 90, start.Dim * 100);
		var reset = new Button { Content = "Reset position" };

		reset.Click += (_, _) => {
			loading = true;
			fit.SelectedIndex = 0;
			zoom.Slider.Value = 100;
			across.Slider.Value = 50;
			down.Slider.Value = 50;
			loading = false;
			Refresh();
		};

		void Refresh() {
			if (loading) {
				return;
			}

			working.Fit = Fits[Math.Max(0, fit.SelectedIndex)].Key;
			working.Zoom = zoom.Slider.Value / 100;
			working.X = across.Slider.Value / 100;
			working.Y = down.Slider.Value / 100;
			working.Dim = dim.Slider.Value / 100;

			var text = hex.Text.Trim();
			var colour = text.Length == 0 ? null : WorkerColors.Parse(text);
			working.Color = colour is { } valid ? WorkerLooks.HexOf(valid) : null;

			var bad = text.Length > 0 && colour is null;
			var path = source ?? WorkerLooks.ExistingImage(working);
			var has = path is not null;

			imageName.Text = source is not null ? Path.GetFileName(source)
				: has ? $"{Path.GetFileName(path)} (kept in Alexander's banner folder)"
				: "No image";

			foreach (var control in new Control[] { fit, zoom.Slider, across.Slider, down.Slider, dim.Slider, reset, remove }) {
				control.IsEnabled = has;
			}

			zoom.Value.Text = $"{zoom.Slider.Value:0}%";
			across.Value.Text = $"{across.Slider.Value:0}%";
			down.Value.Text = $"{down.Slider.Value:0}%";
			dim.Value.Text = $"{dim.Slider.Value:0}%";

			if (bad) {
				note.Text = "That isn't a colour - use #RRGGBB or #AARRGGBB (or pick one above).";
			} else if (note.Text.StartsWith("That isn't a colour", StringComparison.Ordinal)) {
				note.Text = "";
			}

			foreach (var (row, isPicked) in new[] { (normal, false), (picked, true) }) {
				var sample = new WorkerListItem("", item.Name, item.Detail, item.Disabled, paused: false, failed: false, toggle: _ => { }, style: working, bannerPath: path);
				sample.Paint(colors, isPicked, theme, force: true);
				row.Show(sample);
			}
		}

		hex.TextChanged += (_, _) => Refresh();
		fit.SelectionChanged += (_, _) => Refresh();
		zoom.Slider.ValueChanged += (_, _) => Refresh();
		across.Slider.ValueChanged += (_, _) => Refresh();
		down.Slider.ValueChanged += (_, _) => Refresh();
		dim.Slider.ValueChanged += (_, _) => Refresh();

		choose.Click += async (_, _) => {
			try {
				if (await FilePicker.PickFilesAsync("Pick a banner image", Path.GetDirectoryName(item.Path)) is not { Count: > 0 } files) {
					return;
				}

				if (!ImagePicker.IsImage(files[0])) {
					note.Text = $"Not an image file that exists: {files[0]}";
					return;
				}

				if (new FileInfo(files[0]).Length > WorkerLooks.MaxBytes) {
					note.Text = $"That picture is over {WorkerLooks.MaxBytes / 1024 / 1024} MB - shrink it first.";
					return;
				}

				source = files[0];
				note.Text = "The picture is copied into Alexander's own folder when you press Apply.";
				Refresh();
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				note.Text = $"Couldn't open the file dialog: {exception.Message}";
			}
		};

		remove.Click += (_, _) => {
			source = null;
			working.Image = null;
			note.Text = "";
			Refresh();
		};

		TextBlock Heading(string text) {
			return new TextBlock { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) };
		}

		var colourLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		colourLine.Children.Add(hex);
		colourLine.Children.Add(noColour);

		var imageLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		imageLine.Children.Add(choose);
		imageLine.Children.Add(remove);

		var content = new StackPanel { Spacing = 8, Width = width + 18 };
		content.Children.Add(backdrop);
		content.Children.Add(Heading("Colour"));
		content.Children.Add(swatches);
		content.Children.Add(colourLine);
		content.Children.Add(Heading("Banner image"));
		content.Children.Add(imageLine);
		content.Children.Add(imageName);
		content.Children.Add(fit);
		content.Children.Add(zoom.Row);
		content.Children.Add(across.Row);
		content.Children.Add(down.Row);
		content.Children.Add(dim.Row);
		content.Children.Add(reset);
		content.Children.Add(note);

		var dialog = new ContentDialog {
			Title = $"Row look: {item.Name}",
			Content = new ScrollViewer { Content = content, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
			PrimaryButtonText = "Apply",
			SecondaryButtonText = "Clear look",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		dialog.Resources["ContentDialogMaxWidth"] = Math.Max(548, width + 80);

		dialog.PrimaryButtonClick += (_, e) => {
			if (hex.Text.Trim().Length > 0 && WorkerColors.Parse(hex.Text) is null) {
				note.Text = "That isn't a colour - use #RRGGBB or #AARRGGBB (or pick one above).";
				e.Cancel = true;
				return;
			}

			if (source is not null) {
				try {
					working.Image = WorkerLooks.Import(source);
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
					note.Text = $"Couldn't keep that picture: {exception.Message}";
					e.Cancel = true;
				}
			}
		};

		loading = false;
		Refresh();

		return await host.ShowDialogAsync(dialog) switch {
			ContentDialogResult.Primary => working,
			// "Clear look" clears the colour and the banner; the icon has its own menu.
			ContentDialogResult.Secondary => new WorkerRowLook { Icon = start.Icon, IconSeed = start.IconSeed, IconFile = start.IconFile, IconForFolder = start.IconForFolder },
			_ => null
		};
	}
}
