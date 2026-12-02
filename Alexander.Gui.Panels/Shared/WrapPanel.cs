using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Windows.Foundation;

namespace Alexander.Gui.Panels;

// Children side by side, each as wide as it needs, going on to a new line
// when the width runs out - like a strip of tabs that wraps. Made in code
// (panels' loose .xaml can't name the panels' own types).
internal sealed class WrapPanel : Panel {
	public double HorizontalSpacing { get; set; } = 4;
	public double VerticalSpacing { get; set; } = 4;

	protected override Size MeasureOverride(Size availableSize) {
		foreach (var child in Children) {
			child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
		}

		var (width, height) = Lay(availableSize.Width, place: null);
		return new Size(double.IsInfinity(availableSize.Width) ? width : Math.Min(width, availableSize.Width), height);
	}

	protected override Size ArrangeOverride(Size finalSize) {
		var (_, height) = Lay(finalSize.Width, (child, rect) => child.Arrange(rect));
		return new Size(finalSize.Width, Math.Max(height, finalSize.Height));
	}

	// Goes through the lines: how wide and high they are in all, placing each child if asked.
	private (double Width, double Height) Lay(double room, Action<UIElement, Rect>? place) {
		double x = 0, y = 0, line = 0, widest = 0;

		foreach (var child in Children) {
			var size = child.DesiredSize;

			if (size.Width <= 0 && size.Height <= 0) {
				continue;
			}

			if (x > 0 && x + size.Width > room + 0.5) {
				x = 0;
				y += line + VerticalSpacing;
				line = 0;
			}

			place?.Invoke(child, new Rect(x, y, Math.Min(size.Width, room), size.Height));
			widest = Math.Max(widest, x + size.Width);
			x += size.Width + HorizontalSpacing;
			line = Math.Max(line, size.Height);
		}

		return (widest, y + line);
	}
}
