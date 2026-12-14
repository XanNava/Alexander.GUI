using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;

using Alexander.Gui.Panels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

using G = Alexander.Graphics;
using PC = Alexander.Panels.Commands;

namespace Alexander.Gui;

// One panel the loaded Panels assembly offers: its [Panel] attribute,
// with the .xaml resolved to a full path in the project folder.
internal sealed record HotPanelInfo(string Id, string Title, string XamlPath, Type LogicType, bool IsTool, string Dock = "right", string? Below = null, bool Listed = true, IReadOnlyList<string>? Documents = null, int Icon = 0, PanelGroup Group = PanelGroup.Application);

// Hot-loaded panels (the Alexander.Gui.Panels project). Each is visuals
// (.xaml) plus functionality (a PanelLogic class), and both reload while
// the GUI runs, much as the Shell rebuilds Core:
//
//   * a saved .xaml is read straight from the project folder - no build -
//     and the panels showing it reload (XamlChanged);
//   * a saved .cs (or the .csproj) rebuilds the project with "dotnet build"
//     in the background, and the new assembly is loaded from bytes into a
//     fresh collectible load context (Reloaded). The previous context is
//     unloaded once nothing uses it. A failed build keeps the last good
//     panels running and reports the errors (StatusChanged).
//
// Watcher events and builds run off the UI thread; everything raised
// here arrives on it.
internal sealed partial class PanelCatalog : IDisposable {
	private readonly SemaphoreSlim buildGate = new(1, 1);
	private readonly ConcurrentDictionary<string, int> xamlVersions = new(StringComparer.OrdinalIgnoreCase);

	private IReadOnlyList<HotPanelInfo> legacyPanels = [];

	public IReadOnlyList<HotPanelInfo> Panels { get; private set; } = [];

	// What panels post for each other (ISharedValues); outlives reloads.
	public SharedValues Shared { get; } = new();

	private readonly string? project;
	private readonly string? folder;

	private readonly string? interfaceFolder;
	private readonly PackageCatalog packages;

	private FileSystemWatcher? watcher;
	private FileSystemWatcher? interfaceWatcher;
	private FileSystemWatcher? guiWatcher;
	private string? restartProblem;   // why the GUI can't restart for the interface change yet
	private PanelsLoadContext? context;
	private int sourceVersion;
	private bool disposed;

	public PanelCatalog(string? projectPath) {
		if (projectPath is { Length: > 0 } && File.Exists(projectPath)) {
			project = Path.GetFullPath(projectPath);
			folder = Path.GetDirectoryName(project);

			// Abstractions (the shared panel interface) sits beside Panels.
			var abstractions = Path.GetFullPath(Path.Combine(folder!, "..", "Alexander.Gui.Abstractions"));
			interfaceFolder = Directory.Exists(abstractions) ? abstractions : null;
		}

		// Panel packages (Panels\<Name>\Commands and \Gui) sit beside the panels project too.
		packages = new PackageCatalog(
			folder is null ? null : Path.GetFullPath(Path.Combine(folder, "..", "Panels")),
			interfaceFolder,
			folder is null ? null : Path.GetFullPath(Path.Combine(folder, "..", "Alexander.Panels.Commands")),
			buildGate,
			() => InterfaceChangedSinceStart() is not null);

		packages.PanelsChanged += OnPackagePanelsChanged;
		packages.StatusChanged += () => StatusChanged?.Invoke();
		packages.XamlChanged += path => XamlChanged?.Invoke(path);
		packages.ActionLogged += record => ActionLogged?.Invoke(record);
	}

	// Packages loaded or reloaded: the panel ids they offered before or offer now (UI thread).
	public event Action<IReadOnlyCollection<string>>? PackagesChanged;

	// A command of a panel package ran (UI thread), from the GUI, a terminal or an exe.
	public event Action<PC.PanelActionRecord>? ActionLogged;

	public bool IsPackagePanel(string id) {
		return packages.Owns(id);
	}

	public bool BuildingFor(string id) {
		return packages.Owns(id) ? packages.BuildingFor(id) : IsBuilding;
	}

	public string? ErrorFor(string id) {
		return packages.Owns(id) ? packages.ErrorFor(id) : Error;
	}

