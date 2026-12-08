using System.Globalization;
using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels.Hardware;

// The sound devices and their values, kept in a database the Database panel (and any db.* call) can read and WRITE:
// hardware-audio.adb in the databases folder (%AppData%\Alexander\databases).
//
//   Devices   one row per sound device: kind (playback / recording), os_id (the system's own id), name, description,
//             status, present (false for a device that has gone), system (which backend read it), seen.
//   Values    one row per value of a device: device (-> Devices), setting (volume, mute, default, ...), label, value,
//             current, unit, type, writable, choices.
//
// Two columns hold a value on purpose:
//   current   what the operating system said last (the sync writes it);
//   value     what it should be. The sync keeps it the same as current - but a value that is CHANGED here (a double-click
//             in the Database panel, a db.row.update, a db.query UPDATE) differs from current, and the next sync sets
//             that value on the operating system, then writes it back as current.
// So "any value we can change has a value in the database, and changing it changes the system's" - and the other way
// round: when the system's changes (the volume keys, the sound settings), current and value follow it.
//
// When both changed since the last sync, the database's value wins (it was asked for). A value that can't be taken
// (text where a number goes, 150 for a volume, a device that is unplugged) is put back to what the system has, and the
// reason is reported. Read-only values (the sample rate) are only ever written by the sync.
//
// The sync runs while a Playback or Recording panel is open (every few seconds, and after a change made there); it
// isn't a service of its own, so nothing is applied while no panel is open.
internal sealed class AudioDb(Func<bool> isAvailable, Func<string, string, CancellationToken, Task<string?>> call, string file = AudioDb.FileName) {
	public const string FileName = "hardware-audio.adb";
	public const string DevicesTable = "Devices";
	public const string ValuesTable = "Values";
	public const string Group = "Hardware/Audio";

	private static readonly SemaphoreSlim Gate = new(1, 1);

