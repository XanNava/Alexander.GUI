using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.Panels.Commands;

/// <include file="Docs/Commands.xml" path="docs/member[@name='PackageLayout']/*" />
public sealed record PackageLayout(string Name, string Folder, string? GuiProject, string? CommandsProject, IReadOnlyList<string> PanelIds) {
	public const string GuiFramework = "net10.0-desktop";
	public const string CommandsFramework = "net10.0";

	public string? GuiFolder {
		get {
			return GuiProject is null ? null : Path.GetDirectoryName(GuiProject);
		}
	}

	public string? CommandsFolder {
		get {
			return CommandsProject is null ? null : Path.GetDirectoryName(CommandsProject);
		}
	}

	public string? GuiOutput {
		get {
			return GuiProject is null ? null : Path.Combine(GuiFolder!, "bin", "Debug", GuiFramework, Path.GetFileNameWithoutExtension(GuiProject) + ".dll");
		}
	}

	public string? CommandsOutput {
		get {
			return CommandsProject is null ? null : Path.Combine(CommandsFolder!, "bin", "Debug", CommandsFramework, Path.GetFileNameWithoutExtension(CommandsProject) + ".dll");
		}
	}

	public string? ProjectOf(PackagePart part) {
		return part == PackagePart.Gui ? GuiProject : CommandsProject;
	}

	public string? FolderOf(PackagePart part) {
		return part == PackagePart.Gui ? GuiFolder : CommandsFolder;
	}

	public string? OutputOf(PackagePart part) {
		return part == PackagePart.Gui ? GuiOutput : CommandsOutput;
	}

	public string IdOf(PackagePart part) {
		return $"{Name}:{part.ToString().ToLowerInvariant()}";
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PackagePart']/*" />
public enum PackagePart {
	Commands,
	Gui
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PackageDiscovery']/*" />
public static partial class PackageDiscovery {
	private static readonly string[] SkippedFolders = ["Tests", "bin", "obj"];

	[GeneratedRegex("""\[Panel\(\s*"(?<id>[^"]+)"\s*,""")]
	private static partial Regex PanelAttribute();

	public static IReadOnlyList<PackageLayout> Find(string panelsFolder) {
		if (!Directory.Exists(panelsFolder)) {
			return [];
		}

		var found = new List<PackageLayout>();

		foreach (var folder in Directory.EnumerateDirectories(panelsFolder).OrderBy(path => path, StringComparer.OrdinalIgnoreCase)) {
			var name = Path.GetFileName(folder);

			if (SkippedFolders.Contains(name, StringComparer.OrdinalIgnoreCase)) {
				continue;
			}

			var gui = ProjectIn(Path.Combine(folder, "Gui"));
			var commands = ProjectIn(Path.Combine(folder, "Commands"));

			if (gui is null && commands is null) {
				continue;
			}

			found.Add(new PackageLayout(name, folder, gui, commands, gui is null ? [] : PanelIdsIn(Path.GetDirectoryName(gui)!)));
		}

		return found;
	}

	private static string? ProjectIn(string folder) {
		return Directory.Exists(folder)
			? Directory.EnumerateFiles(folder, "*.csproj").OrderBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
			: null;
	}

	private static IReadOnlyList<string> PanelIdsIn(string folder) {
		var ids = new List<string>();

		foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)) {
			var relative = Path.GetRelativePath(folder, file);

			if (relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
				continue;
			}

			try {
				ids.AddRange(PanelAttribute().Matches(File.ReadAllText(file)).Select(match => match.Groups["id"].Value));
			}
			catch (IOException) {
			}
		}

		return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PackageStamp']/*" />
public sealed record PackageStamp(string Fingerprint, DateTimeOffset Built) {
	public static string PathOf(PackageLayout layout, PackagePart part) {
		return Path.Combine(layout.Folder, "bin", part.ToString().ToLowerInvariant() + ".stamp");
	}

	public static PackageStamp? Read(PackageLayout layout, PackagePart part) {
		try {
			var path = PathOf(layout, part);
			return File.Exists(path) ? JsonSerializer.Deserialize<PackageStamp>(File.ReadAllText(path), ActionJson.Options) : null;
		}
		catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) {
			return null;
		}
	}

	public static void Write(PackageLayout layout, PackagePart part, string fingerprint) {
		var path = PathOf(layout, part);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		var temporary = path + ".tmp";
		File.WriteAllText(temporary, JsonSerializer.Serialize(new PackageStamp(fingerprint, DateTimeOffset.Now), ActionJson.Options));
		File.Move(temporary, path, overwrite: true);
	}
}