	public bool OwnsAction(string id, PC.PanelActionRecord record) {
		return packages.OwnsAction(id, record);
	}

	public IPanelCommands? CommandsFor(string id) {
		return packages.CommandsFor(id);
	}

	public void Register(HotPanel panel) {
		packages.Register(panel);
	}

	public void Unregister(HotPanel panel) {
		packages.Unregister(panel);
	}

	// Which package parts are current, outdated or not loaded, for the state snapshot.
	public IReadOnlyList<PackageReport> PackageReports() {
		return packages.Report();
	}

	public string? PackageWeaveSummary(string id) {
		return packages.WeaveSummaryFor(id);
	}

	private void OnPackagePanelsChanged(IReadOnlyCollection<string> ids) {
		RefreshPanels();
		PackagesChanged?.Invoke(ids);
	}

	// A package's panel wins over a panel of the same id in the panels project.
	private void RefreshPanels() {
		Panels = packages.Panels.Concat(legacyPanels.Where(panel => !packages.Owns(panel.Id))).ToList();
	}

	// The shared panel interface was saved after this GUI loaded it, so no
	// hot build can match it until the GUI is rebuilt and restarted (UI
	// thread). Raised on every attempt to rebuild while that's so.
	public event Action<InterfaceChange>? InterfaceChanged;

	// A path in the panels project, as [Panel].Xaml and LoadVisual give it.
	public string Resolve(string relative) {
		if (folder is null) {
			throw new InvalidOperationException("The panels project wasn't found.");
		}

		return Path.GetFullPath(Path.Combine(folder, relative));
	}

	// The same for a panel's own visuals: a package's panel reads them from its Gui folder.
	public string Resolve(string panelId, string relative) {
		return packages.ResolveVisual(panelId, relative) ?? Resolve(relative);
	}

	public bool IsBuilding { get; private set; }

	// What loading the current panels did to their input hooks (PanelWeaver); null before the first load.
	public string? WeaveSummary { get; private set; }

	// Why the current panels may be stale or missing; null when all's well.
	public string? Error { get; private set; }

	// A new generation of panel logic loaded (UI thread).
	public event Action? Reloaded;

	// Building started or finished, or Error changed (UI thread).
	public event Action? StatusChanged;

	// A .xaml in the project was saved (UI thread). Full path.
	public event Action<string>? XamlChanged;

	public HotPanelInfo? Find(string id) {
		return Panels.FirstOrDefault(panel => string.Equals(panel.Id, id, StringComparison.OrdinalIgnoreCase));
	}

	// The registry of document services: the panel that declared the file's
	// extension in [Panel(Documents = ".txt;.log")] - an exact extension wins
	// over "*" (any file). Read from the panels as they load, so it's hot.
	public HotPanelInfo? FindDocumentHandler(string path) {
		var extension = Path.GetExtension(path);

		return Panels.FirstOrDefault(panel => panel.Documents?.Any(known => string.Equals(known, extension, StringComparison.OrdinalIgnoreCase)) == true)
			?? Panels.FirstOrDefault(panel => panel.Documents?.Contains("*") == true);
	}

	// UI thread. Loads the last build at once, and rebuilds in the
	// background if the sources have changed since.
	public void Start() {
		if (project is null || folder is null) {
			Error = $"The panels project wasn't found ({BuildDefaults.PanelsProject ?? "not set"}). It's set in Directory.Build.props (AlexanderPanelsProject).";
			StatusChanged?.Invoke();
			return;
		}

		watcher = new FileSystemWatcher(folder) {
			IncludeSubdirectories = true,
			NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
		};

		watcher.Changed += OnFileEvent;
		watcher.Created += OnFileEvent;
		watcher.Renamed += OnFileEvent;
		watcher.Deleted += OnFileEvent;
		watcher.EnableRaisingEvents = true;

		// Saving the interface goes the same way as saving a panel: the
		// rebuild notices it changed and says so (InterfaceChanged).
		if (interfaceFolder is not null) {
			interfaceWatcher = new FileSystemWatcher(interfaceFolder) {
				IncludeSubdirectories = true,
				NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
			};

			interfaceWatcher.Changed += OnInterfaceFileEvent;
			interfaceWatcher.Created += OnInterfaceFileEvent;
			interfaceWatcher.Renamed += OnInterfaceFileEvent;
			interfaceWatcher.Deleted += OnInterfaceFileEvent;
			interfaceWatcher.EnableRaisingEvents = true;
		}

		// An interface change usually comes with a change to the GUI's side
		// of it (PanelHost), so while one is waiting, saving the GUI's own
		// sources tries the restart again too.
		var gui = Path.GetFullPath(Path.Combine(folder, "..", "Alexander.Gui"));

		if (Directory.Exists(gui)) {
			guiWatcher = new FileSystemWatcher(gui) {
				IncludeSubdirectories = true,
				NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
			};

			guiWatcher.Changed += OnGuiFileEvent;
			guiWatcher.Created += OnGuiFileEvent;
			guiWatcher.Renamed += OnGuiFileEvent;
			guiWatcher.Deleted += OnGuiFileEvent;
			guiWatcher.EnableRaisingEvents = true;
		}

		var output = OutputPath();

		if (File.Exists(output)) {
			Load(output);
		}

		if (!File.Exists(output) || SourcesNewerThan(output) || InterfaceChangedSinceStart() is not null) {
			RebuildAsync().Forget("Building panels");
		}

		packages.Start();
	}

