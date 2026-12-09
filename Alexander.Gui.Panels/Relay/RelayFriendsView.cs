using System.Globalization;
using System.Text.Json.Nodes;

using Alexander.Gui.Panels.Phone;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Windows.ApplicationModel.DataTransfer;

namespace Alexander.Gui.Panels.Relay;

// The Users part of the Relay panel (the logic of it is RelayFriends.cs; this only draws the list and asks the questions). A "user" here is a
// friend: someone who was given a token. It sits right under the buttons so it can't be missed, and always shows - with a grey "none yet" when
// there are none, and an amber note when a server hasn't been updated to know users yet.
//   * a header in the same tones as the status header (grey: none, green: all well, amber: needs your attention, red: every token has run out);
//   * a table, a row for each user: the name they typed (and when they last used the link, how often), the token's label and id and when it ends,
//     which workers are shared with them (by name) and whether they may answer;
//   * Add a user: a label and how many days -> the link to send them, shown ONCE (only a hash of the token is kept);
//   * Workers...: which workers this user sees (nothing is shared by default, one worker at a time, each tick is yours);
//   * May answer: off until you turn it on, per user - they can then answer the questions of the workers you share with them and let those carry
//     on (never a worker that may change files outside its folders: that one always needs you);
//   * Revoke: the token stops working at once, on every server.
// Names are free text from strangers: every one is shown as plain text (TextBlock.Text), never as markup.
internal sealed class RelayFriendsView {
	private static readonly double[] Widths = [2.3, 1.7, 1.9, 1.5, 1.1];

	private readonly StackPanel list;
	private readonly Border banner;
	private readonly TextBlock title;
	private readonly TextBlock detail;
	private readonly IPanelHost host;
	private readonly Func<XamlRoot?> root;
	private readonly Func<string, byte, SolidColorBrush> tone;
	private string lastKey = "";
	private Dictionary<string, string> names = new(StringComparer.Ordinal);
	private DateTimeOffset namesAt = DateTimeOffset.MinValue;
	private int namesStamp;
	private bool namesBusy;

	public RelayFriendsView(StackPanel list, Border banner, TextBlock title, TextBlock detail, Button add, IPanelHost host, Func<XamlRoot?> root, Func<string, byte, SolidColorBrush> tone) {
		this.list = list;
		this.banner = banner;
		this.title = title;
		this.detail = detail;
		this.host = host;
		this.root = root;
		this.tone = tone;
		add.Click += async (_, _) => await AddAsync();
	}

