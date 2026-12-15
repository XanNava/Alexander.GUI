namespace Alexander.Panels.Commands;

/// <include file="Docs/Commands.xml" path="docs/member[@name='GuiCommand']/*" />
public sealed record GuiCommand(string Panel, string Command, IReadOnlyDictionary<string, string> Arguments);

/// <include file="Docs/Commands.xml" path="docs/member[@name='GuiDelivery']/*" />
public sealed record GuiDelivery(bool Delivered, string? Reply = null, string? Reason = null);

/// <include file="Docs/Commands.xml" path="docs/member[@name='IGuiChannel']/*" />
public interface IGuiChannel {
	Task<GuiDelivery> SendAsync(GuiCommand command, CancellationToken cancellationToken);
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='NoGuiChannel']/*" />
public sealed class NoGuiChannel : IGuiChannel {
	public static NoGuiChannel Instance { get; } = new();

	public Task<GuiDelivery> SendAsync(GuiCommand command, CancellationToken cancellationToken) {
		return Task.FromResult(new GuiDelivery(false, Reason: "The panel's window isn't open here, so there is nothing to show it in."));
	}
}

/// <include file="Docs/Commands.xml" path="docs/member[@name='DelegateGuiChannel']/*" />
public sealed class DelegateGuiChannel(Func<GuiCommand, CancellationToken, Task<GuiDelivery>> deliver) : IGuiChannel {
	public Task<GuiDelivery> SendAsync(GuiCommand command, CancellationToken cancellationToken) {
		return deliver(command, cancellationToken);
	}
}
