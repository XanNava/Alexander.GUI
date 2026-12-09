using System.Globalization;
using System.Text.Json.Nodes;

using Alexander.Gui.Panels.Phone;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Windows.ApplicationModel.DataTransfer;

namespace Alexander.Gui.Panels.Relay;

// The Friends part of the Relay panel (the logic of friends is RelayFriends.cs; this only draws the list and asks the questions):
//   * one card for each friend: the label you gave the token, its id (the part of it that isn't secret), when it runs out, the name the friend
//     gave, when they last used it and how often, how many workers are shared with them, and whether they may answer;
//   * Add a friend: a label and how many days -> the link to send them, shown ONCE (only a hash of the token is kept);
//   * Workers...: which workers this friend sees (a worker is shared with the people you tick, one by one - nothing is shared by default);
//   * May answer: off until you turn it on, for that friend - they can then answer the questions of the workers you share with them and let those
//     carry on (never a worker that may change files outside its folders: that one always needs you);
//   * Revoke: the token stops working at once, on every server.
// Names are free text from strangers: every one is shown as plain text (TextBlock.Text), never as markup.
internal sealed class RelayFriendsView {
	private readonly StackPanel list;
	private readonly TextBlock note;
	private readonly IPanelHost host;
	private readonly Func<XamlRoot?> root;
	private string lastKey = "";

	public RelayFriendsView(StackPanel list, TextBlock note, Button add, IPanelHost host, Func<XamlRoot?> root) {
		this.list = list;
		this.note = note;
		this.host = host;
		this.root = root;
		add.Click += async (_, _) => await AddAsync();
	}

