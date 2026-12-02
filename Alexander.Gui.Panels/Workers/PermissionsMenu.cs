using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui.Panels.Workers;

// The Permissions button's drop-down (the Worker window's header, and next
// to every send to an AI step) and the Permissions panel's contents: a row
// for each setting - Create, Overwrite, Edit, Rename, Move, Delete - with
// two switches, Internal (inside AI folders: folders AI steps made) and
// External (anywhere else); plus All on / Default / All off. A step's menu
// also has "Use the worker's": while it's ticked the step has no
// permissions of its own and follows the worker's.
// Every change is written at once (write) and the button repainted.
public static class PermissionsMenu {
	// read: the permissions that count now, and the step's own (null = it
	// uses the worker's; always non-null for the worker itself).
	// write: the new own permissions (null = use the worker's).
	// inherited: the worker's, for a step's menu; null for the worker's own menu.
	public static void Attach(
		Button button,
		Func<(AiPermissions Effective, AiPermissions? Own)> read,
		Action<AiPermissions?> write,
		Func<AiPermissions>? inherited = null) {

		var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
		button.Flyout = flyout;
		flyout.Opening += (_, _) => flyout.Content = Build(read, value => {
			write(value);
			Paint(button, read().Effective, read().Own is null && inherited is not null);
		}, inherited);
		Paint(button, read().Effective, read().Own is null && inherited is not null);
	}

