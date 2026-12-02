using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels;

// One way for every multi-line box in the panels: Templates/TextArea.xaml.
// Apply puts a panel's own TextBox (declared in its .xaml as usual) inside
// the template's ScrollViewer, which takes the box's place, with the shared
// drawn scroll bars (ScrollArea) - so it scrolls instead of wrapping, and
// grows taller up to the template's MaxHeight. Change a template and every
// text area follows (the panels using it reload when it's saved).
internal static class TextArea {
	public const string Template = "Templates/TextArea.xaml";
	private const string Marker = "TextArea";

	// Per box: whether the template lets Enter add a line (its AcceptsReturn).
	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBox, AllowsReturn> Allows = new();

	private sealed record AllowsReturn(bool Value);

	// Returns the area (to size it, e.g. MaxWidth in a row that scrolls
	// sideways). multiline false: Enter doesn't add a line (a command part),
	// but it scrolls the same. Applying again only updates multiline.
	public static FrameworkElement Apply(TextBox box, IPanelHost host, bool multiline = true) {
		if (box.Parent is ScrollViewer { Tag: Marker } placed) {
			SetMultiline(box, multiline);
			return ScrollArea.Apply(placed, host, overlay: true);
		}

		var scroll = host.LoadVisual(Template) as ScrollViewer
			?? throw new InvalidOperationException($"{Template}: its root has to be a ScrollViewer.");

		// The template's own box: what text areas are like; then dropped.
		var model = scroll.Content as TextBox;
		scroll.Content = null;
		scroll.Tag = Marker;

		box.TextWrapping = model?.TextWrapping ?? TextWrapping.NoWrap;
		Allows.AddOrUpdate(box, new AllowsReturn(model?.AcceptsReturn ?? true));
		SetMultiline(box, multiline);
		box.MaxHeight = double.PositiveInfinity;
		box.MaxWidth = double.PositiveInfinity;

		PanelKit.Replace(box, scroll, place: () => scroll.Content = box);

		// The bars lie over the box's edges: a box is as high with a bar
		// showing as without (a part stays level with the buttons beside it).
		var area = ScrollArea.Apply(scroll, host, overlay: true);

		// The box is as big as its text, so it never scrolls itself: keep
		// the caret in sight by scrolling the area.
		box.SelectionChanged += (_, _) => KeepCaretInView(box, scroll);
		box.TextChanged += (_, _) => KeepCaretInView(box, scroll);
		return area;
	}

	public static void SetMultiline(TextBox box, bool multiline) {
		box.AcceptsReturn = multiline && (!Allows.TryGetValue(box, out var allows) || allows.Value);
	}

	// Scrolls so the caret shows (for a box sized to its text inside a ScrollViewer).
	internal static void KeepCaretInView(TextBox box, ScrollViewer scroll) {
		try {
			var length = box.Text.Length;
			var at = Math.Clamp(box.SelectionStart + box.SelectionLength, 0, length);

			if (length == 0) {
				return;
			}

			// The edge of the character before the caret (or the first's left edge).
			var rect = at > 0 ? box.GetRectFromCharacterIndex(at - 1, true) : box.GetRectFromCharacterIndex(0, false);
			const double room = 16;

			double? x = null;
			double? y = null;

			if (rect.Right + room > scroll.HorizontalOffset + scroll.ViewportWidth) {
				x = rect.Right + room - scroll.ViewportWidth;
			} else if (rect.Left - room < scroll.HorizontalOffset) {
				x = Math.Max(0, rect.Left - room);
			}

			if (rect.Bottom + 4 > scroll.VerticalOffset + scroll.ViewportHeight) {
				y = rect.Bottom + 4 - scroll.ViewportHeight;
			} else if (rect.Top < scroll.VerticalOffset) {
				y = Math.Max(0, rect.Top);
			}

			if (x is not null || y is not null) {
				scroll.ChangeView(x, y, null, disableAnimation: true);
			}
		}
		catch (Exception exception) when (exception is NotImplementedException or NotSupportedException or ArgumentException) {
			// No caret position here: the scroll bars still work.
		}
	}
}