	public void Show(RelayAgent agent, bool force) {
		var now = DateTimeOffset.UtcNow;
		var friends = agent.Friends.List();
		var unsupported = agent.FriendsUnsupportedTargets();

		if (friends.Any(friend => friend.Shares.Count > 0)) {
			_ = RefreshNamesAsync(agent);
		}

		var key = string.Join("|", friends.Select(friend =>
			$"{friend.Id}/{friend.Label}/{friend.Nickname}/{friend.Name}/{friend.CanPrompt}/{string.Join(",", friend.Shares)}/{friend.Expires:O}/{friend.LastSeen:O}/{friend.Visits}"))
			+ "/" + string.Join(",", unsupported) + "/" + namesStamp + "/" + now.Date.ToString("O", CultureInfo.InvariantCulture);

		if (!force && key == lastKey) {
			return;
		}

		lastKey = key;
		var (toneName, headTitle, headDetail) = Headline(friends, unsupported, now);
		banner.Background = tone(toneName, 0x2E);
		banner.BorderBrush = tone(toneName, 0xFF);
		title.Text = $"● {headTitle}";
		title.Foreground = tone(toneName, 0xFF);
		detail.Text = headDetail;
		list.Children.Clear();

		if (friends.Count == 0) {
			return;
		}

		try {
			list.Children.Add(HeaderRow());

			foreach (var friend in friends) {
				list.Children.Add(Card(agent, friend, now));
			}
		}
		catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) {
			// Drawing the rows is only a view of friends.json: say so and go on (this runs on the panel's timer).
			list.Children.Clear();
			list.Children.Add(new TextBlock { Text = $"The list of users couldn't be drawn ({exception.GetType().Name}). The users themselves are fine; see the agent log.", FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = tone("bad", 0xFF) });
			agent.Note($"users list: couldn't draw it: {exception.Message}");
		}
	}

	// Tones: good (green) | warn (amber) | bad (red) | off (grey), the same as the status header.
	private static (string Tone, string Title, string Detail) Headline(List<FriendRecord> friends, IReadOnlyList<string> unsupported, DateTimeOffset now) {
		var lines = new List<string>();

		if (unsupported.Count > 0) {
			lines.Add($"{string.Join(", ", unsupported)} {(unsupported.Count == 1 ? "needs" : "need")} the update to support users: {(unsupported.Count == 1 ? "it was" : "they were")} deployed before users existed. "
				+ (friends.Count == 0 ? "You can add users now; they start working there" : "Your users are kept here; they start working there")
				+ " once you deploy again (Deploy-Aws.ps1 -Go -Update). Nothing else changes.");
		}

		if (friends.Count == 0) {
			lines.Add("No users yet. Add a user to give someone a link to a page that shows only the workers you share with them. Nothing is shared by default.");
			return (unsupported.Count > 0 ? "warn" : "off", unsupported.Count > 0 ? "Users - the relay needs an update" : "Users - none yet", string.Join("\n", lines));
		}

		var active = friends.Count(friend => friend.Active(now));
		var ending = friends.Count(friend => friend.Active(now) && friend.Expires is { } until && until - now < TimeSpan.FromDays(3));
		var used = friends.Count(friend => friend.LastSeen is not null);
		var shares = friends.Sum(friend => friend.Shares.Count);
		var asking = friends.Count(friend => friend.CanPrompt);

		var counts = $"{friends.Count} user{(friends.Count == 1 ? "" : "s")}: {active} active{(active < friends.Count ? $", {friends.Count - active} run out" : "")}"
			+ $" · {used} {(used == 1 ? "has" : "have")} opened their link · {shares} worker share{(shares == 1 ? "" : "s")}"
			+ (asking > 0 ? $" · {asking} may answer" : "");

		if (ending > 0) {
			counts += $" · {ending} end{(ending == 1 ? "s" : "")} within 3 days";
		}

		lines.Add(counts + ".");

		var toneName = active == 0 ? "bad" : unsupported.Count > 0 || active < friends.Count || ending > 0 ? "warn" : "good";
		var headTitle = unsupported.Count > 0 ? "Users - the relay needs an update" : active == 0 ? "Users - every token has run out" : $"Users - {friends.Count}";
		return (toneName, headTitle, string.Join("\n", lines));
	}

	// --- the table -------------------------------------------------------------------------------------------------------

	private static Grid Columns() {
		var grid = new Grid { ColumnSpacing = 10 };

		foreach (var width in Widths) {
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
		}

		return grid;
	}

	private static void Put(Grid grid, int column, UIElement element) {
		Grid.SetColumn((FrameworkElement)element, column);
		grid.Children.Add(element);
	}

	private static UIElement HeaderRow() {
		var grid = Columns();
		grid.Margin = new Thickness(10, 2, 10, 0);
		string[] heads = ["User", "Token", "Last used", "Shared with them", "May answer"];

		for (var column = 0; column < heads.Length; column++) {
			Put(grid, column, new TextBlock { Text = heads[column], FontSize = 11, FontWeight = FontWeights.SemiBold, Opacity = 0.6 });
		}

		return grid;
	}

	private UIElement Card(RelayAgent agent, FriendRecord friend, DateTimeOffset now) {
		var active = friend.Active(now);
		var soon = active && friend.Expires is { } until && until - now < TimeSpan.FromDays(3);
		var dot = !active ? "bad" : soon ? "warn" : friend.LastSeen is null ? "off" : "good";
		var shown = friend.Display.Length > 0 ? friend.Display : "";

		var row = Columns();

		// User: a dot (green: in use, grey: not used yet, amber: ends soon, red: run out), the name they typed, what you call them.
		var who = new StackPanel { Spacing = 1 };
		var nameLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
		nameLine.Children.Add(new TextBlock { Text = "●", FontSize = 12, Foreground = tone(dot, 0xFF), VerticalAlignment = VerticalAlignment.Center });
		nameLine.Children.Add(new TextBlock { Text = shown.Length > 0 ? shown : "(no name yet)", FontWeight = FontWeights.SemiBold, Opacity = shown.Length > 0 ? 1 : 0.55, TextTrimming = TextTrimming.CharacterEllipsis });
		who.Children.Add(nameLine);
		who.Children.Add(Small(friend.Name.Length == 0 ? "hasn't typed a name" : friend.Nickname.Length > 0 && friend.Nickname != friend.Name ? $"typed \"{friend.Name}\"" : "typed it themselves"));
		Put(row, 0, who);

		// Token: the label you gave it, its id (the part that isn't secret) and when it ends.
		var token = new StackPanel { Spacing = 1 };
		token.Children.Add(new TextBlock { Text = friend.Label, TextTrimming = TextTrimming.CharacterEllipsis });
		token.Children.Add(Small($"{friend.Id} · {(friend.Expires is { } end ? (active ? "ends " : "ran out ") + Local(end) : "no end date")}", soon || !active ? tone(active ? "warn" : "bad", 0xFF) : null));
		Put(row, 1, token);

		// Last used: when, and how often.
		var used = new StackPanel { Spacing = 1 };
		used.Children.Add(new TextBlock { Text = friend.LastSeen is { } seen ? Local(seen) : "never", Opacity = friend.LastSeen is null ? 0.55 : 1 });
		used.Children.Add(Small(friend.LastSeen is null ? "link not opened yet" : $"{friend.Visits} visit{(friend.Visits == 1 ? "" : "s")}"));
		Put(row, 2, used);

		// Shared: by name (what a friend can see is exactly this and no more).
		Put(row, 3, SharedCell(friend));

		Put(row, 4, new TextBlock { Text = friend.CanPrompt ? "yes" : "look only", Foreground = friend.CanPrompt ? tone("warn", 0xFF) : null, FontWeight = friend.CanPrompt ? FontWeights.SemiBold : FontWeights.Normal, Opacity = friend.CanPrompt ? 1 : 0.7 });

		var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
		buttons.Children.Add(MakeButton("Workers…", async () => await SharesAsync(agent, friend)));
		buttons.Children.Add(MakeButton(friend.CanPrompt ? "May answer: on" : "May answer: off", async () => await PromptAsync(agent, friend)));
		buttons.Children.Add(MakeButton("Name…", async () => await NameAsync(agent, friend)));

		buttons.Children.Add(MakeButton("Revoke", async () => {
			if (await ConfirmAsync($"Revoke {friend.Label}?", "The token stops working at once, on every server, and what was put out for it is overwritten. The link they were given is dead. This can't be undone (make a new token if you change your mind).", "Revoke")) {
				agent.RemoveFriend(friend.Id);
				Show(agent, force: true);
			}
		}));

		var card = new StackPanel { Spacing = 0 };
		card.Children.Add(row);
		card.Children.Add(buttons);

		return new Border {
			Child = card,
			Padding = new Thickness(10, 8, 10, 8),
			CornerRadius = new CornerRadius(4),
			BorderThickness = new Thickness(1),
			BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 128, 128, 128))
		};
	}

	private UIElement SharedCell(FriendRecord friend) {
		var cell = new StackPanel { Spacing = 1 };

		if (friend.Shares.Count == 0) {
			cell.Children.Add(new TextBlock { Text = "nothing", Opacity = 0.55 });
			cell.Children.Add(Small("use Workers…"));
			return cell;
		}

		// By name when the names are known (they are looked up every couple of minutes); else just how many.
		var known = friend.Shares.Select(id => names.TryGetValue(id, out var name) ? name : null).Where(name => name is not null).Cast<string>().ToList();

		if (known.Count == 0) {
			cell.Children.Add(new TextBlock { Text = $"{friend.Shares.Count} worker{(friend.Shares.Count == 1 ? "" : "s")}" });
			return cell;
		}

		foreach (var name in known.Take(2)) {
			cell.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
		}

		if (friend.Shares.Count > Math.Min(2, known.Count)) {
			cell.Children.Add(Small($"and {friend.Shares.Count - Math.Min(2, known.Count)} more"));
		}

		return cell;
	}

	private async Task RefreshNamesAsync(RelayAgent agent) {
		if (namesBusy || DateTimeOffset.UtcNow - namesAt < TimeSpan.FromSeconds(120)) {
			return;
		}

		namesBusy = true;

		try {
			var found = new Dictionary<string, string>(StringComparer.Ordinal);

			foreach (var (_, workers) in await LoadProjectsAsync()) {
				foreach (var (id, name, _) in workers) {
					found[id] = name;
				}
			}

			namesAt = DateTimeOffset.UtcNow;

			if (found.Count != names.Count || found.Any(pair => !names.TryGetValue(pair.Key, out var name) || name != pair.Value)) {
				names = found;
				namesStamp++;
				Show(agent, force: false);
			}
		}
		catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or FormatException) {
			namesAt = DateTimeOffset.UtcNow;
		}
		finally {
			namesBusy = false;
		}
	}

	// --- add -------------------------------------------------------------------------------------------------------------

	private async Task AddAsync() {
		if (RelayAgent.Current is not { } agent) {
			return;
		}

		var label = new TextBox { PlaceholderText = "Who is it for? (e.g. Dave)", MaxLength = 60, MinWidth = 320 };
		var days = new TextBox { Text = FriendStore.DefaultDays.ToString(CultureInfo.InvariantCulture), MaxLength = 3, Width = 80 };
		var form = new StackPanel { Spacing = 8, MaxWidth = 460 };
		form.Children.Add(new TextBlock { Text = "A user gets a link that opens a page of their own. It shows only the workers you share with them, one by one. They can't reach anything else on this PC, and you can revoke the link at any time.", TextWrapping = TextWrapping.Wrap });
		form.Children.Add(new TextBlock { Text = "Label (only you see it)", FontSize = 12, Opacity = 0.7 });
		form.Children.Add(label);
		form.Children.Add(new TextBlock { Text = "Good for how many days (1 to 365)", FontSize = 12, Opacity = 0.7 });
		form.Children.Add(days);

		var dialog = new ContentDialog { Title = "Add a user", Content = form, PrimaryButtonText = "Make the link", CloseButtonText = "Cancel", XamlRoot = root() };

		if (await ShowAsync(dialog) != ContentDialogResult.Primary) {
			return;
		}

		var targets = agent.FriendTargets();
		var (friend, code, error) = agent.Friends.Create(label.Text, int.TryParse(days.Text, out var number) ? number : FriendStore.DefaultDays, targets);

		if (friend is null || code is null) {
			host.Report($"No user added: {error}.", isError: true);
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

	// Every project with its workers (id, name, folder), as the phone app's own lists give them.
	private static async Task<List<(string Project, List<(string Id, string Name, string Folder)> Workers)>> LoadProjectsAsync() {
		var projects = new List<(string Project, List<(string Id, string Name, string Folder)> Workers)>();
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

		return projects;
	}

	private async Task SharesAsync(RelayAgent agent, FriendRecord friend) {
		List<(string Project, List<(string Id, string Name, string Folder)> Workers)> projects;

		try {
			projects = await LoadProjectsAsync();
		}
		catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or FormatException) {
			host.Report("The workers couldn't be listed just now.", isError: true);
			return;
		}

		var boxes = new List<(CheckBox Box, string Id)>();
		var known = projects.SelectMany(project => project.Workers).Select(worker => worker.Id).ToHashSet(StringComparer.Ordinal);
		var body = new StackPanel { Spacing = 2 };
		var who = friend.Display.Length > 0 ? friend.Display : friend.Label;

		body.Children.Add(new TextBlock {
			Text = $"{who} will see, for each worker you tick: its name, whether it is running or waiting, the end of its last output, a TL;DR if you already made one, and the questions it is waiting on. Look at the output of the ones you tick first: it is shown as it is.",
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
			Title = $"Workers shared with {who}",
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
			host.Report($"At most {FriendStore.MaxShares} workers can be shared with one user: nothing was changed.", isError: true);
			return;
		}

		agent.Friends.SetShares(friend.Id, chosen);
		agent.Note($"friend {friend.Id}: {chosen.Count} worker{(chosen.Count == 1 ? "" : "s")} shared");
		namesAt = DateTimeOffset.MinValue;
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
			"They will be able to type answers to the questions of the workers you share with them, and let a worker carry on. What they type goes to the AI that runs that step, and the run uses your AI budget or your Claude usage (limited to 6 runs an hour for them, and by your usage cap). Workers that may change files outside their own folders, or run every other worker, never start from a user: they need you. Only turn this on for someone you trust with that.",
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

	private static TextBlock Small(string text, Brush? foreground = null) {
		var block = new TextBlock { Text = text, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };

		if (foreground is not null) {
			block.Foreground = foreground;
		}
		else {
			block.Opacity = 0.6;
		}

		return block;
	}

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