	// The settings themselves (the drop-down's content; the Permissions panel shows it too).
	public static FrameworkElement Build(
		Func<(AiPermissions Effective, AiPermissions? Own)> read,
		Action<AiPermissions?> write,
		Func<AiPermissions>? inherited = null) {

		var panel = new StackPanel { Spacing = 4, MinWidth = 340, MaxWidth = 420 };
		panel.Children.Add(new TextBlock { Text = "Permissions", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
		panel.Children.Add(new TextBlock {
			Text = (inherited is null ? "What this worker's AI steps may do with files. " : "What this AI step may do with files. ") +
				"Internal = inside an AI folder (a folder an AI step made - it makes one per folder, in the worker's folder first). " +
				"External = anywhere else: your own files. What a step made itself it may always change. Each change is backed up; /undo puts it back.",
			FontSize = 11,
			Opacity = 0.7,
			TextWrapping = TextWrapping.Wrap,
			Margin = new Thickness(0, 0, 0, 2)
		});

		var switches = new Dictionary<string, (ToggleSwitch Internal, ToggleSwitch External)>();
		var showing = false;
		CheckBox? useWorker = null;

		// Beyond files (built below the grid): sub-workers, the usage cap, best-guess answers.
		// (declared first: the switches' handlers call FromSwitches, which reads them all)
		ToggleSwitch subWorkers = null!;
		ToggleSwitch guessAnswers = null!;
		var stopAt = new ComboBox { MinWidth = 76, Height = 28, MinHeight = 0, FontSize = 12, Padding = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };

		foreach (var percent in StopAtChoices) {
			stopAt.Items.Add(Percent(percent));
		}

		subWorkers = ExtraSwitch();
		guessAnswers = ExtraSwitch();

		AiPermissions FromSwitches() {
			var permissions = AiPermissions.Default();

			foreach (var (name, _, scope) in permissions.Settings) {
				scope.Internal = switches[name].Internal.IsOn;
				scope.External = switches[name].External.IsOn;
			}

			permissions.SubWorkers = subWorkers.IsOn;
			permissions.GuessAnswers = guessAnswers.IsOn;
			permissions.StopAtPercent = stopAt.SelectedItem is string chosen && ParsePercent(chosen) is { } picked ? picked : AiPermissions.DefaultStopAtPercent;
			return permissions;
		}

		ToggleSwitch ExtraSwitch() {
			var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, Width = 52, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
			toggle.Toggled += (_, _) => {
				if (!showing) {
					write(FromSwitches());
					Show();
				}
			};
			return toggle;
		}

		void Show() {
			var (effective, own) = read();
			var follows = inherited is not null && own is null;
			showing = true;

			try {
				if (useWorker is not null) {
					useWorker.IsChecked = follows;
				}

				foreach (var (name, _, scope) in effective.Settings) {
					var (inside, outside) = switches[name];

					if (inside.IsOn != scope.Internal) {
						inside.IsOn = scope.Internal;
					}

					if (outside.IsOn != scope.External) {
						outside.IsOn = scope.External;
					}

					inside.IsEnabled = outside.IsEnabled = !follows;
				}

				if (subWorkers.IsOn != effective.SubWorkers) {
					subWorkers.IsOn = effective.SubWorkers;
				}

				if (guessAnswers.IsOn != effective.GuessAnswers) {
					guessAnswers.IsOn = effective.GuessAnswers;
				}

				// The cap's own value, even if it isn't one of the steps (a hand-edited 55): it's added.
				var label = Percent(Math.Clamp(effective.StopAtPercent, 1, 100));

				if (!stopAt.Items.Contains(label)) {
					stopAt.Items.Add(label);
				}

				if (!Equals(stopAt.SelectedItem, label)) {
					stopAt.SelectedItem = label;
				}

				subWorkers.IsEnabled = guessAnswers.IsEnabled = stopAt.IsEnabled = !follows;
			}
			finally {
				showing = false;
			}
		}

		if (inherited is not null) {
			useWorker = new CheckBox { Content = "Use the worker's permissions", FontSize = 12 };
			ToolTipService.SetToolTip(useWorker, "Ticked: this step follows the worker's permissions (header menu / Permissions panel). Untick to give it its own.");
			useWorker.Click += (_, _) => {
				// Untick: start its own from what it had (the worker's).
				write(useWorker.IsChecked == true ? null : inherited().Copy());
				Show();
			};
			panel.Children.Add(useWorker);
		}

		// Setting | Internal | External
		var grid = new Grid { ColumnSpacing = 8, RowSpacing = 0 };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

		void Cell(FrameworkElement element, int row, int column) {
			Grid.SetRow(element, row);
			Grid.SetColumn(element, column);
			grid.Children.Add(element);
		}

		grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Cell(new TextBlock { Text = "Internal", FontSize = 11, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center }, 0, 1);
		Cell(new TextBlock { Text = "External", FontSize = 11, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center }, 0, 2);

		ToggleSwitch Switch() {
			var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, Width = 52, HorizontalAlignment = HorizontalAlignment.Center };
			toggle.Toggled += (_, _) => {
				if (!showing) {
					write(FromSwitches());
					Show();
				}
			};
			return toggle;
		}

		var row = 1;

		foreach (var (name, label, _) in AiPermissions.Default().Settings) {
			grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			Cell(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }, row, 0);

			var inside = Switch();
			var outside = Switch();
			ToolTipService.SetToolTip(inside, $"{name} inside AI folders");
			ToolTipService.SetToolTip(outside, $"{name} anywhere else (your own files)");
			Cell(inside, row, 1);
			Cell(outside, row, 2);
			switches[name] = (inside, outside);
			row++;
		}

		panel.Children.Add(grid);

		// Sub-workers, the Claude usage cap and best-guess answers: not about files, but they are
		// permissions too (what a worker's AI steps may do on their own).
		panel.Children.Add(new TextBlock { Text = "Sub-workers and questions", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
		panel.Children.Add(new TextBlock {
			Text = "Give an AI step an end goal (the box under its instruction) and, with sub-workers allowed, it asks the AI for the steps that reach the goal, " +
				"makes a worker for each and runs them in order. Those workers aren't run once the Claude usage is at the cap.",
			FontSize = 11,
			Opacity = 0.7,
			TextWrapping = TextWrapping.Wrap,
			Margin = new Thickness(0, 0, 0, 2)
		});

		var extras = new Grid { ColumnSpacing = 8, RowSpacing = 2 };
		extras.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		extras.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

		void ExtraRow(int at, string label, string tip, FrameworkElement control) {
			extras.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			var text = new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
			ToolTipService.SetToolTip(text, tip);
			ToolTipService.SetToolTip(control, tip);
			Grid.SetRow(text, at);
			Grid.SetRow(control, at);
			Grid.SetColumn(control, 1);
			extras.Children.Add(text);
			extras.Children.Add(control);
		}

		ExtraRow(0, "Allow sub worker creation",
			"On: an AI step with an end goal asks the AI for the steps to reach it, makes a sub-worker for each and runs them in order. Needs the goal box filled in.",
			subWorkers);

		ExtraRow(1, "Stop sub workers at this much Claude usage",
			"Sub-workers aren't run (and no plan is made) once the Claude app's usage - or the AI budget - is at this share. Applies while sub worker creation is on.",
			stopAt);

		ExtraRow(2, "Generate best guess answer for questions",
			"On: when an AI step asks questions, the AI is asked for its best guess at each answer, instead of waiting for you. Edit a guess to give your own.",
			guessAnswers);

		stopAt.SelectionChanged += (_, _) => {
			if (!showing && stopAt.SelectedItem is not null) {
				write(FromSwitches());
				Show();
			}
		};

		panel.Children.Add(extras);

		var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };

		Button Choice(string text, string tip, Func<AiPermissions> make) {
			var button = new Button { Content = text, FontSize = 12, Height = 26, MinHeight = 0, Padding = new Thickness(8, 0, 8, 0) };
			ToolTipService.SetToolTip(button, tip);
			button.Click += (_, _) => {
				// These set the file permissions: sub-workers, the cap and the guesses stay as they are.
				write(make().WithExtrasOf(read().Effective));
				Show();
			};
			buttons.Children.Add(button);
			return button;
		}

		Choice("All on (unsafe)", "Everything, inside and outside AI folders", AiPermissions.All);
		Choice("Default", "Everything inside AI folders, nothing outside", AiPermissions.Default);
		Choice("All off", "Nothing - not even inside AI folders (it can only change what it makes in the same step)", AiPermissions.None);
		panel.Children.Add(buttons);

		Show();
		return panel;
	}

	// The usage cap's drop-down: 10% steps (a value that isn't one - set by hand in the file - is added).
	private static readonly int[] StopAtChoices = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];

	private static string Percent(int value) => $"{value}%";

	private static int? ParsePercent(string text) {
		return int.TryParse(text.TrimEnd('%'), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, 1, 100) : null;
	}

	// "Permissions" - red with ⚠ while anything outside AI folders is
	// allowed; the tooltip says what's set. follows: a step that uses the worker's.
	public static void Paint(Button button, AiPermissions effective, bool follows = false) {
		button.Content = effective.AnyExternal ? "⚠ Permissions" : "Permissions";

		if (effective.AnyExternal) {
			button.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xB8, 0x32, 0x20));
			button.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
		} else {
			button.ClearValue(Control.BackgroundProperty);
			button.ClearValue(Control.ForegroundProperty);
		}

		ToolTipService.SetToolTip(button, $"Permissions: {effective.Names()}{(follows ? " - the worker's" : "")}. Click to set each one, inside and outside AI folders");
	}
}
