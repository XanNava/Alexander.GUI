using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Workers;

// The line the gear at the end of an AI step shows under it: a row of toggles for the step's
// settings (AiStepSettings). One class, used in both places the gear is - the end of an AI
// step's line in the Worker window, and the end of a worker's prompt row in the command
// window's worker list - so they look and behave the same, and a change in one is the other's
// at once (both read and write the step's settings in the .wrk).
//
// Each toggle shows its current value, and a click moves it to the other one:
//   Autocompact 400K <-> Keep 1M            (Claude's "Autocompact now defaults to 400K" options)
//   All models <-> This model only          (only while autocompact is on)
//   Sub-workers: on / off / worker's        (a click goes round the three: worker's = follow the
//   Best guesses: on / off / worker's        Permissions menu; the last two are its switches)
//
// The caller says how the settings are read and kept: read gives the step's (null = none set),
// write is given the new ones (null = back to all defaults). worker gives the worker's permissions,
// for what "worker's" means right now.
public sealed class AiStepSettingsLine {
	// Segoe MDL2 Assets: Settings - the gear.
	public const string GearGlyph = "";

	public const string GearTip = "Settings for this AI step: autocompact (400K or keep 1M), this model only, sub-workers, best-guess answers. Click to show or hide the line of toggles under it.";

