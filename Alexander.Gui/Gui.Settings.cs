using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.Gui;

internal static class PanelKinds {
	public const string Command = "command";

	// Saved layouts from before Folders and Files were hot panels name
	// them by these two; they open as the hot panels HotPanelIds.Folders/Files.
	public const string Explorer = "explorer";
	public const string Files = "files";
	public const string Settings = "settings";
	public const string View = "view";

	// Hot-loaded panels (Alexander.Gui.Panels); PanelState.ViewId is the panel's id.
	public const string Hot = "panel";
}

// The [Panel] ids of the hot panels the GUI opens by itself.
internal static class HotPanelIds {
	public const string Folders = "folders";
	public const string Files = "files";
}

// User preferences - edited in the Settings panel, saved to settings.json.
internal sealed class GuiSettings {
	// "dark" or "light".
	public string Theme { get; set; } = "dark";

	// Preferred monospace fonts, first installed one wins (per machine -
	// the list covers Windows, macOS and Linux defaults).
	public string FontFamily { get; set; } = "Cascadia Mono, Consolas, SF Mono, Menlo, JetBrains Mono, DejaVu Sans Mono, Liberation Mono";
	public double FontSize { get; set; } = 13;

	// Oldest lines are dropped past this, per command window.
	public int MaxOutputLines { get; set; } = 2000;

	// Commands remembered per command window (Up/Down), saved with the layout.
	public int HistorySize { get; set; } = 200;

	// Reopen the panels and docking layout from last time.
	public bool RestoreLayout { get; set; } = true;

	public bool ShowHiddenFolders { get; set; }

	// See-through window (Windows 11): what shows behind the panels - "none",
	// "mica" (the wallpaper, softly blurred) or "acrylic" (whatever is behind the
	// window, blurred like frosted glass: the diffuse look). Opacity is how solid
	// the panels' own backgrounds are over it (100 = not see-through at all).
	public string Backdrop { get; set; } = "none";
	public double Opacity { get; set; } = 100;

	// How diffuse the glass is, 0 - 1: a light frosting behind the panels (the theme colour
	// at a low strength) with a fine grain over it. 0 = clear glass.
	public double Diffuse { get; set; }

	// Alexander's windows are kept out of screenshots, recordings and screen
	// sharing (CaptureGuard) unless this is on.
	public bool AllowScreenCapture { get; set; }

	// Folder a new Shell starts in when it has nothing better; null means
	// the folder Alexander.Gui was launched from.
	public string? StartFolder { get; set; }

	// Prefilled in the folder explorer's "Run" box.
	public string ExplorerCommand { get; set; } = "/ls";

	// Sleep mode starts by itself when nothing has been typed, clicked or moved in Alexander for
	// this many minutes (0 = never), and ends with the next input. Edit settings.json to change it.
	public int AutoSleepMinutes { get; set; } = 60;

	// When a tab group's tabs don't fit its width: "menu" (the default) - one row that scrolls, and a
	// list button at its end with every tab; "rows" - they wrap onto more rows (the rows under an open
	// tab group's own are hidden, so the group's tabs come right after its row).
	public string TabOverflow { get; set; } = "menu";

	// The Shell to launch per command window: its executable, its .dll, or
	// its .csproj (run with "dotnet run" - slower to start). Null means
	// the path baked in from Directory.Build.props.
	public string? ShellPath { get; set; }

	public string? EffectiveShellPath =>
		ShellPath is { Length: > 0 } configured ? configured : BuildDefaults.ShellProject;

	public GuiSettings Normalize() {
		Theme = Theme is "light" ? "light" : "dark";
		Backdrop = Backdrop is "mica" or "acrylic" or "clear" ? Backdrop : "none";
		TabOverflow = TabOverflow is "rows" ? "rows" : "menu";
		Opacity = Math.Clamp(Opacity, 0, 100);
		Diffuse = Math.Round(Math.Clamp(Diffuse, 0, 1), 1);
		FontSize = Math.Clamp(FontSize, 8, 32);
		MaxOutputLines = Math.Clamp(MaxOutputLines, 100, 100_000);
		HistorySize = Math.Clamp(HistorySize, 0, 10_000);
		AutoSleepMinutes = Math.Clamp(AutoSleepMinutes, 0, 10_080);

		if (string.IsNullOrWhiteSpace(FontFamily)) {
			FontFamily = new GuiSettings().FontFamily;
		}

		return this;
	}
}

