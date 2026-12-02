using System.Globalization;

using Alexander.Hosting;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Alexander.Gui;

// "Ask AI" on a folder. Two steps in one dialog:
//
//   1. Ask    - your text, the AI client to use, and the cost box: about
//               how many tokens the request will load (your text plus the
//               template of Alexander's commands, for the plan and the
//               review pass) and roughly what each saved client would
//               charge for it.
//   2. Review - the commands found in the AI's answer, each with the
//               review pass's verdict and reason, ticked when it said
//               "run"; commands Alexander doesn't allow AI plans to use
//               are shown, greyed, with why. The cost box now shows what
//               the two requests really used.
//
// Nothing runs from here: the ticked commands come back to the caller,
// which runs them in the folder's command window.
internal static class AiCommandDialog {
	// The commands to run, in order; empty when cancelled.
	public static async Task<IReadOnlyList<string>> ShowAsync(XamlRoot root, IWorkbench workbench, ShellSession session, string folder) {
		var theme = workbench.Theme;
		var small = theme.Style.SmallFontSize;
		var mono = new FontFamily(workbench.Fonts.MonoFamily);

		var prompt = new TextBox {
			PlaceholderText = "What should happen in this folder?",
			AcceptsReturn = true,
			TextWrapping = TextWrapping.Wrap,
			MinHeight = 80
		};

		var profiles = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
		var cost = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = small, IsTextSelectionEnabled = true };
		var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = GuiTheme.Brush(theme.View.Danger), Visibility = Visibility.Collapsed };

		var costBox = new Border {
			Child = cost,
			Padding = new Thickness(8, 6, 8, 6),
			CornerRadius = new CornerRadius(4),
			BorderThickness = new Thickness(1),
			BorderBrush = theme.Border,
			Background = theme.Surface
		};

		var askPanel = new StackPanel { Spacing = 8, MinWidth = 460 };
		askPanel.Children.Add(Muted($"In {folder}", small, theme));
		askPanel.Children.Add(prompt);
		askPanel.Children.Add(Muted("AI client", small, theme));
		askPanel.Children.Add(profiles);
		askPanel.Children.Add(Muted("Cost", small, theme));
		askPanel.Children.Add(costBox);
		askPanel.Children.Add(Muted(
			"Your text, the folder's path and the names in it go to the chosen AI client, wrapped in a template listing " +
			"Alexander's commands. A second request reviews each command it suggests. Nothing runs until you tick it and confirm.",
			small,
			theme));
		askPanel.Children.Add(error);

		var dialog = new ContentDialog {
			Title = "Ask AI",
			Content = new ScrollViewer { Content = askPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
			PrimaryButtonText = "Ask AI",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			IsPrimaryButtonEnabled = false,
			XamlRoot = root,
			RequestedTheme = theme.ElementTheme
		};

		PlannerInfoState? info = null;
		CommandPlanState? plan = null;
		var choices = new List<(CheckBox Box, string Text)>();
		var estimateVersion = 0;

		PlannerProfileState? Selected() {
			return info is not null && profiles.SelectedIndex >= 0 && profiles.SelectedIndex < info.Profiles.Count
				? info.Profiles[profiles.SelectedIndex]
				: null;
		}

		void ShowEstimate() {
			if (info is null) {
				return;
			}

			if (info.Profiles.Count == 0) {
				cost.Text = "No AI client is set up yet. In a command window: /ai set --id=<name> --provider=claude --model=<model> " +
					"--api-key-env=ANTHROPIC_API_KEY, then /ai use --id=<name>.";
				dialog.IsPrimaryButtonEnabled = false;
				return;
			}

			var profile = Selected();

			var limits =
				$"Today: {Money(info.SpentToday)} spent" +
				(info.MaxPerDay is { } perDay ? $" of your {Money(perDay)} daily limit" : " (no daily limit)") +
				(info.MaxPerRequest is { } perRequest ? $"; per-request limit {Money(perRequest)}" : "") +
				". Limits are set in ai-prices.json.";

			cost.Text =
				$"Load: about {info.EstimatedInputTokens:N0} tokens sent (your text and the command template, for the plan and the review), " +
				$"about {info.AssumedOutputTokens:N0} back (assumed).\n" +
				(profile is null ? "" : $"With {profile.Model}: about {Money(profile.EstimatedCost)}.\n") +
				limits +
				(profile?.ProviderLimits is { } provider ? $"\nProvider limits for {profile.Id}: {provider}." : "");

			// A limit that would be broken: say which, and don't send.
			if (profile?.Blocked is { } blocked) {
				error.Text = blocked;
				error.Visibility = Visibility.Visible;
			} else if (plan is null) {
				error.Visibility = Visibility.Collapsed;
			}

			dialog.IsPrimaryButtonEnabled = prompt.Text.Trim().Length > 0 && profile is not null && profile.Blocked is null;
		}

		// The cheapest priced client is pointed out; which to use stays yours.
		void FillProfiles() {
			var keep = Selected()?.Id;
			var cheapest = info!.Profiles.Where(profile => profile.EstimatedCost is not null).MinBy(profile => profile.EstimatedCost);

			profiles.ItemsSource = info.Profiles
				.Select(profile =>
					$"{profile.Id} · {profile.Model} ({profile.Provider}) · about {Money(profile.EstimatedCost)}" +
					(profile == cheapest && info.Profiles.Count > 1 ? " · lowest estimate" : "") +
					(profile.IsDefault ? " · default" : ""))
				.ToList();

			var index = info.Profiles.ToList().FindIndex(profile => profile.Id == keep);

			if (index < 0) {
				index = info.Profiles.ToList().FindIndex(profile => profile.IsDefault);
			}

			profiles.SelectedIndex = info.Profiles.Count == 0 ? -1 : Math.Max(0, index);
		}

		// Re-estimated a moment after typing stops.
		async Task EstimateAsync() {
			var version = ++estimateVersion;
			await Task.Delay(350);

			if (version != estimateVersion) {
				return;
			}

			try {
				var latest = await session.PlanInfoAsync(prompt.Text, folder);

				if (version != estimateVersion || plan is not null) {
					return;
				}

				info = latest;
				FillProfiles();
				ShowEstimate();
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				cost.Text = $"No estimate: {exception.Message}";
			}
		}

		void ShowPlan(CommandPlanState result) {
			var panel = new StackPanel { Spacing = 8, MinWidth = 460 };

			// It stopped short (the review was refused, or a limit was hit).
			if (result.Notice is { } notice) {
				panel.Children.Add(new TextBlock {
					Text = notice,
					TextWrapping = TextWrapping.Wrap,
					Foreground = GuiTheme.Brush(theme.View.Danger),
					IsTextSelectionEnabled = true
				});
			}

			if (result.Explanation.Length > 0) {
				panel.Children.Add(new TextBlock { Text = result.Explanation, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
			}

			if (result.Commands.Count == 0) {
				panel.Children.Add(Muted("The AI's answer had no commands to run.", small, theme));
			}

			foreach (var command in result.Commands) {
				var box = new CheckBox {
					IsChecked = command.Verdict == "run",
					IsEnabled = command.Verdict != "blocked",
					Content = new TextBlock { Text = command.Text, FontFamily = mono, TextWrapping = TextWrapping.Wrap }
				};

				box.Checked += (_, _) => UpdateRunButton();
				box.Unchecked += (_, _) => UpdateRunButton();

				var reason = new TextBlock {
					Text = $"{Verdict(command.Verdict)}: {command.Reason}",
					FontSize = small,
					TextWrapping = TextWrapping.Wrap,
					Margin = new Thickness(28, -4, 0, 0),
					Foreground = command.Verdict switch {
						"run" => GuiTheme.Brush(theme.View.Success),
						"blocked" => GuiTheme.Brush(theme.View.Danger),
						_ => theme.Muted
					}
				};

				var row = new StackPanel();
				row.Children.Add(box);
				row.Children.Add(reason);
				panel.Children.Add(row);
				choices.Add((box, command.Text));
			}

			var lines = result.Usage
				.Select(usage =>
					$"{char.ToUpperInvariant(usage.Pass[0])}{usage.Pass[1..]}: {usage.InputTokens:N0} tokens in, {usage.OutputTokens:N0} out" +
					$"{(usage.Estimated ? " (estimated)" : "")} · {Money(usage.Cost)}")
				.Append($"{result.Model} ({result.ProfileId}) · total {Money(result.TotalCost)}");

			cost.Text = string.Join("\n", lines);
			panel.Children.Add(Muted("Cost", small, theme));
			panel.Children.Add(costBox);
			panel.Children.Add(Muted(
				"Ticked commands run in order in this folder's command window, and are logged in its .terminal.log. " +
				"/undo reverses /mkdir, /make, /rm and /cd.",
				small,
				theme));

			dialog.Title = "Review the AI's commands";
			((ScrollViewer)dialog.Content).Content = panel;
			UpdateRunButton();
		}

		void UpdateRunButton() {
			var count = choices.Count(choice => choice.Box.IsChecked == true);
			dialog.PrimaryButtonText = count == 1 ? "Run 1 command" : $"Run {count} commands";
			dialog.IsPrimaryButtonEnabled = count > 0;
		}

		prompt.TextChanged += (_, _) => {
			ShowEstimate();
			EstimateAsync().Forget("Estimating an AI request");
		};

		profiles.SelectionChanged += (_, _) => ShowEstimate();

		// Step 1's button asks, and keeps the dialog open for step 2; step
		// 2's runs (closes it).
		dialog.PrimaryButtonClick += async (_, args) => {
			if (plan is not null) {
				return;
			}

			args.Cancel = true;
			var deferral = args.GetDeferral();
			var profile = Selected();
			dialog.IsPrimaryButtonEnabled = false;
			dialog.PrimaryButtonText = "Asking…";
			error.Visibility = Visibility.Collapsed;

			try {
				plan = await session.PlanAsync(prompt.Text.Trim(), folder, profile?.Id);
				ShowPlan(plan);
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				error.Text = exception.Message;
				error.Visibility = Visibility.Visible;
				dialog.PrimaryButtonText = "Ask AI";
				dialog.IsPrimaryButtonEnabled = true;
			}
			finally {
				deferral.Complete();
			}
		};

		EstimateAsync().Forget("Estimating an AI request");

		var result = await Diagnostics.ShowDialogAsync(dialog);
		estimateVersion++;

		return result == ContentDialogResult.Primary && plan is not null
			? choices.Where(choice => choice.Box.IsChecked == true).Select(choice => choice.Text).ToList()
			: [];
	}

	private static TextBlock Muted(string text, double size, GuiTheme theme) {
		return new TextBlock { Text = text, FontSize = size, Foreground = theme.Muted, TextWrapping = TextWrapping.Wrap };
	}

	private static string Verdict(string verdict) {
		return verdict switch {
			"run" => "Review: run",
			"skip" => "Review: skip",
			"blocked" => "Not allowed",
			_ => "Not reviewed"
		};
	}

	private static string Money(decimal? cost) {
		return cost switch {
			null => "price unknown (add the model to ai-prices.json)",
			< 0.01m => "$" + cost.Value.ToString("0.0000", CultureInfo.InvariantCulture),
			_ => "$" + cost.Value.ToString("0.00", CultureInfo.InvariantCulture)
		};
	}
}
