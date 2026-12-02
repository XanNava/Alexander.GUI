namespace Alexander.Gui.Panels;

// A panel's settings (PanelLogic.SettingsPage): the gear in its tab bar opens
// them in place of its content, drawn the same as every window's (a service
// view's too). A page has a title and an icon (shown in the way back once a
// page under it is open: gear › speaker › equalizer), settings to pick from,
// and pages under it. Kept for every panel of its kind, beside the service
// views' (%AppData%\Alexander\view-settings.json, "panel:<SettingsKey>").
public enum PanelIcon {
	Gear,
	Refresh,
	Speaker,
	Equalizer,
	Chart,
	List
}

public sealed record PanelSettingChoice(string Value, string Label, string? Description = null);

public sealed record PanelSetting(string Key, string Label, string Default, IReadOnlyList<PanelSettingChoice> Choices, string? Description = null);

public sealed record PanelSettingsPage(string Title, PanelIcon Icon, IReadOnlyList<PanelSetting> Settings, IReadOnlyList<PanelSettingsPage>? Pages = null) {
	// The setting with this key, on this page or one under it.
	public PanelSetting? Find(string key) {
		return Settings.FirstOrDefault(setting => setting.Key == key)
			?? Pages?.Select(page => page.Find(key)).FirstOrDefault(found => found is not null);
	}
}
