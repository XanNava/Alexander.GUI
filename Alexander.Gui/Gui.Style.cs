using System.Globalization;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using G = Alexander.Graphics;

namespace Alexander.Gui;

// Sizes, spacing and color overrides for the tool panels, from theme.json
// next to settings.json. Hand-edited (comments and trailing commas are
// fine) and reloaded while the GUI runs - see StyleWatcher.
internal sealed class GuiStyle {
	// Windows' Settings > Accessibility > Text size enlarges every font
	// size here by its percentage. False draws them at exactly these sizes.
	public bool FollowWindowsTextSize { get; set; } = true;

	// The panels' own controls: buttons, boxes, labels.
	public double FontSize { get; set; } = 12;

	// Status lines and secondary text (a file's subfolder, hints).
	public double SmallFontSize { get; set; } = 11;

	// Around each panel's content, and between its rows and buttons.
	public double PanelPadding { get; set; } = 4;
	public double Spacing { get; set; } = 4;

	// Buttons, text boxes and drop-downs in the panels.
	public double ControlHeight { get; set; } = 24;
	public string ControlPadding { get; set; } = "6,1,6,1";

	public RowStyle Folders { get; set; } = new();

	public FileRowStyle Files { get; set; } = new();

	// "#RRGGBB" or "#RRGGBBAA" per palette entry; unset keeps the built-in color.
	public ColorOverrides Dark { get; set; } = new();
	public ColorOverrides Light { get; set; } = new();

	public GuiStyle Normalize() {
		FontSize = Math.Clamp(FontSize, 6, 48);
		SmallFontSize = Math.Clamp(SmallFontSize, 6, 48);
		PanelPadding = Math.Clamp(PanelPadding, 0, 64);
		Spacing = Math.Clamp(Spacing, 0, 64);
		ControlHeight = Math.Clamp(ControlHeight, 0, 128);
		Folders ??= new RowStyle();
		Folders.Normalize();
		Files ??= new FileRowStyle();
		Files.Normalize();
		Dark ??= new ColorOverrides();
		Light ??= new ColorOverrides();
		return this;
	}
}

// One row of the folder tree or the Files list.
internal class RowStyle {
	public double FontSize { get; set; } = 12;
	public double RowHeight { get; set; } = 20;
	public string RowPadding { get; set; } = "2,0,4,0";

	// The Windows shell icon each row shows; off elsewhere regardless.
	public bool ShowIcons { get; set; } = true;
	public double IconSize { get; set; } = 16;
	public double IconSpacing { get; set; } = 4;

	public virtual void Normalize() {
		FontSize = Math.Clamp(FontSize, 6, 48);
		RowHeight = Math.Clamp(RowHeight, 0, 128);
		IconSize = Math.Clamp(IconSize, 8, 64);
		IconSpacing = Math.Clamp(IconSpacing, 0, 64);
		RowPadding ??= "";
	}
}

internal sealed class FileRowStyle : RowStyle {
	public FileRowStyle() {
		RowPadding = "4,0,4,0";
		IconSpacing = 6;
	}

	// Between the name, size and modified columns.
	public double ColumnSpacing { get; set; } = 10;
	public double SizeColumnWidth { get; set; } = 70;
	public double ModifiedColumnWidth { get; set; } = 110;

	public override void Normalize() {
		base.Normalize();
		ColumnSpacing = Math.Clamp(ColumnSpacing, 0, 64);
		SizeColumnWidth = Math.Clamp(SizeColumnWidth, 0, 400);
		ModifiedColumnWidth = Math.Clamp(ModifiedColumnWidth, 0, 400);
	}
}

internal sealed class ColorOverrides {
	public string? Background { get; set; }
	public string? Surface { get; set; }
	public string? Border { get; set; }
	public string? Text { get; set; }
	public string? MutedText { get; set; }
	public string? Accent { get; set; }
	public string? Danger { get; set; }
	public string? Success { get; set; }

	// The tab icon colours of the panel groups (PanelGroup): unset = the accent (blue), the muted
	// text (grey) and a purple. Not part of the shared view palette: only the GUI's tabs use them.
	public string? PanelSystem { get; set; }
	public string? PanelApplication { get; set; }
	public string? PanelAutomation { get; set; }

