namespace Alexander.Gui.Panels;

// What a panel's code calls when it hooks one of its elements' input events - without writing it.
//
// The GUI *weaves* the Panels assembly as it loads it: every `element.Click += handler`,
// `element.KeyDown += handler`, ... (the user-input events, see PanelInputPipe) in the panels' code
// becomes a call to PanelInputHooks.Add(element, "Click", handler). So a panel hooks its elements
// the usual way and its input still goes through its pipe (IPanelInput): the handler runs only
// after the pipe has seen the input - Received observes it, an Intercept can swallow it, and
// nothing gets through while the panel is blocked.
//
// Which pipe: the one of the panel's logic that is running. The GUI sets it (Enter) around the
// logic's OnAttached, and again around each handler the pipe lets through, so elements a panel
// hooks later - in a handler, or in an async method that carries on after an await - find it too.
// Hooked with no pipe in reach (a timer's callback, say) the event is simply subscribed directly,
// as it was written: nothing is lost, it just isn't in the pipe.
//
// Panels don't call this themselves; write `Input.On(...)` (IPanelInput) to be explicit.
public static class PanelInputHooks {
	private static readonly AsyncLocal<IPanelInputHooks?> Ambient = new();

	// The pipe in reach of the code running now, or null.
	public static IPanelInputHooks? Current => Ambient.Value;

	// Puts hooks in reach (for this code and what it starts) until the result is disposed.
	public static IDisposable Enter(IPanelInputHooks hooks) {
		var previous = Ambient.Value;
		Ambient.Value = hooks;
		return new Restore(previous);
	}

	// `target.<eventName> += handler`, through the pipe in reach when there is one.
	public static void Add(object target, string eventName, Delegate handler) {
		ArgumentNullException.ThrowIfNull(target);

		if (Ambient.Value is { } hooks && Routed(() => hooks.Add(target, eventName, handler))) {
			return;
		}

		Direct(target, eventName, handler, add: true);
	}

	// `target.<eventName> -= handler`.
	public static void Remove(object target, string eventName, Delegate handler) {
		ArgumentNullException.ThrowIfNull(target);

		if (Ambient.Value is { } hooks && Routed(() => hooks.Remove(target, eventName, handler))) {
			return;
		}

		Direct(target, eventName, handler, add: false);
	}

	// A pipe that can't take a hook (or fails) must never lose the subscription: it falls back to direct.
	private static bool Routed(Func<bool> route) {
		try {
			return route();
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			return false;
		}
	}

	// The event by name; a control that hides its base class's event with a new one has two - the most derived.
	private static System.Reflection.EventInfo? FindEvent(Type type, string name) {
		try {
			return type.GetEvent(name);
		}
		catch (System.Reflection.AmbiguousMatchException) {
			var found = type.GetEvents().Where(item => item.Name == name).ToList();
			return found.FirstOrDefault(item => found.All(other => other.DeclaringType!.IsAssignableFrom(item.DeclaringType)));
		}
	}

	private static void Direct(object target, string eventName, Delegate handler, bool add) {
		var info = FindEvent(target.GetType(), eventName)
			?? throw new MissingMemberException(target.GetType().FullName, eventName);

		if (add) {
			info.AddEventHandler(target, handler);
		} else {
			info.RemoveEventHandler(target, handler);
		}
	}

	private sealed class Restore(IPanelInputHooks? previous) : IDisposable {
		private bool done;

		public void Dispose() {
			if (!done) {
				done = true;
				Ambient.Value = previous;
			}
		}
	}
}

// The pipe's side of PanelInputHooks (the GUI implements it on the pipe of each panel's logic).
public interface IPanelInputHooks {
	// Hooks handler to the target's event so it runs only for input that gets through the pipe.
	// False: not taken - the caller subscribes directly.
	bool Add(object target, string eventName, Delegate handler);

	// Takes a handler Add took off again. False: it wasn't one of these - the caller removes it directly.
	bool Remove(object target, string eventName, Delegate handler);
}
