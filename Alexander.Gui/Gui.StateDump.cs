using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Alexander.Gui;

// The whole state of the running GUI as JSON, for debugging - read by
// reflection, so every field of every Alexander object is in it, private or
// not, including the hot-loaded panels (Workers...), with nothing to
// maintain: a field added tomorrow shows up tomorrow.
//
// Ask for one by creating "state-request" in the GUI's settings folder
// (%AppData%\Alexander\Gui); the GUI answers with "app-state.json" there
// and deletes the request. View > Save app state does the same, and a
// shown error saves one by itself.
//
// Reads fields only - never calls a getter of ours, so taking a snapshot
// can't change anything. Controls are summed up by what they show (text,
// selection, checked...), not their internals. Strings in fields named like
// keys, tokens, secrets or passwords are hidden.
internal static class StateDump {
	private const int MaxDepth = 14;
	private const int MaxItems = 300;          // per collection: the last ones (newest output)
	private const int MaxString = 20_000;      // per string: the end of it

	public static string RequestFile => Path.Combine(GuiStore.Folder, "state-request");

	public static string OutputFile => Path.Combine(GuiStore.Folder, "app-state.json");

	// UI thread. Writes app-state.json (atomically: never half-written).
	public static void Save(object root, string reason) {
		var json = Capture(root, reason);
		GuiStore.EnsureFolder();
		var temporary = OutputFile + ".tmp";
		File.WriteAllText(temporary, json, new UTF8Encoding(false));
		File.Move(temporary, OutputFile, overwrite: true);
	}

	public static string Capture(object root, string reason) {
		var buffer = new MemoryStream();

		using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) {
			var walker = new Walker(writer);
			writer.WriteStartObject();
			writer.WriteString("capturedAt", DateTimeOffset.Now.ToString("o"));
			writer.WriteString("reason", reason);

			writer.WritePropertyName("process");
			writer.WriteStartObject();
			using (var self = Process.GetCurrentProcess()) {
				writer.WriteNumber("id", self.Id);
				writer.WriteString("started", self.StartTime.ToString("o"));
				writer.WriteNumber("workingSetMb", self.WorkingSet64 / (1024 * 1024));
			}
			writer.WriteString("exe", Environment.ProcessPath);
			writer.WriteString("arguments", string.Join(' ', Environment.GetCommandLineArgs().Skip(1)));
			writer.WriteString("workingFolder", Environment.CurrentDirectory);
			writer.WriteString("settingsFolder", GuiStore.Folder);
			writer.WriteEndObject();

			writer.WritePropertyName("app");
			walker.Walk(root, "$.app", 0);

			// Statics hold caches and global switches; their own section.
			writer.WritePropertyName("statics");
			writer.WriteStartObject();
			foreach (var type in StaticHolders()) {
				writer.WritePropertyName(type.FullName ?? type.Name);
				walker.WalkStatics(type, $"$.statics.{type.Name}");
			}
			writer.WriteEndObject();

			writer.WriteEndObject();
		}

