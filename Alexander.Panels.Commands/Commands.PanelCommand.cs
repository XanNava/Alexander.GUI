using System.Globalization;

using Alexander.Services.Contracts;

namespace Alexander.Panels.Commands;

/// <include file="Docs/Commands.xml" path="docs/member[@name='CommandKind']/*" />
public enum CommandKind {
	Run,
	Gui
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='CommandOrigin']/*" />
public enum CommandOrigin {
	Gui,
	Terminal,
	Exe,
	Script
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='ActionOutcome']/*" />
public enum ActionOutcome {
	Ok,
	Failed,
	Rejected,
	NotDelivered
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PanelCommandHandler']/*" />
public delegate Task<PanelCommandResult> PanelCommandHandler(PanelCommandContext context, CancellationToken cancellationToken);

/// <include file="Docs/Commands.xml" path="docs/member[@name='PanelCommand']/*" />
public sealed record PanelCommand(CommandDefinition Definition, CommandKind Kind, PanelCommandHandler? Handler) {
	public string Text {
		get {
			return Definition.Text;
		}
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PanelCommandResult']/*" />
public sealed record PanelCommandResult(ActionOutcome Outcome, string? Text = null) {
	public bool Succeeded {
		get {
			return Outcome == ActionOutcome.Ok;
		}
	}

	public int ExitCode {
		get {
			return Outcome switch {
				ActionOutcome.Ok => 0,
				ActionOutcome.Rejected => 2,
				ActionOutcome.NotDelivered => 3,
				_ => 1
			};
		}
	}

	public static PanelCommandResult Ok(string? text = null) {
		return new PanelCommandResult(ActionOutcome.Ok, text);
	}

	public static PanelCommandResult Fail(string message) {
		return new PanelCommandResult(ActionOutcome.Failed, message);
	}

	public static PanelCommandResult Reject(string message) {
		return new PanelCommandResult(ActionOutcome.Rejected, message);
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PanelCommandContext']/*" />
public sealed class PanelCommandContext(string panel, ParsedCommand command, CommandOrigin origin, IGuiChannel gui) {
	public string Panel { get; } = panel;

	public ParsedCommand Command { get; } = command;

	public CommandOrigin Origin { get; } = origin;

	public IGuiChannel Gui { get; } = gui;

	public bool Has(string flag) {
		return Command.Flags.ContainsKey(flag);
	}

	public string Required(string flag) {
		return Command.Required(flag);
	}

	public string? Value(string flag) {
		return Command.Flags.TryGetValue(flag, out var value) ? value : null;
	}

	public string Value(string flag, string fallback) {
		return Value(flag) is { Length: > 0 } value ? value : fallback;
	}

	public bool Switch(string flag) {
		return Command.Flags.TryGetValue(flag, out var value) && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
	}

	public int Int(string flag, int fallback) {
		if (Value(flag) is not { Length: > 0 } text) {
			return fallback;
		}

		if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) {
			throw new CommandValidationException($"{flag} must be a whole number.");
		}

		return number;
	}

	public Task<GuiDelivery> ToGuiAsync(string command, CancellationToken cancellationToken, params (string Name, string Value)[] arguments) {
		var map = arguments.ToDictionary(argument => argument.Name, argument => argument.Value, StringComparer.OrdinalIgnoreCase);
		return Gui.SendAsync(new GuiCommand(Panel, command, map), cancellationToken);
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PanelCommandBuilder']/*" />
public sealed class PanelCommandBuilder {
	private readonly List<PanelCommand> commands = [];

	public PanelCommandBuilder Run(string text, string description, PanelCommandHandler handler, params CommandFlag[] flags) {
		Add(new PanelCommand(new CommandDefinition(text, description, flags), CommandKind.Run, handler));
		return this;
	}

	public PanelCommandBuilder Gui(string text, string description, params CommandFlag[] flags) {
		Add(new PanelCommand(new CommandDefinition(text, description, flags), CommandKind.Gui, null));
		return this;
	}

	internal IReadOnlyList<PanelCommand> Build() {
		return commands.ToArray();
	}

	private void Add(PanelCommand command) {
		if (commands.Any(existing => string.Equals(existing.Text, command.Text, StringComparison.OrdinalIgnoreCase))) {
			throw new InvalidOperationException($"Two commands are both called '{command.Text}'.");
		}

		commands.Add(command);
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='PanelFlag']/*" />
public static class PanelFlag {
	public static CommandFlag Value(string name, string description) {
		return new CommandFlag(name, description);
	}

	public static CommandFlag Switch(string name, string description) {
		return new CommandFlag(name, description, IsBoolean: true);
	}
}
