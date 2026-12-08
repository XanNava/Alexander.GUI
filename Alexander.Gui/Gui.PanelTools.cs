using Alexander.Gui.Panels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using SkiaSharp;

using Uno.WinUI.Graphics2DSK;

using G = Alexander.Graphics;

namespace Alexander.Gui;

// A panel's buttons in its tab bar (the far right of the strip, for the tab
// showing): the output log's, refresh, then the gear when it has settings. Every kind of panel
// can have them - a hot panel through PanelLogic (SettingsPage, RefreshAsync),
// a service view through its Shell (ServiceView), a command window through
// the panel inside it. Settings open in place of the panel's content, drawn
// the same way for all of them (Graphics' ViewSettingsSheet).
internal interface IPanelTools {
	bool CanRefresh { get; }
	bool IsRefreshing { get; }
	bool HasSettings { get; }
	bool SettingsOpen { get; }

	// Where its settings are kept (view-settings.json): "panel:<logic>",
	// "view:<id>" - the shared ones too (Refresh by itself).
	string SettingsScope { get; }

	// The output log every panel has (PanelOutputPane): whether this one has it, whether it's showing.
	bool HasOutput { get; }
	bool OutputOpen { get; }

	// A lock beside the gear: a panel that follows something shared (the Files panel follows the folder
	// picked in Folders) can be pinned where it is. Most panels have none.
	bool HasLock => false;
	bool IsLocked => false;
	string LockTip => "";
	void ToggleLock() { }

	void Refresh();
	void ToggleSettings();
	void ToggleOutput();
}

// Raised (on the UI thread) when a panel's buttons should look different:
// it gained or lost settings, they opened or closed, a refresh started or ended.
internal static class PanelTools {
	public static event Action<IPanel>? Changed;

	public static void RaiseChanged(IPanel panel) {
		Changed?.Invoke(panel);
	}

	// A panel's own settings page (Abstractions) as Graphics draws one.
	public static G.ViewSettingsPage Convert(PanelSettingsPage page) {
		return new G.ViewSettingsPage(
			page.Title,
			Enum.TryParse<G.ViewIcon>(page.Icon.ToString(), out var icon) ? icon : G.ViewIcon.Gear,
			[.. page.Settings.Select(setting => new G.ViewSetting(
				setting.Key, setting.Label, setting.Default,
				[.. setting.Choices.Select(choice => new G.ViewSettingChoice(choice.Value, choice.Label, choice.Description))],
				setting.Description))],
			page.Pages?.Select(Convert).ToList());
	}

	// Every setting on a page and the pages under it.
	public static IEnumerable<PanelSetting> All(PanelSettingsPage page) {
		return page.Settings.Concat((page.Pages ?? []).SelectMany(All));
	}

	// Where a hot panel's settings are kept: beside the service views' own
	// (%AppData%\Alexander\view-settings.json), under "panel:<its key>".
	public static string Scope(PanelLogic logic) {
		return "panel:" + logic.SettingsKey;
	}

	// --- what every panel's gear has ---------------------------------------------------

	// Every panel's page ends with this: its ⟳ run on its own, while it's open
	// (MainWindow's timer). Kept with the panel's other settings.
	public const string AutoRefreshKey = "autoRefresh";

	public static G.ViewSetting AutoRefreshSetting { get; } = new(AutoRefreshKey, "Refresh by itself", "off", [
		new G.ViewSettingChoice("off", "Off"),
		new G.ViewSettingChoice("1", "Every minute"),
		new G.ViewSettingChoice("5", "Every 5 minutes"),
		new G.ViewSettingChoice("15", "Every 15 minutes"),
		new G.ViewSettingChoice("60", "Every hour")
	], "Runs this panel's ⟳ by itself while it's open.");

	// A panel's own page, with what every panel has after its own settings.
	public static G.ViewSettingsPage WithCommon(G.ViewSettingsPage page) {
		return page with { Settings = [.. page.Settings.Where(setting => setting.Key != AutoRefreshKey), AutoRefreshSetting] };
	}