		return Encoding.UTF8.GetString(buffer.ToArray());
	}

	// Our types with static fields worth seeing (not constants, not
	// compiler-made, not JSON options and the like).
	private static IEnumerable<Type> StaticHolders() {
		return typeof(StateDump).Assembly.GetTypes()
			.Where(type => type.Namespace?.StartsWith("Alexander", StringComparison.Ordinal) == true && !IsCompilerMade(type) && type != typeof(StateDump)
				&& !type.IsDefined(typeof(System.CodeDom.Compiler.GeneratedCodeAttribute)) && type.Name != "GlobalStaticResources")
			.Where(type => StaticFields(type).Any())
			.OrderBy(type => type.FullName, StringComparer.Ordinal);
	}

	internal static IEnumerable<FieldInfo> StaticFields(Type type) {
		return type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
			.Where(field => !field.IsLiteral && !IsCompilerMade(field) && !typeof(Delegate).IsAssignableFrom(field.FieldType)
				&& !(field.IsInitOnly && field.FieldType.IsArray)          // fixed lookup tables
				&& field.FieldType != typeof(JsonSerializerOptions) && field.FieldType != typeof(System.Text.RegularExpressions.Regex));
	}

	internal static bool IsCompilerMade(MemberInfo member) {
		return member.IsDefined(typeof(CompilerGeneratedAttribute)) && !member.Name.EndsWith("k__BackingField", StringComparison.Ordinal)
			|| member.Name.Contains("<>", StringComparison.Ordinal);
	}

	private sealed class Walker(Utf8JsonWriter writer) {
		private readonly Dictionary<object, string> seen = new(ReferenceEqualityComparer.Instance);

		public void WalkStatics(Type type, string path) {
			writer.WriteStartObject();
			foreach (var field in StaticFields(type)) {
				Member(field, null, path);
			}
			writer.WriteEndObject();
		}

		public void Walk(object? value, string path, int depth) {
			try {
				WalkCore(value, path, depth);
			}
			catch (Exception exception) {
				// A collection changing on another thread mid-read, and such.
				writer.WriteStringValue($"(unreadable: {exception.GetType().Name}: {exception.Message})");
			}
		}

		private void WalkCore(object? value, string path, int depth) {
			switch (value) {
				case null:
					writer.WriteNullValue();
					return;
				case string text:
					writer.WriteStringValue(Clip(text));
					return;
				case bool flag:
					writer.WriteBooleanValue(flag);
					return;
				case Enum:
					writer.WriteStringValue(value.ToString());
					return;
				case byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
					WriteNumber(value);
					return;
				case DateTime time:
					writer.WriteStringValue(time == default ? "(never)" : time.ToString("o"));
					return;
				case DateTimeOffset time:
					writer.WriteStringValue(time.ToString("o"));
					return;
				case char or TimeSpan or Guid or Uri or Version:
					writer.WriteStringValue(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
					return;
				case StringBuilder builder:
					writer.WriteStringValue(Clip(builder.ToString()));
					return;
				case Type type:
					writer.WriteStringValue($"(type {type.FullName})");
					return;
				case Delegate callback:
					writer.WriteStringValue($"(callback {callback.Method.DeclaringType?.Name}.{callback.Method.Name})");
					return;
				case Assembly assembly:
					writer.WriteStringValue($"(assembly {assembly.GetName().Name} {assembly.GetName().Version})");
					return;
			}

			var valueType = value.GetType();

			if (depth < MaxDepth && Special(value, path, depth)) {
				return;
			}

			if (valueType.IsValueType && !IsOurs(valueType) && !IsTuple(valueType)) {
				// Points, sizes, colors, thicknesses...: their text says it all.
				writer.WriteStringValue(value.ToString());
				return;
			}

			if (!valueType.IsValueType) {
				if (seen.TryGetValue(value, out var first)) {
					writer.WriteStartObject();
					writer.WriteString("$ref", first);
					writer.WriteEndObject();
					return;
				}

				seen[value] = path;
			}

			if (depth >= MaxDepth) {
				writer.WriteStringValue($"({Name(valueType)}, too deep to show)");
				return;
			}

			if (value is DependencyObject) {
				// Uno's controls enumerate their children, so ours (panels,
				// docks) must be read by their fields before that rule applies.
				if (IsOurs(valueType)) {
					Fields(value, valueType, path, depth);
				} else {
					Control(value, path, depth);
				}

				return;
			}

			if (value is IDictionary dictionary) {
				Dictionary(dictionary, path, depth);
				return;
			}

			if (value is IEnumerable sequence) {
				Sequence(sequence, path, depth);
				return;
			}

			if (IsOurs(valueType) || IsTuple(valueType) || IsCompilerMade(valueType)) {
				Fields(value, valueType, path, depth);
				return;
			}

			// Someone else's object: what it says about itself.
			writer.WriteStringValue($"({Name(valueType)}) {Clip(value.ToString() ?? "")}");
		}

		// Our objects: every instance field down to the framework's own base
		// classes (a panel's fields, not UserControl's internals).
		private void Fields(object value, Type type, string path, int depth) {
			writer.WriteStartObject();
			writer.WriteString("$type", Name(type));

			for (var current = type; current is not null && (IsOurs(current) || IsTuple(current) || IsCompilerMade(current)); current = current.BaseType) {
				foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) {
					if (IsCompilerMade(field) || typeof(Delegate).IsAssignableFrom(field.FieldType)) {
						continue;   // event handlers, closures and locks: noise
					}

					Member(field, value, path, depth);
				}
			}

			// A control of ours also shows what the framework part shows.
			if (value is FrameworkElement element) {
				writer.WritePropertyName("$view");
				ControlSummary(element, path + ".$view", depth + 1);
			}

			writer.WriteEndObject();
		}

		private void Member(FieldInfo field, object? owner, string path, int depth = 0) {
			var name = CleanName(field.Name);
			object? fieldValue;

			try {
				fieldValue = field.GetValue(owner);
			}
			catch (Exception exception) {
				writer.WriteString(name, $"(unreadable: {exception.Message})");
				return;
			}

			if (fieldValue?.GetType() == typeof(object)) {
				return;   // a lock: nothing to see
			}

			writer.WritePropertyName(name);

			if (fieldValue is string text && IsSecret(name)) {
				writer.WriteStringValue(text.Length == 0 ? "" : $"(hidden, {text.Length} characters)");
				return;
			}

			Walk(fieldValue, $"{path}.{name}", depth + 1);
		}

		private void Dictionary(IDictionary dictionary, string path, int depth) {
			writer.WriteStartObject();
			writer.WriteNumber("$count", dictionary.Count);
			var shown = 0;

			foreach (DictionaryEntry entry in dictionary) {
				if (++shown > MaxItems) {
					writer.WriteString("$more", $"{dictionary.Count - MaxItems} more not shown");
					break;
				}

				var key = Convert.ToString(entry.Key, System.Globalization.CultureInfo.InvariantCulture) ?? "(null)";
				writer.WritePropertyName(key);

				if (entry.Value is string text && IsSecret(key)) {
					writer.WriteStringValue($"(hidden, {text.Length} characters)");
				} else {
					Walk(entry.Value, $"{path}[{key}]", depth + 1);
				}
			}

			writer.WriteEndObject();
		}

		// The newest items when there are too many (output, history).
		private void Sequence(IEnumerable sequence, string path, int depth) {
			var items = new List<object?>();

			foreach (var item in sequence) {
				items.Add(item);

				if (items.Count > 100_000) {
					break;   // something endless; enough
				}
			}

			// Long runs of numbers (glyph widths, sample buffers) say nothing read one by one.
			if (items.Count > 32 && items.All(item => item is byte or short or int or long or float or double or decimal)) {
				var numbers = items.Select(item => Convert.ToDouble(item, System.Globalization.CultureInfo.InvariantCulture)).ToList();
				writer.WriteStringValue($"({items.Count} numbers, {numbers.Min():0.###} to {numbers.Max():0.###})");
				return;
			}

			writer.WriteStartArray();
			var skip = Math.Max(0, items.Count - MaxItems);

			if (skip > 0) {
				writer.WriteStringValue($"({skip} older items not shown, {items.Count} in all)");
			}

			for (var index = skip; index < items.Count; index++) {
				Walk(items[index], $"{path}[{index}]", depth + 1);
			}

			writer.WriteEndArray();
		}

		// Framework objects worth a short, readable summary.
		private bool Special(object value, string path, int depth) {
			switch (value) {
				case Task task:
					writer.WriteStringValue($"(task {task.Status})");
					return true;
				case CancellationTokenSource source:
					writer.WriteStringValue(source.IsCancellationRequested ? "(cancelled)" : "(running, not cancelled)");
					return true;
				case CancellationToken token:
					writer.WriteStringValue(token.IsCancellationRequested ? "(cancelled)" : "(not cancelled)");
					return true;
				case SemaphoreSlim semaphore:
					writer.WriteStringValue($"(semaphore, {semaphore.CurrentCount} free)");
					return true;
				case Process process:
					writer.WriteStringValue(Describe(process));
					return true;
				case FileSystemWatcher watcher:
					writer.WriteStringValue($"(watching {watcher.Path} {watcher.Filter}, {(watcher.EnableRaisingEvents ? "on" : "off")})");
					return true;
				case Stream or TextWriter or TextReader or Thread or Encoding or System.Runtime.Loader.AssemblyLoadContext:
					writer.WriteStringValue($"({Name(value.GetType())}) {value}");
					return true;
				case TreeViewNode node:
					TreeNode(node, path, depth);
					return true;
				case System.Text.Json.Nodes.JsonNode node:
					writer.WriteStringValue(Clip(node.ToJsonString()));
					return true;
				case JsonElement element:
					writer.WriteStringValue(Clip(element.GetRawText()));
					return true;
			}

			var type = value.GetType();

			if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Lazy<>)) {
				var created = (bool)type.GetProperty("IsValueCreated")!.GetValue(value)!;

				if (created) {
					Walk(type.GetProperty("Value")!.GetValue(value), path, depth);
				} else {
					writer.WriteStringValue("(not created yet)");
				}

				return true;
			}

			return false;
		}

		// A folder tree: label, expanded, and the open parts below.
		private void TreeNode(TreeViewNode node, string path, int depth) {
			writer.WriteStartObject();
			writer.WritePropertyName("content");
			Walk(node.Content, path + ".content", depth + 1);
			writer.WriteBoolean("expanded", node.IsExpanded);
			writer.WriteNumber("childCount", node.Children.Count);

			if (node.IsExpanded && node.Children.Count > 0) {
				writer.WritePropertyName("children");
				Sequence(node.Children, path + ".children", depth);
			}

			writer.WriteEndObject();
		}

		private void Control(object value, string path, int depth) {
			if (value is FrameworkElement element) {
				ControlSummary(element, path, depth);
			} else {
				writer.WriteStringValue($"({Name(value.GetType())})");
			}
		}

		// What a control shows, not how it's built.
		private void ControlSummary(FrameworkElement element, string path, int depth) {
			writer.WriteStartObject();
			writer.WriteString("$control", Name(element.GetType()));

			if (element.Name is { Length: > 0 } name) {
				writer.WriteString("name", name);
			}

			if (element.Visibility != Visibility.Visible) {
				writer.WriteString("visibility", element.Visibility.ToString());
			}

			if (element is Control { IsEnabled: false }) {
				writer.WriteBoolean("enabled", false);
			}

			if (element.ActualWidth > 0) {
				writer.WriteString("size", $"{element.ActualWidth:0}x{element.ActualHeight:0}");
			}

			switch (element) {
				case PasswordBox:   // a TextBox in Uno: first
					writer.WriteString("text", "(hidden)");
					break;
				case TextBox box:
					writer.WriteString("text", IsSecret(box.Name) ? "(hidden)" : Clip(box.Text));
					break;
				case TextBlock block:
					writer.WriteString("text", Clip(block.Text));
					break;
				case ToggleButton toggle:
					writer.WriteString("checked", toggle.IsChecked?.ToString() ?? "indeterminate");
					WriteContent(toggle.Content, path, depth);
					break;
				case Selector selector:
					writer.WriteNumber("selectedIndex", selector.SelectedIndex);
					writer.WriteNumber("itemCount", selector.Items.Count);
					writer.WritePropertyName("selectedItem");
					Walk(selector.SelectedItem, path + ".selectedItem", depth + 1);
					break;
				case TreeView tree:
					writer.WritePropertyName("selectedNode");
					Walk(tree.SelectedNode?.Content, path + ".selectedNode", depth + 1);
					writer.WritePropertyName("roots");
					Sequence(tree.RootNodes, path + ".roots", depth);
					break;
				case ContentControl content:
					WriteContent(content.Content, path, depth);
					break;
				case Panel panel:
					writer.WriteNumber("children", panel.Children.Count);
					break;
			}

			writer.WriteEndObject();
		}

		private void WriteContent(object? content, string path, int depth) {
			if (content is null) {
				return;
			}

			writer.WritePropertyName("content");

			if (content is string text) {
				writer.WriteStringValue(Clip(text));
			} else if (content is FrameworkElement child && !IsOurs(child.GetType())) {
				writer.WriteStringValue($"({Name(child.GetType())})");   // a control's insides: skip
			} else {
				Walk(content, path + ".content", depth + 1);
			}
		}

		private void WriteNumber(object value) {
			switch (value) {
				case double number when double.IsFinite(number):
					writer.WriteNumberValue(number);
					break;
				case float number when float.IsFinite(number):
					writer.WriteNumberValue(number);
					break;
				case double or float:
					writer.WriteStringValue(value.ToString());
					break;
				case decimal number:
					writer.WriteNumberValue(number);
					break;
				case ulong number:
					writer.WriteNumberValue(number);
					break;
				default:
					writer.WriteNumberValue(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
					break;
			}
		}

		private static string Describe(Process process) {
			try {
				return process.HasExited
					? $"(process {process.Id}, exited with {process.ExitCode})"
					: $"(process {process.Id} {process.ProcessName}, running)";
			}
			catch {
				return "(process, not started or not ours)";
			}
		}
	}

	// Alexander's own types - including the hot-loaded panels, which live
	// in their own load context but the same namespaces.
	private static bool IsOurs(Type type) {
		return type.Namespace?.StartsWith("Alexander", StringComparison.Ordinal) == true;
	}

	private static bool IsTuple(Type type) {
		return type.IsGenericType && type.FullName?.StartsWith("System.ValueTuple", StringComparison.Ordinal) == true
			|| type.FullName?.StartsWith("System.Tuple", StringComparison.Ordinal) == true;
	}

	// "<Title>k__BackingField" is the auto-property Title.
	private static string CleanName(string name) {
		return name.StartsWith('<') && name.IndexOf('>') is > 1 and var end ? name[1..end] : name;
	}

	private static bool IsSecret(string name) {
		var lower = name.ToLowerInvariant();
		return lower.Contains("password") || lower.Contains("secret") || lower.Contains("apikey") || lower.Contains("api_key")
			|| lower is "key" or "token" || lower.EndsWith("key", StringComparison.Ordinal) && !lower.EndsWith("hotkey", StringComparison.Ordinal)
			|| lower.EndsWith("token", StringComparison.Ordinal);
	}

	// Every string in a snapshot goes through here: an --api-key value typed
	// into a command (input box, output) is hidden too.
	private static string Clip(string text) {
		text = SecretFlags.Redact(text);
		return text.Length <= MaxString ? text : $"(first {text.Length - MaxString} characters not shown) " + text[^MaxString..];
	}

	private static string Name(Type type) {
		if (!type.IsGenericType) {
			return type.Name;
		}

		var tick = type.Name.IndexOf('`');
		var name = tick > 0 ? type.Name[..tick] : type.Name;
		return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(Name))}>";
	}
}

