using Alexander.Gui.Panels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace Alexander.Gui;

// The pipe a panel's logic hears the user through (IPanelInput): the host side.
//
// IPanelInput.On hooks the element's own event; when it fires, it becomes a PanelInput that goes
// through the pipe - dropped while the panel's gate is blocked, shown to Received, offered to the
// interceptors - and only then reaches the logic's handler. Send makes the same thing up by the
// element's x:Name, so a test or a macro drives a panel exactly the way the user does.
//
// One pipe per logic: disposing it (the logic was replaced) unhooks every element and drops the
// handlers, interceptors and holds. UI thread only.
internal sealed partial class PanelInputPipe : IPanelInput, IDisposable {
	private readonly PanelGate gate;
	private readonly Action<Exception> failed;
	private readonly List<Binding> bindings = [];
	private readonly List<Func<PanelInput, bool>> interceptors = [];
	private readonly List<IDisposable> holds = [];
	private bool blocked;
	private bool disposed;

	// failed: what happens to an exception a handler, observer or interceptor throws (the panel's
	// status line) - it never reaches the element's event, so one bad handler can't break the UI.
	public PanelInputPipe(PanelGate gate, Action<Exception> failed) {
		this.gate = gate;
		this.failed = failed;
		blocked = gate.IsBlocked;
		gate.Changed += OnGateChanged;
	}

	public event Action? BlockedChanged;

	public event Action<PanelInput>? Received;

	// A pipe whose logic was replaced takes nothing.
	public bool IsBlocked => disposed || gate.IsBlocked;

	public IDisposable Block() {
		if (disposed) {
			return Nothing.Instance;
		}

		var hold = gate.Hold();
		holds.Add(hold);
		return hold;
	}

	public IDisposable On(FrameworkElement element, PanelInputKind kind, Action<PanelInput> handler) {
		ArgumentNullException.ThrowIfNull(element);
		ArgumentNullException.ThrowIfNull(handler);

		if (disposed) {
			return Nothing.Instance;
		}

		var binding = new Binding(this, element, kind, handler);

		// Throws (naming the element) for one that can't give this kind of input.
		binding.Attach();
		bindings.Add(binding);
		return binding;
	}

	public bool Send(PanelInput input) {
		ArgumentNullException.ThrowIfNull(input);

		if (disposed) {
			return false;
		}

		var targets = bindings
			.Where(binding => binding.Kind == input.Kind && string.Equals(binding.Name, input.Target, StringComparison.Ordinal))
			.ToList();

		// Nothing hooked with On: the handlers hooked the usual way (see Gui.PanelInput.Hooks).
		if (targets.Count == 0) {
			return SendToHooked(input);
		}

		input.Synthetic = true;
		return Deliver(input, targets);
	}

	public IDisposable Intercept(Func<PanelInput, bool> swallow) {
		ArgumentNullException.ThrowIfNull(swallow);

		if (disposed) {
			return Nothing.Instance;
		}

		interceptors.Add(swallow);
		return new Undo(() => interceptors.Remove(swallow));
	}

	public void Dispose() {
		if (disposed) {
			return;
		}

		disposed = true;
		gate.Changed -= OnGateChanged;

		foreach (var binding in bindings.ToList()) {
			binding.Dispose();
		}

		bindings.Clear();
		interceptors.Clear();

		foreach (var hold in holds) {
			hold.Dispose();
		}

		holds.Clear();
		Received = null;
		BlockedChanged = null;
	}

	// The one way in. Blocked: nothing is delivered and the real event is marked handled (it
	// stops here). Otherwise Received sees it, an interceptor may swallow it, then the handlers run.
	private bool Deliver(PanelInput input, IReadOnlyList<Binding> targets) {
		if (IsBlocked) {
			input.Handled = true;
			return false;
		}

		try {
			Received?.Invoke(input);

			foreach (var swallow in interceptors.ToList()) {
				if (swallow(input)) {
					input.Handled = true;
					return false;
				}
			}

			foreach (var target in targets) {
				target.Handler(input);
			}

			return true;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			failed(exception);
			return false;
		}
	}

	private void OnGateChanged() {
		var now = gate.IsBlocked;

		if (now == blocked || disposed) {
			return;
		}

		blocked = now;

		try {
			BlockedChanged?.Invoke();
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			failed(exception);
		}
	}

	// One hooked element: the real event feeding the pipe.
	private sealed class Binding(PanelInputPipe pipe, FrameworkElement element, PanelInputKind kind, Action<PanelInput> handler) : IDisposable {
		private Action? detach;

		public PanelInputKind Kind { get; } = kind;

		public Action<PanelInput> Handler { get; } = handler;

		// What Send finds it by.
		public string Name => element.Name;