	// View > Panels > Rebuild panels: the panels project, and every panel package.
	public async Task RebuildAllAsync() {
		await RebuildAsync();
		await packages.RefreshAllAsync(force: true);
	}

	// Safe from any thread; builds queue up one at a time.
	public async Task RebuildAsync() {
		if (project is null) {
			return;
		}

		await buildGate.WaitAsync();

		try {
			UiThread.Post(() => {
				IsBuilding = true;
				StatusChanged?.Invoke();
			});

			// Panels compile against the Abstractions this GUI has loaded; once
			// its sources move on, no hot build can match it - say so plainly
			// instead of showing whatever compiler error that causes.
			if (InterfaceChangedSinceStart() is { } changed) {
				UiThread.Post(() => {
					IsBuilding = false;
					Error = InterfaceMessage(changed);
					StatusChanged?.Invoke();
					InterfaceChanged?.Invoke(changed);
				});

				return;
			}

			var (succeeded, errors) = await Task.Run(async () => {
				var built = await BuildAsync();

				// The weave of the new build (PanelWeaver) takes half a second: done here, off the UI
				// thread, so the load that follows finds it ready.
				if (built.Succeeded && PanelWeaver.Enabled) {
					try {
						PanelWeaver.Prepare(OutputPath(), [Path.GetDirectoryName(OutputPath())!, AppContext.BaseDirectory]);
					}
					catch (Exception exception) when (exception is not OutOfMemoryException) {
						// The load weaves it again, and says what went wrong.
					}
				}

				return built;
			});

			UiThread.Post(() => {
				IsBuilding = false;

				if (succeeded) {
					Load(OutputPath());
				} else {
					Error = Panels.Count > 0
						? $"Panel logic failed to build - the last good version is still running.\n{errors}"
						: $"Panel logic failed to build.\n{errors}";
				}

				StatusChanged?.Invoke();
			});
		}
		finally {
			buildGate.Release();
		}
	}

	// Work that mustn't overlap a panel build (both write Panels' obj
	// folder): the GUI's trial build before a restart.
	public async Task<T> WhileNotBuildingAsync<T>(Func<Task<T>> work) {
		await buildGate.WaitAsync();

		try {
			return await work();
		}
		finally {
			buildGate.Release();
		}
	}

	// UI thread. Why the restart for the interface change is held back (its
	// trial build failed), or null; shown on the panels until it builds.
	public void SetRestartProblem(string? problem) {
		restartProblem = problem;

		if (InterfaceChangedSinceStart() is { } changed) {
			Error = InterfaceMessage(changed);
			StatusChanged?.Invoke();
		}
	}

	private string InterfaceMessage(InterfaceChange changed) {
		var text = $"The shared panel interface changed after the GUI started ({changed.File}). "
			+ "The GUI has to be rebuilt and restarted to load it - View > Panels > Rebuild and restart GUI."
			+ (Panels.Count > 0 ? " The last good version is still running." : "");

		return restartProblem is null
			? text
			: $"{text}\n\nIt won't restart until the GUI builds - saving a fix tries again:\n{restartProblem}";
	}