	// The page of a panel that has no settings of its own (yet).
	public static G.ViewSettingsPage DefaultPage(string title) {
		return new G.ViewSettingsPage(title, G.ViewIcon.Gear, [AutoRefreshSetting]);
	}

	// A shared setting's value (else its default).
	public static string Common(string scope, string key) {
		return G.ViewSettingsStore.Get(scope, key) is { } kept ? kept : key == AutoRefreshKey ? "off" : "";
	}

	// How often a panel refreshes by itself (null: it doesn't).
	public static TimeSpan? AutoRefreshEvery(string scope) {
		return int.TryParse(Common(scope, AutoRefreshKey), out var minutes) && minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;
	}

	// Opens a default page (shared settings only) on a panel's surface.
	public static void OpenDefault(SettingsSurface surface, string title, string scope) {
		surface.Open(DefaultPage(title), key => Common(scope, key), (key, value) => G.ViewSettingsStore.Set(scope, key, value));
	}
}

// A panel's settings, drawn over it while open: the same sheet a service
// view draws (Graphics' ViewSettingsSheet), here replayed with Skia like a
// service view's frames.
internal sealed class SettingsSurface : Grid {
	private readonly IWorkbench workbench;
	private readonly SheetCanvas canvas;
	private G.ViewSettingsSheet? sheet;
	private Func<string, string> value = _ => "";
	private Action<string, string> pick = (_, _) => { };

	public SettingsSurface(IWorkbench workbench) {
		this.workbench = workbench;
		canvas = new SheetCanvas(this);
		Children.Add(canvas);
		Visibility = Visibility.Collapsed;
		Background = workbench.Theme.Background;

		PointerMoved += (_, e) => {
			if (sheet?.PointerMove(Convert(e.GetCurrentPoint(this).Position)) == true) {
				canvas.Invalidate();
			}

			e.Handled = true;
		};

		PointerPressed += (_, e) => {
			var point = e.GetCurrentPoint(this);

			if (point.Properties.IsLeftButtonPressed && sheet?.PointerDown(Convert(point.Position)) == true) {
				canvas.Invalidate();
			}

			e.Handled = true;
		};

		PointerExited += (_, _) => {
			if (sheet?.PointerLeave() == true) {
				canvas.Invalidate();
			}
		};

		// The wheel scrolls a page taller than the panel.
		PointerWheelChanged += (_, e) => {
			if (sheet?.Wheel(e.GetCurrentPoint(this).Properties.MouseWheelDelta / 120.0) == true) {
				canvas.Invalidate();
			}

			e.Handled = true;
		};
	}

	public bool IsOpen => sheet is not null;

	public void Open(G.ViewSettingsPage root, Func<string, string> current, Action<string, string> picked) {
		sheet = new G.ViewSettingsSheet(root);
		value = current;
		pick = (key, chosen) => {
			picked(key, chosen);
			canvas.Invalidate();
		};

		Background = workbench.Theme.Background;
		Visibility = Visibility.Visible;
		canvas.Invalidate();
	}

	public void Close() {
		sheet = null;
		Visibility = Visibility.Collapsed;
	}

	public void ApplyTheme() {
		Background = workbench.Theme.Background;
		canvas.Invalidate();
	}

	private static G.Point Convert(Windows.Foundation.Point point) {
		return new G.Point(point.X, point.Y);
	}

	private sealed class SheetCanvas(SettingsSurface owner) : SKCanvasElement {
		protected override void RenderOverride(SKCanvas canvas, Windows.Foundation.Size area) {
			var theme = owner.workbench.Theme.View;
			var graphics = new SkiaGraphics(canvas, new G.Size(area.Width, area.Height), theme, owner.workbench.Fonts);

			try {
				graphics.Clear(theme.Background);
				owner.sheet?.Draw(graphics, owner.value, owner.pick);
			}
			finally {
				graphics.Finish();
			}
		}
	}
}
