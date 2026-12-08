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
internal sealed class PanelCatalog : IDisposable {
	private readonly string? project;
	private readonly string? folder;
	private readonly SemaphoreSlim buildGate = new(1, 1);
	private readonly ConcurrentDictionary<string, int> xamlVersions = new(StringComparer.OrdinalIgnoreCase);
	private readonly string? interfaceFolder;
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
	}

	// The shared panel interface was saved after this GUI loaded it, so no
	// hot build can match it until the GUI is rebuilt and restarted (UI
	// thread). Raised on every attempt to rebuild while that's so.
	public event Action<InterfaceChange>? InterfaceChanged;

	public IReadOnlyList<HotPanelInfo> Panels { get; private set; } = [];

	// What panels post for each other (ISharedValues); outlives reloads.
	public SharedValues Shared { get; } = new();

	// A path in the panels project, as [Panel].Xaml and LoadVisual give it.
	public string Resolve(string relative) {
		if (folder is null) {
			throw new InvalidOperationException("The panels project wasn't found.");
		}

		return Path.GetFullPath(Path.Combine(folder, relative));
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
			Panels = panels;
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

// A dock panel showing one hot-loaded panel: its visuals, its logic
// attached to them, and a status line for build and XAML errors. Any
// reload - visuals or logic - rebuilds the whole thing; a broken .xaml
// leaves the last good one on screen.
//
// While it loads (the panels building, or what its logic began through
// IPanelHost.Loading) the panel is greyed out, takes no input and shows a
// loading bar in the middle: Gate / PanelLoadingLayer, the same for every panel.
internal sealed class HotPanel : UserControl, IPanel, IPanelTools, IPanelClosing, IGatedPanel {
	private readonly IWorkbench workbench;
	private readonly PanelCatalog catalog;
	private readonly Grid root = new();
	private readonly Border viewHost = new();
	private readonly TextBlock status = new();
	private readonly Grid statusRow = new();      // the status line, and Copy at its end (errors)
	private readonly Button copyStatus = new();
	private readonly PanelLoadingLayer? loadingLayer;   // the loading bar (null inside a command window: its own draws it)
	private PanelGateLoad? buildLoad;                   // open while the panels build
	private readonly SettingsSurface settingsSurface;
	private readonly PanelOutputPane? outputPane;       // its output log (null inside a command window: that window's)
	private string? lastLoggedProblem;
	private bool refreshing;
	private PanelLogic? logic;
	private PanelHost? host;
	private string? problem;
	private string? report;
	private bool reportIsError;
	private string? lastTitle;
	private readonly IPanel? owner;

	// owner: shown inside that panel (a command window) rather than docked
	// on its own - focus and the title are the owner's. session: what the
	// logic gets as IPanelHost.CommandSession.
	public HotPanel(IWorkbench workbench, PanelCatalog catalog, string id, PanelState? restore,
		IPanel? owner = null, ICommandSession? session = null, string? documentPath = null) {

		this.workbench = workbench;
		DocumentPath = documentPath ?? restore?.DocumentPath;
		this.catalog = catalog;
		this.owner = owner;
		Session = session;
		Id = id;
		ContentId = restore?.ContentId ?? $"{PanelKinds.Hot}:{id}:{Guid.NewGuid():N}";

		status.TextWrapping = TextWrapping.Wrap;
		status.Margin = new Thickness(6, 2, 6, 4);
		status.IsTextSelectionEnabled = true;
		status.VerticalAlignment = VerticalAlignment.Center;

		// Copy, at the end of an error: the whole message, to paste elsewhere.
		copyStatus.Content = "Copy";
		copyStatus.FontSize = 11;
		copyStatus.Height = 22;
		copyStatus.MinHeight = 0;
		copyStatus.Padding = new Thickness(8, 0, 8, 1);
		copyStatus.Margin = new Thickness(0, 2, 6, 4);
		copyStatus.VerticalAlignment = VerticalAlignment.Center;
		copyStatus.Visibility = Visibility.Collapsed;
		ToolTipService.SetToolTip(copyStatus, "Copy this message");
		copyStatus.Click += async (_, _) => {
			var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
			package.SetText(status.Text);
			Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
			copyStatus.Content = "Copied ✓";
			await Task.Delay(1500);
			copyStatus.Content = "Copy";
		};

		statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(copyStatus, 1);
		statusRow.Children.Add(status);
		statusRow.Children.Add(copyStatus);

		// Its output log: a pane under the visuals, shown and hidden by the output button in the tab bar.
		// (A panel shown inside a command window writes to that window's.)
		if (owner is null) {
			outputPane = new PanelOutputPane(workbench, "output:" + id);
			outputPane.OpenChanged += RaiseToolsChanged;
		}

		root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

		if (outputPane is not null) {
			root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			Grid.SetRow(outputPane.Element, 1);
		}

		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Grid.SetRow(statusRow, outputPane is null ? 1 : 2);
		root.Children.Add(viewHost);

		if (outputPane is not null) {
			root.Children.Add(outputPane.Element);
		}

		root.Children.Add(statusRow);

		// Its settings (the gear in the tab bar), drawn over its visuals while open.
		settingsSurface = new SettingsSurface(workbench);
		root.Children.Add(settingsSurface);

		// The loading bar goes over the whole panel, from its own gate - or its owner's when it's
		// shown inside another panel (a command window), which draws the one bar for both.
		if (owner is IGatedPanel gated) {
			Gate = gated.Gate;
			Content = root;
		} else {
			Gate = new PanelGate();

			// The contents sit in a control of their own: disabling it while the panel loads takes
			// away keyboard input and focus (the layer over it takes the pointer).
			var contents = new UserControl {
				Content = root,
				IsTabStop = false,
				HorizontalContentAlignment = HorizontalAlignment.Stretch,
				VerticalContentAlignment = VerticalAlignment.Stretch
			};

			loadingLayer = new PanelLoadingLayer(Gate, contents);
			var outer = new Grid();
			outer.Children.Add(contents);
			outer.Children.Add(loadingLayer);
			Content = outer;
		}

		catalog.Reloaded += Load;
		catalog.StatusChanged += OnCatalogStatus;
		catalog.XamlChanged += OnXamlChanged;
		GotFocus += (_, _) => workbench.PanelFocused(owner ?? this);

		ApplySettings(workbench.Settings, workbench.Theme);
		Load();
	}

	public ICommandSession? Session { get; }

	// What's loading in it and whether it takes input (PanelGate): the panels building, and
	// whatever its logic began through IPanelHost.Loading / holds with IPanelHost.Input.Block.
	public PanelGate Gate { get; }

	public string Id { get; }

	public string ContentId { get; }

	// A document panel's file: its tab says it (the logic reads it from
	// IPanelHost.DocumentPath).
	public string? DocumentPath { get; }

	public string Title => DocumentPath is { Length: > 0 } document ? Path.GetFileName(document) : catalog.Find(Id)?.Title ?? Id;

	// The icon in its tab, asked of the panel: its logic's TabIcon (it can change - RaiseTabChanged),
	// else the [Panel] attribute's Icon / Group; null for none. A logic that throws has none of its own.
	public PanelTabIcon? TabIcon {
		get {
			PanelTabIcon? own = null;

			try {
				own = logic?.TabIcon;
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				// Falls back to the attribute's.
			}

			if (own is not null) {
				return own.IsNone ? null : own;
			}

			return catalog.Find(Id) is { Icon: > 0 } info ? PanelTabIcon.Mdl2(info.Icon, info.Group) : null;
		}
	}

	// A logic's TabIcon changed: the tab (the owner's, inside a command window) draws it again.
	private void OnLogicTabChanged() {
		workbench.PanelIconChanged(owner ?? this);
	}

	// The tab's ✕ asks the logic first (unsaved changes): see DockManager.RequestClose.
	public Task<bool> CanCloseAsync() {
		return logic is { } current ? current.CanCloseAsync() : Task.FromResult(true);
	}

	public FrameworkElement Element => this;

	public bool IsTool => catalog.Find(Id)?.IsTool ?? true;

	// Saved as: which hot panel (its [Panel] id).
	public string SavedKind => PanelKinds.Hot;

	public void SaveTo(PanelState state) {
		state.ViewId = Id;
		state.DocumentPath = DocumentPath;
	}

	public void ApplySettings(GuiSettings settings, GuiTheme theme) {
		RequestedTheme = theme.ElementTheme;
		root.Background = theme.Background;
		FontSize = theme.Style.FontSize;
		status.FontSize = theme.Style.SmallFontSize;
		StyleValues.ApplyToResources(Resources, theme.Style);
		loadingLayer?.ApplyTheme(theme);
		settingsSurface.ApplyTheme();
		outputPane?.ApplyTheme();
		ShowStatus();
		host?.RaiseThemeChanged();
	}

	// --- the tab bar's refresh and gear (PanelLogic's SettingsPage / RefreshAsync) ---

	// Every hot panel has both: ⟳ runs its logic's refresh, or reloads the
	// panel when it has none; the gear its page plus what every panel has.
	public bool CanRefresh => logic is not null;

	public bool IsRefreshing => refreshing;

	public bool HasSettings => logic is not null;

	public bool SettingsOpen => settingsSurface.IsOpen;

	public string SettingsScope => logic is { } current ? PanelTools.Scope(current) : "panel:" + Id;

	// The output button: every hot panel has an output log (a panel inside a command window shows the window's).
	public bool HasOutput => outputPane is not null;

	public bool OutputOpen => outputPane?.IsOpen == true;

	public void ToggleOutput() {
		outputPane?.Toggle();
	}

	// The lock beside the gear: its logic's (PanelLogic.IsLocked; the Files panel has one). A logic with none
	// - or one that throws - has no button.
	public bool HasLock => Lock() is not null;

	public bool IsLocked => Lock() == true;

	public string LockTip {
		get {
			try {
				return logic?.LockTip ?? "";
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				return "";
			}
		}
	}

	public void ToggleLock() {
		try {
			logic?.ToggleLock();
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			Report($"Lock: {exception.Message}", isError: true);
		}

		RaiseToolsChanged();
	}

	private bool? Lock() {
		try {
			return logic?.IsLocked;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			return null;
		}
	}

	// Where its logic's IPanelHost.Output goes: its own pane, or the command window's it's shown in.
	public PanelOutputPane? OutputPane => outputPane ?? (owner as IOutputPanel)?.OutputPane;

	public async void Refresh() {
		if (refreshing || logic is not { } current) {
			return;
		}

		// No refresh of its own: the panel loaded again (its visuals and a new logic).
		if (!current.CanRefresh) {
			Load();
			return;
		}

		refreshing = true;
		RaiseToolsChanged();

		try {
			await current.RefreshAsync(CancellationToken.None);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			Report($"Refresh failed: {exception.Message}", isError: true);
		}
		finally {
			refreshing = false;
			RaiseToolsChanged();
		}
	}

	public void ToggleSettings() {
		if (settingsSurface.IsOpen) {
			settingsSurface.Close();
		} else if (logic is { } current) {
			var scope = PanelTools.Scope(current);
			var page = PanelTools.WithCommon(Page() is { } own ? PanelTools.Convert(own) : PanelTools.DefaultPage(Title));

			settingsSurface.Open(page,
				key => key == PanelTools.AutoRefreshKey ? PanelTools.Common(scope, key) : current.SettingValue(key),
				(key, value) => {
					G.ViewSettingsStore.Set(scope, key, value);

					if (key != PanelTools.AutoRefreshKey) {
						current.UseSetting(key, value, notify: true);
					}
				});
		}

		RaiseToolsChanged();
	}

	// Its logic's settings page; a page that throws counts as none.
	private PanelSettingsPage? Page() {
		try {
			return logic?.SettingsPage;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			return null;
		}
	}

	// What's kept for each of its settings, given to a new logic before it's attached.
	private static void LoadSettings(PanelLogic fresh) {
		try {
			if (fresh.SettingsPage is not { } page) {
				return;
			}

			var scope = PanelTools.Scope(fresh);

			foreach (var setting in PanelTools.All(page)) {
				if (G.ViewSettingsStore.Get(scope, setting.Key) is { } kept && setting.Choices.Any(choice => choice.Value == kept)) {
					fresh.UseSetting(setting.Key, kept, notify: false);
				}
			}
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			// No settings, then: its defaults.
		}
	}

	private void RaiseToolsChanged() {
		PanelTools.RaiseChanged(owner ?? this);
	}

	public ValueTask DisposeAsync() {
		catalog.Reloaded -= Load;
		catalog.StatusChanged -= OnCatalogStatus;
		catalog.XamlChanged -= OnXamlChanged;
		Detach();
		buildLoad?.Dispose();
		buildLoad = null;
		loadingLayer?.Detach();
		return ValueTask.CompletedTask;
	}

	// From the logic, through IPanelHost.Report.
	public void Report(string message, bool isError) {
		report = message;
		reportIsError = isError;
		ShowStatus();

		// An error is kept in the output log too: the status line shows only the latest.
		if (isError) {
			OutputPane?.Log.WriteLine("! " + message, timestamp: true);
		}
	}

	// Building the panels is a load: the bar and the grey-out while it runs. How it went is
	// the status line's (a failed build says why there, in red).
	private void SyncBuildLoad() {
		if (catalog.IsBuilding) {
			buildLoad ??= Gate.Begin(logic is null ? "Building panels…" : "Rebuilding panels…");
		} else if (buildLoad is not null) {
			buildLoad.Dispose();
			buildLoad = null;
		}
	}

	private void OnCatalogStatus() {
		SyncBuildLoad();

		// The first build finishing brings in a panel that wasn't there.
		if (logic is null && catalog.Find(Id) is not null) {
			Load();
			return;
		}

		ShowStatus();
	}

	// Its own visuals, or any it loaded with LoadVisual.
	private void OnXamlChanged(string path) {
		if (catalog.Find(Id) is { } info
			&& (string.Equals(info.XamlPath, path, StringComparison.OrdinalIgnoreCase) || host?.UsesVisual(path) == true)) {

			Load();
		}
	}

	// Visuals from disk, then a fresh logic instance attached to them.
	private void Load() {
		// The build is over when the new logic arrives (the panels reloaded): enabled again
		// before it attaches, so what it focuses takes the focus.
		SyncBuildLoad();

		if (owner is null && Title != lastTitle) {
			lastTitle = Title;
			workbench.PanelTitleChanged(this);
		}

		if (catalog.Find(Id) is not { } info) {
			Detach();
			viewHost.Child = null;
			problem = catalog.IsBuilding || catalog.Error is not null ? null : $"No panel named '{Id}' in the panels project.";
			ShowStatus();
			return;
		}

		FrameworkElement view;

		try {
			view = XamlReader.Load(File.ReadAllText(info.XamlPath)) as FrameworkElement
				?? throw new InvalidOperationException("The root element isn't a FrameworkElement.");
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			// Keep what's on screen; say what's wrong with the file.
			problem = $"{Path.GetFileName(info.XamlPath)}: {exception.Message}";
			ShowStatus();
			return;
		}

		Detach();
		problem = null;
		report = null;
		viewHost.Child = view;
		view.Loaded += (_, _) => StyleValues.CompactListsIn(view);

		try {
			var panelHost = new PanelHost(workbench, catalog, this);
			host = panelHost;

			// The logic's own hooks on its elements (button.Click += ..., woven into PanelInputHooks.Add as
			// the panels loaded) go through its pipe: this is the one in reach while it's made and attached,
			// and for what it starts.
			using (PanelInputHooks.Enter(panelHost.InputHooks)) {
				logic = (PanelLogic)Activator.CreateInstance(info.LogicType)!;
				LoadSettings(logic);
				logic.Attach(view, panelHost);
			}

			logic.TabChanged += OnLogicTabChanged;
			logic.ToolsChanged += RaiseToolsChanged;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			var cause = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
			problem = $"{info.LogicType.Name}: {cause.Message}";
			Detach();
		}

		ShowStatus();

		// A new logic: its settings closed, its buttons (it may have gained or lost them), its
		// tab icon (it may give another).
		settingsSurface.Close();
		RaiseToolsChanged();
		workbench.PanelIconChanged(owner ?? this);
	}

	private void Detach() {
		if (logic is not null) {
			logic.TabChanged -= OnLogicTabChanged;
			logic.ToolsChanged -= RaiseToolsChanged;
		}

		host?.Dispose();
		host = null;

		try {
			logic?.Dispose();
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			Diagnostics.Report($"Closing panel '{Id}'", exception, quiet: true);
		}

		logic = null;
	}

	// Most urgent first: this panel's own problem, the build, the logic's report.
	private void ShowStatus() {
		var theme = workbench.Theme;

		var (text, isError) =
			problem is not null ? (problem, true)
			: catalog.IsBuilding ? ("Building panel logic…", false)
			: catalog.Error is not null ? (catalog.Error, true)
			: report is not null ? (report, reportIsError)
			: ("", false);

		// A build or XAML problem is written to the output log once (each time it changes).
		var found = problem ?? (catalog.IsBuilding ? null : catalog.Error);

		if (found is not null && found != lastLoggedProblem) {
			lastLoggedProblem = found;
			OutputPane?.Log.WriteLine("! " + found, timestamp: true);
		} else if (found is null) {
			lastLoggedProblem = null;
		}

		status.Text = text;
		status.Foreground = isError ? GuiTheme.Brush(theme.View.Danger) : theme.Muted;
		status.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
		copyStatus.Visibility = isError && text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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
		var full = catalog.Resolve(path);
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

// The values panels share (ISharedValues), one store for the whole GUI.
// Safe from any thread; Changed is raised on the UI thread, after the post
// (never inside it), so a handler can post in turn.
internal sealed class SharedValues {
	private readonly object gate = new();
	private readonly Dictionary<string, object?> values = new(StringComparer.Ordinal);

	public event Action<string>? Changed;

	public IReadOnlyCollection<string> Keys {
		get {
			lock (gate) {
				return values.Keys.ToList();
			}
		}
	}

	public void Post(string key, object? value) {
		lock (gate) {
			values[key] = value;
		}

		UiThread.Post(() => Changed?.Invoke(key));
	}

	public bool TryRead(string key, out object? value) {
		lock (gate) {
			return values.TryGetValue(key, out value);
		}
	}

	// A panels rebuild: values whose type (or any type inside it, e.g. a
	// List<OldType>) came from the old generation would keep it in memory
	// and fail every cast in the new one.
	public void DropCollectible() {
		List<string> dropped;

		lock (gate) {
			dropped = values.Where(pair => pair.Value is { } value && FromCollectible(value.GetType())).Select(pair => pair.Key).ToList();

			foreach (var key in dropped) {
				values.Remove(key);
			}
		}

		foreach (var key in dropped) {
			UiThread.Post(() => Changed?.Invoke(key));
		}
	}

	private static bool FromCollectible(Type type) {
		if (AssemblyLoadContext.GetLoadContext(type.Assembly)?.IsCollectible == true) {
			return true;
		}

		return (type.HasElementType && type.GetElementType() is { } element && FromCollectible(element))
			|| (type.IsGenericType && type.GetGenericArguments().Any(FromCollectible));
	}
}

// One panel logic's view of the shared values: its Posted handlers go
// when the logic is replaced, and a failing handler is that panel's
// problem (its status line), not the GUI's.
internal sealed class ScopedSharedValues : ISharedValues, IDisposable {
	private readonly SharedValues store;
	private readonly HotPanel panel;
	private bool disposed;

	public ScopedSharedValues(SharedValues store, HotPanel panel) {
		this.store = store;
		this.panel = panel;
		store.Changed += OnChanged;
	}

	public event Action<string>? Posted;

	public IReadOnlyCollection<string> Keys => store.Keys;

	public void Post(string key, object? value) {
		store.Post(key, value);
	}

	public T? Read<T>(string key) {
		return TryRead<T>(key, out var value) ? value : default;
	}

	public bool TryRead<T>(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T value) {
		if (store.TryRead(key, out var stored) && stored is T typed) {
			value = typed;
			return true;
		}

		value = default;
		return false;
	}

	public void Dispose() {
		disposed = true;
		Posted = null;
		store.Changed -= OnChanged;
	}

	private void OnChanged(string key) {
		if (disposed) {
			return;
		}

		try {
			Posted?.Invoke(key);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			panel.Report($"{exception.GetType().Name}: {exception.Message}", isError: true);
		}
	}
}