	// Where the file is (a name lives in the databases folder; a full path is taken as it is).
	public string FullPath => System.IO.Path.IsPathRooted(file) ? file : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "databases", file);

	// The writes go through a command window's Shell (Core's db.* calls).
	public bool Available => isAvailable();

	// What a sync did.
	public sealed record SyncResult(int Applied, int Written, IReadOnlyList<string> Problems, bool Changed);

	// Sets a value on the operating system (the panel gives the backend's SetAsync).
	public delegate Task ApplyAsync(AudioDevice device, AudioValue value, string wanted);

	private sealed record DeviceRow(long Id, string Name, string Description, string Status, bool Present, string System);

	private sealed record ValueRow(long Id, string Value, string Current, string Label, string Unit, string Type, bool Writable, string Choices);

	// Brings the database and the system in step for one kind of device, as the system is now (devices).
	public async Task<SyncResult> SyncAsync(AudioKind kind, string system, IReadOnlyList<AudioDevice> devices, ApplyAsync apply, CancellationToken cancellationToken) {
		await Gate.WaitAsync(cancellationToken);

		try {
			return await SyncCoreAsync(kind, system, devices, apply, cancellationToken);
		}
		finally {
			Gate.Release();
		}
	}

	private async Task<SyncResult> SyncCoreAsync(AudioKind kind, string system, IReadOnlyList<AudioDevice> devices, ApplyAsync apply, CancellationToken cancellationToken) {
		var kindName = kind == AudioKind.Recording ? "recording" : "playback";
		var problems = new List<string>();
		var applied = 0;
		var written = 0;

		await EnsureAsync(cancellationToken);

		var deviceRows = new Dictionary<string, DeviceRow>(StringComparer.Ordinal);
		var deviceIdsOfKind = new HashSet<long>();

		foreach (var row in await ReadAllAsync(DevicesTable, cancellationToken)) {
			if (Text(row, "kind") == kindName && Text(row, "os_id") is { Length: > 0 } osId) {
				deviceRows[osId] = new DeviceRow(Id(row), Text(row, "name"), Text(row, "description"), Text(row, "status"), Flag(row, "present"), Text(row, "system"));
				deviceIdsOfKind.Add(Id(row));
			}
		}

		var valueRows = new Dictionary<(long Device, string Setting), ValueRow>();

		foreach (var row in await ReadAllAsync(ValuesTable, cancellationToken)) {
			if (Whole(row, "device") is { } owner && deviceIdsOfKind.Contains(owner) && Text(row, "setting") is { Length: > 0 } setting) {
				valueRows[(owner, setting)] = new ValueRow(Id(row), Text(row, "value"), Text(row, "current"), Text(row, "label"), Text(row, "unit"), Text(row, "type"), Flag(row, "writable"), Text(row, "choices"));
			}
		}

		foreach (var device in devices) {
			var deviceId = await SyncDeviceAsync(kindName, system, device, deviceRows, cancellationToken);

			foreach (var value in device.Values) {
				try {
					var outcome = await SyncValueAsync(deviceId, device, value, valueRows, apply, cancellationToken);
					applied += outcome.Applied ? 1 : 0;
					written += outcome.Written ? 1 : 0;

					if (outcome.Problem is not null) {
						problems.Add(outcome.Problem);
					}
				}
				catch (InvalidOperationException exception) {
					problems.Add($"{device.Title} - {value.Label}: {exception.Message}");
				}
			}
		}

		// Devices that are gone: kept (with their values), marked.
		var seen = devices.Select(device => device.Id).ToHashSet(StringComparer.Ordinal);

		foreach (var (osId, row) in deviceRows) {
			if (!seen.Contains(osId) && row.Present) {
				await CallAsync("db.row.update", new JsonObject { ["table"] = DevicesTable, ["id"] = row.Id, ["values"] = new JsonObject { ["present"] = false, ["status"] = "Not found" } }, cancellationToken);
				written++;
			}
		}

		return new SyncResult(applied, written, problems, applied > 0);
	}

	// The device's row: made when it is new, brought up to date when its name or status changed. Its id.
	private async Task<long> SyncDeviceAsync(string kindName, string system, AudioDevice device, Dictionary<string, DeviceRow> rows, CancellationToken cancellationToken) {
		if (rows.TryGetValue(device.Id, out var row)) {
			if (row.Name != device.Name || row.Description != device.Description || row.Status != device.Status || !row.Present || row.System != system) {
				await CallAsync("db.row.update", new JsonObject {
					["table"] = DevicesTable,
					["id"] = row.Id,
					["values"] = new JsonObject {
						["name"] = device.Name,
						["description"] = device.Description,
						["status"] = device.Status,
						["present"] = true,
						["system"] = system,
						["seen"] = Now()
					}
				}, cancellationToken);
			}

			return row.Id;
		}

		var added = await CallAsync("db.row.add", new JsonObject {
			["table"] = DevicesTable,
			["values"] = new JsonObject {
				["kind"] = kindName,
				["os_id"] = device.Id,
				["name"] = device.Name,
				["description"] = device.Description,
				["status"] = device.Status,
				["present"] = true,
				["system"] = system,
				["seen"] = Now()
			}
		}, cancellationToken);

		var id = added["id"]?.GetValue<long>() ?? throw new InvalidOperationException("The database didn't say which row it made.");
		rows[device.Id] = new DeviceRow(id, device.Name, device.Description, device.Status, true, system);
		return id;
	}

	private sealed record Outcome(bool Applied, bool Written, string? Problem);

	private async Task<Outcome> SyncValueAsync(long deviceId, AudioDevice device, AudioValue value, Dictionary<(long Device, string Setting), ValueRow> rows, ApplyAsync apply, CancellationToken cancellationToken) {
		var choices = string.Join(" / ", value.Choices ?? []);
		var type = value.Type.ToString().ToLowerInvariant();

		if (!rows.TryGetValue((deviceId, value.Key), out var row)) {
			await CallAsync("db.row.add", new JsonObject {
				["table"] = ValuesTable,
				["values"] = new JsonObject {
					["device"] = deviceId,
					["setting"] = value.Key,
					["label"] = value.Label,
					["value"] = value.Value,
					["current"] = value.Value,
					["unit"] = value.Unit,
					["type"] = type,
					["writable"] = value.Writable,
					["choices"] = choices
				}
			}, cancellationToken);

			return new Outcome(false, true, null);
		}

		var now = value.Value;
		string? wanted = null;
		string? problem = null;

		// What the database asks for: only a value that can be changed, and that was changed there.
		if (value.Writable && row.Value != row.Current && row.Value != now) {
			try {
				wanted = value.Canon(row.Value);
			}
			catch (FormatException exception) {
				problem = $"{device.Title} - {value.Label}: {exception.Message} It is back to {value.Shown}.";
			}
		}

		if (wanted is not null && wanted != row.Current && wanted != now) {
			try {
				await apply(device, value, wanted);
				await CallAsync("db.row.update", new JsonObject { ["table"] = ValuesTable, ["id"] = row.Id, ["values"] = new JsonObject { ["value"] = wanted, ["current"] = wanted } }, cancellationToken);
				return new Outcome(true, true, null);
			}
			catch (InvalidOperationException exception) {
				problem = $"{device.Title} - {value.Label}: couldn't be set to {wanted}: {exception.Message}";
			}
		}

		// Otherwise the system's value is the truth (it changed, or nothing did), and so are its labels.
		var changes = new JsonObject();

		if (row.Value != now) {
			changes["value"] = now;
		}

		if (row.Current != now) {
			changes["current"] = now;
		}

		if (row.Label != value.Label) {
			changes["label"] = value.Label;
		}

		if (row.Unit != value.Unit) {
			changes["unit"] = value.Unit;
		}

		if (row.Type != type) {
			changes["type"] = type;
		}

		if (row.Writable != value.Writable) {
			changes["writable"] = value.Writable;
		}

		if (row.Choices != choices) {
			changes["choices"] = choices;
		}

		if (changes.Count == 0) {
			return new Outcome(false, false, problem);
		}

		await CallAsync("db.row.update", new JsonObject { ["table"] = ValuesTable, ["id"] = row.Id, ["values"] = changes }, cancellationToken);
		return new Outcome(false, true, problem);
	}

	// --- the file ---------------------------------------------------------------------------------------------

	// Made the first time: the two tables, empty. (db.load writes the whole file, so only when it isn't there.)
	private async Task EnsureAsync(CancellationToken cancellationToken) {
		if (File.Exists(FullPath)) {
			return;
		}

		JsonObject Column(string name, string type = "text", string? references = null) {
			var column = new JsonObject { ["name"] = name, ["type"] = type };

			if (references is not null) {
				column["references"] = references;
			}

			return column;
		}

		var devices = new JsonObject {
			["name"] = DevicesTable,
			["group"] = Group,
			["display"] = "name",
			["columns"] = new JsonArray(Column("kind"), Column("os_id"), Column("name"), Column("description"), Column("status"), Column("present", "boolean"), Column("system"), Column("seen", "date")),
			["rows"] = new JsonArray()
		};

		var values = new JsonObject {
			["name"] = ValuesTable,
			["group"] = Group,
			["display"] = "label",
			["columns"] = new JsonArray(Column("device", "integer", DevicesTable), Column("setting"), Column("label"), Column("value"), Column("current"), Column("unit"), Column("type"), Column("writable", "boolean"), Column("choices")),
			["rows"] = new JsonArray()
		};

		await CallAsync("db.load", new JsonObject {
			["name"] = "Hardware audio",
			["kind"] = "hardware-audio",
			["tables"] = new JsonArray(devices, values)
		}, cancellationToken);
	}

	private async Task<List<JsonObject>> ReadAllAsync(string table, CancellationToken cancellationToken) {
		var all = new List<JsonObject>();
		var offset = 0;

		while (true) {
			var page = await CallAsync("db.rows", new JsonObject { ["table"] = table, ["offset"] = offset, ["limit"] = 2000 }, cancellationToken);
			var rows = page["rows"] as JsonArray ?? new JsonArray();

			foreach (var row in rows) {
				if (row is JsonObject { } found) {
					all.Add(found);
				}
			}

			offset += rows.Count;

			if (rows.Count == 0 || offset >= (page["total"]?.GetValue<int>() ?? 0)) {
				return all;
			}
		}
	}

	private async Task<JsonNode> CallAsync(string name, JsonObject payload, CancellationToken cancellationToken) {
		payload["file"] = file;

		var reply = await call(name, payload.ToJsonString(), cancellationToken);
		return string.IsNullOrWhiteSpace(reply) ? new JsonObject() : JsonNode.Parse(reply) ?? new JsonObject();
	}

	// --- reading a row ------------------------------------------------------------------------------------------

	private static long Id(JsonObject row) => row["id"]?.GetValue<long>() ?? 0;

	private static JsonNode? Field(JsonObject row, string name) => (row["values"] as JsonObject)?[name];

	private static string Text(JsonObject row, string name) => Field(row, name) is JsonValue value ? value.ToString() : "";

	private static bool Flag(JsonObject row, string name) => Field(row, name) is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

	private static long? Whole(JsonObject row, string name) => Field(row, name) is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

	private static string Now() => DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
}