// Watches for "state-request" in the settings folder, and answers each with
// a fresh app-state.json (on the UI thread).
internal sealed class StateRequests : IDisposable {
	private readonly FileSystemWatcher watcher;
	private readonly Action<string> save;
	private int pending;

	public StateRequests(Action<string> save) {
		this.save = save;
		GuiStore.EnsureFolder();

		watcher = new FileSystemWatcher(GuiStore.Folder, Path.GetFileName(StateDump.RequestFile)) {
			NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
		};

		watcher.Created += (_, _) => Answer();
		watcher.Changed += (_, _) => Answer();
		watcher.Renamed += (_, _) => Answer();
		watcher.EnableRaisingEvents = true;

		// One left from before this GUI started.
		if (File.Exists(StateDump.RequestFile)) {
			Answer();
		}
	}

	public void Dispose() {
		watcher.Dispose();
	}

	// A request can raise several events; one answer each burst.
	private void Answer() {
		if (Interlocked.Exchange(ref pending, 1) == 1) {
			return;
		}

		// Created fires before the writer has put the reason in; give it a moment.
		Task.Delay(200).ContinueWith(_ => UiThread.Post(Respond), TaskScheduler.Default);
	}

	// UI thread.
	private void Respond() {
		try {
			var reason = "requested";

			try {
				var text = File.ReadAllText(StateDump.RequestFile).Trim().TrimStart('\uFEFF');
				reason = text.Length > 0 ? $"requested: {text}" : reason;
				File.Delete(StateDump.RequestFile);
			}
			catch {
				// Gone already, or still being written: answer anyway.
			}

			Volatile.Write(ref pending, 0);
			save(reason);
		}
		catch (Exception exception) {
			Volatile.Write(ref pending, 0);
			Diagnostics.Report("Saving the app state", exception, quiet: true);
		}
	}
}