	public void Dispose() {
		disposed = true;
		watcher?.Dispose();
		interfaceWatcher?.Dispose();
		guiWatcher?.Dispose();
		packages.Dispose();
	}

	private void OnGuiFileEvent(object sender, FileSystemEventArgs e) {
		var relative = Path.GetRelativePath(((FileSystemWatcher)sender).Path, e.FullPath);
		var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];

		if (disposed || first.Equals("bin", StringComparison.OrdinalIgnoreCase) || first.Equals("obj", StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		var extension = Path.GetExtension(e.FullPath);

		if ((extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) || extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
			&& InterfaceChangedSinceStart() is not null) {
			SourceSavedAsync().Forget("Checking the GUI restart");
		}
	}

	private void OnInterfaceFileEvent(object sender, FileSystemEventArgs e) {
		var relative = Path.GetRelativePath(interfaceFolder!, e.FullPath);
		var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];

		if (disposed || first.Equals("bin", StringComparison.OrdinalIgnoreCase) || first.Equals("obj", StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		var extension = Path.GetExtension(e.FullPath);

		if (extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) || extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)) {
			SourceSavedAsync().Forget("Rebuilding panels");
		}
	}

	// --- watching ----------------------------------------------------------

	private void OnFileEvent(object sender, FileSystemEventArgs e) {
		if (disposed || IsBuildOutput(e.FullPath)) {
			return;
		}

		var extension = Path.GetExtension(e.FullPath);

		if (extension.Equals(".xaml", StringComparison.OrdinalIgnoreCase)) {
			XamlSavedAsync(e.FullPath).Forget("Reloading panel visuals");
		} else if (extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) || extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)) {
			SourceSavedAsync().Forget("Rebuilding panels");
		}
	}

	// Editors save in bursts (write, rename, touch): wait for it to settle.
	private async Task XamlSavedAsync(string path) {
		var version = xamlVersions.AddOrUpdate(path, 1, (_, current) => current + 1);
		await Task.Delay(150);

		if (xamlVersions.TryGetValue(path, out var latest) && latest == version) {
			UiThread.Post(() => XamlChanged?.Invoke(Path.GetFullPath(path)));
		}
	}

	// Saving several files at once is one rebuild.
	private async Task SourceSavedAsync() {
		var version = Interlocked.Increment(ref sourceVersion);
		await Task.Delay(500);

		if (version == Volatile.Read(ref sourceVersion)) {
			await RebuildAsync();
		}
	}

	private bool IsBuildOutput(string path) {
		var relative = Path.GetRelativePath(folder!, path);
		var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
		return first.Equals("bin", StringComparison.OrdinalIgnoreCase) || first.Equals("obj", StringComparison.OrdinalIgnoreCase);
	}

	// --- building ------------------------------------------------------------

	private string OutputPath() {
		return Path.Combine(folder!, "bin", "Debug", "net10.0-desktop", Path.GetFileNameWithoutExtension(project) + ".dll");
	}

	private bool SourcesNewerThan(string output) {
		var built = File.GetLastWriteTimeUtc(output);

		return Directory
			.EnumerateFiles(folder!, "*.*", SearchOption.AllDirectories)
			.Where(path => !IsBuildOutput(path))
			.Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
			.Any(path => File.GetLastWriteTimeUtc(path) > built);
	}

	// The newest Abstractions source saved after the loaded Abstractions
	// assembly was built, or null.
	public InterfaceChange? InterfaceChangedSinceStart() {
		var loaded = typeof(PanelLogic).Assembly.Location;

		if (interfaceFolder is null || string.IsNullOrEmpty(loaded) || !File.Exists(loaded)) {
			return null;
		}

		var built = File.GetLastWriteTimeUtc(loaded);
		var separator = Path.DirectorySeparatorChar;

		return Directory
			.EnumerateFiles(interfaceFolder, "*.*", SearchOption.AllDirectories)
			.Where(path => !path.Contains($"{separator}bin{separator}", StringComparison.OrdinalIgnoreCase)
				&& !path.Contains($"{separator}obj{separator}", StringComparison.OrdinalIgnoreCase))
			.Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
			.Select(path => new InterfaceChange(Path.GetFileName(path), File.GetLastWriteTimeUtc(path)))
			.Where(change => change.SavedUtc > built)
			.OrderByDescending(change => change.SavedUtc)
			.FirstOrDefault();
	}

	// Only this project: Abstractions is the GUI's own, already loaded and
	// in use, and isn't rebuilt while it runs.
	private async Task<(bool Succeeded, string Errors)> BuildAsync() {
		var start = new ProcessStartInfo("dotnet") {
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true,
			WorkingDirectory = folder
		};

		foreach (var argument in new[] {
			"build", project!, "-c", "Debug", "-f", "net10.0-desktop",
			"-p:BuildProjectReferences=false", "-nologo", "-v:q", "-clp:ErrorsOnly;NoSummary"
		}) {
			start.ArgumentList.Add(argument);
		}

		DotnetBuild.CleanEnvironment(start);

		using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start dotnet.");
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();
		await process.WaitForExitAsync();

		var lines = (await output + "\n" + await error)
			.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(Tidy)
			.Distinct()
			.ToList();

		// Just the errors, without MSBuild's summary - unless there are none
		// (a restore or SDK problem), when everything is worth seeing.
		var errors = lines.Where(line => line.Contains(": error ", StringComparison.Ordinal)).ToList();

		return (process.ExitCode == 0, string.Join('\n', (errors.Count > 0 ? errors : lines).Take(20)));
	}

	// "C:\...\Panels\Services\X.cs(12,5): error CS1002: ; expected [C:\...\csproj]"
	// becomes "Services\X.cs(12,5): error CS1002: ; expected".
	private string Tidy(string line) {
		line = Regex.Replace(line, @"\s*\[[^\]]+\.csproj[^\]]*\]$", "");
		return line.Replace(folder! + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
	}

	// --- loading ---------------------------------------------------------------

	// UI thread.
	private void Load(string output) {
		try {
			var next = new PanelsLoadContext(Path.GetDirectoryName(output)!);
			var assembly = next.LoadUnlocked(output);
			WeaveSummary = next.WeaveSummary;

			var panels = assembly.GetTypes()
				.Where(type => !type.IsAbstract && typeof(PanelLogic).IsAssignableFrom(type))
				.Select(type => (Type: type, Attribute: type.GetCustomAttribute<PanelAttribute>()))
				.Where(found => found.Attribute is not null)
				.Select(found => new HotPanelInfo(
					found.Attribute!.Id,
					found.Attribute.Title,
					Path.GetFullPath(Path.Combine(folder!, found.Attribute.Xaml)),
					found.Type,
					found.Attribute.IsTool,
					found.Attribute.Dock,
					found.Attribute.Below,
					found.Attribute.Listed,
					(found.Attribute.Documents ?? "").Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries),
					found.Attribute.Icon,
					found.Attribute.Group))
				.ToList();

			var previous = context;
			context = next;
			legacyPanels = panels;
			RefreshPanels();
			Error = null;

			// Values only the old generation's types could use; the new
			// panels post their own as they attach.
			Shared.DropCollectible();
			Reloaded?.Invoke();

			// Panels have swapped to the new types; the old ones go once
			// the last reference does.
			previous?.Unload();
		}
		catch (Exception exception) when (exception is IOException or BadImageFormatException or ReflectionTypeLoadException or FileLoadException or TypeLoadException) {
			Error = $"Couldn't load the panels: {exception.Message}";
		}
	}
}

