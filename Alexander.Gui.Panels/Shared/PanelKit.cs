using System.Globalization;
using System.Windows.Input;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels;

// A button's Command that runs an action.
internal sealed class ActionCommand(Action run) : ICommand {
	public event EventHandler? CanExecuteChanged {
		add { }
		remove { }
	}

	public bool CanExecute(object? parameter) => true;

	public void Execute(object? parameter) => run();
}

// theme.json, as the panels read it (IPanelHost.Style<PanelStyle>()):
// the same names as the GUI's, defaults for anything left out.
internal sealed class PanelStyle {
	public double FontSize { get; set; } = 12;
	public double SmallFontSize { get; set; } = 11;
	public double PanelPadding { get; set; } = 4;
	public double Spacing { get; set; } = 4;
	public double ControlHeight { get; set; } = 24;
	public string ControlPadding { get; set; } = "6,1,6,1";
	public RowStyle Folders { get; set; } = new();
	public FileRowStyle Files { get; set; } = new();
}

// One row of the folder tree ("folders") or the Files list ("files").
internal class RowStyle {
	public double FontSize { get; set; } = 12;
	public double RowHeight { get; set; } = 20;
	public string RowPadding { get; set; } = "2,0,4,0";
	public bool ShowIcons { get; set; } = true;
	public double IconSize { get; set; } = 16;
	public double IconSpacing { get; set; } = 4;
}

internal sealed class FileRowStyle : RowStyle {
	public FileRowStyle() {
		RowPadding = "4,0,4,0";
		IconSpacing = 6;
	}

	public double ColumnSpacing { get; set; } = 10;
	public double SizeColumnWidth { get; set; } = 70;
	public double ModifiedColumnWidth { get; set; } = 110;
}

// settings.json, the parts the panels use.
internal sealed class PanelSettings {
	public bool ShowHiddenFolders { get; set; }
	public string ExplorerCommand { get; set; } = "/ls";
}

internal static class PanelKit {
	// A number for XAML built from strings.
	public static string Xaml(double value) {
		return value.ToString(CultureInfo.InvariantCulture);
	}

	public static string Xaml(Thickness value) {
		return string.Join(',', new[] { value.Left, value.Top, value.Right, value.Bottom }.Select(Xaml));
	}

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
	public static void ApplyToControls(IEnumerable<Control> controls, PanelStyle style) {
		var padding = Thickness(style.ControlPadding, new Thickness(6, 1, 6, 1));

		foreach (var control in controls) {
			control.MinHeight = style.ControlHeight;
			control.Padding = padding;
			control.FontSize = style.FontSize;
		}
	}

	// The same folder, whatever the trailing separator.
	public static bool SamePath(string first, string second, StringComparison comparison) {
		return string.Equals(
			Path.TrimEndingDirectorySeparator(first),
			Path.TrimEndingDirectorySeparator(second),
			comparison);
	}

	// Puts replacement where element is (same parent, place among its
	// children, Grid cell, margin and alignment), then place() puts element
	// inside the replacement. For templates that wrap a panel's own control.
	public static void Replace(FrameworkElement element, FrameworkElement replacement, Action place) {
		Grid.SetRow(replacement, Grid.GetRow(element));
		Grid.SetColumn(replacement, Grid.GetColumn(element));
		Grid.SetRowSpan(replacement, Grid.GetRowSpan(element));
		Grid.SetColumnSpan(replacement, Grid.GetColumnSpan(element));
		replacement.Margin = element.Margin;
		replacement.HorizontalAlignment = element.HorizontalAlignment;
		replacement.VerticalAlignment = element.VerticalAlignment;
		replacement.MinWidth = element.MinWidth;

		element.Margin = new Thickness(0);
		element.HorizontalAlignment = HorizontalAlignment.Stretch;
		element.VerticalAlignment = VerticalAlignment.Stretch;

		switch (element.Parent) {
			case Panel panel:
				var index = panel.Children.IndexOf(element);
				panel.Children.RemoveAt(index);
				place();
				panel.Children.Insert(index, replacement);
				break;

			case Border border:
				border.Child = null;
				place();
				border.Child = replacement;
				break;

			case ContentControl control:
				control.Content = null;
				place();
				control.Content = replacement;
				break;

			default:
				throw new InvalidOperationException($"'{element.Name}' has to be in a panel, a Border or a ContentControl to be wrapped.");
		}
	}

	public static string DisplayName(string path) {
		var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
		return string.IsNullOrEmpty(name) ? path : name;
	}

	// Runs a task without awaiting it; a failure shows on the panel's
	// status line instead of going unobserved.
	public static async void Forget(this Task task, IPanelHost host, string context) {
		try {
			await task;
		}
		catch (OperationCanceledException) {
			// Expected when something closes.
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			try {
				host.Report($"{context}: {exception.Message}", isError: true);
			}
			catch (InvalidOperationException) {
				// The panel has gone.
			}
		}
	}
}
