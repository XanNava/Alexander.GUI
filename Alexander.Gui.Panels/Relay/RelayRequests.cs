using System.Text.Json;

namespace Alexander.Gui.Panels.Relay;

// What the friends wrote to the owner (a request for a new look, something they would like, something that is wrong), as the PC keeps it once it
// has fetched it from the relay (RelayAgentFriends.RequestsTickAsync). It is free text from strangers, so:
//   * it is only ever SHOWN, as plain text, in the Users panel: never rendered as markup, never put in a path or a command, and never given to an
//     AI or a worker by anything here - the owner reads it and decides what to do;
//   * it is kept in requests.json beside friends.json (not in the repo), and there are at most MaxKept of them (the oldest finished ones go first).
internal sealed class FriendRequest {
	// The relay's id for it (12 hex characters): the same request fetched twice is kept once.
	public string Id { get; set; } = "";

	// The friend's token id - the link to the friend, never the token.
	public string FriendId { get; set; } = "";

	// theme | feature | problem | other
	public string Type { get; set; } = "other";
	public string Text { get; set; } = "";
	public DateTimeOffset At { get; set; }
	public DateTimeOffset Received { get; set; }
	public bool Read { get; set; }
	public bool Done { get; set; }

	public FriendRequest Copy() => (FriendRequest)MemberwiseClone();
}

internal sealed class RequestsFile {
	public List<FriendRequest> Requests { get; set; } = [];
}

internal sealed class RequestStore {
	public const int MaxKept = 500;

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

	private readonly string path;
	private readonly object gate = new();
	private List<FriendRequest> requests = [];
	private long stamp = 1;

	public RequestStore(string folder) {
		path = Path.Combine(folder, "requests.json");

		try {
			if (File.Exists(path) && JsonSerializer.Deserialize<RequestsFile>(File.ReadAllText(path), Json) is { } file) {
				requests = [.. file.Requests.Where(request => FriendRules.ValidRequestId(request.Id) && request.FriendId.Length > 0).Take(MaxKept)];
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			requests = [];
		}
	}

	// Goes up whenever anything in the list changes: what the panel looks at to know it must draw again.
	public long Stamp {
		get {
			lock (gate) {
				return stamp;
			}
		}
	}

	public int Unread {
		get {
			lock (gate) {
				return requests.Count(request => !request.Read);
			}
		}
	}

	// Newest first.
	public List<FriendRequest> List() {
		lock (gate) {
			return [.. requests.OrderByDescending(request => request.At).Select(request => request.Copy())];
		}
	}

	// Takes in what the relay gave (the ones this PC doesn't have yet). Returns how many were new. Saved before the caller tells the relay it can let go.
	public int Add(IEnumerable<FriendRequest> incoming) {
		lock (gate) {
			var added = 0;

			foreach (var request in incoming) {
				if (!FriendRules.ValidRequestId(request.Id) || requests.Any(known => known.Id == request.Id)) {
					continue;
				}

				requests.Add(request);
				added++;
			}

			if (added > 0) {
				Trim();
				stamp++;
				Save();
			}

			return added;
		}
	}

	public bool SetRead(string id, bool read) => Change(id, request => request.Read = read);

	public bool SetDone(string id, bool done) => Change(id, request => {
		request.Done = done;

		// Finishing one is reading it.
		if (done) {
			request.Read = true;
		}
	});

	public int MarkAllRead(string friendId) {
		lock (gate) {
			var changed = requests.Where(request => request.FriendId == friendId && !request.Read).ToList();

			foreach (var request in changed) {
				request.Read = true;
			}

			if (changed.Count > 0) {
				stamp++;
				Save();
			}

			return changed.Count;
		}
	}

	public bool Delete(string id) {
		lock (gate) {
			if (requests.RemoveAll(request => request.Id == id) == 0) {
				return false;
			}

			stamp++;
			Save();
			return true;
		}
	}

	public int DeleteFinished(string friendId) {
		lock (gate) {
			var removed = requests.RemoveAll(request => request.FriendId == friendId && request.Done);

			if (removed > 0) {
				stamp++;
				Save();
			}

			return removed;
		}
	}

	private bool Change(string id, Action<FriendRequest> change) {
		lock (gate) {
			if (requests.FirstOrDefault(request => request.Id == id) is not { } request) {
				return false;
			}

			change(request);
			stamp++;
			Save();
			return true;
		}
	}

	// Too many: the oldest finished ones go first, then the oldest read ones; an unread one only when nothing else is left.
	private void Trim() {
		while (requests.Count > MaxKept) {
			var drop = requests.Where(request => request.Done).OrderBy(request => request.At).FirstOrDefault()
				?? requests.Where(request => request.Read).OrderBy(request => request.At).FirstOrDefault()
				?? requests.OrderBy(request => request.At).First();
			requests.Remove(drop);
		}
	}

	private void Save() {
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			var temporary = path + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(new RequestsFile { Requests = requests }, Json));
			File.Move(temporary, path, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Kept in memory; the next change tries again.
		}
	}
}