// One generation of Alexander.Gui.Panels. Everything the GUI already has
// (Uno, Abstractions, the framework) is shared from the default context,
// so PanelLogic and the controls are the same types on both sides; only
// the panels' own assemblies load here. From bytes, so "dotnet build" can
// overwrite the files while they're in use.
internal sealed class PanelsLoadContext(string folder) : AssemblyLoadContext($"Panels-{Guid.NewGuid():N}", isCollectible: true) {
	protected override Assembly? Load(AssemblyName assemblyName) {
		var name = assemblyName.Name ?? "";

		if (Default.Assemblies.Any(loaded => string.Equals(loaded.GetName().Name, name, StringComparison.OrdinalIgnoreCase))
			|| name.StartsWith("Alexander.Gui.Abstractions", StringComparison.OrdinalIgnoreCase)
			|| name.StartsWith("Uno", StringComparison.OrdinalIgnoreCase)
			|| name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
			|| name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)) {

			return null;
		}

		var path = Path.Combine(folder, name + ".dll");
		return File.Exists(path) ? LoadUnlocked(path) : null;
	}

	// What was done to the panels' assembly as it loaded (PanelWeaver): shown in the state dump.
	public string? WeaveSummary { get; private set; }

	public Assembly LoadUnlocked(string path) {
		var bytes = File.ReadAllBytes(path);
		var symbolsPath = Path.ChangeExtension(path, ".pdb");
		var symbols = File.Exists(symbolsPath) ? File.ReadAllBytes(symbolsPath) : null;

		// The panels' own assembly gets its input hooks put through each panel's pipe (PanelWeaver,
		// PanelInputHooks). Any trouble: it loads as it was built.
		if (string.Equals(Path.GetFileNameWithoutExtension(path), PanelWeaver.PanelsAssembly, StringComparison.OrdinalIgnoreCase)) {
			if (!PanelWeaver.Enabled) {
				WeaveSummary = "off (no-weave in the GUI's folder)";
			} else {
				try {
					var woven = PanelWeaver.TakePrepared(path) ?? PanelWeaver.Weave(bytes, symbols, [folder, AppContext.BaseDirectory]);
					bytes = woven.Assembly;
					symbols = woven.Symbols;
					WeaveSummary = woven.ToString();
				}
				catch (Exception exception) when (exception is not OutOfMemoryException) {
					WeaveSummary = $"not woven: {exception.GetType().Name}: {exception.Message}";
					Diagnostics.Report("Routing the panels' input through the pipe", exception, quiet: true);
				}
			}
		}

		using var assembly = new MemoryStream(bytes);

		if (symbols is null) {
			return LoadFromStream(assembly);
		}

		using var symbolStream = new MemoryStream(symbols);
		return LoadFromStream(assembly, symbolStream);
	}
}

