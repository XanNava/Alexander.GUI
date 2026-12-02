using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels;

// Drawn scroll bars for any ScrollViewer in the panels: Templates/
// ScrollArea.xaml. The WinUI scroll bars don't show in this GUI, so Apply
// puts the panel's own ScrollViewer (declared in its .xaml as usual, still
// found by its name) into the template's Content, in the same place, hides
// its own bars and runs the template's. Change the template and every
// scrolling area follows (the panels using it reload when it's saved).
internal static class ScrollArea {
	public const string Template = "Templates/ScrollArea.xaml";
	private const string Marker = "ScrollArea";
	private const double MinThumb = 18;

	// Returns the area that took the ScrollViewer's place. Applying again
	// returns the same area.
	// overlay: the bars lie over the content's bottom and right edges instead
	// of taking room beside it - so a box doesn't get taller (or wider) when
	// its bar shows (text areas: a part stays as high as the buttons beside it).
	public static FrameworkElement Apply(ScrollViewer scroll, IPanelHost host, bool overlay = false) {
		if (scroll.Parent is Border { Tag: Marker } slot && slot.Parent is FrameworkElement existing) {
			return existing;
		}

		var area = host.LoadVisual(Template);
		var content = area.FindName("Content") as Border
			?? throw new InvalidOperationException($"{Template} needs a Border named Content.");

		content.Tag = Marker;
		PanelKit.Replace(scroll, area, place: () => content.Child = scroll);

		if (overlay) {
			Overlay(area);
		}

		scroll.HorizontalScrollBarVisibility = scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled
			? ScrollBarVisibility.Disabled
			: ScrollBarVisibility.Hidden;
		scroll.VerticalScrollBarVisibility = scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled
			? ScrollBarVisibility.Disabled
			: ScrollBarVisibility.Hidden;

		var grabbed = area.Resources.TryGetValue("ThumbGrabbed", out var found) ? found as Brush : null;
		var vertical = new Bar(scroll, area.FindName("VerticalTrack") as Border, area.FindName("VerticalThumb") as Border, horizontal: false, grabbed);
		var horizontal = new Bar(scroll, area.FindName("HorizontalTrack") as Border, area.FindName("HorizontalThumb") as Border, horizontal: true, grabbed);

		void Sync() {
			vertical.Sync();
			horizontal.Sync();
		}

		scroll.ViewChanged += (_, _) => Sync();
		scroll.SizeChanged += (_, _) => Sync();
		vertical.TrackSizeChanged += Sync;
		horizontal.TrackSizeChanged += Sync;

		if (scroll.Content is FrameworkElement inner) {
			inner.SizeChanged += (_, _) => Sync();
		}

		// Content swapped later (or text that grows without resizing it).
		scroll.LayoutUpdated += (_, _) => Sync();
		return area;
	}

	// Moves the bars into the content's cell, along its bottom and right
	// edges, thinner (they lie over the box's padding, under the text); the
	// template's bar row and column are left empty, with no gap.
	private const double OverlayThickness = 4;

	private static void Overlay(FrameworkElement area) {
		if (area is Grid grid) {
			grid.RowSpacing = 0;
			grid.ColumnSpacing = 0;
		}

		if (area.FindName("HorizontalTrack") is FrameworkElement across) {
			Grid.SetRow(across, 0);
			Grid.SetColumn(across, 0);
			across.VerticalAlignment = VerticalAlignment.Bottom;
			across.Height = OverlayThickness;
			// Clear of the box's bottom border (and a frame around it).
			across.Margin = new Thickness(4, 0, 8, 3);
		}

		if (area.FindName("VerticalTrack") is FrameworkElement down) {
			Grid.SetRow(down, 0);
			Grid.SetColumn(down, 0);
			down.HorizontalAlignment = HorizontalAlignment.Right;
			down.Width = OverlayThickness;
			down.Margin = new Thickness(0, 4, 3, 4);
		}
	}

