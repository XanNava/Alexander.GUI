using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Workers;

// Permissions - logic. The worker-wide permissions of the worker picked in
// the Workers list (WorkerKeys.Selected): the same settings as the
// Permissions drop-down (PermissionsMenu.Build) - each of Create, Overwrite,
// Edit, Rename, Move, Delete inside AI folders (internal) and outside
// (external). Saved in the .wrk at once (WorkerFile.SetPermissions) and read
// fresh by each AI step. The Worker window's buttons follow it
// (WorkerFile.ResultSaved).
[Panel("permissions", "Permissions", Xaml = "Workers/PermissionsPanel.xaml", Below = "workers", Icon = 0xE72E, Group = PanelGroup.Automation)]
public sealed class PermissionsPanel : PanelLogic {
	private string? path;

	protected override void OnAttached() {
		Host.Shared.Posted += OnPosted;
		WorkerFile.ResultSaved += OnSavedAnyThread;
		Show();
	}

	public override void Dispose() {
		Host.Shared.Posted -= OnPosted;
		WorkerFile.ResultSaved -= OnSavedAnyThread;
		base.Dispose();
	}

	private void OnPosted(string key) {
		if (key == WorkerKeys.Selected) {
			Show();
		}
	}

	// Saved by anyone (a Worker window's menu, a run): show it again if it's
	// this one. The runner can save from any thread.
	private void OnSavedAnyThread(string saved) {
		var queue = View.DispatcherQueue;

		void Check() {
			if (path is not null && string.Equals(Path.GetFullPath(saved), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) {
				Show();
			}
		}

		if (queue.HasThreadAccess) {
			Check();
		} else {
			queue.TryEnqueue(Check);
		}
	}

	private AiPermissions Load() {
		try {
			return path is null ? AiPermissions.Default() : WorkerFile.Load(path).EffectivePermissions;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return AiPermissions.Default();
		}
	}

	private void Show() {
		path = Host.Shared.Read<string>(WorkerKeys.Selected) is { Length: > 0 } picked && File.Exists(picked) ? picked : null;
		Part<TextBlock>("WorkerName").Text = path is null ? "(pick a worker in the Workers list)" : Path.GetFileNameWithoutExtension(path);

		var settings = Part<ContentControl>("Settings");

		if (path is null) {
			settings.Content = null;
			return;
		}

		var current = path;
		settings.Content = PermissionsMenu.Build(
			() => {
				var now = Load();
				return (now, now);
			},
			permissions => {
				if (permissions is not null && !WorkerFile.UpdateState(current, file => file.SetPermissions(permissions))) {
					Host.Report($"Couldn't save the permissions of {Path.GetFileNameWithoutExtension(current)}.", isError: true);
				}
			});
	}
}