// What a panel's logic gets (IPanelHost). One per attached logic;
// disposing it drops every handler the logic added, so a replaced
// generation never hears another event.
internal sealed class PanelHost : IPanelHost, IDisposable {
	private readonly IWorkbench workbench;
	private readonly PanelCatalog catalog;
	private readonly HotPanel panel;
	private readonly ScopedSharedValues shared;
	private readonly PanelLoadingApi loading;
	private readonly PanelInputPipe input;
	private readonly PanelOutputApi? output;
	private readonly HashSet<string> visuals = new(StringComparer.OrdinalIgnoreCase);
	private IPanelCommands? commands;
	private bool disposed;

	public PanelHost(IWorkbench workbench, PanelCatalog catalog, HotPanel panel) {
		this.workbench = workbench;
		this.catalog = catalog;
		this.panel = panel;
		shared = new ScopedSharedValues(catalog.Shared, panel);
		loading = new PanelLoadingApi(panel.Gate);
		output = panel.OutputPane is { } pane ? new PanelOutputApi(pane) : null;

		// A handler that throws is this panel's problem: its status line, not the GUI.
		input = new PanelInputPipe(panel.Gate, exception => panel.Report($"{exception.GetType().Name}: {exception.Message}", isError: true));
		workbench.CommandPanelsChanged += OnCommandPanelsChanged;
	}

	public event Action? Changed;

	public ISharedValues Shared => shared;

	// Loading and user input: the panel's gate (what blocks it, and why) behind both.
	public IPanelLoading Loading => loading;

	public IPanelInput Input => input;

	// The panel's output log (its pane's, which outlives this logic), with what this logic added to it.
	public IPanelOutput Output => output is not null ? output : NoPanelOutput.Instance;

	// The commands of this panel's package; null for a panel of the panels project.
	public IPanelCommands? Commands => commands ??= catalog.CommandsFor(panel.Id);

	// Where the logic's hooks on its own elements go (PanelInputHooks).
	public IPanelInputHooks InputHooks => input;

	public ICommandSession? CommandSession => panel.Session;

	public void ShowPanel(string id) {
		workbench.ShowHotPanel(id);
	}

	public bool OpenDocument(string path) {
		return workbench.OpenDocument(path);
	}

	public string? DocumentPath => panel.DocumentPath;

