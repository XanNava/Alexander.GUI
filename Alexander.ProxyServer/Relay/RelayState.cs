namespace Alexander.ProxyServer;

// Where the PC told phones to go next (it moved to another target because this one was near its limit).
public sealed record Handoff(string[] To, DateTimeOffset At, string? Reason);

// Who has been here lately: the PC's agent (it comes by to push state and take commands) and a phone (it reads). The two drive
// how often the PC comes by: while a phone is looking the PC waits for commands as long as the host allows; with none it
// looks every IdlePollSeconds, so a relay that scales to zero can sleep between visits.
public sealed class RelayState(RelayOptions options) {
	private long phoneTicks, agentTicks;
	private Handoff? handoff;

	public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;

	public void PhoneSeen(DateTimeOffset now) => Interlocked.Exchange(ref phoneTicks, now.UtcTicks);

	public void AgentSeen(DateTimeOffset now) => Interlocked.Exchange(ref agentTicks, now.UtcTicks);

	public bool PhonePresent(DateTimeOffset now) =>
		Volatile.Read(ref phoneTicks) is > 0 and var ticks && now - new DateTimeOffset(ticks, TimeSpan.Zero) <= TimeSpan.FromSeconds(options.PresenceSeconds);

	public DateTimeOffset? LastAgent => Volatile.Read(ref agentTicks) is > 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

	// "Online" = it came by within two idle visits (plus a little): a PC that checks every two minutes is still there.
	public bool AgentOnline(DateTimeOffset now) =>
		LastAgent is { } at && now - at <= TimeSpan.FromSeconds(Math.Max(60, options.IdlePollSeconds * 2 + 30));

	// What the PC is told to wait before looking again: 0 = a phone is looking, wait for commands (long polling if the host allows).
	public int PollHintMs(DateTimeOffset now) => PhonePresent(now) ? 0 : options.IdlePollSeconds * 1000;

	public Handoff? Handoff {
		get => Volatile.Read(ref handoff);
		set => Volatile.Write(ref handoff, value);
	}
}
