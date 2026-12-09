using System.Text.Json;

using Microsoft.UI;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Workers;

// A worker's state, as its colour shows it.
public enum WorkerLook {
	Normal,
	Selected,
	Paused,
	Playing,
	Error
}

// The state colours of the Workers panels - the "workers" section of the
// GUI's theme.json (View > Edit theme file), followed while the GUI runs:
//
//   "workers": { "normal": "#00000000", "selected": "#6A3FA0",
//                "paused": "#D97706", "playing": "#0E8A86", "error": "#A0A0A0" }
//
// "#RRGGBB" or "#AARRGGBB"; a missing or bad one keeps its default. Text on
// each is black or white, whichever reads better - except on a colour that
// is (nearly) clear, like "normal" by default: the Workers list's idle rows
// show the panel's own background through, with the theme's text colour
// (IsClear). One per panel (Dispose it): a watcher left behind would keep an
// old panels generation loaded.
public sealed class WorkerColors : IDisposable {
	public static readonly IReadOnlyDictionary<WorkerLook, string> Defaults = new Dictionary<WorkerLook, string> {
		[WorkerLook.Normal] = "#00000000",  // clear (it was dark grey, #2D2D30)
		[WorkerLook.Selected] = "#6A3FA0",  // purple
		[WorkerLook.Paused] = "#D97706",    // orange
		[WorkerLook.Playing] = "#0E8A86",   // teal
		[WorkerLook.Error] = "#A0A0A0"      // grey
	};

	private static readonly JsonDocumentOptions Options = new() {
		CommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true
	};

	private readonly Dictionary<WorkerLook, Windows.UI.Color> colors = [];
	private readonly FileSystemWatcher? watcher;
	private readonly Microsoft.UI.Dispatching.DispatcherQueue queue;
	private int version;

	public WorkerColors(Microsoft.UI.Dispatching.DispatcherQueue queue) {
		this.queue = queue;
		Load();

		var folder = Path.GetDirectoryName(ThemeFile)!;

		if (Directory.Exists(folder)) {
			watcher = new FileSystemWatcher(folder, Path.GetFileName(ThemeFile)) {
				NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
			};

			watcher.Changed += (_, _) => Reload();
			watcher.Created += (_, _) => Reload();
			watcher.Renamed += (_, _) => Reload();
			watcher.EnableRaisingEvents = true;
		}
	}

	// %AppData%\Alexander\Gui\theme.json - the GUI's own style file.
	public static string ThemeFile => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "Gui", "theme.json");

	// The colours changed (UI thread).
	public event Action? Changed;

	public Brush Background(WorkerLook look) {
		return new SolidColorBrush(colors[look]);
	}

	// The colour itself (with its alpha).
	public Windows.UI.Color Color(WorkerLook look) {
		return colors[look];
	}

	// Nearly clear: nothing is drawn behind the row, so the panel's own text colour is used on it.
	public bool IsClear(WorkerLook look) {
		return colors[look].A < 0x40;
	}

	// Black on light colours, white on dark ones.
	public Brush Text(WorkerLook look) {
		return new SolidColorBrush(IsLight(look) ? Colors.Black : Colors.White);
	}

	// Whether the colour is light enough to want dark text and light-theme
	// controls on it (a white "error", say).
	public bool IsLight(WorkerLook look) {
		return IsLight(colors[look]);
	}

	public static bool IsLight(Windows.UI.Color color) {
		var luminance = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255;
		return luminance > 0.55;
	}

	public void Dispose() {
		watcher?.Dispose();
	}

	// Editors save in bursts: settle, then read once.
	private async void Reload() {
		var mine = Interlocked.Increment(ref version);
		await Task.Delay(200);

		if (mine == Volatile.Read(ref version)) {
			queue.TryEnqueue(() => {
				Load();
				Changed?.Invoke();
			});
		}
	}

	private void Load() {
		var loaded = Defaults.ToDictionary(pair => pair.Key, pair => Parse(pair.Value)!.Value);

		try {
			if (File.Exists(ThemeFile)) {
				using var document = JsonDocument.Parse(File.ReadAllText(ThemeFile), Options);

				var section = document.RootElement.EnumerateObject()
					.FirstOrDefault(property => property.Name.Equals("workers", StringComparison.OrdinalIgnoreCase));

				if (section.Value.ValueKind == JsonValueKind.Object) {
					foreach (var property in section.Value.EnumerateObject()) {
						if (Enum.TryParse<WorkerLook>(property.Name, ignoreCase: true, out var look)
							&& property.Value.ValueKind == JsonValueKind.String
							&& Parse(property.Value.GetString()) is { } color) {
							loaded[look] = color;
						}
					}
				}
			}
		}
		catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) {
			// Mid-save or broken: keep what was read before (the defaults at first).
			if (colors.Count > 0) {
				return;
			}
		}

		foreach (var (look, color) in loaded) {
			colors[look] = color;
		}
	}

	// "#RRGGBB" / "#AARRGGBB" (the # is optional); null when it isn't one.
	internal static Windows.UI.Color? Parse(string? hex) {
		var text = hex?.Trim().TrimStart('#') ?? "";

		if (text.Length is not (6 or 8) || !uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var value)) {
			return null;
		}

		if (text.Length == 6) {
			value |= 0xFF000000;
		}

		return Windows.UI.Color.FromArgb((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value);
	}
}
