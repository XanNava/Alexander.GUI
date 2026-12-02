using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

using Alexander.Gui.Panels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Alexander.Gui;

// The pipe's other way in: the events a panel hooks the usual way (`button.Click += handler`),
// which PanelWeaver has turned into PanelInputHooks.Add calls as the panels loaded (see
// PanelInputHooks). Each such handler is wrapped in a *relay* of the same delegate type that goes
// through the pipe first - Received sees the input, an Intercept can swallow it - and then runs the
// handler as written, with the event's own arguments (nothing is lost on the way).
//
// Blocking is not applied to these: while a panel loads, its contents are covered and disabled
// (PanelLoadingLayer), and the dialogs and menus a panel opens belong to it too and must keep working.
//
// What a relay does to value events (a text box's text, a selection, a toggle): they are shown to
// Received but never swallowed - they happen when the panel sets them from code as well, and a panel
// that missed one would be out of step with its own controls.
internal sealed partial class PanelInputPipe : IPanelInputHooks {
	// The user-input events the weaver routes, and the pipe's kind for each.
	internal static readonly IReadOnlyDictionary<string, PanelInputKind> EventKinds = new Dictionary<string, PanelInputKind>(StringComparer.Ordinal) {
		["Click"] = PanelInputKind.Click,
		["Tapped"] = PanelInputKind.Tap,
		["DoubleTapped"] = PanelInputKind.DoubleTap,
		["RightTapped"] = PanelInputKind.RightTap,
		["KeyDown"] = PanelInputKind.KeyDown,
		["PreviewKeyDown"] = PanelInputKind.KeyDown,
		["KeyUp"] = PanelInputKind.KeyUp,
		["PointerPressed"] = PanelInputKind.PointerDown,
		["PointerReleased"] = PanelInputKind.PointerUp,
		["PointerMoved"] = PanelInputKind.PointerMove,
		["PointerWheelChanged"] = PanelInputKind.Wheel,
		["DragOver"] = PanelInputKind.DragOver,
		["Drop"] = PanelInputKind.Drop,
		["TextChanged"] = PanelInputKind.Text,
		["SelectionChanged"] = PanelInputKind.Select,
		["Checked"] = PanelInputKind.Toggle,
		["Unchecked"] = PanelInputKind.Toggle,
		["Toggled"] = PanelInputKind.Toggle,
		["ItemClick"] = PanelInputKind.Invoke,
		["ItemInvoked"] = PanelInputKind.Invoke
	};

	private static bool IsValueKind(PanelInputKind kind) => kind is PanelInputKind.Text or PanelInputKind.Select or PanelInputKind.Toggle;

	// Set while Send runs a hooked handler, so what it makes is marked Synthetic.
	[ThreadStatic]
	private static bool sending;

	// What was hooked, by element (weakly: an element that goes takes its entry with it).
	private readonly ConditionalWeakTable<object, List<Hooked>> hooked = new();

	// Counts, for the state dump: handlers taken through the pipe, and inputs that went through it.
	private int woven;
	private int relayed;

	private sealed record Hooked(string Event, PanelInputKind Kind, Delegate Original, Delegate Wrapper);

	public bool Add(object target, string eventName, Delegate handler) {
		if (disposed || !EventKinds.TryGetValue(eventName, out var kind)) {
			return false;
		}

		var info = FindEvent(target.GetType(), eventName);

		if (info is null || info.EventHandlerType != handler.GetType()) {
			return false;
		}

		var relay = new Relay(this, kind, NameOf(target), eventName);
		var wrapper = Relay.Wrap(handler, relay);

		// Last: if anything above failed, nothing is subscribed and the caller subscribes directly.
		info.AddEventHandler(target, wrapper);
		hooked.GetOrCreateValue(target).Add(new Hooked(eventName, kind, handler, wrapper));
		woven++;
		return true;
	}

	public bool Remove(object target, string eventName, Delegate handler) {
		if (disposed || !hooked.TryGetValue(target, out var list)) {
			return false;
		}

		var found = list.LastOrDefault(item => item.Event == eventName && item.Original.Equals(handler));

		if (found is null || FindEvent(target.GetType(), eventName) is not { } info) {
			return false;
		}

		info.RemoveEventHandler(target, found.Wrapper);
		list.Remove(found);
		return true;
	}

	// Send, for handlers hooked the usual way: runs those of the element named input.Target for
	// input.Kind with event arguments made fresh - which only works for events whose arguments can be
	// made without the framework (a Click's can; a key's can't). False when there is nothing it can run.
	private bool SendToHooked(PanelInput input) {
		var ran = false;

		foreach (var (target, list) in hooked) {
			if (!string.Equals(NameOf(target), input.Target, StringComparison.Ordinal)) {
				continue;
			}

			foreach (var item in list.ToList().Where(item => item.Kind == input.Kind)) {
				var arguments = item.Wrapper.GetType().GetMethod("Invoke")!.GetParameters();

				if (arguments.Length != 2 || arguments[1].ParameterType.GetConstructor(Type.EmptyTypes) is not { } constructor) {
					continue;
				}

				sending = true;

				try {
					item.Wrapper.DynamicInvoke(target, constructor.Invoke(null));
					ran = true;
				}
				finally {
					sending = false;
				}
			}
		}

		return ran;
	}