	// One drawn scroll bar: a track, and a thumb sized to how much shows,
	// placed by how far it's scrolled. Drag the thumb (it takes the
	// "grabbed" colour meanwhile), or press the track to jump there.
	// Missing parts (a template without them): no bar.
	private sealed class Bar {
		private readonly ScrollViewer scroll;
		private readonly Border? track;
		private readonly Border? thumb;
		private readonly bool horizontal;
		private double dragFrom;
		private double offsetFrom;
		private bool dragging;
		private double lastLength = double.NaN;
		private double lastAt = double.NaN;

		public Bar(ScrollViewer scroll, Border? track, Border? thumb, bool horizontal, Brush? grabbed) {
			this.scroll = scroll;
			this.track = track;
			this.thumb = thumb;
			this.horizontal = horizontal;

			if (track is null || thumb is null) {
				return;
			}

			var normal = thumb.Background;
			track.SizeChanged += (_, _) => TrackSizeChanged?.Invoke();

			thumb.PointerPressed += (_, e) => {
				dragging = thumb.CapturePointer(e.Pointer);
				dragFrom = Along(e.GetCurrentPoint(track).Position);
				offsetFrom = Offset;

				if (dragging && grabbed is not null) {
					thumb.Background = grabbed;
				}

				e.Handled = true;
			};

			thumb.PointerMoved += (_, e) => {
				if (!dragging) {
					return;
				}

				var room = TrackLength - ThumbLength;

				if (room > 0) {
					Go(offsetFrom + (Along(e.GetCurrentPoint(track).Position) - dragFrom) * Scrollable / room);
				}

				e.Handled = true;
			};

			void LetGo() {
				dragging = false;
				thumb.Background = normal;
			}

			thumb.PointerReleased += (_, e) => {
				thumb.ReleasePointerCapture(e.Pointer);
				LetGo();
			};

			thumb.PointerCaptureLost += (_, _) => LetGo();

			// The track (not the thumb): centre the thumb on that point.
			track.PointerPressed += (_, e) => {
				var room = TrackLength - ThumbLength;

				if (room > 0) {
					Go((Along(e.GetCurrentPoint(track).Position) - ThumbLength / 2) * Scrollable / room);
				}

				e.Handled = true;
			};
		}

		public event Action? TrackSizeChanged;

		private double Scrollable => horizontal ? scroll.ScrollableWidth : scroll.ScrollableHeight;
		private double Viewport => horizontal ? scroll.ViewportWidth : scroll.ViewportHeight;
		private double Offset => horizontal ? scroll.HorizontalOffset : scroll.VerticalOffset;
		private double TrackLength => track is null ? 0 : horizontal ? track.ActualWidth : track.ActualHeight;
		private double ThumbLength => thumb is null ? 0 : horizontal ? thumb.Width : thumb.Height;

		private double Along(Windows.Foundation.Point point) => horizontal ? point.X : point.Y;

		private void Go(double offset) {
			offset = Math.Clamp(offset, 0, Scrollable);

			if (horizontal) {
				scroll.ChangeView(offset, null, null, disableAnimation: true);
			} else {
				scroll.ChangeView(null, offset, null, disableAnimation: true);
			}
		}

		// Only changes what's different (it runs on every layout pass).
		public void Sync() {
			if (track is null || thumb is null) {
				return;
			}

			var needed = Scrollable > 0.5;
			var shown = needed ? Visibility.Visible : Visibility.Collapsed;

			if (track.Visibility != shown) {
				track.Visibility = shown;
			}

			if (!needed || TrackLength <= 0) {
				return;
			}

			var extent = Viewport + Scrollable;
			var length = Math.Clamp(TrackLength * Viewport / extent, Math.Min(MinThumb, TrackLength), TrackLength);
			var at = (TrackLength - length) * (Offset / Scrollable);

			if (Math.Abs(length - lastLength) < 0.5 && Math.Abs(at - lastAt) < 0.5) {
				return;
			}

			(lastLength, lastAt) = (length, at);

			if (horizontal) {
				thumb.Width = length;
				thumb.Margin = new Thickness(at, 0, 0, 0);
			} else {
				thumb.Height = length;
				thumb.Margin = new Thickness(0, at, 0, 0);
			}
		}
	}
}