	// The output pane's background (every panel's output log): unset = a solid dark grey (#2D2D30) on the
	// dark theme, a light grey (#E4E4E8) on the light one - solid however see-through the panels are.
	public string? OutputBackground { get; set; }

	public G.ViewTheme Apply(G.ViewTheme view) {
		return view with {
			Background = Pick(Background, view.Background),
			Surface = Pick(Surface, view.Surface),
			Border = Pick(Border, view.Border),
			Text = Pick(Text, view.Text),
			MutedText = Pick(MutedText, view.MutedText),
			Accent = Pick(Accent, view.Accent),
			Danger = Pick(Danger, view.Danger),
			Success = Pick(Success, view.Success)
		};
	}

	// A typo keeps the built-in color rather than failing the whole file.
	internal static G.Color Pick(string? hex, G.Color fallback) {
		if (string.IsNullOrWhiteSpace(hex)) {
			return fallback;
		}

		try {
			return G.Color.FromHex(hex.Trim());
		}
		catch (FormatException) {
			return fallback;
		}
	}
}

// Numbers for code and for XAML built from strings.
internal static class StyleValues {
	// "4", "4,2" (horizontal, vertical) or "4,2,4,2" (left, top, right, bottom).
	public static Thickness Thickness(string? text, Thickness fallback = default) {
		var parts = (text ?? "")
			.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(part => double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, 0, 64) : double.NaN)
			.ToArray();

		if (parts.Any(double.IsNaN)) {
			return fallback;
		}

		return parts.Length switch {
			1 => new Thickness(parts[0]),
			2 => new Thickness(parts[0], parts[1], parts[0], parts[1]),
			4 => new Thickness(parts[0], parts[1], parts[2], parts[3]),
			_ => fallback
		};
	}

	// Buttons, boxes and drop-downs: theme.json's control height and padding.
	public static void ApplyToControls(IEnumerable<Control> controls, GuiStyle style) {
		var padding = Thickness(style.ControlPadding, new Thickness(6, 1, 6, 1));

		foreach (var control in controls) {
			control.MinHeight = style.ControlHeight;
			control.Padding = padding;
			control.FontSize = style.FontSize;
		}
	}

	// The Fluent templates take their minimum heights and inner padding
	// from these theme resources, not from the controls' own properties.
	// Looked up when a control or row is (re)created: rows pick changes up
	// at once, the panel's own boxes on the next start.
	public static void ApplyToResources(ResourceDictionary resources, GuiStyle style) {
		var padding = Thickness(style.ControlPadding, new Thickness(6, 1, 6, 1));

		resources["TextControlThemeMinHeight"] = style.ControlHeight;
		resources["TextControlThemePadding"] = padding;
		resources["ComboBoxMinHeight"] = style.ControlHeight;
		resources["ComboBoxPadding"] = padding;
		resources["CheckBoxMinHeight"] = style.ControlHeight;
		resources["CheckBoxHeight"] = style.ControlHeight;
		resources["ListViewItemMinHeight"] = style.Files.RowHeight;
		resources["TreeViewItemMinHeight"] = style.Folders.RowHeight;
		resources["TreeViewItemContentHeight"] = style.Folders.RowHeight;
	}

	// Uno's ListViewItem template keeps two invisible text parts - the
	// drag-count overlay (a fixed 26.7px font, 9px down, enlarged further
	// by Windows' text size) and a loading placeholder - that still take
	// up room, putting a ~45px floor under every row whatever the row
	// height is set to. Collapsing them lets the configured height through.
	private static readonly HashSet<string> RowFillers = ["MultiArrangeOverlayText", "PlaceholderTextBlock"];

	public static void CompactRows(ListView list) {
		list.ContainerContentChanging += (_, e) => {
			if (e.ItemContainer is ListViewItem container) {
				CompactRow(container);
			}
		};
	}

	// Every ListView under root (a hot panel's loaded visuals), including
	// rows already shown.
	public static void CompactListsIn(DependencyObject root) {
		for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++) {
			var child = VisualTreeHelper.GetChild(root, index);

			if (child is ListView list) {
				CompactRows(list);

				for (var item = 0; item < list.Items.Count; item++) {
					if (list.ContainerFromIndex(item) is ListViewItem container) {
						CompactRow(container);
					}
				}

				continue;
			}

			CompactListsIn(child);
		}
	}

	private static void CompactRow(ListViewItem container) {
		if (Collapse(container) == 0) {
			// Template not applied yet.
			void OnLoaded(object sender, RoutedEventArgs e) {
				container.Loaded -= OnLoaded;
				Collapse(container);
			}

			container.Loaded += OnLoaded;
		}

		static int Collapse(DependencyObject node) {
			var found = 0;

			for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++) {
				var child = VisualTreeHelper.GetChild(node, index);

				// Only the template's own parts, never the row's content.
				if (child is ContentPresenter) {
					continue;
				}

				if (child is TextBlock { Name: { } name } text && RowFillers.Contains(name)) {
					text.Visibility = Visibility.Collapsed;
					found++;
				}

				found += Collapse(child);
			}

			return found;
		}
	}

	// Global; text already on screen re-measures on its own.
	public static void ApplyTextScale(GuiStyle style) {
		Uno.UI.FeatureConfiguration.Font.IgnoreTextScaleFactor = !style.FollowWindowsTextSize;
	}

	public static string Xaml(double value) {
		return value.ToString(CultureInfo.InvariantCulture);
	}

	public static string Xaml(Thickness value) {
		return string.Join(',', new[] { value.Left, value.Top, value.Right, value.Bottom }.Select(Xaml));
	}
}

