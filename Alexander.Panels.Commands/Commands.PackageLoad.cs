using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;

namespace Alexander.Panels.Commands;

/// <include file="Docs/Commands.xml" path="docs/member[@name='BuildOutcome']/*" />
public sealed record BuildOutcome(bool Succeeded, string Errors);

/// <include file="Docs/Commands.xml" path="docs/member[@name='DotnetBuilder']/*" />
public sealed partial class DotnetBuilder(Action<ProcessStartInfo>? prepare = null, bool buildReferences = false) {
	[GeneratedRegex(@"\s*\[[^\]]+\.csproj[^\]]*\]$")]
	private static partial Regex ProjectTail();

	public async Task<BuildOutcome> BuildAsync(string project, string? framework, CancellationToken cancellationToken = default) {
		var folder = Path.GetDirectoryName(project)!;

		var start = new ProcessStartInfo("dotnet") {
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true,
			WorkingDirectory = folder
		};

		var arguments = new List<string> { "build", project, "-c", "Debug" };

		if (framework is not null) {
			arguments.AddRange(["-f", framework]);
		}

		if (!buildReferences) {
			arguments.Add("-p:BuildProjectReferences=false");
		}

		arguments.AddRange(["-nologo", "-v:q", "-clp:ErrorsOnly;NoSummary"]);

		foreach (var argument in arguments) {
			start.ArgumentList.Add(argument);
		}

		prepare?.Invoke(start);

		using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start dotnet.");
		var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
		var error = process.StandardError.ReadToEndAsync(cancellationToken);
		await process.WaitForExitAsync(cancellationToken);

		var lines = (await output + "\n" + await error)
			.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(line => ProjectTail().Replace(line, "").Replace(folder + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase))
			.Distinct()
			.ToList();

		var errors = lines.Where(line => line.Contains(": error ", StringComparison.Ordinal)).ToList();
		return new BuildOutcome(process.ExitCode == 0, string.Join('\n', (errors.Count > 0 ? errors : lines).Take(20)));
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PackageLoadContext']/*" />
public sealed class PackageLoadContext(string folder, Func<byte[], byte[]?, (byte[] Assembly, byte[]? Symbols)>? transform = null)
	: AssemblyLoadContext($"Package-{Guid.NewGuid():N}", isCollectible: true) {

	private static readonly string[] SharedPrefixes = ["Alexander.Gui.Abstractions", "Alexander.Panels.Commands", "Alexander.Contracts", "Uno", "Microsoft.", "System."];

	protected override Assembly? Load(AssemblyName assemblyName) {
		var name = assemblyName.Name ?? "";

		if (SharedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
			|| Default.Assemblies.Any(loaded => string.Equals(loaded.GetName().Name, name, StringComparison.OrdinalIgnoreCase))) {

			return null;
		}

		var path = Path.Combine(folder, name + ".dll");
		return File.Exists(path) ? Read(path, transformed: false) : null;
	}

	public Assembly LoadEntry(string path) {
		return Read(path, transformed: true);
	}

	private Assembly Read(string path, bool transformed) {
		var bytes = File.ReadAllBytes(path);
		var symbolsPath = Path.ChangeExtension(path, ".pdb");
		var symbols = File.Exists(symbolsPath) ? File.ReadAllBytes(symbolsPath) : null;

		if (transformed && transform is not null) {
			(bytes, symbols) = transform(bytes, symbols);
		}

		using var assembly = new MemoryStream(bytes);

		if (symbols is null) {
			return LoadFromStream(assembly);
		}

		using var symbolStream = new MemoryStream(symbols);
		return LoadFromStream(assembly, symbolStream);
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='LoadedCommands']/*" />
public sealed record LoadedCommands(PanelCommandApp App, PackageLoadContext Context);

/// <include file="Docs/Commands.xml" path="docs/member[@name='CommandAppLoader']/*" />
public static class CommandAppLoader {
	public static LoadedCommands Load(string dll) {
		var context = new PackageLoadContext(Path.GetDirectoryName(dll)!);

		try {
			var assembly = context.LoadEntry(dll);

			var type = assembly.GetTypes().FirstOrDefault(candidate => !candidate.IsAbstract
				&& typeof(PanelCommandApp).IsAssignableFrom(candidate)
				&& candidate.GetConstructor(Type.EmptyTypes) is not null)
				?? throw new InvalidOperationException($"{Path.GetFileName(dll)} has no command app: a class deriving from PanelCommandApp with a public constructor that takes nothing.");

			return new LoadedCommands((PanelCommandApp)Activator.CreateInstance(type)!, context);
		}
		catch {
			context.Unload();
			throw;
		}
	}
}
