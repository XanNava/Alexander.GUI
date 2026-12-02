using System.Diagnostics;

using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Alexander.Gui;

// Turns the panels' own input hooks into pipe hooks, as the Panels assembly is loaded.
//
// The panels subscribe to their elements' events the usual way - `button.Click += handler` - and
// the user's input still has to go through each panel's pipe (IPanelInput) so it can be watched,
// swallowed or made up. Rather than rewrite hundreds of lines by hand (and every new one), the GUI
// rewrites the compiled assembly in memory as PanelCatalog loads it: each `add_Click` / `remove_KeyDown`
// / ... call on one of the user-input events (Events below) becomes
//
//     PanelInputHooks.Add(target, "Click", handler)        // Alexander.Gui.Abstractions
//
// - the target and the handler are already on the stack; the weaver stores the handler in a local,
// pushes the event's name, and loads the handler again. Nothing else in the panels changes, nothing
// on disk changes (the build output is the plain build), and a panel never has to know.
//
// If anything goes wrong - the weaver throws, the assembly isn't what it expects - the load carries
// on with the original bytes: no weaving is the same as before. Creating `no-weave` in the GUI's
// folder (%AppData%\Alexander\Gui) turns it off for the next load.
internal static class PanelWeaver {
	// The user-input events, by the type that declares them - the type the compiler names in the call.
	private static readonly Dictionary<string, string[]> Events = new(StringComparer.Ordinal) {
		["Microsoft.UI.Xaml.Controls.Primitives.ButtonBase"] = ["Click"],
		["Microsoft.UI.Xaml.Controls.MenuFlyoutItem"] = ["Click"],
		["Microsoft.UI.Xaml.Documents.Hyperlink"] = ["Click"],
		["Microsoft.UI.Xaml.UIElement"] = [
			"Tapped", "DoubleTapped", "RightTapped", "KeyDown", "KeyUp", "PreviewKeyDown",
			"PointerPressed", "PointerReleased", "PointerMoved", "PointerWheelChanged", "DragOver", "Drop"],
		["Microsoft.UI.Xaml.Controls.Primitives.Selector"] = ["SelectionChanged"],
		["Microsoft.UI.Xaml.Controls.TextBox"] = ["TextChanged"],
		["Microsoft.UI.Xaml.Controls.Primitives.ToggleButton"] = ["Checked", "Unchecked"],
		["Microsoft.UI.Xaml.Controls.ToggleSwitch"] = ["Toggled"],
		["Microsoft.UI.Xaml.Controls.ListViewBase"] = ["ItemClick"],
		["Microsoft.UI.Xaml.Controls.TreeView"] = ["ItemInvoked", "SelectionChanged"]
	};

	// The assembly the GUI weaves (the panels project's output).
	public const string PanelsAssembly = "Alexander.Gui.Panels";

	// Off while the file `no-weave` is in the GUI's folder - the panels then load as built.
	public static bool Enabled => !File.Exists(Path.Combine(GuiStore.Folder, "no-weave"));

	// What a weave did.
	public sealed record Result(byte[] Assembly, byte[]? Symbols, int Added, int Removed, int Methods, TimeSpan Took) {
		public override string ToString() => $"{Added} hooks + {Removed} unhooks routed through the pipe, in {Methods} methods ({Took.TotalMilliseconds:0} ms)";
	}

	// A weave made ahead of the load (on the build's thread), for the file as it was then.
	private static readonly object PreparedLock = new();
	private static (string Stamp, Result Result)? prepared;

	// Where the file was last written and how big it (and its symbols) are: a weave is of that file only.
	private static string StampOf(string path) {
		static string One(string file) => File.Exists(file) ? $"{File.GetLastWriteTimeUtc(file).Ticks}/{new FileInfo(file).Length}" : "-";
		return $"{path}|{One(path)}|{One(Path.ChangeExtension(path, ".pdb"))}";
	}

	// Weaves the assembly file now and keeps the result for TakePrepared. Safe from any thread.
	public static void Prepare(string path, IEnumerable<string> searchFolders) {
		var stamp = StampOf(path);
		var symbolsPath = Path.ChangeExtension(path, ".pdb");
		var result = Weave(File.ReadAllBytes(path), File.Exists(symbolsPath) ? File.ReadAllBytes(symbolsPath) : null, searchFolders);

		// Written again while it was being woven: the load does it afresh.
		if (StampOf(path) != stamp) {
			return;
		}

		lock (PreparedLock) {
			prepared = (stamp, result);
		}
	}

	// The weave Prepare made, if it is of the file as it is now (and then it is used once).
	public static Result? TakePrepared(string path) {
		lock (PreparedLock) {
			if (prepared is { } ready && ready.Stamp == StampOf(path)) {
				prepared = null;
				return ready.Result;
			}
		}

		return null;
	}

