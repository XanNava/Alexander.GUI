namespace Alexander.ProxyServer;

// Who has been here lately: the PC's agent (it comes by to push state and take commands) and a phone (it reads). The two drive
// how often the PC comes by: while a phone is looking the PC waits for commands as long as the host allows; with none it
// looks every IdlePollSeconds, so a relay that scales to zero can sleep between visits. Also where the PC said to go next
// (Handoff) and the keys it said must stop working.
// This is the one-process version; SharedRelayState is the same thing over a shared table (see Storage\).
public sealed class RelayState(RelayOptions options) : IRelayState {
	private long phoneTicks, agentTicks, revokedStamp;
	private Handoff? handoff;
	private string[] revoked = [];

	public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;

	public bool Shared => false;

	public void PhoneSeen(DateTimeOffset now) => Interlocked.Exchange(ref phoneTicks, now.UtcTicks);

	public void AgentSeen(DateTimeOffset now) => Interlocked.Exchange(ref agentTicks, now.UtcTicks);

	public Task SyncAsync(DateTimeOffset now) => Task.CompletedTask;

	public bool PhonePresent(DateTimeOffset now) =>
		Volatile.Read(ref phoneTicks) is > 0 and var ticks && now - new DateTimeOffset(ticks, TimeSpan.Zero) <= TimeSpan.FromSeconds(options.PresenceSeconds);

	public DateTimeOffset? LastAgent => Volatile.Read(ref agentTicks) is > 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

	// "Online" = it came by within two idle visits (plus a little): a PC that checks every two minutes is still there.
	public bool AgentOnline(DateTimeOffset now) =>
		LastAgent is { } at && now - at <= TimeSpan.FromSeconds(Math.Max(60, options.IdlePollSeconds * 2 + 30));

	// What the PC is told to wait before looking again: 0 = a phone is looking, wait for commands (long polling if the host allows).
	public int PollHintMs(DateTimeOffset now) => PhonePresent(now) ? 0 : options.IdlePollSeconds * 1000;

	public Handoff? Handoff => Volatile.Read(ref handoff);

	public Task SetHandoffAsync(Handoff? value) {
		Volatile.Write(ref handoff, value);
		return Task.CompletedTask;
	}

	public IReadOnlyCollection<string> Revoked => Volatile.Read(ref revoked);

	public long RevokedStamp => Volatile.Read(ref revokedStamp);

	public Task SetRevokedAsync(IReadOnlyCollection<string> ids) {
		Volatile.Write(ref revoked, [.. ids]);
		Interlocked.Increment(ref revokedStamp);
		return Task.CompletedTask;
	}
}
