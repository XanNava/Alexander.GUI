namespace Alexander.Panels.Commands;

/// <include file="Docs/Commands.xml" path="docs/member[@name='PanelCommandProgram']/*" />
public static class PanelCommandProgram {
	public static async Task<int> RunAsync(
		PanelCommandApp app,
		string[] arguments,
		TextWriter? output = null,
		TextWriter? error = null,
		IPanelActionLog? log = null,
		IGuiChannel? gui = null,
		CancellationToken cancellationToken = default) {

		output ??= Console.Out;
		error ??= Console.Error;

		if (arguments.Length == 0 || arguments[0] is "help" or "--help" or "-h" or "/?") {
			Help(app, arguments.Length > 1 ? arguments[1] : null, output);
			return 0;
		}

		if (arguments[0] == "--version") {
			output.WriteLine($"{app.Name} {app.Version}");
			return 0;
		}

		app.Use(log ?? new FilePanelActionLog(FilePanelActionLog.DefaultFolder), gui);
		var result = await app.RunAsync(arguments, CommandOrigin.Exe, cancellationToken);

		if (result.Succeeded) {
			if (result.Text is { Length: > 0 } text) {
				output.WriteLine(text);
			}
		} else {
			error.WriteLine(result.Text);
		}

		return result.ExitCode;
	}

	private static void Help(PanelCommandApp app, string? topic, TextWriter output) {
		var one = topic is null
			? null
			: app.Registered.FirstOrDefault(command => string.Equals(command.Text, topic, StringComparison.OrdinalIgnoreCase));

		if (one is not null) {
			output.WriteLine($"{app.Name} {one.Text} - {one.Definition.Description}");

			foreach (var flag in one.Definition.Flags) {
				output.WriteLine($"  {flag.Text}{(flag.IsBoolean ? "" : " <value>")}  {flag.Description}");
			}

			if (one.Kind == CommandKind.Gui) {
				output.WriteLine("  Changes only what the panel's window shows, so it needs the panel open.");
			}

			return;
		}

		output.WriteLine($"{app.Name} - {app.Description}");
		var width = app.Registered.Count == 0 ? 0 : app.Registered.Max(command => command.Text.Length);

		foreach (var command in app.Registered) {
			var marker = command.Kind == CommandKind.Gui ? "  [panel only]" : "";
			output.WriteLine($"  {command.Text.PadRight(width)}  {command.Definition.Description}{marker}");
		}

		output.WriteLine();
		output.WriteLine($"{app.Name} help <command> shows a command's flags.");
	}
}
