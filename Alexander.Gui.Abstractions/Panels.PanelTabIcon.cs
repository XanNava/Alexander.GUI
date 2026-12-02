namespace Alexander.Gui.Panels;

// What kind of thing a panel is. The GUI colours the panel's tab icon by it, so the tabs read at a
// glance - the colours are the theme's (theme.json "dark" / "light": panelSystem, panelApplication,
// panelAutomation), so a panel names its group, never a colour.
public enum PanelGroup {
	// Alexander itself - blue: the file explorer (Storage, Files), Security, the User panel,
	// Settings, and the folders that tabs are grouped in.
	System,

	// A module you work in - grey: the terminal, the text editor (notes), Git.
	Application,

	// Workers and AI - purple.
	Automation
}

// A panel's icon in its tab: a glyph, and the group that colours it. Plain data the GUI draws, the
// way a PanelSettingsPage is. A panel gives its icon in [Panel(Icon = ..., Group = ...)] (always
// the same), or through PanelLogic.TabIcon when it changes (and says so with RaiseTabChanged).
public sealed record PanelTabIcon(string Glyph, PanelGroup Group = PanelGroup.Application, string? Font = null) {
	// No icon - also where [Panel] names one: return it from TabIcon to take the icon away.
	public static PanelTabIcon None { get; } = new("");

	public bool IsNone => Glyph.Length == 0;

	// A glyph of Segoe MDL2 Assets, the font the GUI's own icons come from, by its code point:
	// PanelTabIcon.Mdl2(0xEA18, PanelGroup.System) is the shield.
	public static PanelTabIcon Mdl2(int codePoint, PanelGroup group = PanelGroup.Application) {
		return new PanelTabIcon(char.ConvertFromUtf32(codePoint), group);
	}
}
