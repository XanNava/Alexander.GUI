using Alexander.Gui.Panels.Phone;
using Alexander.Gui.Panels.Relay;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Workers;

// A worker's users: the people (the Users panel's list - the tokens made in the Relay panel) this worker is shown to on the web app.
//   * the list is the worker's own (WorkerFile.Users, saved in its .wrk: the ids only, never a token);
//   * everyone on it also sees its sub-workers (WorkerFile.Parent, any depth) - tick a worker and its whole tree is shared;
//   * a project (the Projects panel) that lists the worker shares it with the project's users as well, without anyone being added here;
//   * what a user sees of a worker is what a friend always saw: its name, state, the end of its last output, a TL;DR if there is one, the questions
//     it waits on - never its commands, prompts or folders; they can answer or carry it on only if the owner switched "May answer" on for them in
//     the Relay panel, and never for a worker that may change files outside its folders (PhoneRuns.Risks).
// Ticking someone here shares nothing by itself until the relay is on and that person has a token: it only says who may see it.
internal static class WorkerUsers {
	// "none", or how many, for a button or a tooltip.
	public static string Count(IReadOnlyCollection<string>? users) => users is { Count: > 0 } ? users.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";

	// The dialog. Saves through WorkerFile.UpdateState (the Worker windows are told) when OK is pressed; returns whether it changed anything.
	public static async Task<bool> EditAsync(XamlRoot? xamlRoot, string path, Action<string> say) {
		WorkerFile file;

		try {
			file = WorkerFile.Load(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			say($"Couldn't read {System.IO.Path.GetFileName(path)}: {exception.Message}");
			return false;
		}

		var name = System.IO.Path.GetFileNameWithoutExtension(path);
		var agent = RelayAgent.Current;
		var friends = agent?.Friends.List() ?? [];
		var now = DateTimeOffset.UtcNow;
		var current = new HashSet<string>(file.Users ?? [], StringComparer.Ordinal);

		var body = new StackPanel { Spacing = 4, MinWidth = 440 };

		body.Children.Add(new TextBlock {
			Text = $"The users you tick see {name} on the web app, and its sub-workers too: its name, whether it is running or waiting, the end of its last output, a TL;DR if one was made, and the questions it is waiting on.",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 12,
			Opacity = 0.8,
			Margin = new Thickness(0, 0, 0, 6)
		});

		if (file.Parent is { Length: > 0 } parent) {
			body.Children.Add(Note($"It is a sub-worker of {System.IO.Path.GetFileNameWithoutExtension(parent)}: whoever that one is shown to sees this one already."));
		}

		if (PhoneRuns.Risks(file).Count > 0) {
			body.Children.Add(Note("This worker may change files outside its folders (or runs every other worker): users can look at it but never start it - only you can."));
		}

		var boxes = new List<(CheckBox Box, string Id)>();

		foreach (var friend in friends) {
			var who = friend.Display.Length > 0 ? friend.Display : friend.Label;
			var state = friend.Active(now) ? "" : "  (ran out)";
			var box = new CheckBox { Content = $"{who}  ·  {friend.Id}{state}", IsChecked = current.Contains(friend.Id), MinHeight = 0, Opacity = friend.Active(now) ? 1 : 0.6 };
			boxes.Add((box, friend.Id));
			body.Children.Add(box);
		}

		// Listed before, not there now (the token was revoked): kept as it is unless unticked.
		foreach (var missing in current.Where(id => friends.All(friend => friend.Id != id)).Order(StringComparer.Ordinal)) {
			var box = new CheckBox { Content = $"(a user that no longer exists)  ·  {missing}", IsChecked = true, MinHeight = 0, Opacity = 0.6 };
			boxes.Add((box, missing));
			body.Children.Add(box);
		}

		if (boxes.Count == 0) {
			body.Children.Add(new TextBlock {
				Text = agent is null
					? "The relay agent isn't running yet (the panels are loading) - try again in a moment."
					: "There are no users yet. Make a token for someone in the Relay panel (Add a user…); they then show up here and in the Users panel.",
				TextWrapping = TextWrapping.Wrap,
				Opacity = 0.7
			});
		}

		var dialog = new ContentDialog {
			Title = $"Users of {name}",
			Content = new ScrollViewer { Content = body, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
			PrimaryButtonText = "Save",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = xamlRoot,
			IsPrimaryButtonEnabled = boxes.Count > 0
		};

		ContentDialogResult result;

		try {
			result = await dialog.ShowAsync();
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			// Another dialog is open.
			return false;
		}

		if (result != ContentDialogResult.Primary) {
			return false;
		}

		var chosen = boxes.Where(pair => pair.Box.IsChecked == true).Select(pair => pair.Id).ToList();

		if (chosen.Count == current.Count && chosen.All(current.Contains)) {
			return false;
		}

		if (!WorkerFile.UpdateState(path, worker => worker.SetUsers(chosen))) {
			say($"Couldn't save the users of {name}.");
			return false;
		}

		say(chosen.Count == 0
			? $"{name} is shown to no one now."
			: $"{name} and its sub-workers are shown to {chosen.Count} user{(chosen.Count == 1 ? "" : "s")} (they see it on the web app within a minute).");

		return true;
	}

	private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, FontStyle = Windows.UI.Text.FontStyle.Italic, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 4) };
}