		// The real event's way in; true when the event should stop here.
		private bool Raise(PanelInput input) {
			pipe.Deliver(input, [this]);
			return input.Handled;
		}

		public void Attach() {
			switch (Kind) {
				case PanelInputKind.Click when element is ButtonBase button: {
					RoutedEventHandler click = (_, _) => Raise(new PanelInput(Kind, Name));
					button.Click += click;
					detach = () => button.Click -= click;
					return;
				}

				case PanelInputKind.Click when element is MenuFlyoutItem item: {
					RoutedEventHandler click = (_, _) => Raise(new PanelInput(Kind, Name));
					item.Click += click;
					detach = () => item.Click -= click;
					return;
				}

				case PanelInputKind.Tap: {
					TappedEventHandler tapped = (_, e) => {
						var at = e.GetPosition(element);
						e.Handled |= Raise(new PanelInput(Kind, Name) { X = at.X, Y = at.Y });
					};

					element.Tapped += tapped;
					detach = () => element.Tapped -= tapped;
					return;
				}

				case PanelInputKind.DoubleTap: {
					DoubleTappedEventHandler tapped = (_, e) => {
						var at = e.GetPosition(element);
						e.Handled |= Raise(new PanelInput(Kind, Name) { X = at.X, Y = at.Y });
					};

					element.DoubleTapped += tapped;
					detach = () => element.DoubleTapped -= tapped;
					return;
				}

				case PanelInputKind.RightTap: {
					RightTappedEventHandler tapped = (_, e) => {
						var at = e.GetPosition(element);
						e.Handled |= Raise(new PanelInput(Kind, Name) { X = at.X, Y = at.Y });
					};

					element.RightTapped += tapped;
					detach = () => element.RightTapped -= tapped;
					return;
				}

				case PanelInputKind.KeyDown: {
					KeyEventHandler key = (_, e) => e.Handled |= Raise(new PanelInput(Kind, Name) { Key = e.Key.ToString() });
					element.KeyDown += key;
					detach = () => element.KeyDown -= key;
					return;
				}

				case PanelInputKind.Text when element is TextBox box: {
					TextChangedEventHandler changed = (_, _) => Raise(new PanelInput(Kind, Name) { Text = box.Text });
					box.TextChanged += changed;
					detach = () => box.TextChanged -= changed;
					return;
				}

				case PanelInputKind.Wheel: {
					Microsoft.UI.Xaml.Input.PointerEventHandler wheel = (_, e) => {
						var point = e.GetCurrentPoint(element);

						e.Handled |= Raise(new PanelInput(Kind, Name) {
							Delta = point.Properties.MouseWheelDelta,
							X = point.Position.X,
							Y = point.Position.Y
						});
					};

					element.PointerWheelChanged += wheel;
					detach = () => element.PointerWheelChanged -= wheel;
					return;
				}

				case PanelInputKind.Select when element is Selector selector: {
					SelectionChangedEventHandler changed = (_, _) => Raise(new PanelInput(Kind, Name) { Text = ItemText(selector.SelectedItem) });
					selector.SelectionChanged += changed;
					detach = () => selector.SelectionChanged -= changed;
					return;
				}

				case PanelInputKind.Toggle when element is ToggleButton toggle: {
					RoutedEventHandler changed = (_, _) => Raise(new PanelInput(Kind, Name) { Text = toggle.IsChecked == true ? "true" : "false" });
					toggle.Checked += changed;
					toggle.Unchecked += changed;

					detach = () => {
						toggle.Checked -= changed;
						toggle.Unchecked -= changed;
					};

					return;
				}

				case PanelInputKind.Toggle when element is ToggleSwitch toggleSwitch: {
					RoutedEventHandler changed = (_, _) => Raise(new PanelInput(Kind, Name) { Text = toggleSwitch.IsOn ? "true" : "false" });
					toggleSwitch.Toggled += changed;
					detach = () => toggleSwitch.Toggled -= changed;
					return;
				}

				default:
					throw new InvalidOperationException($"A {element.GetType().Name} named '{element.Name}' can't give {Kind} input.");
			}
		}

		public void Dispose() {
			detach?.Invoke();
			detach = null;
			pipe.bindings.Remove(this);
		}

		// The picked item as text: a list item's content, else the item itself.
		private static string ItemText(object? item) {
			return item switch {
				null => "",
				ContentControl { Content: { } content } => content.ToString() ?? "",
				_ => item.ToString() ?? ""
			};
		}
	}

	private sealed class Undo(Action undo) : IDisposable {
		private Action? pending = undo;

		public void Dispose() {
			var once = pending;
			pending = null;
			once?.Invoke();
		}
	}

	private sealed class Nothing : IDisposable {
		public static readonly Nothing Instance = new();

		public void Dispose() { }
	}
}
