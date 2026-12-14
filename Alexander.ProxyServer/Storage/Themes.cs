using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.ProxyServer;

// The themes a friend's page can wear. A theme is a folder of static files that WE ship with the page (web/themes/<id>/): never something a
// friend or any request supplies. The folder holds a manifest, theme.json:
//   { "id": "candy", "name": "Candy", "description": "...", "css": "theme.css", "js": "theme.js", "icon": "icon.html" }
// (css, js and icon are optional file names inside the folder.) A new theme is one new folder: the relay finds it by itself, nothing else lists it.
// The page loads the chosen theme's css and js next to its own; a friend's choice is only ever an id from this list.
public sealed record ThemeInfo(string Id, string Name, string Description, string? Css, string? Js, string? Icon);

public sealed partial class ThemeRegistry {
	public const string Default = "default";
	public const int MaxThemes = 24;

	private static readonly ThemeInfo Plain = new(Default, "Default", "The plain page.", null, null, null);

	[GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$", RegexOptions.CultureInvariant)]
	private static partial Regex FileShape();

	private readonly string? root;
	private readonly TimeSpan keep;
	private readonly object gate = new();
	private DateTimeOffset readAt = DateTimeOffset.MinValue;
	private IReadOnlyList<ThemeInfo> list = [Plain];

	public ThemeRegistry(string? webRoot, TimeSpan? keep = null) {
		root = webRoot;
		this.keep = keep ?? TimeSpan.FromSeconds(60);
	}

	// The installed themes, "default" first (it always exists, even when the folder is missing). Re-read from the disk at most once in a while.
	public IReadOnlyList<ThemeInfo> List(DateTimeOffset now) {
		lock (gate) {
			if (now - readAt >= keep) {
				list = Read();
				readAt = now;
			}

			return list;
		}
	}

	public bool Has(string? id, DateTimeOffset now) => id is not null && List(now).Any(theme => theme.Id == id);

	// The id to use for a page: the one asked for if it is installed, else the default.
	public string Resolve(string? id, DateTimeOffset now) => Has(id, now) ? id! : Default;

	private IReadOnlyList<ThemeInfo> Read() {
		var found = new List<ThemeInfo>();

		try {
			var folder = root is null ? null : Path.Combine(root, "themes");

			if (folder is not null && Directory.Exists(folder)) {
				foreach (var directory in Directory.EnumerateDirectories(folder).OrderBy(path => path, StringComparer.Ordinal).Take(MaxThemes)) {
					if (Load(directory) is { } theme && found.All(other => other.Id != theme.Id)) {
						found.Add(theme);
					}
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Unreadable folder: only the default.
		}

		if (found.All(theme => theme.Id != Default)) {
			found.Insert(0, Plain);
		}

		return [.. found.OrderBy(theme => theme.Id == Default ? 0 : 1).ThenBy(theme => theme.Id, StringComparer.Ordinal)];
	}

	private static ThemeInfo? Load(string directory) {
		var id = Path.GetFileName(directory);
		var manifest = Path.Combine(directory, "theme.json");

		if (!GuestRules.ValidTheme(id) || !File.Exists(manifest) || new FileInfo(manifest).Length > 8_000) {
			return null;
		}

		try {
			using var document = JsonDocument.Parse(File.ReadAllText(manifest));
			var item = document.RootElement;

			string Text(string field) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

			// A file name inside the folder, and only if it is really there (a name with a slash or a dot-dot never gets through).
			string? Asset(string field) => Text(field) is { Length: > 0 } name && FileShape().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal) && File.Exists(Path.Combine(directory, name)) ? name : null;

			if (Text("id") != id) {
				return null;
			}

			return new ThemeInfo(id, GuestRules.CleanText(Text("name"), 40) ?? id, GuestRules.CleanText(Text("description"), 160) ?? "", Asset("css"), Asset("js"), Asset("icon"));
		}
		catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException) {
			return null;
		}
	}
}
