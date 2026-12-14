using System.Text;
using System.Text.Json;

namespace Alexander.Panels.Commands;

/// <include file="Docs/Commands.xml" path="docs/member[@name='PanelLogTail']/*" />
public sealed class PanelLogTail(string folder, bool ignoreOwnProcess = true) : IDisposable {
	private readonly Dictionary<string, long> offsets = new(StringComparer.OrdinalIgnoreCase);
	private readonly object gate = new();
	private FileSystemWatcher? watcher;

	public event Action<PanelActionRecord>? Appended;

	public void Start() {
		Directory.CreateDirectory(folder);

		lock (gate) {
			foreach (var file in Directory.EnumerateFiles(folder, "*.jsonl").Where(IsCurrent)) {
				offsets[file] = new FileInfo(file).Length;
			}
		}

		watcher = new FileSystemWatcher(folder, "*.jsonl") {
			NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
		};

		watcher.Changed += (_, e) => Task.Run(() => Poll(e.FullPath));
		watcher.Created += (_, e) => Task.Run(() => Poll(e.FullPath));
		watcher.EnableRaisingEvents = true;
	}

	public void Poll(string file) {
		if (!IsCurrent(file)) {
			return;
		}

		var found = new List<PanelActionRecord>();

		lock (gate) {
			try {
				using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				var offset = offsets.GetValueOrDefault(file);

				if (stream.Length < offset) {
					offset = 0;
				}

				stream.Seek(offset, SeekOrigin.Begin);
				var buffer = new byte[stream.Length - offset];
				var read = stream.Read(buffer, 0, buffer.Length);
				var complete = Array.LastIndexOf(buffer, (byte)'\n', Math.Max(read - 1, 0));

				if (read == 0 || complete < 0) {
					offsets[file] = offset;
					return;
				}

				offsets[file] = offset + complete + 1;

				foreach (var line in Encoding.UTF8.GetString(buffer, 0, complete + 1).Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
					try {
						if (JsonSerializer.Deserialize<PanelActionRecord>(line, ActionJson.Options) is { } record
							&& !(ignoreOwnProcess && record.ProcessId == Environment.ProcessId)) {

							found.Add(record);
						}
					}
					catch (JsonException) {
					}
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				return;
			}
		}

		foreach (var record in found) {
			try {
				Appended?.Invoke(record);
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
			}
		}
	}

	public void Dispose() {
		watcher?.Dispose();
		watcher = null;
	}

	private static bool IsCurrent(string file) {
		return !Path.GetFileName(file).Contains(".1.", StringComparison.Ordinal);
	}
}
