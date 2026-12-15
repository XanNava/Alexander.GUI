using System.Reflection;

using Alexander.Gui.Panels;

namespace Alexander.Gui;

// Joins the phone gateway (stable, in this host) to PhoneApi (hot, in the panels assembly) - by name, with BCL and Abstractions
// types only, so nothing here changes when the panels do, and no interface (IPanelHost) gets a new member:
//   * after each panels load (PanelCatalog.Reloaded) the old generation's PhoneApi.Detach() runs and the new one's
//     PhoneApi.Attach(call, ask, folder) is given the two things it needs from this side - a named Core call and one AI request
//     through the active command window's Shell, exactly as PanelHost gives them to a panel;
//   * the gateway's Backend is a delegate straight to PhoneApi.HandleAsync of the generation now loaded. While there is none
//     (panels building their first time, a failed build with nothing loaded) it is null and the gateway answers 503.
// Nothing here keeps a reference to an old generation once Detach has run (its load context could not be unloaded otherwise).
internal sealed class PhoneWiring : IDisposable {
	private const string ApiType = "Alexander.Gui.Panels.Phone.PhoneApi";

	private readonly IWorkbench workbench;
	private readonly PanelCatalog catalog;
	private readonly PhoneController controller;
	private readonly string folder;
	private PhoneGateway.Backend? backend;
	private MethodInfo? detach;
	private bool disposed;

	public PhoneWiring(IWorkbench workbench, PanelCatalog catalog) {
		this.workbench = workbench;
		this.catalog = catalog;
		folder = Path.Combine(GuiStore.Folder, "phone");

		var store = new PhoneStore(folder);
		controller = new PhoneController(GuiStore.Folder, store, WebRoot(), () => Volatile.Read(ref backend));

		catalog.Reloaded += Bind;
		Bind();
	}

	public PhoneController Controller => controller;

	public bool IsAttached => Volatile.Read(ref backend) is not null;

	// Alexander.GUI\Alexander.UI.Mobile\web (the phone app's own project), found from the panels project (Directory.Build.props bakes
	// its path in). The old place, Alexander.GUI\Phone\web, is still used when only that one exists.
	private static string WebRoot() {
		var panels = BuildDefaults.PanelsProject is { Length: > 0 } project ? Path.GetDirectoryName(project) : null;

		if (panels is null) {
			return Path.Combine(AppContext.BaseDirectory, "phone-web");
		}

		var mobile = Path.GetFullPath(Path.Combine(panels, "..", "Alexander.UI.Mobile", "web"));
		var old = Path.GetFullPath(Path.Combine(panels, "..", "Phone", "web"));
		return !Directory.Exists(mobile) && Directory.Exists(old) ? old : mobile;
	}

	public void Dispose() {
		disposed = true;
		catalog.Reloaded -= Bind;
		Unbind();
		controller.Dispose();
	}

	// UI thread.
	private void Bind() {
		if (disposed) {
			return;
		}

		Unbind();

		try {
			var assembly = catalog.Panels.FirstOrDefault()?.LogicType.Assembly;

			if (assembly?.GetType(ApiType) is not { } type) {
				return;
			}

			var attach = type.GetMethod("Attach", BindingFlags.Public | BindingFlags.Static);
			var handle = type.GetMethod("HandleAsync", BindingFlags.Public | BindingFlags.Static);
			detach = type.GetMethod("Detach", BindingFlags.Public | BindingFlags.Static);

			if (attach is null || handle is null || detach is null) {
				detach = null;
				return;
			}

			attach.Invoke(null, [
					(Func<string, string?, CancellationToken, Task<string?>>)CallAsync,
					(Func<string, string?, string?, CancellationToken, Task<AiAnswer>>)AskAsync,
					(Func<string, CancellationToken, Task<string?>>)ReadStateAsync,
					(Func<byte[], byte[]>)PhoneProtect.Protect,
					(Func<byte[], byte[]?>)PhoneProtect.Unprotect,
					folder]);
			Volatile.Write(ref backend, (PhoneGateway.Backend)Delegate.CreateDelegate(typeof(PhoneGateway.Backend), handle));
		}
		catch (Exception exception) when (exception is TargetInvocationException or ArgumentException or MissingMethodException or InvalidCastException) {
			Diagnostics.Report("Attaching the phone API", exception.InnerException ?? exception, quiet: true);
			Volatile.Write(ref backend, null);
			detach = null;
		}
	}

	private void Unbind() {
		Volatile.Write(ref backend, null);

		try {
			detach?.Invoke(null, null);
		}
		catch (Exception exception) when (exception is TargetInvocationException or ArgumentException) {
			Diagnostics.Report("Detaching the phone API", exception.InnerException ?? exception, quiet: true);
		}

		detach = null;
	}

	// The same two things PanelHost gives a panel: through the active command window's Shell.
	private async Task<string?> CallAsync(string name, string? payloadJson, CancellationToken cancellationToken) {
		var target = await OnUi(() => workbench.ActiveCommandPanel is { Session.IsReady: true } panel ? panel : null).ConfigureAwait(false);

		if (target is null) {
			throw new InvalidOperationException("Open a command window first: calls go through its Shell.");
		}

		return await target.Session.CallAsync(name, payloadJson).WaitAsync(cancellationToken).ConfigureAwait(false);
	}

	private async Task<AiAnswer> AskAsync(string prompt, string? input, string? folder, CancellationToken cancellationToken) {
		var target = await OnUi(() => workbench.ActiveCommandPanel is { Session.IsReady: true } panel ? panel : null).ConfigureAwait(false);

		if (target is null) {
			throw new InvalidOperationException("Open a command window first: AI requests go through its Shell.");
		}

		var answer = await target.Session
			.AskAiAsync(prompt, input, folder ?? await OnUi(() => target.Session.State?.Folder ?? "").ConfigureAwait(false))
			.WaitAsync(cancellationToken)
			.ConfigureAwait(false);

		return new AiAnswer(answer.Text, answer.ProfileId, answer.Model, answer.InputTokens, answer.OutputTokens, answer.Estimated, answer.Cost);
	}

	// One section of the saved panel state ("folders", "workers.order") as JSON, the way PanelHost.LoadState reads it - on the UI thread, which owns it.
	private async Task<string?> ReadStateAsync(string key, CancellationToken cancellationToken) {
		return await OnUi(() => workbench.State.PanelData.TryGetValue(key, out var saved) ? saved.GetRawText() : null).WaitAsync(cancellationToken).ConfigureAwait(false);
	}

	private static Task<T> OnUi<T>(Func<T> work) {
		var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

		UiThread.Post(() => {
			try {
				done.SetResult(work());
			}
			catch (Exception exception) {
				done.SetException(exception);
			}
		});

		return done.Task;
	}
}
