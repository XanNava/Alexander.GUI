using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

using Windows.Foundation;

namespace Alexander.Gui.Chrome;

// The pointer side of dragging a tab (and of clicking it): a press that moves far enough is a drag,
// one that doesn't is a click. What a place is (the dock tree, the other windows, the drop highlight and
// the preview window) is the GUI's: this only reports through ITabDragHost - held over a position, dropped
// at one, or clicked.
//
// A drag ends on whichever arrives first: the tab's PointerReleased, the window root's (handledEventsToo -
// if the release is routed to wherever the pointer is rather than to the tab holding capture), or the
// tab's PointerCaptureLost. On Uno a release outside the capturing element can arrive only as a lost
// capture, which used to cancel the drop.
//
// On Windows a lost capture while the button is still down (showing the preview window can take it) isn't
// the end: the drag carries on by polling the cursor and button until the real release.
internal static class TabDrag {
	// How far the pointer moves, in pixels along either axis, before a press counts as a drag.
	private const double Threshold = 8;

	// How often the cursor and the button are polled while the pointer has no capture.
	private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(15);

	// Makes tab draggable and clickable; key is the tab's (or the group's) own, handed back to drag.
	public static void Attach(ITabDragHost drag, FrameworkElement tab, object key) {
		var space = drag.Space;
		var pressed = false;
		var dragging = false;
		var start = default(Point);
		var last = default(Point);
		DispatcherQueueTimer? poller = null;

		// Screen cursor minus ToScreen(pointer): the window frame's offset, measured on real pointer
		// events so polling can convert back.
		Point? cursorOffset = null;

		// The window root's catch of the release, held only while a tab is pressed: the root outlives
		// this bar, so a handler left on it would keep this build of the tab bar from unloading.
		PointerEventHandler? catcher = null;
		DispatcherQueue? queue = null;

		void Watch() {
			if (catcher is not null) {
				return;
			}

			var handler = new PointerEventHandler((_, e) => {
				if (pressed) {
					Finish(e.GetCurrentPoint(space).Position, released: true);
				}
			});

			catcher = handler;
			queue = DispatcherQueue.GetForCurrentThread();
			space.AddHandler(UIElement.PointerReleasedEvent, handler, handledEventsToo: true);
		}

		// Not while the root is still routing the release that got us here.
		void Unwatch() {
			if (catcher is not { } handler) {
				return;
			}

			catcher = null;

			if (queue is null || !queue.TryEnqueue(() => space.RemoveHandler(UIElement.PointerReleasedEvent, handler))) {
				space.RemoveHandler(UIElement.PointerReleasedEvent, handler);
			}
		}

		void Track(Point position, bool fromPointer) {
			last = position;

			if (!dragging && (Math.Abs(last.X - start.X) > Threshold || Math.Abs(last.Y - start.Y) > Threshold)) {
				dragging = true;
			}

			if (!dragging) {
				return;
			}

			if (fromPointer && drag.TryGetCursor(out var x, out var y) && drag.ToScreen(position) is { } screen) {
				cursorOffset = new Point(x - screen.X, y - screen.Y);
			}

			drag.Over(key, position);
		}

		void Finish(Point position, bool released) {
			if (!pressed) {
				return;
			}

			pressed = false;
			Unwatch();
			poller?.Stop();
			poller = null;

			if (dragging) {
				dragging = false;
				drag.Drop(key, position);
			} else if (released) {
				drag.Click(key);
			}
		}

		void StartPolling() {
			if (poller is not null) {
				return;
			}

			poller = DispatcherQueue.GetForCurrentThread().CreateTimer();
			poller.Interval = PollEvery;
			poller.Tick += (_, _) => {
				if (!drag.IsPrimaryButtonDown()) {
					Finish(last, released: true);
					return;
				}

				if (cursorOffset is { } offset
					&& drag.TryGetCursor(out var x, out var y)
					&& drag.FromScreen(new Point(x - offset.X, y - offset.Y)) is { } local) {

					Track(local, fromPointer: false);
				}
			};

			poller.Start();
		}

		tab.PointerPressed += (_, e) => {
			var point = e.GetCurrentPoint(space);

			if (!point.Properties.IsLeftButtonPressed) {
				return;
			}

			pressed = true;
			dragging = false;
			cursorOffset = null;
			start = last = point.Position;
			Watch();
			tab.CapturePointer(e.Pointer);
			e.Handled = true;
		};

		tab.PointerMoved += (_, e) => {
			if (pressed) {
				Track(e.GetCurrentPoint(space).Position, fromPointer: true);
			}
		};

		tab.PointerReleased += (_, e) => {
			if (!pressed) {
				return;
			}

			// Finish first: releasing capture raises PointerCaptureLost.
			Finish(e.GetCurrentPoint(space).Position, released: true);
			tab.ReleasePointerCapture(e.Pointer);
			e.Handled = true;
		};

		tab.PointerCaptureLost += (_, _) => {
			if (pressed && dragging && cursorOffset is not null && drag.IsPrimaryButtonDown()) {
				StartPolling();
				return;
			}

			Finish(last, released: false);
		};
	}
}