	public void Show(RelayAgent agent, bool force) {
		var friends = agent.Friends.List();
		var unsupported = agent.FriendsUnsupportedTargets();

		var key = string.Join("|", friends.Select(friend =>
			$"{friend.Id}/{friend.Label}/{friend.Nickname}/{friend.Name}/{friend.CanPrompt}/{friend.Shares.Count}/{friend.Expires:O}/{friend.LastSeen:O}/{friend.Visits}")) + "/" + string.Join(",", unsupported);

		if (!force && key == lastKey) {
			return;
		}

		lastKey = key;
		note.Text = unsupported.Count == 0 ? "" : $"{string.Join(", ", unsupported)} {(unsupported.Count == 1 ? "doesn't" : "don't")} know friends yet: deploy {(unsupported.Count == 1 ? "it" : "them")} again (Deploy-*.ps1 -Update) and friends work there. Nothing else changes.";
		note.Visibility = unsupported.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
		list.Children.Clear();

		if (friends.Count == 0) {
			list.Children.Add(new TextBlock { Text = "No friends yet. \"Add a friend\" makes a token and a link to send them.", FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
			return;
		}

		foreach (var friend in friends) {
			list.Children.Add(Card(agent, friend));
		}
	}

	private UIElement Card(RelayAgent agent, FriendRecord friend) {
		var now = DateTimeOffset.UtcNow;
		var panel = new StackPanel { Spacing = 3 };
		var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		head.Children.Add(new TextBlock { Text = friend.Display.Length > 0 ? friend.Display : friend.Label, FontWeight = FontWeights.SemiBold });

		if (!friend.Active(now)) {
			head.Children.Add(new TextBlock { Text = "✕ run out", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xF8, 0x51, 0x49)), VerticalAlignment = VerticalAlignment.Center });
		}

		panel.Children.Add(head);
		panel.Children.Add(Line($"Token {friend.Id} · label \"{friend.Label}\" · {(friend.Expires is { } until ? (friend.Active(now) ? "good until " : "ran out ") + Local(until) : "no end date")}", dim: true));

		panel.Children.Add(Line(friend.Name.Length > 0
			? $"Used by \"{friend.Name}\"{(friend.Nickname.Length > 0 ? $" (you call them {friend.Nickname})" : "")}"
			: "No name given yet (they type it in the page's menu the first time)."));

		panel.Children.Add(Line(friend.LastSeen is { } seen ? $"Last used {Local(seen)} · {friend.Visits} visit{(friend.Visits == 1 ? "" : "s")}{(friend.FirstSeen is { } first ? $" · first {Local(first)}" : "")}" : "Never used."));
		panel.Children.Add(Line($"{friend.Shares.Count} worker{(friend.Shares.Count == 1 ? "" : "s")} shared · {(friend.CanPrompt ? "may answer their questions and let them carry on" : "may only look")}"));

		var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
		buttons.Children.Add(MakeButton("Workers…", async () => await SharesAsync(agent, friend)));
		buttons.Children.Add(MakeButton(friend.CanPrompt ? "May answer: on" : "May answer: off", async () => await PromptAsync(agent, friend)));
		buttons.Children.Add(MakeButton("Name…", async () => await NameAsync(agent, friend)));

		buttons.Children.Add(MakeButton("Revoke", async () => {
			if (await ConfirmAsync($"Revoke {friend.Label}?", "The token stops working at once, on every server, and what was put out for it is overwritten. The link they were given is dead. This can't be undone (make a new token if you change your mind).", "Revoke")) {
				agent.RemoveFriend(friend.Id);
				Show(agent, force: true);
			}
		}));

		panel.Children.Add(buttons);

		return new Border {
			Child = panel,
			Padding = new Thickness(10, 8, 10, 8),
			CornerRadius = new CornerRadius(4),
			BorderThickness = new Thickness(1),
			BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 128, 128, 128))
		};
	}

	// --- add -------------------------------------------------------------------------------------------------------------

	private async Task AddAsync() {
		if (RelayAgent.Current is not { } agent) {
			return;
		}

		var label = new TextBox { PlaceholderText = "Who is it for? (e.g. Dave)", MaxLength = 60, MinWidth = 320 };
		var days = new TextBox { Text = FriendStore.DefaultDays.ToString(CultureInfo.InvariantCulture), MaxLength = 3, Width = 80 };
		var form = new StackPanel { Spacing = 8, MaxWidth = 460 };
		form.Children.Add(new TextBlock { Text = "A friend gets a link that opens a page of their own. It shows only the workers you share with them, one by one. They can't reach anything else on this PC, and you can revoke the link at any time.", TextWrapping = TextWrapping.Wrap });
		form.Children.Add(new TextBlock { Text = "Label (only you see it)", FontSize = 12, Opacity = 0.7 });
		form.Children.Add(label);
		form.Children.Add(new TextBlock { Text = "Good for how many days (1 to 365)", FontSize = 12, Opacity = 0.7 });
		form.Children.Add(days);

		var dialog = new ContentDialog { Title = "Add a friend", Content = form, PrimaryButtonText = "Make the link", CloseButtonText = "Cancel", XamlRoot = root() };

		if (await ShowAsync(dialog) != ContentDialogResult.Primary) {
			return;
		}

		var targets = agent.FriendTargets();
		var (friend, code, error) = agent.Friends.Create(label.Text, int.TryParse(days.Text, out var number) ? number : FriendStore.DefaultDays, targets);

		if (friend is null || code is null) {
			host.Report($"No friend added: {error}.", isError: true);
			return;
		}

		agent.Note($"friend {friend.Id} made ({friend.Label})");
		Show(agent, force: true);

		var first = targets.FirstOrDefault(target => target.Name == agent.Status().Active);
		var link = $"{(first.Url ?? targets[0].Url)}/friend#{code}";

		var box = new TextBox { Text = link, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = false, MinWidth = 420, MaxHeight = 120 };
		var result = new StackPanel { Spacing = 8, MaxWidth = 480 };
		result.Children.Add(new TextBlock { Text = $"The link for {friend.Label}. It is shown once: Alexander keeps only a hash of the token, so a lost link can't be shown again (revoke it and make another).", TextWrapping = TextWrapping.Wrap });
		result.Children.Add(box);
		result.Children.Add(new TextBlock { Text = "Send it to them yourself (a message or an email, not a public place). Anyone who has it sees what you share with them. Nothing is shared yet: tick workers with \"Workers…\".", TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 });

		var shown = new ContentDialog { Title = "Link made", Content = result, PrimaryButtonText = "Copy link", CloseButtonText = "Done", XamlRoot = root() };

		if (await ShowAsync(shown) == ContentDialogResult.Primary) {
			Copy(link, "Link copied. Paste it into your message to them, then clear the clipboard.");
		}
	}

	// --- workers ---------------------------------------------------------------------------------------------------------

	private async Task SharesAsync(RelayAgent agent, FriendRecord friend) {
		var projects = new List<(string Project, List<(string Id, string Name, string Folder)> Workers)>();

		try {
			var (status, json) = await PhoneApi.HandleAsync("GET", "/v1/projects", "", "", "pc", false, CancellationToken.None);

			if (status == 200 && JsonNode.Parse(json)?["projects"] is JsonArray found) {
				foreach (var project in found.OfType<JsonObject>()) {
					var id = project["id"]?.GetValue<string>() ?? "";
					var (workerStatus, workerJson) = await PhoneApi.HandleAsync("GET", $"/v1/projects/{Uri.EscapeDataString(id)}/workers", "", "", "pc", false, CancellationToken.None);
					var workers = new List<(string, string, string)>();

					if (workerStatus == 200 && JsonNode.Parse(workerJson)?["workers"] is JsonArray array) {
						foreach (var worker in array.OfType<JsonObject>()) {
							workers.Add((worker["id"]?.GetValue<string>() ?? "", worker["name"]?.GetValue<string>() ?? "", worker["folder"]?.GetValue<string>() ?? ""));
						}
					}

					projects.Add((project["name"]?.GetValue<string>() ?? id, workers));
				}
			}
		}
		catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or FormatException) {
			host.Report("The workers couldn't be listed just now.", isError: true);
			return;
		}

		var boxes = new List<(CheckBox Box, string Id)>();
		var known = projects.SelectMany(project => project.Workers).Select(worker => worker.Id).ToHashSet(StringComparer.Ordinal);
		var body = new StackPanel { Spacing = 2 };

		body.Children.Add(new TextBlock {
			Text = $"{(friend.Display.Length > 0 ? friend.Display : friend.Label)} will see, for each worker you tick: its name, whether it is running or waiting, the end of its last output, a TL;DR if you already made one, and the questions it is waiting on. Look at the output of the ones you tick first: it is shown as it is.",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 12,
			Opacity = 0.8,
			Margin = new Thickness(0, 0, 0, 8)
		});

		foreach (var (project, workers) in projects) {
			body.Children.Add(new TextBlock { Text = project, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });

			foreach (var (id, name, folder) in workers) {
				var box = new CheckBox { Content = folder.Length > 0 ? $"{name}  ({folder})" : name, IsChecked = friend.Shares.Contains(id, StringComparer.Ordinal), MinHeight = 0 };
				boxes.Add((box, id));
				body.Children.Add(box);
			}
		}

		// Shared before, not found now (its drive is away, it was moved): kept as it is unless unticked.
		foreach (var missing in friend.Shares.Where(id => !known.Contains(id))) {
			var box = new CheckBox { Content = "(a worker that can't be found right now)", IsChecked = true, MinHeight = 0, Opacity = 0.6 };
			boxes.Add((box, missing));
			body.Children.Add(box);
		}

		if (boxes.Count == 0) {
			body.Children.Add(new TextBlock { Text = "No workers found.", Opacity = 0.7 });
		}

		var dialog = new ContentDialog {
			Title = $"Workers shared with {(friend.Display.Length > 0 ? friend.Display : friend.Label)}",
			Content = new ScrollViewer { Content = body, MaxHeight = 460, MinWidth = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
			PrimaryButtonText = "Save",
			CloseButtonText = "Cancel",
			XamlRoot = root()
		};

		if (await ShowAsync(dialog) != ContentDialogResult.Primary) {
			return;
		}

		var chosen = boxes.Where(item => item.Box.IsChecked == true).Select(item => item.Id).ToList();

		if (chosen.Count > FriendStore.MaxShares) {
			host.Report($"At most {FriendStore.MaxShares} workers can be shared with one friend: nothing was changed.", isError: true);
			return;
		}

		agent.Friends.SetShares(friend.Id, chosen);
		agent.Note($"friend {friend.Id}: {chosen.Count} worker{(chosen.Count == 1 ? "" : "s")} shared");
		Show(agent, force: true);
	}

	// --- may answer ------------------------------------------------------------------------------------------------------

	private async Task PromptAsync(RelayAgent agent, FriendRecord friend) {
		if (friend.CanPrompt) {
			agent.Friends.SetCanPrompt(friend.Id, false);
			agent.Note($"friend {friend.Id}: may only look");
			Show(agent, force: true);
			return;
		}

		if (!await ConfirmAsync($"Let {(friend.Display.Length > 0 ? friend.Display : friend.Label)} answer?",
			"They will be able to type answers to the questions of the workers you share with them, and let a worker carry on. What they type goes to the AI that runs that step, and the run uses your AI budget or your Claude usage (limited to 6 runs an hour for them, and by your usage cap). Workers that may change files outside their own folders, or run every other worker, never start from a friend: they need you. Only turn this on for someone you trust with that.",
			"Allow it")) {
			return;
		}

		agent.Friends.SetCanPrompt(friend.Id, true);
		agent.Note($"friend {friend.Id}: may answer");
		Show(agent, force: true);
	}

	private async Task NameAsync(RelayAgent agent, FriendRecord friend) {
		var box = new TextBox { Text = friend.Nickname, PlaceholderText = friend.Name.Length > 0 ? friend.Name : "A name for them", MaxLength = 40, MinWidth = 320 };
		var dialog = new ContentDialog { Title = "What you call them", Content = box, PrimaryButtonText = "Save", CloseButtonText = "Cancel", XamlRoot = root() };

		if (await ShowAsync(dialog) == ContentDialogResult.Primary) {
			agent.Friends.SetNickname(friend.Id, box.Text);
			Show(agent, force: true);
		}
	}

	// --- helpers ---------------------------------------------------------------------------------------------------------

	private static TextBlock Line(string text, bool dim = false) => new() { Text = text, FontSize = dim ? 11 : 12, TextWrapping = TextWrapping.Wrap, Opacity = dim ? 0.6 : 0.85 };

	private static Button MakeButton(string label, Func<Task> click) {
		var button = new Button { Content = label, Height = 26, MinHeight = 0, Padding = new Thickness(10, 0, 10, 0), FontSize = 12 };
		button.Click += async (_, _) => await click();
		return button;
	}

	private async Task<bool> ConfirmAsync(string title, string text, string ok) {
		var dialog = new ContentDialog {
			Title = title,
			Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
			PrimaryButtonText = ok,
			CloseButtonText = "Cancel",
			XamlRoot = root()
		};

		return await ShowAsync(dialog) == ContentDialogResult.Primary;
	}

	private static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog) {
		try {
			return await dialog.ShowAsync();
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			// Another dialog is open.
			return ContentDialogResult.None;
		}
	}

	private void Copy(string text, string message) {
		try {
			var package = new DataPackage();
			package.SetText(text);
			Clipboard.SetContent(package);
			host.Report(message, isError: false);
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			host.Report("Couldn't reach the clipboard.", isError: true);
		}
	}

	private static string Local(DateTimeOffset at) {
		var local = at.ToLocalTime();
		return local.Date == DateTime.Today ? local.ToString("HH:mm", CultureInfo.CurrentCulture) : local.ToString("MMM d", CultureInfo.CurrentCulture);
	}
}