// Everything restored between runs. Saved on exit, and from File > Save layout.
internal sealed class GuiState {
	public WindowPlacement Window { get; set; } = new();

	// The docking arrangement: which panels sit where, by ContentId.
	public DockLayoutState? Layout { get; set; }

	// One entry per open panel; ContentId ties it to its spot in Layout.
	public List<PanelState> Panels { get; set; } = [];

	public string? ExplorerPath { get; set; }

	// What hot-loaded panels save (IPanelHost.SaveState): JSON by key, so
	// the GUI never holds a panel's own types. "folders": the Folders
	// panel's bookmarks, filters and View menu; "files": the Files panel's
	// depth and folded types.
	public Dictionary<string, JsonElement> PanelData { get; set; } = [];

	// Before the Folders and Files panels were hot-loaded, their state was
	// kept here. Read once into PanelData (MovePanelData), then dropped.
	public List<string>? Bookmarks { get; set; }

	public ExplorerViewState? Explorer { get; set; }

	public void MovePanelData() {
		if (Explorer is null && Bookmarks is null) {
			return;
		}

		var explorer = Explorer ?? new ExplorerViewState();
		var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

		PanelData.TryAdd("folders", JsonSerializer.SerializeToElement(new {
			Bookmarks = Bookmarks ?? [],
			explorer.ShowFiles,
			explorer.FiltersOnly,
			explorer.ActiveFilter,
			explorer.ActiveFilterVisible,
			explorer.Filters
		}, options));

		PanelData.TryAdd("files", JsonSerializer.SerializeToElement(new {
			Depth = explorer.FilesDepth,
			explorer.CollapsedTypes
		}, options));

		Explorer = null;
		Bookmarks = null;
	}
}

internal sealed class ExplorerViewState {
	// List files under each folder, not just folders.
	public bool ShowFiles { get; set; }

	// With any filter shown, hide Bookmarks / Home / This PC.
	public bool FiltersOnly { get; set; }

	// The "active folder" filter: follows the current folder of the
	// Send-to command window. Present in the list / shown in the tree.
	public bool ActiveFilter { get; set; }
	public bool ActiveFilterVisible { get; set; } = true;

	public List<FolderFilterState> Filters { get; set; } = [];

	// The Files panel: how deep below the selected folder to list
	// (0 = just its contents, -1 = every subfolder).
	public int FilesDepth { get; set; }

	// File types folded into one line in the Files panel (".cab", "" for
	// no extension), lower case.
	public List<string> CollapsedTypes { get; set; } = [];
}

internal sealed class FolderFilterState {
	public string Path { get; set; } = "";

	// Unticked filters stay in the list but out of the tree.
	public bool Visible { get; set; } = true;
}

internal sealed class WindowPlacement {
	public double Width { get; set; } = 1280;
	public double Height { get; set; } = 800;
}

internal sealed class PanelState {
	public string ContentId { get; set; } = "";
	public string Kind { get; set; } = "";
	public string? Title { get; set; }

	// Command windows: where the session was, and what was typed.
	public string? Folder { get; set; }
	public string? Layer { get; set; }
	public List<string> History { get; set; } = [];

	// Service views: which view, and which command window's Shell owns it.
	public string? ViewId { get; set; }
	public string? OwnerId { get; set; }

	// A document panel (the Text editor...): the file it was opened for.
	public string? DocumentPath { get; set; }
}

// Serialized form of the docking tree (see Gui.Docking.cs).
internal sealed class DockLayoutState {
	public DockNodeState? Root { get; set; }
	public List<FloatingState> Floating { get; set; } = [];
}

internal sealed class DockNodeState {
	// "split" or "tabs".
	public string Kind { get; set; } = "tabs";

	// Splits.
	public bool Horizontal { get; set; }
	public List<double> Sizes { get; set; } = [];
	public List<DockNodeState> Children { get; set; } = [];

	// Tab groups: panel ContentIds in tab order.
	public List<string> Panels { get; set; } = [];
	public int Selected { get; set; }

	// Stacked tabs (layered as one): each stack's tabs, by their place in
	// Panels, and its front tab. Null when there are none.
	public List<TabStackState>? Stacks { get; set; }
}