	public static readonly Brush OnBackground = new SolidColorBrush(Windows.UI.Color.FromArgb(0x55, 0x37, 0x94, 0xFF));
	public static readonly Brush OffBackground = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, 0x80, 0x80, 0x80));
	public static readonly Brush SetForeground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x37, 0x94, 0xFF));

	private readonly Func<AiStepSettings?> read;
	private readonly Action<AiStepSettings?> write;
	private readonly Func<AiPermissions> worker;
	private readonly Button autocompact;
	private readonly Button scope;
	private readonly Button subWorkers;
	private readonly Button guesses;

	// The line itself: put it where it goes.
	public StackPanel Element { get; }

	public AiStepSettingsLine(
		Func<AiStepSettings?> read,
		Action<AiStepSettings?> write,
		Func<AiPermissions> worker,
		FontFamily? font = null,
		double size = 12,
		Brush? foreground = null) {

		(this.read, this.write, this.worker) = (read, write, worker);

		Button Chip(Action<AiStepSettings> change) {
			var chip = new Button {
				Height = 24, MinHeight = 0, MinWidth = 0, Padding = new Thickness(8, 0, 8, 0), FontSize = size,
				BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center
			};

			if (font is not null) {
				chip.FontFamily = font;
			}

			if (foreground is not null) {
				chip.Foreground = foreground;
			}

			chip.Click += (_, _) => Change(change);
			return chip;
		}

		autocompact = Chip(settings => {
			settings.CompactAtTokens = settings.Autocompact ? 0 : AiStepSettings.Autocompact400K;

			// Back to keeping the window: "this model only" goes with it.
			if (!settings.Autocompact) {
				(settings.CompactModelOnly, settings.CompactModel) = (false, null);
			}
		});

		scope = Chip(settings => (settings.CompactModelOnly, settings.CompactModel) = (!settings.CompactModelOnly, null));
		subWorkers = Chip(settings => settings.SubWorkers = Next(settings.SubWorkers));
		guesses = Chip(settings => settings.GuessAnswers = Next(settings.GuessAnswers));

		var label = new TextBlock { Text = "Settings", FontSize = size, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };

		if (font is not null) {
			label.FontFamily = font;
		}

		if (foreground is not null) {
			label.Foreground = foreground;
		}

		Element = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		Element.Children.Add(label);

		foreach (var chip in new[] { autocompact, scope, subWorkers, guesses }) {
			Element.Children.Add(chip);
		}

		Refresh();
	}

	// worker's -> on -> off -> worker's.
	private static bool? Next(bool? value) => value switch {
		null => true,
		true => false,
		false => null
	};

	private void Change(Action<AiStepSettings> change) {
		var settings = (read() ?? new AiStepSettings()).Copy();
		change(settings);
		write(settings.IsDefault ? null : settings);
		Refresh();
	}

	// The toggles as the settings stand now (also called when they changed elsewhere).
	public void Refresh() {
		var settings = read() ?? new AiStepSettings();
		var permissions = worker();

		Paint(autocompact, settings.Autocompact ? "Autocompact 400K" : "Keep 1M", settings.Autocompact,
			"Autocompact: once the conversation is estimated at 400K tokens, its older parts are shortened before the step is sent " +
			"(the first message and the newest turns stay). Off = keep the model's whole window, 1M. Click to switch. " +
			"It works when Alexander sends the step to the model; the Claude app's window keeps its own.");

		Paint(scope, settings.CompactModelOnly ? "This model only" : "All models", settings.CompactModelOnly,
			settings.CompactModelOnly
				? $"Autocompact applies on {(string.IsNullOrEmpty(settings.CompactModel) ? "the model this step answers with (noted at its next answer)" : settings.CompactModel)} only. Click for every model."
				: "Autocompact applies on every model this step runs on. Click for this model only.");
		scope.IsEnabled = settings.Autocompact;

		Paint(subWorkers, Three("Sub-workers", settings.SubWorkers, permissions.SubWorkers), settings.SubWorkers == true,
			"Sub-workers for this step (it needs an end goal): on asks the AI for the steps that reach the goal and runs a worker for each. " +
			"Click goes round: on, off, and the worker's (the Permissions menu).");

		Paint(guesses, Three("Best guesses", settings.GuessAnswers, permissions.GuessAnswers), settings.GuessAnswers == true,
			"Best-guess answers for this step: on asks the AI for its best guess at each question it asks instead of waiting for you. " +
			"Click goes round: on, off, and the worker's (the Permissions menu).");
	}

	private static string Three(string name, bool? own, bool workers) {
		return own is { } value ? $"{name} {(value ? "on" : "off")}" : $"{name}: worker's ({(workers ? "on" : "off")})";
	}

	private static void Paint(Button chip, string text, bool on, string tip) {
		chip.Content = text;
		chip.Background = on ? OnBackground : OffBackground;
		ToolTipService.SetToolTip(chip, tip);
	}

	// The gear on an AI step's line (the Worker window): lit while its line is showing, blue while
	// the step has settings of its own. (The command window's gear is part of its row template.)
	public static void PaintGear(Button gear, AiStepSettings? settings, bool open) {
		if (open) {
			gear.Background = OnBackground;
		} else {
			gear.ClearValue(Control.BackgroundProperty);
		}

		if (settings is { IsDefault: false }) {
			gear.Foreground = SetForeground;
		} else {
			gear.ClearValue(Control.ForegroundProperty);
		}

		ToolTipService.SetToolTip(gear, settings is { IsDefault: false } ? $"{GearTip} Now: {settings.Names()}." : GearTip);
	}
}

// Where a worker's gear line keeps what it sets when it is the command window's (there, the
// step is the worker's first AI step - the one its prompt row shows): read and written in the
// .wrk, and the Worker windows told (WorkerFile.UpdateState), so one showing the same step takes
// the change in.
public static class AiStepSettingsStore {
	public static WorkerCommand? FirstAiStep(WorkerFile file) {
		return file.Commands.FirstOrDefault(command => command.Blocks.Any(block => block.Kind == BlockKinds.Ai));
	}

	// null: none set, or the file has no AI step / can't be read (HasStep says which).
	public static AiStepSettings? Read(string path, out bool hasStep) {
		hasStep = false;

		try {
			var step = FirstAiStep(WorkerFile.Load(path));
			hasStep = step is not null;
			return step?.Settings;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return null;
		}
	}

	public static bool Write(string path, AiStepSettings? settings) {
		return WorkerFile.UpdateState(path, file => {
			if (FirstAiStep(file) is { } step) {
				step.Settings = settings;
			}
		});
	}
}
