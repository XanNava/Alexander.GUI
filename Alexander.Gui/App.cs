using System.Reflection;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui;

// Code-only app (no App.xaml): default control styles come from
// XamlControlsResources, everything else is built in code.
public sealed class App : Application {
	private MainWindow? main;

	protected override void OnLaunched(LaunchActivatedEventArgs args) {
		Resources ??= new ResourceDictionary();
		Resources.MergedDictionaries.Add(new XamlControlsResources());
		UiThread.Initialize();

		// Last line of defence: report and keep running rather than crash.
		UnhandledException += (_, e) => {
			Diagnostics.Report("Unexpected error", e.Exception);
			e.Handled = true;
		};

		TaskScheduler.UnobservedTaskException += (_, e) => {
			Diagnostics.Report("Background task", e.Exception, quiet: true);
			e.SetObserved();
		};

		main = new MainWindow(GuiStore.LoadSettings(), GuiStore.LoadState());
		main.Activate();
	}
}

// The UI thread's dispatcher, captured at startup so background work
// (Shell pipes, timers) can hand results back without blocking.
internal static class UiThread {
	private static DispatcherQueue? queue;

	public static void Initialize() {
		queue = DispatcherQueue.GetForCurrentThread();
	}

	public static void Post(Action action, DispatcherQueuePriority priority = DispatcherQueuePriority.Normal) {
		if (queue is null || !queue.TryEnqueue(priority, () => action())) {
			// No UI (shutting down): run inline rather than lose it.
			action();
		}
	}
}

internal static class Diagnostics {
	private static readonly SemaphoreSlim LogGate = new(1, 1);
	private static readonly SemaphoreSlim DialogGate = new(1, 1);

	// Set by MainWindow: where message dialogs appear.
	public static Func<XamlRoot?>? DialogRoot { get; set; }

	// Set by MainWindow: called (UI thread) when an error is shown, to save
	// the app state as it was then.
	public static Action<string>? ProblemShown { get; set; }

	// Appends to gui.log in the background; shows a dialog unless quiet.
	// Safe from any thread.
	public static void Report(string context, Exception exception, bool quiet = false) {
		_ = WriteLogAsync($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {context}: {exception}{Environment.NewLine}");

		if (!quiet) {
			UiThread.Post(() => {
				ProblemShown?.Invoke(context);
				ShowAsync(context, exception.Message).Forget("Showing a message");
			}, DispatcherQueuePriority.Low);
		}
	}

	// Any dialog, one at a time with the message dialogs (two open at once
	// is an error). Waits its turn if one is showing.
	public static async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog) {
		await DialogGate.WaitAsync();

		try {
			return await dialog.ShowAsync();
		}
		finally {
			DialogGate.Release();
		}
	}

	public static async Task ShowAsync(string title, string message) {
		if (DialogRoot?.Invoke() is not { } root) {
			return;
		}

		// Only one dialog can be open at a time.
		await DialogGate.WaitAsync();

		try {
			// Selectable, scrolls when long, and Copy puts the title and
			// message on the clipboard without closing the dialog.
			var dialog = new ContentDialog {
				Title = title,
				Content = new ScrollViewer {
					MaxHeight = 420,
					VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
					HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
					Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
				},
				CloseButtonText = "OK",
				SecondaryButtonText = "Copy",
				DefaultButton = ContentDialogButton.Close,
				XamlRoot = root
			};

			dialog.SecondaryButtonClick += (_, args) => {
				args.Cancel = true;

				try {
					PlatformShell.CopyText($"{title}\n\n{message}");
					dialog.SecondaryButtonText = "Copied";
				}
				catch (Exception exception) {
					dialog.SecondaryButtonText = "Couldn't copy";
					Report("Copying a message", exception, quiet: true);
				}
			};

			await dialog.ShowAsync();
		}
		finally {
			DialogGate.Release();
		}
	}

	private static async Task WriteLogAsync(string entry) {
		try {
			await LogGate.WaitAsync();

			try {
				GuiStore.EnsureFolder();
				await File.AppendAllTextAsync(Path.Combine(GuiStore.Folder, "gui.log"), entry);
			}
			finally {
				LogGate.Release();
			}
		}
		catch {
			// Logging must never throw.
		}
	}
}

internal static class TaskExtensions {
	// Runs a task without awaiting it, reporting (quietly) if it fails, so
	// nothing is left unobserved. Use for fire-and-forget UI actions.
	public static async void Forget(this Task task, string context = "Background task") {
		try {
			await task;
		}
		catch (OperationCanceledException) {
			// Expected when something closes.
		}
		catch (Exception exception) {
			Diagnostics.Report(context, exception, quiet: true);
		}
	}
}

// Paths baked in at build time from Directory.Build.props (AssemblyMetadata).
internal static class BuildDefaults {
	public static string? ShellProject => Metadata("AlexanderShellProject");

	public static string? PanelsProject => Metadata("AlexanderPanelsProject");

	// The tab bar's project; beside the panels one when this build didn't bake it in.
	public static string? ChromeProject {
		get {
			if (Metadata("AlexanderChromeProject") is { } baked) {
				return baked;
			}

			return PanelsProject is { } panels && Path.GetDirectoryName(panels) is { } folder
				? Path.GetFullPath(Path.Combine(folder, "..", "Alexander.Gui.Chrome", "Alexander.Gui.Chrome.csproj"))
				: null;
		}
	}

	public static string? GuiProject => Metadata("AlexanderGuiProject");

	private static string? Metadata(string key) {
		return typeof(BuildDefaults).Assembly
			.GetCustomAttributes<AssemblyMetadataAttribute>()
			.FirstOrDefault(attribute => attribute.Key == key)?.Value is { Length: > 0 } value
				? value
				: null;
	}
}