	// The assembly (and its symbols, if it has them) with its input hooks rewritten; throws when it can't.
	// searchFolders: where the assemblies it refers to can be found (Cecil only reads them for names).
	public static Result Weave(byte[] assembly, byte[]? symbols, IEnumerable<string> searchFolders) {
		var clock = Stopwatch.StartNew();
		var resolver = new DefaultAssemblyResolver();

		foreach (var folder in searchFolders.Where(Directory.Exists)) {
			resolver.AddSearchDirectory(folder);
		}

		var reading = new ReaderParameters {
			AssemblyResolver = resolver,
			InMemory = true,
			ReadSymbols = symbols is not null,
			SymbolReaderProvider = symbols is not null ? new PortablePdbReaderProvider() : null,
			SymbolStream = symbols is not null ? new MemoryStream(symbols) : null
		};

		using var module = ModuleDefinition.ReadModule(new MemoryStream(assembly), reading);

		var abstractions = module.AssemblyReferences.FirstOrDefault(reference => reference.Name == "Alexander.Gui.Abstractions")
			?? throw new InvalidOperationException("The assembly doesn't refer to Alexander.Gui.Abstractions.");

		// References made by hand, to the assembly's own corelib reference (System.Runtime) - not to
		// whatever the GUI's runtime calls it.
		var types = module.TypeSystem;
		var delegateType = new TypeReference("System", "Delegate", module, types.CoreLibrary);
		var hooks = new TypeReference("Alexander.Gui.Panels", "PanelInputHooks", module, abstractions);
		var add = HookMethod("Add");
		var remove = HookMethod("Remove");

		MethodReference HookMethod(string name) {
			var method = new MethodReference(name, types.Void, hooks);
			method.Parameters.Add(new ParameterDefinition(types.Object));
			method.Parameters.Add(new ParameterDefinition(types.String));
			method.Parameters.Add(new ParameterDefinition(delegateType));
			return module.ImportReference(method);
		}

		int added = 0, removed = 0, methods = 0;

		foreach (var type in module.GetTypes().ToList()) {
			foreach (var method in type.Methods.Where(method => method.HasBody)) {
				if (!Calls(method).Any()) {
					continue;
				}

				// Short branches may no longer reach their targets once instructions go in.
				method.Body.SimplifyMacros();
				var local = new VariableDefinition(delegateType);
				method.Body.Variables.Add(local);
				method.Body.InitLocals = true;
				var il = method.Body.GetILProcessor();

				foreach (var (instruction, name, isAdd) in Calls(method).ToList()) {
					// The call itself becomes "store the handler" (so whatever branched to it still does),
					// then: push the event's name, load the handler, call the pipe.
					instruction.OpCode = OpCodes.Stloc;
					instruction.Operand = local;
					var pushName = il.Create(OpCodes.Ldstr, name);
					var loadHandler = il.Create(OpCodes.Ldloc, local);
					var call = il.Create(OpCodes.Call, isAdd ? add : remove);
					il.InsertAfter(instruction, pushName);
					il.InsertAfter(pushName, loadHandler);
					il.InsertAfter(loadHandler, call);

					if (isAdd) {
						added++;
					} else {
						removed++;
					}
				}

				// One more on the stack than the call had.
				method.Body.MaxStackSize += 1;
				method.Body.OptimizeMacros();
				methods++;
			}
		}

		var output = new MemoryStream();
		var symbolOutput = symbols is not null ? new MemoryStream() : null;

		module.Write(output, new WriterParameters {
			WriteSymbols = symbols is not null,
			SymbolWriterProvider = symbols is not null ? new PortablePdbWriterProvider() : null,
			SymbolStream = symbolOutput
		});

		return new Result(output.ToArray(), symbolOutput?.ToArray(), added, removed, methods, clock.Elapsed);
	}

	// The event subscriptions in a method that are user-input events: add_X / remove_X on one of Events.
	private static IEnumerable<(Instruction Instruction, string Name, bool IsAdd)> Calls(MethodDefinition method) {
		foreach (var instruction in method.Body.Instructions) {
			if (instruction.OpCode.Code is not (Code.Call or Code.Callvirt) || instruction.Operand is not MethodReference target) {
				continue;
			}

			var isAdd = target.Name.StartsWith("add_", StringComparison.Ordinal);
			var isRemove = target.Name.StartsWith("remove_", StringComparison.Ordinal);

			if (!isAdd && !isRemove) {
				continue;
			}

			var name = target.Name[(isAdd ? 4 : 7)..];

			if (Events.TryGetValue(target.DeclaringType.FullName, out var names) && Array.IndexOf(names, name) >= 0) {
				yield return (instruction, name, isAdd);
			}
		}
	}
}
