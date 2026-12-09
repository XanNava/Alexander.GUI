using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alexander.ProxyServer;

// What the relay has to remember, as the rest of the program sees it. Two ways to remember it:
//   memory   StateChannels / CommandQueue / RelayState: one process, its own memory (IBM Code Engine, Azure, a container).
//   shared   Shared* over an IRelayTable (DynamoDB): every instance of the relay sees the same state and queue. AWS Lambda
//            needs this - it starts a second instance whenever two requests overlap, and an in-memory queue would be split.
// The HTTP API, the PC's agent and the phone app can't tell which one is behind it.

// The latest JSON the PC pushed for a channel ("projects", "runs", "usage").
public sealed record StateEntry(string Name, long Version, DateTimeOffset At, string Json);

public sealed record StatePut(long Version, bool Changed);

public interface IStateChannels {
	// Stores the channel. A version goes up only when the content changed. Error text when it can't be stored.
	Task<(StatePut? Put, string? Error)> PutAsync(string name, string json, DateTimeOffset now);

	// The entry, or null. With `since`, an entry that is not newer may come back with an empty Json (only its version is looked at).
	Task<StateEntry?> GetAsync(string name, long since = 0);

	// The entry once its version is above `since`; null if `wait` passes first (or there is nothing yet).
	Task<StateEntry?> WaitAsync(string name, long since, TimeSpan wait, CancellationToken token);

	Task<IReadOnlyDictionary<string, long>> VersionsAsync();
}

public static partial class StateRules {
	public const int MaxChannels = 24;
	public const int MaxBytes = 200_000;
	public const int MaxTotalBytes = 1_500_000;

	[GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,39}$", RegexOptions.CultureInvariant)]
	private static partial Regex NameShape();

	public static bool ValidName(string name) => NameShape().IsMatch(name);

	// Error text when this can't be a channel's state; null when it can.
	public static string? Check(string name, string json) {
		if (!ValidName(name)) {
			return "bad channel name";
		}

		if (Encoding.UTF8.GetByteCount(json) > MaxBytes) {
			return "too big";
		}

		try {
			using var document = JsonDocument.Parse(json);

			if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) {
				return "state must be a JSON object or array";
			}
		}
		catch (JsonException) {
			return "not JSON";
		}

		return null;
	}

	public static string Hash(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
}

// What the phone asks the PC to do, and where it stands.
public sealed record Command(string Id, string By, string Method, string Path, string Query, string Body, string Nonce, long Ts, string Sig, DateTimeOffset Created, DateTimeOffset Expires);

public sealed record CommandStatus(string Id, string State, int HttpStatus, string? ResultJson, DateTimeOffset Expires);

public static class CommandLimits {
	public const int MaxPending = 60;
	public const int MaxPerKey = 20;
	public const int MaxBodyChars = 64_000;
	public const int MaxResultChars = 250_000;

	public const string Pending = "pending";
	public const string Taken = "taken";
	public const string Done = "done";
	public const string Expired = "expired";

	public static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
}

// The relay only carries a command: it can't read the signature (it doesn't have the secret), the PC checks that and what the
// command may touch. Rules: a command is handed to the PC at most once; it expires after CommandTtlSeconds; the same nonce from
// the same key returns the first command; at most MaxPending waiting, MaxPerKey per key.
public interface ICommandQueue {
	Task<(Command? Command, bool Duplicate, string? Error)> EnqueueAsync(string by, string method, string path, string query, string body, string nonce, long ts, string sig, DateTimeOffset now);

	// Up to `max` waiting commands, handed over now (and marked taken); waits up to `wait` for the first one.
	Task<List<Command>> TakeAsync(int max, TimeSpan wait, CancellationToken token);

	// The PC's answer. False if there is no such command (expired, or never handed over).
	Task<bool> CompleteAsync(string id, int httpStatus, string resultJson, DateTimeOffset now);

	// Where a command stands; waits up to `wait` for it to finish. null = unknown (never queued, or long gone).
	Task<CommandStatus?> GetAsync(string id, string by, bool anyKey, TimeSpan wait, CancellationToken token);

	Task<(int Pending, int Taken)> CountsAsync();
}

// Where the PC told phones to go next (it moved to another target because this one was near its limit).
public sealed record Handoff(string[] To, DateTimeOffset At, string? Reason);

// Who has been here lately (the PC's agent, a phone), where the PC said to go next, and which keys are revoked.
public interface IRelayState {
	// When this relay's memory began: for a shared store, when the store did (an instance that restarts doesn't move it).
	DateTimeOffset Started { get; }

	bool Shared { get; }

	void PhoneSeen(DateTimeOffset now);

	void AgentSeen(DateTimeOffset now);

	// A shared store: reads what the other instances saw and set (at most every few seconds) and writes what this one saw.
	// Never throws: a store that can't be reached leaves the last known view in place.
	Task SyncAsync(DateTimeOffset now);

	DateTimeOffset? LastAgent { get; }

	bool PhonePresent(DateTimeOffset now);

	bool AgentOnline(DateTimeOffset now);

	// What the PC is told to wait before looking again: 0 = a phone is looking, wait for commands.
	int PollHintMs(DateTimeOffset now);

	Handoff? Handoff { get; }

	Task SetHandoffAsync(Handoff? handoff);

	IReadOnlyCollection<string> Revoked { get; }

	// Goes up whenever the revoked list changes (here or on another instance).
	long RevokedStamp { get; }

	Task SetRevokedAsync(IReadOnlyCollection<string> ids);
}
