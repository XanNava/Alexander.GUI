using System.Diagnostics;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.System;

namespace Alexander.Gui;

// What the user does in Alexander's windows, handed to the screen recorder's input log while it records:
// pointer presses and releases (which button, over what), wheel turns and keys. Mouse movement isn't here -
// the recorder samples the mouse itself, at the video's frame rate.
//
// Attach it to a window's root once (the main window's, and every floating window's); while no recording
// runs the handlers return at once. Only input that reaches Alexander's own windows is seen - never what is
// typed in other programs.
//
// Privacy: a key typed into a password box, or into a box that holds an --api-key, is logged as "hidden"
// (which key it was is not kept). TextBox contents are never put in the log; "over" gives a control's type,
// its x:Name and a short label, nothing a person typed.
internal static class InputTap {
	private const int MaxLabel = 40;

	// Set (UI thread) by the record button while a recording runs.
	public static ScreenRecorder? Recorder { get; set; }

	// Keys held down now, and when each last reported (so auto-repeat isn't logged as a stream of presses). A key
	// whose release never came (the window lost focus while it was down) is a new press after this long.
	private static readonly Dictionary<VirtualKey, long> Held = [];
	private static readonly long HeldFor = Stopwatch.Frequency * 3 / 2;

	public static void Attach(UIElement root) {
		root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) => Pointer("down", root, e)), handledEventsToo: true);
		root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) => Pointer("up", root, e)), handledEventsToo: true);
		root.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) => Wheel(root, e)), handledEventsToo: true);
		root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) => Key("down", e)), handledEventsToo: true);
		root.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((_, e) => Key("up", e)), handledEventsToo: true);
	}

	private static void Pointer(string kind, UIElement root, PointerRoutedEventArgs e) {
		if (Recorder is not { IsRecording: true } recorder) {
			return;
		}

		string? button;

		try {
			button = e.GetCurrentPoint(root).Properties.PointerUpdateKind switch {
				PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => "left",
				PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => "right",
				PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => "middle",
				PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton1Released => "x1",
				PointerUpdateKind.XButton2Pressed or PointerUpdateKind.XButton2Released => "x2",
				_ => null
			};
		}
		catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException) {
			button = null;
		}

		// Touch and pen have no buttons: the contact is the press.
		button ??= e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse ? null : e.Pointer.PointerDeviceType.ToString().ToLowerInvariant();

		// A mouse event that isn't a press or release of a button (a move reported as one).
		if (button is null) {
			return;
		}

		recorder.Note(kind, new Dictionary<string, object?> {
			["button"] = button,
			["over"] = Describe(e.OriginalSource),
			["mods"] = Modifiers(e.KeyModifiers)
		});
	}

	private static void Wheel(UIElement root, PointerRoutedEventArgs e) {
		if (Recorder is not { IsRecording: true } recorder) {
			return;
		}

		recorder.Note("wheel", new Dictionary<string, object?> {
			["delta"] = e.GetCurrentPoint(root).Properties.MouseWheelDelta,
			["over"] = Describe(e.OriginalSource),
			["mods"] = Modifiers(e.KeyModifiers)
		});
	}

	private static void Key(string state, KeyRoutedEventArgs e) {
		if (Recorder is not { IsRecording: true } recorder) {
			Held.Clear();
			return;
		}

		// A held key repeats KeyDown: logged once, when it went down (and its release once).
		if (state == "down") {
			var now = Stopwatch.GetTimestamp();
			var repeat = Held.TryGetValue(e.Key, out var last) && now - last < HeldFor;
			Held[e.Key] = now;

			if (repeat) {
				return;
			}
		} else if (!Held.Remove(e.Key)) {
			return;
		}

		var hidden = IsSecret(e.OriginalSource);

		recorder.Note("key", new Dictionary<string, object?> {
			["state"] = state,
			["key"] = hidden ? "hidden" : e.Key.ToString(),
			["mods"] = hidden ? null : Modifiers(null)
		});
	}

	// Typing into a password box, or into a box that holds an --api-key: whatever is typed there is a secret.
	private static bool IsSecret(object? source) {
		for (var node = source as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node)) {
			if (node is PasswordBox) {
				return true;
			}

			if (node is TextBox box && box.Text.Contains("--api-key", StringComparison.OrdinalIgnoreCase)) {
				return true;
			}
		}

		return false;
	}

	// ctrl+shift... from the pointer event's own modifiers, or - for a key - from the keyboard right now.
	private static string? Modifiers(VirtualKeyModifiers? given) {
		var parts = new List<string>(4);

		if (given is { } modifiers) {
			AddIf(parts, modifiers.HasFlag(VirtualKeyModifiers.Control), "ctrl");
			AddIf(parts, modifiers.HasFlag(VirtualKeyModifiers.Shift), "shift");
			AddIf(parts, modifiers.HasFlag(VirtualKeyModifiers.Menu), "alt");
			AddIf(parts, modifiers.HasFlag(VirtualKeyModifiers.Windows), "win");
		} else {
			AddIf(parts, IsDown(VirtualKey.Control), "ctrl");
			AddIf(parts, IsDown(VirtualKey.Shift), "shift");
			AddIf(parts, IsDown(VirtualKey.Menu), "alt");
			AddIf(parts, IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows), "win");
		}

		return parts.Count == 0 ? null : string.Join('+', parts);
	}

	private static void AddIf(List<string> parts, bool condition, string name) {
		if (condition) {
			parts.Add(name);
		}
	}

	private static bool IsDown(VirtualKey key) {
		try {
			return InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
		}
		catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException) {
			return false;
		}
	}

	// "Button#Run \"Run\"": the nearest control (or named element, or text) at or above what was hit.
	private static string? Describe(object? source) {
		var node = source as DependencyObject;

		for (var hops = 0; node is not null && hops < 14; node = VisualTreeHelper.GetParent(node), hops++) {
			if (node is not FrameworkElement element) {
				continue;
			}

			if (element is Control or TextBlock || element.Name.Length > 0) {
				var name = element.Name.Length > 0 ? "#" + element.Name : "";
				var label = Label(element);
				return element.GetType().Name + name + (label is null ? "" : " \"" + label + "\"");
			}
		}

		return source?.GetType().Name;
	}

	// A control's own short text - never a TextBox's contents (what a person typed).
	private static string? Label(FrameworkElement element) {
		var text = element switch {
			TextBox or PasswordBox or RichEditBox => null,
			TextBlock block => block.Text,
			ContentControl { Content: string content } => content,
			_ => null
		};

		if (string.IsNullOrWhiteSpace(text)) {
			return null;
		}

		text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
		return text.Length > MaxLabel ? text[..MaxLabel] + "…" : text;
	}
}
