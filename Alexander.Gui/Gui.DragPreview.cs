using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Windows.Graphics;

namespace Alexander.Gui;

// While a tab is dragged outside every Alexander window: a half-transparent
// stand-in for the window that releasing would create, at the same size,
// following the cursor (which sits on its tab, where the real window's tab
// will be). Click-through and never activated, so the drag keeps the mouse.
//
// Windows only (it needs Win32 to make a window translucent); TryCreate
// returns null elsewhere and the drag simply has no preview.
internal sealed class DragPreview {
	// Tries to find the native window for this many moves before giving up.
	private const int FindAttempts = 10;

	private readonly Window window;
	private readonly string marker;
	private readonly int width;
	private readonly int height;
	private IntPtr handle;
	private int attempts;

	private DragPreview(Window window, string marker, int width, int height) {
		this.window = window;
		this.marker = marker;
		this.width = width;
		this.height = height;
	}

	// False once the native window couldn't be found: the caller drops it.
	public bool Usable => handle != IntPtr.Zero || attempts < FindAttempts;

	public static DragPreview? TryCreate(GuiTheme theme, string title, int width, int height) {
		if (!NativeWindows.Supported) {
			return null;
		}

		// A unique title to find the native window by; replaced once found.
		var marker = $"Alexander drag preview {Guid.NewGuid():N}";
		var window = new Window { Title = marker, Content = BuildContent(theme, title) };

		try {
			try {
				window.AppWindow.Resize(new SizeInt32 { Width = width, Height = height });
			}
			catch {
				// Sized by ShowTopmostAt below anyway.
			}

			window.Activate();
			var preview = new DragPreview(window, marker, width, height);
			preview.EnsureHandle();
			return preview;
		}
		catch {
			try {
				window.Close();
			}
			catch {
				// Nothing more to do.
			}

			return null;
		}
	}

	// Outer top-left corner, in screen pixels.
	public void MoveTo(PointInt32 position) {
		if (EnsureHandle()) {
			NativeWindows.ShowTopmostAt(handle, position.X, position.Y, width, height);
		}
	}

	public void Hide() {
		if (handle != IntPtr.Zero) {
			NativeWindows.Hide(handle);
		}
	}

	public void Close() {
		Hide();

		try {
			window.Close();
		}
		catch {
			// Already gone.
		}
	}

	private bool EnsureHandle() {
		if (handle != IntPtr.Zero) {
			return true;
		}

		if (attempts >= FindAttempts) {
			return false;
		}

		attempts++;
		handle = NativeWindows.Find(marker);

		if (handle == IntPtr.Zero) {
			return false;
		}

		NativeWindows.MakeOverlay(handle, alpha: 128);
		CaptureGuard.Apply();
		window.Title = "Alexander";
		return true;
	}

	// Looks like a floating window holding the tab: a strip with the
	// selected tab, and an outlined body.
	private static FrameworkElement BuildContent(GuiTheme theme, string title) {
		var tab = new Border {
			Background = theme.Background,
			BorderBrush = theme.Accent,
			BorderThickness = new Thickness(0, 0, 0, 2),
			Padding = new Thickness(10, 5, 10, 5),
			HorizontalAlignment = HorizontalAlignment.Left,
			Child = new TextBlock { Text = title, Foreground = theme.Text }
		};

		var strip = new Border { Background = theme.Surface, Child = tab };

		var body = new Border {
			Background = theme.AccentWash,
			BorderBrush = theme.Accent,
			BorderThickness = new Thickness(2),
			Child = new TextBlock {
				Text = "Release to open in a new window",
				Foreground = theme.Muted,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center
			}
		};

		var grid = new Grid { Background = theme.Background, RequestedTheme = theme.ElementTheme };
		grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		Grid.SetRow(body, 1);
		grid.Children.Add(strip);
		grid.Children.Add(body);
		return grid;
	}
}