	// The event by name; a control that hides its base class's event with a new one has two - the most derived.
	private static EventInfo? FindEvent(Type type, string name) {
		try {
			return type.GetEvent(name);
		}
		catch (AmbiguousMatchException) {
			var found = type.GetEvents().Where(item => item.Name == name).ToList();
			return found.FirstOrDefault(item => found.All(other => other.DeclaringType!.IsAssignableFrom(item.DeclaringType)));
		}
	}

	private static string NameOf(object target) {
		return target switch {
			FrameworkElement element => element.Name,
			Microsoft.UI.Xaml.Documents.TextElement text => text.Name,
			_ => ""
		};
	}

	// One hooked handler's go-between: the wrapper calls Invoke, which is the pipe's view of that input.
	internal sealed class Relay(PanelInputPipe pipe, PanelInputKind kind, string name, string eventName) {
		private static readonly ConcurrentDictionary<Type, Func<Delegate, Relay, Delegate>> Factories = new();
		private static readonly ConcurrentDictionary<(Type, string), PropertyInfo?> Properties = new();

		// A delegate of handler's own type that runs handler through relay. Handlers of the framework's
		// events are all (sender, arguments) with no result; anything else isn't wrapped (NotSupported).
		public static Delegate Wrap(Delegate handler, Relay relay) {
			return Factories.GetOrAdd(handler.GetType(), Build)(handler, relay);
		}

		private static Func<Delegate, Relay, Delegate> Build(Type handlerType) {
			var invoke = handlerType.GetMethod("Invoke")!;
			var parameters = invoke.GetParameters();

			if (invoke.ReturnType != typeof(void) || parameters.Length != 2) {
				throw new NotSupportedException($"{handlerType.Name} isn't a (sender, arguments) handler.");
			}

			var original = Expression.Parameter(typeof(Delegate), "original");
			var relay = Expression.Parameter(typeof(Relay), "relay");
			var typed = Expression.Variable(handlerType, "typed");
			var sender = Expression.Parameter(parameters[0].ParameterType, "sender");
			var arguments = Expression.Parameter(parameters[1].ParameterType, "arguments");

			// (sender, arguments) => relay.Invoke(sender, arguments, () => typed(sender, arguments))
			var run = Expression.Lambda<Action>(Expression.Invoke(typed, sender, arguments));

			var routed = Expression.Lambda(
				handlerType,
				Expression.Call(relay, nameof(Invoke), null, Expression.Convert(sender, typeof(object)), Expression.Convert(arguments, typeof(object)), run),
				sender, arguments);

			var body = Expression.Block(
				[typed],
				Expression.Assign(typed, Expression.Convert(original, handlerType)),
				Expression.Convert(routed, typeof(Delegate)));

			return Expression.Lambda<Func<Delegate, Relay, Delegate>>(body, original, relay).Compile();
		}

		public void Invoke(object? sender, object? arguments, Action run) {
			// The logic was replaced and this is a left-over element: as written, no pipe.
			if (pipe.disposed) {
				run();
				return;
			}

			pipe.relayed++;

			// Nobody is watching or swallowing: no description to make (pointer moves come often).
			PanelInput? input = null;

			if (pipe.Received is not null || pipe.interceptors.Count > 0) {
				input = Describe(sender, arguments);

				try {
					pipe.Received?.Invoke(input);

					if (!IsValueKind(kind)) {
						foreach (var swallow in pipe.interceptors.ToList()) {
							if (swallow(input)) {
								Handle(arguments);
								return;
							}
						}
					}
				}
				catch (Exception exception) when (exception is not OutOfMemoryException) {
					pipe.failed(exception);
				}
			}

			// Anything the handler hooks while it runs belongs to this panel too.
			using (PanelInputHooks.Enter(pipe)) {
				run();
			}

			if (input is { Handled: true }) {
				Handle(arguments);
			}
		}

		// What the pipe is told about it: the kind, which element, and what's easy to read off the arguments.
		private PanelInput Describe(object? sender, object? arguments) {
			return new PanelInput(kind, name) {
				Synthetic = sending,
				Key = IsKey ? Read(arguments, "Key")?.ToString() : null,
				Text = kind switch {
					PanelInputKind.Text => (sender as TextBox)?.Text,
					PanelInputKind.Select => ItemText((sender as Selector)?.SelectedItem),
					PanelInputKind.Toggle => sender switch {
						ToggleButton toggle => toggle.IsChecked == true ? "true" : "false",
						ToggleSwitch toggleSwitch => toggleSwitch.IsOn ? "true" : "false",
						_ => null
					},
					_ => null
				}
			};
		}

		private bool IsKey => kind is PanelInputKind.KeyDown or PanelInputKind.KeyUp;

		private static string ItemText(object? item) {
			return item switch {
				null => "",
				ContentControl { Content: { } content } => content.ToString() ?? "",
				_ => item.ToString() ?? ""
			};
		}

		// Stops the event here, for arguments that have a Handled.
		private static void Handle(object? arguments) {
			if (arguments is not null && Property(arguments.GetType(), "Handled") is { CanWrite: true } handled) {
				handled.SetValue(arguments, true);
			}
		}

		private static object? Read(object? arguments, string property) {
			return arguments is not null ? Property(arguments.GetType(), property)?.GetValue(arguments) : null;
		}

		private static PropertyInfo? Property(Type type, string name) {
			return Properties.GetOrAdd((type, name), key => key.Item1.GetProperty(key.Item2, BindingFlags.Public | BindingFlags.Instance));
		}

		public override string ToString() => $"{eventName} ({kind}) of '{name}'";
	}
}
