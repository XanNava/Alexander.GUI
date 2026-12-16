using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using Windows.System;
using Windows.UI.Core;

namespace Alexander.Gui.Panels;

// Ctrl+V for a panel whose rows are not focusable (a TableView is drawn from plain borders): a click in the panel
// puts the focus on a tiny hidden control, so the panel's keys reach it, and Ctrl+V then runs onPaste. A click on a
// control that takes the focus itself (a button, a box, a list) is left alone, and so is Ctrl+V inside a text
// box (that pastes text) or while a PanelDialog is open.
internal static class PanelPaste {
	public static void Attach(Grid root, Func<bool> canPaste, Action onPaste) {
		var anchor = new ContentControl {
			Width = 1,
			Height = 1,
			Opacity = 0,
			IsTabStop = true,
			UseSystemFocusVisuals = false,
			IsHitTestVisible = false,
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Top
		};

		Grid.SetRowSpan(anchor, Math.Max(1, root.RowDefinitions.Count));
		root.Children.Add(anchor);

		root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) => {
			if (!PanelDialog.IsOpen(root) && !TakesFocusItself(e.OriginalSource as DependencyObject, root, anchor)) {
				anchor.Focus(FocusState.Pointer);
			}
		}), handledEventsToo: true);

		root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) => {
			if (e.Key != VirtualKey.V || !IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Menu)) {
				return;
			}

			if (e.OriginalSource is TextBox or PasswordBox or RichEditBox || PanelDialog.IsOpen(root) || !canPaste()) {
				return;
			}

			e.Handled = true;
			onPaste();
		}), handledEventsToo: false);
	}

	// Anything between the click and the panel that is a control with its own place in the Tab order.
	private static bool TakesFocusItself(DependencyObject? source, DependencyObject root, DependencyObject anchor) {
		for (var at = source; at is not null && !ReferenceEquals(at, root); at = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(at)) {
			if (!ReferenceEquals(at, anchor) && at is Control { IsTabStop: true, IsEnabled: true }) {
				return true;
			}
		}

		return false;
	}

	private static bool IsDown(VirtualKey key) {
		return InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
	}
}
