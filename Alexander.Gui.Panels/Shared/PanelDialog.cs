using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.System;

namespace Alexander.Gui.Panels;

// A dialog that covers only the panel that asked for it - the rest of the window stays usable - where
// IPanelHost.ShowDialogAsync's ContentDialog dims and blocks the whole window. It is drawn inside the panel's
// own root Grid, over everything in it: a dimmed layer that takes the mouse, with a card in the middle
// (title, the body, and the two buttons). Enter takes the primary button (unless a button, a list or a
// multi-line box has the focus), Esc cancels. The dialog goes with the panel when it is reloaded or closed.
internal static class PanelDialog {
	private const string OverlayName = "PanelDialogOverlay";

	// Whether one is open in this panel now.
	public static bool IsOpen(Grid root) {
		return root.Children.OfType<FrameworkElement>().Any(child => child.Name == OverlayName);
	}

	// Shows it; true when the primary button was pressed (and accept, if given, allowed it: it can show a
	// problem in the body and return false to keep the dialog open), false for Cancel or Esc. opened runs
	// once the dialog is on screen (to put the focus in a box); without it the primary button gets the focus.
	public static Task<bool> ShowAsync(IPanelHost host, Grid root, string title, UIElement body, string primary, string cancel = "Cancel", Func<bool>? accept = null, Action? opened = null) {
		if (IsOpen(root)) {
			return Task.FromResult(false);
		}

		var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		var theme = host.Theme;

		var heading = new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };

		var scroll = new ScrollViewer {
			Content = body,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			HorizontalScrollMode = ScrollMode.Auto,
			VerticalScrollMode = ScrollMode.Auto
		};

		var ok = new Button { Content = primary, HorizontalAlignment = HorizontalAlignment.Stretch };
		var no = new Button { Content = cancel, HorizontalAlignment = HorizontalAlignment.Stretch };

		var buttons = new Grid { ColumnSpacing = 8 };
		buttons.ColumnDefinitions.Add(new ColumnDefinition());
		buttons.ColumnDefinitions.Add(new ColumnDefinition());
		Grid.SetColumn(no, 1);
		buttons.Children.Add(ok);
		buttons.Children.Add(no);

		var card = new Grid { RowSpacing = 12 };
		card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		card.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Grid.SetRow(scroll, 1);
		Grid.SetRow(buttons, 2);
		card.Children.Add(heading);
		card.Children.Add(scroll);
		card.Children.Add(buttons);

		var frame = new Border {
			Background = theme.Surface,
			BorderBrush = theme.Border,
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(8),
			Padding = new Thickness(20),
			MinWidth = 300,
			MaxWidth = 540,
			Margin = new Thickness(12),
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			RequestedTheme = theme.ElementTheme,
			Child = card
		};

		var overlay = new Grid {
			Name = OverlayName,
			Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xA0, 0, 0, 0)),
			Children = { frame }
		};

		Grid.SetRowSpan(overlay, Math.Max(1, root.RowDefinitions.Count));
		Grid.SetColumnSpan(overlay, Math.Max(1, root.ColumnDefinitions.Count));

		// The card never grows taller than the panel; the body scrolls instead.
		void Fit(object? sender, SizeChangedEventArgs? args) {
			frame.MaxHeight = Math.Max(160, root.ActualHeight - 24);
		}

		void Close(bool result) {
			if (done.Task.IsCompleted) {
				return;
			}

			root.SizeChanged -= Fit;
			root.Children.Remove(overlay);
			done.TrySetResult(result);
		}

		void Accept() {
			if (accept is null || accept()) {
				Close(true);
			}
		}

		ok.Click += (_, _) => Accept();
		no.Click += (_, _) => Close(false);

		overlay.KeyDown += (_, e) => {
			if (e.Key == VirtualKey.Escape) {
				e.Handled = true;
				Close(false);
			}
			else if (e.Key == VirtualKey.Enter && e.OriginalSource is not (Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or ListViewBase or ComboBox or TextBox { AcceptsReturn: true })) {
				e.Handled = true;
				Accept();
			}
		};

		root.SizeChanged += Fit;
		Fit(null, null);
		root.Children.Add(overlay);

		frame.Loaded += (_, _) => {
			if (opened is not null) {
				opened();
			}
			else {
				ok.Focus(FocusState.Programmatic);
			}
		};

		return done.Task;
	}
}
