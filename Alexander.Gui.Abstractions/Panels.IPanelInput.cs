using Microsoft.UI.Xaml;

namespace Alexander.Gui.Panels;

// The kinds of user input a panel takes through the pipe.
public enum PanelInputKind {
	// A button (or anything with a Click) pressed.
	Click,

	// Tapped, double-tapped, right-tapped (a click and a touch are the same thing here).
	Tap,
	DoubleTap,
	RightTap,

	// A key went down in the element (Key is its name: "Enter", "Escape", "A", ...).
	KeyDown,

	// A text box's text changed (Text is the new text).
	Text,

	// The mouse wheel turned over the element (Delta: positive is up).
	Wheel,

	// A list / combo box selection changed (Text is the picked item's text).
	Select,

	// A check box / toggle went on or off (Text is "true" or "false").
	Toggle,

	// A key came up.
	KeyUp,

	// The pointer (mouse, pen, touch) went down, came up, or moved over the element.
	PointerDown,
	PointerUp,
	PointerMove,

	// Something is dragged over the element / dropped on it.
	DragOver,
	Drop,

	// A list or tree item was invoked (ItemClick, ItemInvoked).
	Invoke
}

// One piece of user input. The same object whether the user did it or something else sent it
// (Synthetic) - a handler can't tell, and doesn't need to.
public sealed class PanelInput(PanelInputKind kind, string target) {
	public PanelInputKind Kind { get; } = kind;

	// Which element: its x:Name (or the name given to IPanelInput.On); "" when it has none.
	public string Target { get; } = target;

	// KeyDown: the key's name.
	public string? Key { get; init; }

	// Text, Select and Toggle: the value.
	public string? Text { get; init; }

	// Tap and friends: where, from the element's top left.
	public double X { get; init; }

	public double Y { get; init; }

	// Wheel: how far.
	public int Delta { get; init; }

	// Sent with IPanelInput.Send (a test, a macro) rather than made by the user (Send sets it).
	public bool Synthetic { get; set; }

	// A handler sets this when it has dealt with the input: the real event is marked handled, so
	// it goes no further (a Tab or Enter the panel used).
	public bool Handled { get; set; }
}

// The pipe between the user and a panel's logic.
//
// A panel hears the user through here instead of hooking the elements' own events: the
// handler it gives On runs only when the input has been through the pipe. So the GUI can
//   * stop it - nothing gets through while IsBlocked (a panel that is loading, or held with
//     Block), and the same input sent with Send is refused too;
//   * look at it - Received sees every input that gets through, e.g. to record it;
//   * change it - Intercept can swallow an input before the handler sees it;
//   * make it up - Send runs the handler of a named element as if the user had done it (a
//     test, a macro, a remote control), through the same checks.
//
// Whatever a panel hooks directly on its elements isn't in the pipe, but is still stopped
// while the panel is blocked: the GUI disables and covers the panel's contents. The pipe is
// how a panel can be driven and watched; the cover is what makes "loading" safe for every panel.
//
// Everything runs on the UI thread; the handlers are dropped when the logic is replaced.
public interface IPanelInput {
	// True while no input gets through: the panel is loading, or something holds it (Block).
	bool IsBlocked { get; }

	// Raised (UI thread) when IsBlocked changes.
	event Action? BlockedChanged;

	// Holds input back until the result is disposed (several holds can be open at once) - to
	// interrupt the user for a moment without a loading bar.
	IDisposable Block();

	// Runs handler for input of this kind on the element, when it gets through the pipe.
	// The element is found again by its x:Name (Target) when something is sent. Dispose the
	// result to stop hearing it (it also stops when the logic is replaced).
	IDisposable On(FrameworkElement element, PanelInputKind kind, Action<PanelInput> handler);

	// As if the user had done it: runs the handler of the element named input.Target for
	// input.Kind, through the same block / intercept checks. False when it didn't get that far
	// (blocked, swallowed, or nothing is listening for it).
	bool Send(PanelInput input);

	// Every input that got through the block (before the handlers, and also what Send sent).
	event Action<PanelInput>? Received;

	// Looks at each input before the handlers: return true to swallow it. Dispose the result
	// to stop intercepting.
	IDisposable Intercept(Func<PanelInput, bool> swallow);
}