	public FrameworkElement LoadVisual(string path) {
		var full = catalog.Resolve(panel.Id, path);
		visuals.Add(full);

		try {
			return XamlReader.Load(File.ReadAllText(full)) as FrameworkElement
				?? throw new InvalidOperationException("The root element isn't a FrameworkElement.");
		}
		catch (Exception exception) when (exception is not OutOfMemoryException and not InvalidOperationException) {
			throw new InvalidOperationException($"{Path.GetFileName(full)}: {exception.Message}", exception);
		}
	}

	// Whether saving path should reload this panel.
	public bool UsesVisual(string path) {
		return visuals.Contains(path);
	}

	public string? ActiveFolder =>
		workbench.ActiveCommandPanel?.Session.State?.Folder is { Length: > 0 } folder ? folder : null;

	public IReadOnlyList<ServiceWorker> ServiceWorkers =>
		workbench.ActiveCommandPanel?.Session.State?.Services?
			.Select(worker => new ServiceWorker(worker.Name, worker.Type, worker.Folder, worker.Status))
			.ToList() ?? [];

	public async Task RunCommandAsync(string command) {
		if (workbench.ActiveCommandPanel is { } target) {
			await target.RunAsync(command);
			return;
		}

		var created = workbench.OpenCommandWindow();
		await created.Ready;
		await created.RunAsync(command);
	}

	public void Report(string message, bool isError = false) {
		if (!disposed) {
			panel.Report(message, isError);
		}
	}

	public async Task<AiAnswer> AskAiAsync(string prompt, string? input, string? folder, CancellationToken cancellationToken) {
		if (workbench.ActiveCommandPanel is not { Session.IsReady: true } target) {
			throw new InvalidOperationException("Open a command window first: AI requests go through its Shell.");
		}

		var answer = await target.Session
			.AskAiAsync(prompt, input, folder ?? target.Session.State?.Folder ?? "")
			.WaitAsync(cancellationToken);

		return new AiAnswer(answer.Text, answer.ProfileId, answer.Model, answer.InputTokens, answer.OutputTokens, answer.Estimated, answer.Cost);
	}

	// A named Core call through the active command window's Shell: panels
	// reach any Core capability by name, so a new one needs no change here.
	public async Task<string?> CallAsync(string name, string? payloadJson, CancellationToken cancellationToken) {
		if (workbench.ActiveCommandPanel is not { Session.IsReady: true } target) {
			throw new InvalidOperationException("Open a command window first: calls go through its Shell.");
		}

		return await target.Session.CallAsync(name, payloadJson).WaitAsync(cancellationToken);
	}

	// --- command windows -------------------------------------------------------

	public IReadOnlyList<CommandWindow> CommandWindows =>
		workbench.CommandPanels
			.Select(window => new CommandWindow(
				window.ContentId,
				window.Title,
				window.Session.State?.Folder is { Length: > 0 } folder ? folder : null,
				window.Session.IsReady))
			.ToList();

	public string? ActiveCommandWindowId => workbench.ActiveCommandPanel?.ContentId;

	public string OpenCommandWindow(string? folder = null) {
		return workbench.OpenCommandWindow(folder).ContentId;
	}

	public void ActivateCommandWindow(string id) {
		if (FindWindow(id) is { } window) {
			workbench.Activate(window);
		}
	}

	public Task WhenReadyAsync(string id) {
		return Window(id).Ready;
	}

	public Task SetFolderAsync(string id, string folder) {
		return Window(id).SetFolderAsync(folder);
	}

	public Task RunInWindowAsync(string id, string command, string? folder = null) {
		var window = Window(id);
		return folder is null ? window.RunAsync(command) : window.RunInFolderAsync(folder, command);
	}

	public async Task<IReadOnlyList<string>> AskAiForCommandsAsync(string id, string folder) {
		var window = Window(id);

		if (panel.XamlRoot is not { } root) {
			return [];
		}

		await window.Ready;
		return await AiCommandDialog.ShowAsync(root, workbench, window.Session, folder);
	}

	private CommandPanel? FindWindow(string id) {
		return workbench.CommandPanels.FirstOrDefault(window => window.ContentId == id);
	}

	private CommandPanel Window(string id) {
		return FindWindow(id) ?? throw new InvalidOperationException("That command window has been closed.");
	}

