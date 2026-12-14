using System.Security.Cryptography;
using System.Text;

namespace Alexander.Panels.Commands;

/// <include file="Docs/Commands.xml" path="docs/member[@name='PackageFingerprint']/*" />
public static class PackageFingerprint {
	private static readonly string[] Extensions = [".cs", ".xaml", ".csproj", ".props", ".xml", ".json", ".resx"];
	private static readonly string[] SkippedFolders = ["bin", "obj", ".vs", ".git"];

	public static string Of(string folder, IEnumerable<string>? shared = null) {
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

		foreach (var root in new[] { folder }.Concat(shared ?? [])) {
			Add(hash, root);
		}

		return Convert.ToHexString(hash.GetHashAndReset())[..12].ToLowerInvariant();
	}

	private static void Add(IncrementalHash hash, string root) {
		var full = Path.GetFullPath(root);
		hash.AppendData(Encoding.UTF8.GetBytes("root:" + Path.GetFileName(full.TrimEnd('\\', '/')).ToLowerInvariant() + "\0"));

		if (!Directory.Exists(full)) {
			hash.AppendData("missing\0"u8);
			return;
		}

		foreach (var file in Files(full).OrderBy(path => path, StringComparer.OrdinalIgnoreCase)) {
			hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(full, file).Replace('\\', '/').ToLowerInvariant() + "\0"));

			try {
				using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				var buffer = new byte[81920];
				int read;

				while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
					hash.AppendData(buffer.AsSpan(0, read));
				}
			}
			catch (IOException) {
				hash.AppendData("unreadable"u8);
			}

			hash.AppendData("\0"u8);
		}
	}

	private static IEnumerable<string> Files(string folder) {
		foreach (var file in Directory.EnumerateFiles(folder)) {
			if (Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) {
				yield return file;
			}
		}

		foreach (var child in Directory.EnumerateDirectories(folder)) {
			if (SkippedFolders.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase)) {
				continue;
			}

			foreach (var file in Files(child)) {
				yield return file;
			}
		}
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PackageSource']/*" />
public sealed record PackageSource(string Id, string Folder, IReadOnlyList<string>? Shared = null);

/// <include file="Docs/Commands.xml" path="docs/member[@name='PackageState']/*" />
public enum PackageState {
	NotLoaded,
	Current,
	Outdated
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PackageVersionStatus']/*" />
public sealed record PackageVersionStatus(string Id, string? Loaded, string Disk, PackageState State, int Generation);

/// <include file="Docs/Commands.xml" path="docs/member[@name='PackageVersions']/*" />
public sealed class PackageVersions {
	private readonly Dictionary<string, (string Fingerprint, int Generation)> loaded = new(StringComparer.OrdinalIgnoreCase);
	private readonly object gate = new();

	public void Loaded(string id, string fingerprint) {
		lock (gate) {
			loaded[id] = (fingerprint, loaded.TryGetValue(id, out var previous) ? previous.Generation + 1 : 1);
		}
	}

	public void Unloaded(string id) {
		lock (gate) {
			loaded.Remove(id);
		}
	}

	public PackageVersionStatus Check(PackageSource source) {
		var disk = PackageFingerprint.Of(source.Folder, source.Shared);

		lock (gate) {
			if (!loaded.TryGetValue(source.Id, out var running)) {
				return new PackageVersionStatus(source.Id, null, disk, PackageState.NotLoaded, 0);
			}

			var state = string.Equals(running.Fingerprint, disk, StringComparison.Ordinal) ? PackageState.Current : PackageState.Outdated;
			return new PackageVersionStatus(source.Id, running.Fingerprint, disk, state, running.Generation);
		}
	}

	public IReadOnlyList<PackageVersionStatus> Check(IEnumerable<PackageSource> sources) {
		return sources.Select(Check).ToArray();
	}

	public IReadOnlyList<string> Pending(IEnumerable<PackageSource> sources) {
		return Check(sources).Where(status => status.State != PackageState.Current).Select(status => status.Id).ToArray();
	}
}