internal sealed class TabStackState {
	public List<int> Members { get; set; } = [];
	public int Front { get; set; }
	public string? Name { get; set; }
	public bool Open { get; set; }

	// The group's own icon (hex code point) and colour (#RRGGBB); null = the default.
	public string? Icon { get; set; }
	public string? Color { get; set; }
}

internal sealed class FloatingState {
	public DockNodeState? Root { get; set; }
	public double Width { get; set; } = 640;
	public double Height { get; set; } = 480;
}

internal static class GuiStore {
	// %AppData%\Alexander\Gui on Windows, ~/.config/Alexander/Gui on Linux,
	// ~/Library/Application Support/Alexander/Gui on macOS.
	public static readonly string Folder = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
		"Alexander",
		"Gui");

	public static string SettingsFile => Path.Combine(Folder, "settings.json");
	public static string StateFile => Path.Combine(Folder, "state.json");
	public static string StyleFile => Path.Combine(Folder, "theme.json");

	// Comments and trailing commas: theme.json is edited by hand.
	internal static JsonSerializerOptions JsonOptions => Json;

	private static readonly JsonSerializerOptions Json = new() {
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true
	};

	private const string StyleHeader = """
		// Alexander GUI theme: sizes, spacing and colors of the Folders and Files
		// panels. Saved changes apply at once while the GUI is running.
		//   Paddings: "4" (all sides), "4,2" (horizontal, vertical) or "l,t,r,b".
		//   Colors under "dark" / "light": "#RRGGBB" or "#RRGGBBAA" for
		//   background, surface, border, text, mutedText, accent, danger, success -
		//   and panelSystem, panelApplication, panelAutomation: the tab icon colours of
		//   the panel groups (blue, grey and purple unless set here).
		//   followWindowsTextSize: false ignores Windows' Accessibility > Text size,
		//   which otherwise enlarges every font size here.
		// Delete this file to get the defaults back.

		""";

	// Startup only, before any window exists - nothing to block yet.
	public static GuiSettings LoadSettings() {
		return Load<GuiSettings>(SettingsFile).Normalize();
	}

	// Startup only. Writes the defaults on first run so there's a file to
	// edit. Returns the text read, so the watcher can skip it unchanged.
	public static (GuiStyle Style, string Text) LoadStyle() {
		try {
			if (!File.Exists(StyleFile)) {
				EnsureFolder();
				File.WriteAllText(StyleFile, StyleHeader + JsonSerializer.Serialize(new GuiStyle(), Json) + Environment.NewLine);
			}

			var text = File.ReadAllText(StyleFile);

			if (TryParseStyle(text, out var style, out var error)) {
				return (style, text);
			}

			Diagnostics.Report("theme.json not applied", new FormatException(error));
			return (new GuiStyle().Normalize(), text);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return (new GuiStyle().Normalize(), "");
		}
	}

	public static bool TryParseStyle(string text, out GuiStyle style, out string error) {
		try {
			style = (JsonSerializer.Deserialize<GuiStyle>(text, Json) ?? new GuiStyle()).Normalize();
			error = "";
			return true;
		}
		catch (JsonException exception) {
			style = new GuiStyle().Normalize();
			error = exception.Message;
			return false;
		}
	}

	public static GuiState LoadState() {
		return Load<GuiState>(StateFile);
	}

	public static Task SaveSettingsAsync(GuiSettings settings) {
		return SaveAsync(SettingsFile, JsonSerializer.Serialize(settings, Json));
	}

	// Serialized now, on the caller's thread, so later changes to the live
	// object can't race the write.
	public static Task SaveStateAsync(GuiState state) {
		return SaveAsync(StateFile, JsonSerializer.Serialize(state, Json));
	}

	public static void EnsureFolder() {
		Directory.CreateDirectory(Folder);
	}

	private static T Load<T>(string path) where T : new() {
		try {
			return File.Exists(path)
				? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? new T()
				: new T();
		}
		catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) {
			// A damaged file shouldn't stop the GUI from starting.
			return new T();
		}
	}

	// Write-then-rename, so a crash mid-save never leaves a half file.
	private static async Task SaveAsync(string path, string text) {
		await Task.Run(EnsureFolder);
		var temporary = path + ".tmp";
		await File.WriteAllTextAsync(temporary, text);
		File.Move(temporary, path, overwrite: true);
	}
}