// Watches theme.json and hands each good edit to the UI thread. Editors
// save in bursts (write, rename, touch), so changes settle for a moment
// first, and an unchanged file is ignored. A broken edit is reported and
// the current style stays.
internal sealed class StyleWatcher : IDisposable {
	private readonly FileSystemWatcher watcher;
	private readonly Action<GuiStyle> changed;
	private string? lastText;
	private int version;

	public StyleWatcher(string currentText, Action<GuiStyle> changed) {
		this.changed = changed;
		lastText = currentText;
		GuiStore.EnsureFolder();

		// Every .json, filtered below: a rename onto theme.json reports the
		// temporary name too.
		watcher = new FileSystemWatcher(GuiStore.Folder, "*.json") {
			NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
		};

		watcher.Changed += OnEvent;
		watcher.Created += OnEvent;
		watcher.Renamed += OnEvent;
		watcher.EnableRaisingEvents = true;
	}

	public void Dispose() {
		watcher.Dispose();
	}

	private void OnEvent(object sender, FileSystemEventArgs e) {
		if (string.Equals(e.FullPath, GuiStore.StyleFile, PlatformShell.PathComparison)) {
			ReloadAsync().Forget("Reloading theme.json");
		}
	}

	private async Task ReloadAsync() {
		var current = Interlocked.Increment(ref version);
		await Task.Delay(250);

		if (current != Volatile.Read(ref version)) {
			return;
		}

		string text;

		try {
			text = await ReadSharedAsync(GuiStore.StyleFile);
		}
		catch (FileNotFoundException) {
			// Deleted, or mid-save; the next event brings it back.
			return;
		}

		if (text == lastText) {
			return;
		}

		lastText = text;

		if (!GuiStore.TryParseStyle(text, out var style, out var error)) {
			UiThread.Post(() => Diagnostics.ShowAsync("theme.json not applied", error).Forget("Showing a message"));
			return;
		}

		UiThread.Post(() => changed(style));
	}

	// The editor may still hold the file for a moment.
	private static async Task<string> ReadSharedAsync(string path) {
		for (var attempt = 0; ; attempt++) {
			try {
				await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				using var reader = new StreamReader(stream);
				return await reader.ReadToEndAsync();
			}
			catch (IOException exception) when (exception is not FileNotFoundException && attempt < 10) {
				await Task.Delay(100);
			}
		}
	}
}
