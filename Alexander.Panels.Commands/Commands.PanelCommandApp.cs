using System.Diagnostics;
using System.Reflection;

using Alexander.Contracts;
using Alexander.Services.Contracts;

namespace Alexander.Panels.Commands;

/// <include file="Docs/Commands.xml" path="docs/member[@name='PanelCommandApp']/*" />
public abstract class PanelCommandApp : IServiceCommandLayer {
	private IReadOnlyList<PanelCommand>? registered;
	private IReadOnlyList<CommandDefinition>? definitions;
	private IPanelActionLog log = NullActionLog.Instance;
	private IGuiChannel gui = NoGuiChannel.Instance;

	public abstract string Name { get; }

	public abstract string Description { get; }

	protected abstract void Define(PanelCommandBuilder commands);

	public event Action<PanelActionRecord>? Logged;

	public virtual string Version {
		get {
			var informational = GetType().Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
			return informational is { Length: > 0 } ? informational.Split('+')[0] : "0.0.0";
		}
	}

	public IReadOnlyList<PanelCommand> Registered {
		get {
			if (registered is null) {
				var builder = new PanelCommandBuilder();
				Define(builder);
				registered = builder.Build();
			}

			return registered;
		}
	}

	public IReadOnlyList<CommandDefinition> Commands {
		get {
			return definitions ??= Registered.Select(command => command.Definition).ToArray();
		}
	}

	public PanelCommandApp Use(IPanelActionLog? actionLog, IGuiChannel? guiChannel) {
		log = actionLog ?? NullActionLog.Instance;
		gui = guiChannel ?? NoGuiChannel.Instance;
		return this;
	}

	public Task<PanelCommandResult> RunAsync(string line, CommandOrigin origin, CancellationToken cancellationToken = default) {
		ParsedCommand command;

		try {
			command = ParsedCommand.From(line);
		}
		catch (CommandValidationException exception) {
			return Task.FromResult(Finish("", ArgumentLine.Clip(ArgumentLine.Redact(line)), CommandKind.Run, origin, PanelCommandResult.Reject(exception.Message), Stopwatch.GetTimestamp()));
		}

		return RunAsync(command, origin, cancellationToken);
	}

	public Task<PanelCommandResult> RunAsync(IReadOnlyList<string> arguments, CommandOrigin origin, CancellationToken cancellationToken = default) {
		ParsedCommand command;

		try {
			command = ArgumentLine.Parse(arguments);
		}
		catch (CommandValidationException exception) {
			return Task.FromResult(Finish("", ArgumentLine.Join(arguments), CommandKind.Run, origin, PanelCommandResult.Reject(exception.Message), Stopwatch.GetTimestamp()));
		}

		return RunAsync(command, origin, cancellationToken);
	}

	public async Task<PanelCommandResult> RunAsync(ParsedCommand command, CommandOrigin origin, CancellationToken cancellationToken = default) {
		var started = Stopwatch.GetTimestamp();
		var line = ArgumentLine.Describe(command);
		var entry = Registered.FirstOrDefault(candidate => string.Equals(candidate.Text, command.Text, StringComparison.OrdinalIgnoreCase));

		if (entry is null) {
			return Finish(command.Text, line, CommandKind.Run, origin, PanelCommandResult.Reject($"Unknown command '{command.Text}'. Try 'help'."), started);
		}

		PanelCommandResult? result;

		try {
			Validate(command, entry.Definition);
			var context = new PanelCommandContext(Name, command, origin, gui);

			result = entry.Kind == CommandKind.Gui
				? await ForwardAsync(context, entry, cancellationToken)
				: await entry.Handler!(context, cancellationToken);
		}
		catch (CommandValidationException exception) {
			result = PanelCommandResult.Reject(exception.Message);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			Finish(entry.Text, line, entry.Kind, origin, PanelCommandResult.Fail("Cancelled."), started);
			throw;
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			result = PanelCommandResult.Fail(exception.Message);
		}

		return Finish(entry.Text, line, entry.Kind, origin, result ?? PanelCommandResult.Ok(), started);
	}

	public async Task<DtResult> ExecuteAsync(ParsedCommand command, CancellationToken cancellationToken) {
		var result = await RunAsync(command, CommandOrigin.Terminal, cancellationToken);
		return DtResult.Continue(result.Text);
	}

	private async Task<PanelCommandResult> ForwardAsync(PanelCommandContext context, PanelCommand entry, CancellationToken cancellationToken) {
		var arguments = context.Command.Flags.ToDictionary(pair => pair.Key.TrimStart('-'), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
		var delivery = await gui.SendAsync(new GuiCommand(Name, entry.Text, arguments), cancellationToken);

		return delivery.Delivered
			? PanelCommandResult.Ok(delivery.Reply)
			: new PanelCommandResult(ActionOutcome.NotDelivered, delivery.Reason ?? "The panel's window isn't open.");
	}

	private PanelCommandResult Finish(string commandText, string line, CommandKind kind, CommandOrigin origin, PanelCommandResult result, long started) {
		var message = result.Text is { Length: > 0 } text ? ArgumentLine.Clip(text.Split('\n')[0].TrimEnd('\r')) : null;

		var record = new PanelActionRecord(
			DateTimeOffset.Now,
			Name,
			commandText,
			line,
			kind,
			origin,
			result.Outcome,
			message,
			(long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
			Version,
			Environment.ProcessId);

		try {
			log.Write(record);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
		}

		try {
			Logged?.Invoke(record);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
		}

		return result;
	}

	private static void Validate(ParsedCommand command, CommandDefinition definition) {
		var known = definition.Flags.ToDictionary(flag => flag.Text, StringComparer.OrdinalIgnoreCase);

		foreach (var name in command.Flags.Keys) {
			if (!known.TryGetValue(name, out var flag)) {
				throw new CommandValidationException($"{definition.Text} does not accept {name}.");
			}

			if (command.BareFlags.Contains(name) && !flag.IsBoolean) {
				throw new CommandValidationException($"{name} requires a value, e.g. {name}=...");
			}
		}
	}
}