	// --- look, settings and saved state ------------------------------------------

	public PanelTheme Theme {
		get {
			var theme = workbench.Theme;

			return new PanelTheme(
				theme.IsDark, theme.Background, theme.Surface, theme.Border, theme.Text, theme.Muted,
				theme.Accent, theme.Danger, theme.Success, theme.Transparent, workbench.Fonts.MonoFamily);
		}
	}

	public event Action? ThemeChanged;

	public T Style<T>(string? section = null) where T : new() {
		var element = JsonSerializer.SerializeToElement(workbench.Theme.Style, GuiStore.JsonOptions);

		if (section is not null) {
			var found = element.EnumerateObject().FirstOrDefault(property => string.Equals(property.Name, section, StringComparison.OrdinalIgnoreCase));

			if (found.Value.ValueKind != JsonValueKind.Object) {
				return new T();
			}

			element = found.Value;
		}

		return PanelJson.Read<T>(element);
	}

	public T Settings<T>() where T : new() {
		return PanelJson.Read<T>(JsonSerializer.SerializeToElement(workbench.Settings, GuiStore.JsonOptions));
	}

	public T LoadState<T>(string key) where T : new() {
		return workbench.State.PanelData.TryGetValue(key, out var saved) ? PanelJson.Read<T>(saved) : new T();
	}

	public void SaveState<T>(string key, T value) {
		if (!disposed) {
			workbench.State.PanelData[key] = PanelJson.Write(value);
		}
	}

	// From HotPanel.ApplySettings; a failing handler is the panel's problem.
	public void RaiseThemeChanged() {
		if (disposed) {
			return;
		}

		try {
			ThemeChanged?.Invoke();
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			panel.Report($"{exception.GetType().Name}: {exception.Message}", isError: true);
		}
	}

	// --- the desktop -----------------------------------------------------------------

	public void OpenPath(string path) {
		Task.Run(() => PlatformShell.OpenPath(path)).Forget("Opening a file");
	}

	public void RevealInFileManager(string folder) {
		Task.Run(() => PlatformShell.RevealFolder(folder)).Forget("Opening the file manager");
	}

	public string FileManagerName => PlatformShell.FileManagerName;

	public StringComparison PathComparison => PlatformShell.PathComparison;

	public void CopyText(string text) {
		PlatformShell.CopyText(text);
	}

	public bool IconsSupported => FileIcons.Supported;

	public void RequestIcon(string path, bool isFolder, int size, CancellationToken cancellationToken, Action<Microsoft.UI.Xaml.Media.ImageSource> ready) {
		FileIcons.Request(path, isFolder, size, cancellationToken, ready);
	}

	public Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog) {
		dialog.XamlRoot ??= panel.XamlRoot;

		if (dialog.RequestedTheme == ElementTheme.Default) {
			dialog.RequestedTheme = workbench.Theme.ElementTheme;
		}

		return Diagnostics.ShowDialogAsync(dialog);
	}

	public void Dispose() {
		disposed = true;
		Changed = null;
		ThemeChanged = null;

		// What the logic left open goes with it: loads end, holds are released, elements unhooked.
		loading.Dispose();
		input.Dispose();
		output?.Dispose();
		shared.Dispose();
		workbench.CommandPanelsChanged -= OnCommandPanelsChanged;
	}

	// The logic's handler failing is the panel's problem, not the GUI's.
	private void OnCommandPanelsChanged() {
		if (disposed) {
			return;
		}

		try {
			Changed?.Invoke();
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			panel.Report($"{exception.GetType().Name}: {exception.Message}", isError: true);
		}
	}
}

// A panel's own types to and from JSON. Fresh options every time: options
// cache what they learn of a type, and a cached type from the Panels
// assembly would keep that generation from ever unloading.
internal static class PanelJson {
	private static JsonSerializerOptions Options() => new() {
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true
	};

	public static T Read<T>(JsonElement element) where T : new() {
		try {
			return element.Deserialize<T>(Options()) ?? new T();
		}
		catch (JsonException) {
			// Saved by an older version of the panel, in another shape.
			return new T();
		}
	}

	public static JsonElement Write<T>(T value) {
		return JsonSerializer.SerializeToElement(value, Options());
	}
}
