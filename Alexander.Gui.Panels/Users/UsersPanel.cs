using System.Globalization;

using Alexander.Gui.Panels.Relay;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Windows.ApplicationModel.DataTransfer;

namespace Alexander.Gui.Panels.Users;

// Users - logic. Who the people you gave a token to are, and what they asked you for.
//   * one row for each user, in the same table as the Database panel's (TableView): the name they typed, the token's label and id (the id is the
//     link to the Relay panel, where tokens are made, shared and revoked - never the token), their look, when they last used it, how many workers
//     are shared with them, the token's state, and how many requests they wrote (and how many of those are new);
//   * open a row (the arrow) to read their requests under their name: when, what kind (new look, feature, problem, other), the text, whether you
//     have read it, whether it is done. Buttons: mark read / unread, done / reopen, copy the text, delete;
//   * the tab shows an envelope while something is unread;
//   * above them, when anyone has asked for access (the form in the Relay panel, switched on there): a table of the people asking - their name and
//     note, when, and the safety code - and, under each row, Approve… (the usual "make a user" dialog, with their name filled in), Deny, and Block.
//     Approving makes the user and hands them their link, sealed so that only their browser can open it; nothing is shared with them yet.
// What the users wrote is free text from strangers: it is shown as plain text (TextBlock.Text), never as markup, never put in a path or a command,
// and nothing here ever hands it to an AI or a worker - you read it and decide. The panel does no networking: RelayAgent fetches the requests and
// keeps them (RelayRequests.cs); this only shows them and changes the copy kept on this PC.
[Panel("users", "Users", Xaml = "Users/UsersPanel.xaml", Icon = 0xE716, Group = PanelGroup.System)]
public sealed class UsersPanel : PanelLogic {
	private static readonly TableColumn[] Columns = [
		new() { Key = "user", Header = "User", Width = 170 },
		new() { Key = "token", Header = "Token", Width = 170 },
		new() { Key = "created", Header = "Created", Width = 110 },
		new() { Key = "look", Header = "Look", Width = 90 },
		new() { Key = "last", Header = "Last used", Width = 130 },
		new() { Key = "workers", Header = "Workers", Width = 70, Right = true },
		new() { Key = "state", Header = "State", Width = 150 },
		new() { Key = "requests", Header = "Requests", Width = 110 }
	];

	private static readonly TableColumn[] AccessColumns = [
		new() { Key = "who", Header = "Asking for access", Width = 170 },
		new() { Key = "note", Header = "Note", Width = 240 },
		new() { Key = "when", Header = "Asked", Width = 100 },
		new() { Key = "status", Header = "Status", Width = 190 },
		new() { Key = "code", Header = "Safety code", Width = 90 }
	];

	private Border banner = null!;
	private TextBlock bannerTitle = null!;
	private TextBlock bannerDetail = null!;
	private Border tableHost = null!;
	private Border requestsHost = null!;
	private TableView? view;
	private TableView? accessView;
	private TableLook? look;
	private DispatcherTimer? timer;
	private string lastKey = "";
	private int unread;

	protected override void OnAttached() {
		banner = Part<Border>("UsersBanner");
		bannerTitle = Part<TextBlock>("UsersTitle");
		bannerDetail = Part<TextBlock>("UsersDetail");
		tableHost = Part<Border>("TableHost");
		requestsHost = Part<Border>("RequestsHost");

		timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
		timer.Tick += (_, _) => Show(force: false);
		timer.Start();
		Show(force: true);
	}

	public override void Dispose() {
		timer?.Stop();
		base.Dispose();
	}

	public override bool CanRefresh => true;

	// An envelope on the tab while something is unread; the people otherwise.
	public override PanelTabIcon? TabIcon => unread > 0 ? PanelTabIcon.Mdl2(0xE715, PanelGroup.System) : null;

	public override Task RefreshAsync(CancellationToken cancellationToken) {
		// The agent looks at the relay again (names, visits, and what was written) at its next round.
		RelayAgent.Current?.RequestFriendProfiles();
		Show(force: true);
		return Task.CompletedTask;
	}

	// --- drawing ---------------------------------------------------------------------------------------------------

	private void Show(bool force) {
		if (RelayAgent.Current is not { } agent) {
			Paint("off", "Users - starting", "The relay agent isn't running yet (the panels are loading).");
			return;
		}

		var now = DateTimeOffset.UtcNow;
		var friends = agent.Friends.List();
		var requests = agent.Requests.List();
		var looks = agent.Themes();
		var access = agent.Access.List();
		var askingNow = agent.Access.Waiting;
		var unreadNow = requests.Count(request => !request.Read) + agent.Access.Unread;

		// A person asked: said once, whichever panel notices first.
		if (agent.Access.TakeNew() is var fresh and > 0) {
			Host.Report($"{fresh} new access request{(fresh == 1 ? "" : "s")}: open a row under \"Asking for access\" to decide.");
		}

		if (unreadNow != unread) {
			unread = unreadNow;
			RaiseTabChanged();
		}

		var key = string.Join("|", friends.Select(friend =>
			$"{friend.Id}/{friend.Label}/{friend.Nickname}/{friend.Name}/{friend.Theme}/{friend.Expires:O}/{friend.LastSeen:O}/{friend.Visits}/{friend.Shares.Count}/{friend.CanPrompt}/{friend.Blocked.Count}/{friend.SessionsKnown}/{friend.Sessions.Count}/{(friend.Sessions.Count == 0 ? 0 : friend.Sessions.Max(session => session.Last.Ticks))}"))
			+ "#" + agent.Requests.Stamp + "#" + agent.Access.Stamp + "#" + string.Join(",", looks.Select(item => item.Id + item.Name)) + "#" + now.Date.ToString("O", CultureInfo.InvariantCulture);

		if (!force && key == lastKey) {
			return;
		}

		lastKey = key;
		var total = requests.Count;
		var waiting = requests.Count(request => !request.Done);
		var tone = unreadNow > 0 || askingNow > 0 ? "warn" : friends.Count == 0 && total == 0 && access.Count == 0 ? "off" : "good";

		var title = askingNow > 0 ? $"Users - {askingNow} asking for access"
			: unreadNow > 0 ? $"Users - {unreadNow} new request{(unreadNow == 1 ? "" : "s")}"
			: friends.Count == 0 ? "Users - none yet"
			: $"Users - {friends.Count}";

		var detail = friends.Count == 0 && total == 0 && access.Count == 0
			? "No users yet. Make a token for someone in the Relay panel (Add a user…), or switch on Access requests there and give people the request address: they ask, you decide here."
			: (askingNow > 0 ? $"{askingNow} {(askingNow == 1 ? "person is" : "people are")} asking for access: open a row under \"Asking for access\", check the safety code, then Approve, Deny or Block.\n" : "")
				+ $"{friends.Count} user{(friends.Count == 1 ? "" : "s")} · {total} request{(total == 1 ? "" : "s")}, {requests.Count(request => !request.Read)} unread, {waiting} not done. Open a row to read what they wrote. It is only text from them: nothing here runs it or sends it to an AI.";

		Paint(tone, title, detail);

		try {
			DrawAccess(agent, access, now);
			var rows = Rows(agent, friends, requests, looks, now);

			if (rows.Count == 0) {
				tableHost.Child = new TextBlock { Text = "Nothing to show yet.", Margin = new Thickness(12, 6, 12, 6), Opacity = 0.6, TextWrapping = TextWrapping.Wrap };
				return;
			}

			var table = TableFor();
			table.Set(Columns, rows, keepState: true);

			// Set takes away what was under open rows: drawn again from the copy just read.
			foreach (var row in table.OpenRows) {
				row.SetDetail(Detail(agent, (string)row.Key, requests, friends), 760);
			}

			if (!ReferenceEquals(tableHost.Child, table)) {
				tableHost.Child = table;
			}
		}
		catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) {
			// Drawing is only a view of friends.json and requests.json: say so and go on (this runs on the panel's timer).
			tableHost.Child = new TextBlock { Text = $"The table couldn't be drawn ({exception.GetType().Name}). Nothing is lost; see the agent log.", Margin = new Thickness(12, 6, 12, 6), TextWrapping = TextWrapping.Wrap, Foreground = ToneBrush("bad") };
			agent.Note($"users panel: couldn't draw it: {exception.Message}");
		}
	}

	private void Paint(string tone, string title, string detail) {
		banner.Background = ToneBrush(tone, 0x2E);
		banner.BorderBrush = ToneBrush(tone);
		bannerTitle.Text = $"● {title}";
		bannerTitle.Foreground = ToneBrush(tone);
		bannerDetail.Text = detail;
	}

	private TableView TableFor() {
		if (view is { } existing) {
			return existing;
		}

		var made = new TableView(look ??= new TableLook(Host.Theme)) { Mode = TableSelect.Single, Expandable = true };

		made.RowOpened += row => {
			if (RelayAgent.Current is { } current) {
				row.SetDetail(Detail(current, (string)row.Key, current.Requests.List(), current.Friends.List()), 760);
			}
		};

		view = made;
		return made;
	}

	// --- people asking for access --------------------------------------------------------------------------------------------

	private void DrawAccess(RelayAgent agent, List<AccessRecord> access, DateTimeOffset now) {
		if (access.Count == 0) {
			requestsHost.Visibility = Visibility.Collapsed;
			return;
		}

		requestsHost.Visibility = Visibility.Visible;

		if (accessView is null) {
			accessView = new TableView(look ??= new TableLook(Host.Theme)) { Mode = TableSelect.Single, Expandable = true, FitMaxHeight = 330 };

			accessView.RowOpened += row => {
				if (RelayAgent.Current is { } current && current.Access.Get((string)row.Key) is { } record) {
					current.Access.SetRead(record.Id);
					row.SetDetail(AccessDetail(current, record), 760);
				}
			};
		}

		var rows = access.Take(50).Select(record => new TableRow(record.Id, [
			new(record.Name, false, "What they typed. Plain text from a stranger; it only labels the request."),
			record.Note.Length > 0 ? new TableCell(OneLine(record.Note, 80), false, "Open the row to read all of it.") : new TableCell("(no note)", true),
			Local(record.At),
			new(StatusText(record), !record.Open),
			new(record.Code, false, "Six digits from their public key. They see the same on their screen. If they differ, don't approve.")
		]) { Tag = record.Id, OpenTip = record.Status == "waiting" ? "Decide" : "Details" }).ToList();

		accessView.Set(AccessColumns, rows, keepState: true);

		foreach (var row in accessView.OpenRows) {
			if (agent.Access.Get((string)row.Key) is { } record) {
				row.SetDetail(AccessDetail(agent, record), 760);
			}
		}

		if (!ReferenceEquals(requestsHost.Child, accessView)) {
			requestsHost.Child = accessView;
		}
	}

	private static string StatusText(AccessRecord record) => record.Status switch {
		"waiting" => "waiting: open to decide",
		"sending" => "approved, handing the link over",
		"approved" => record.FriendId.Length > 0 ? $"approved: user {record.FriendId}" : "approved",
		"denied" => "denied",
		"blocked" => "denied and blocked",
		_ => "ran out or withdrawn"
	};

	private static string OneLine(string text, int max) {
		var line = text.Replace('\n', ' ');
		return line.Length <= max ? line : line[..max].TrimEnd() + "…";
	}

	private FrameworkElement AccessDetail(RelayAgent agent, AccessRecord record) {
		var stack = new StackPanel { Spacing = 6, Padding = new Thickness(8, 6, 8, 8) };

		// Plain text, selectable: never markup.
		stack.Children.Add(new TextBlock { Text = record.Note.Length > 0 ? record.Note : "They didn't write a note.", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MaxWidth = 700, Opacity = record.Note.Length > 0 ? 1 : 0.6 });
		stack.Children.Add(new TextBlock { Text = $"Safety code {record.Code}. It must be the same on their screen: if it isn't, the request was changed on the way, so don't approve it.", FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap, MaxWidth = 700 });

		var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

		if (record.Status == "waiting") {
			buttons.Children.Add(MakeButton("Approve…", async () => await ApproveAsync(agent, record)));

			buttons.Children.Add(MakeButton("Deny", async () => {
				var (ok, message) = await agent.DenyAccessAsync(record.Id, block: false);
				Host.Report(message, isError: !ok);
				Show(force: true);
			}));

			buttons.Children.Add(MakeButton("Block", async () => {
				if (await ConfirmAsync($"Block {record.Name}?", "They are told no, and that device is turned away for a week if it asks again. Someone else, or the same person on another device, can still ask.", "Block")) {
					var (ok, message) = await agent.DenyAccessAsync(record.Id, block: true);
					Host.Report(message, isError: !ok);
					Show(force: true);
				}
			}));
		}
		else {
			stack.Children.Add(new TextBlock { Text = StatusText(record) + (record.Decided is { } at ? $" · {Local(at)}" : ""), FontSize = 12, Opacity = 0.8 });

			if (!record.Open) {
				buttons.Children.Add(MakeButton("Delete", () => { agent.Access.Delete(record.Id); Show(force: true); }));
			}
		}

		if (buttons.Children.Count > 0) {
			stack.Children.Add(buttons);
		}

		return stack;
	}

	private async Task ApproveAsync(RelayAgent agent, AccessRecord record) {
		var answer = await FriendDialogs.AskAsync(
			tableHost.XamlRoot,
			$"Let {record.Name} in?",
			$"Check that the safety code {record.Code} is the same on their screen. They get their link by themselves, as soon as you say yes: there is nothing to send. They will see nothing until you share workers with them (Relay panel, Workers…).",
			"Let them in",
			record.Name);

		if (answer is not { } ask) {
			return;
		}

		var (ok, message) = await agent.ApproveAccessAsync(record.Id, ask.Label, ask.Days);
		Host.Report(message, isError: !ok);
		Show(force: true);
	}

	private List<TableRow> Rows(RelayAgent agent, List<FriendRecord> friends, List<FriendRequest> requests, IReadOnlyList<ThemeChoice> looks, DateTimeOffset now) {
		var rows = new List<TableRow>();

		foreach (var friend in friends) {
			var mine = requests.Where(request => request.FriendId == friend.Id).ToList();
			var fresh = mine.Count(request => !request.Read);
			var active = friend.Active(now);
			var lookId = friend.Theme.Length > 0 ? friend.Theme : "default";

			var state = !active ? $"ran out {Local(friend.Expires!.Value)}"
				: (friend.Expires is { } end ? $"active, ends {Local(end)}" : "active") + (friend.CanPrompt ? ", may answer" : "") + (friend.LinkOff ? ", no link" : "");

			rows.Add(new TableRow(friend.Id, [
				new(friend.Display.Length > 0 ? friend.Display : "(no name yet)", friend.Display.Length == 0, "The name they typed (or the one you gave them). Plain text from them; it only labels them."),
				new($"{friend.Label} · {friend.Id}", false, "The token's label and id. The id links this row to the Relay panel; the token itself is never kept here."),
				friend.Created == default ? new TableCell("", true) : new TableCell(friend.Created.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.CurrentCulture), false, "When this user was made: " + friend.Created.ToLocalTime().ToString("f", CultureInfo.CurrentCulture)),
				looks.FirstOrDefault(item => item.Id == lookId)?.Name ?? lookId,
				friend.LastSeen is { } seen ? $"{Local(seen)} · {friend.Visits}×" : new TableCell("never", true),
				friend.Shares.Count.ToString(CultureInfo.InvariantCulture),
				new(state, !active),
				mine.Count == 0 ? new TableCell("none", true) : $"{mine.Count}{(fresh > 0 ? $" · {fresh} new" : "")}"
			]) { Tag = friend.Id, OpenTip = "Their requests" });
		}

		// What was written by a token that has been revoked since: still yours to read, and to delete.
		foreach (var group in requests.Where(request => friends.All(friend => friend.Id != request.FriendId)).GroupBy(request => request.FriendId)) {
			var fresh = group.Count(request => !request.Read);

			rows.Add(new TableRow(group.Key, [
				new("(revoked token)", true),
				new(group.Key, true),
				"", "", "", "", new("revoked", true),
				$"{group.Count()}{(fresh > 0 ? $" · {fresh} new" : "")}"
			]) { Tag = group.Key, OpenTip = "What they wrote" });
		}

		return rows;
	}

	// --- what is under a row: their requests ------------------------------------------------------------------------

	// The user's link as an item of their row: whether one is kept, and what can be done with it. The link itself is never drawn here (Get link shows it).
	private UIElement LinkCard(RelayAgent agent, FriendRecord friend) {
		var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		line.Children.Add(new TextBlock { Text = "Link", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

		line.Children.Add(new TextBlock {
			Text = friend.LinkOff ? "removed: nothing opens their page"
				: friend.Key.Length == 0 ? "not kept (made before links were kept): Get link makes a new one"
				: friend.LinkMade is { } made ? $"kept on this PC, made {Local(made)}" : "kept on this PC",
			FontSize = 12,
			Opacity = 0.8,
			VerticalAlignment = VerticalAlignment.Center
		});

		line.Children.Add(MakeButton("Get link", async () => {
			if (await FriendLinks.GetAsync(tableHost.XamlRoot, agent, friend.Id, (text, message) => { Copy(text); Host.Report(message); }, (message, isError) => Host.Report(message, isError))) {
				Show(force: true);
			}
		}));

		if (!friend.LinkOff) {
			line.Children.Add(MakeButton("Remove link", async () => {
				if (await FriendLinks.RemoveAsync(tableHost.XamlRoot, agent, friend.Id, (message, isError) => Host.Report(message, isError))) {
					Show(force: true);
				}
			}));
		}

		return line;
	}

	private sealed record SessionRow(string Ip, string Device, DateTimeOffset? First, DateTimeOffset? Last, long Hits);

	// Where this user's link was used from, under the link: every address the relay saw (the cloud's own view of who asked: the visitor can't change it), the kind of
	// device, when it first and last came, how often, and Block / Unblock. The relay keeps them; this is what it last said (every 30 s while a phone is watching, else
	// every 5 minutes: "Look now" asks at once). A blocked address is turned away on every server within a few seconds. An IPv6 address stands for its /64.
	private UIElement SessionsCard(RelayAgent agent, FriendRecord friend) {
		var who = friend.Display.Length > 0 ? friend.Display : friend.Label;
		var rows = friend.Sessions.Select(session => new SessionRow(session.Ip, session.Device, session.First, session.Last, session.Hits)).ToList();
		rows.AddRange(friend.Blocked.Where(ip => rows.All(row => row.Ip != ip)).Select(ip => new SessionRow(ip, "", null, null, 0)));

		var stack = new StackPanel { Spacing = 4 };
		var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		head.Children.Add(new TextBlock { Text = "Addresses", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

		head.Children.Add(new TextBlock {
			Text = !friend.SessionsKnown && rows.Count == 0 ? "not reported yet: the relay lists them once it has the update; until then Block has no effect"
				: rows.Count == 0 ? "none yet: an address is listed here the first time the link is opened from it"
				: $"{friend.Sessions.Count} used this link{(friend.Blocked.Count > 0 ? $", {friend.Blocked.Count} blocked" : "")}",
			FontSize = 12,
			Opacity = 0.8,
			VerticalAlignment = VerticalAlignment.Center
		});

		head.Children.Add(MakeButton("Look now", () => { agent.RequestFriendProfiles(); Host.Report("Asking the relay who has used the link..."); }));
		stack.Children.Add(head);

		foreach (var row in rows.OrderByDescending(item => item.Last ?? DateTimeOffset.MinValue)) {
			var blocked = friend.Blocked.Contains(row.Ip);
			var shown = row.Ip.Contains(':') ? row.Ip + "/64" : row.Ip;
			var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(12, 0, 0, 0) };
			line.Children.Add(new TextBlock { Text = shown, FontFamily = new FontFamily("Cascadia Mono, Consolas"), IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center, MinWidth = 150 });
			line.Children.Add(new TextBlock { Text = row.Device.Length > 0 ? row.Device : "unknown device", Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center });

			if (row.Last is { } last) {
				var first = row.First is { } started && started != last ? $", first {Local(started)}" : "";
				var visits = row.Hits > 0 ? $", {row.Hits} visit{(row.Hits == 1 ? "" : "s")}" : "";
				line.Children.Add(new TextBlock { Text = $"last {Local(last)}{first}{visits}", FontSize = 12, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center });
			}

			if (blocked) {
				line.Children.Add(new TextBlock { Text = "blocked", Foreground = ToneBrush("warn"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
			}

			line.Children.Add(MakeButton(blocked ? "Unblock" : "Block", async () => {
				if (!blocked && !await ConfirmAsync($"Block {shown} for {who}?",
					"Whoever uses this link from this address is turned away within a few seconds, on every server. Someone else on the same network is turned away too, and so are you if this is your own address. Unblock lets it back in.", "Block")) {
					return;
				}

				if (agent.Friends.SetBlocked(friend.Id, row.Ip, !blocked)) {
					agent.Note($"friend {friend.Id}: an address was {(blocked ? "unblocked" : "blocked")}");
					Host.Report(blocked ? $"{shown} is let back in for {who}." : $"{shown} is blocked for {who}: it is turned away within a few seconds.");
					Show(force: true);
				}
			}));

			stack.Children.Add(line);
		}

		return stack;
	}

	private FrameworkElement Detail(RelayAgent agent, string friendId, List<FriendRequest> all, List<FriendRecord> friends) {
		var friend = friends.FirstOrDefault(item => item.Id == friendId);
		var who = friend is null ? "a revoked token" : friend.Display.Length > 0 ? friend.Display : friend.Label;
		var mine = all.Where(request => request.FriendId == friendId).ToList();
		var stack = new StackPanel { Spacing = 6, Padding = new Thickness(8, 6, 8, 8) };

		if (friend is not null) {
			stack.Children.Add(LinkCard(agent, friend));
			stack.Children.Add(SessionsCard(agent, friend));
		}

		var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		head.Children.Add(new TextBlock { Text = mine.Count == 0 ? $"{who} hasn't written anything." : $"What {who} wrote", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

		if (mine.Any(request => !request.Read)) {
			head.Children.Add(MakeButton("Mark all read", () => { agent.Requests.MarkAllRead(friendId); Show(force: true); }));
		}

		if (mine.Any(request => request.Done)) {
			head.Children.Add(MakeButton("Delete finished", async () => {
				if (await ConfirmAsync("Delete the finished ones?", $"{mine.Count(request => request.Done)} finished request(s) from {who} are removed from this PC. This can't be undone.", "Delete")) {
					agent.Requests.DeleteFinished(friendId);
					Show(force: true);
				}
			}));
		}

		stack.Children.Add(head);

		foreach (var request in mine) {
			stack.Children.Add(RequestCard(agent, request));
		}

		return stack;
	}

	private Border RequestCard(RelayAgent agent, FriendRequest request) {
		var card = new StackPanel { Spacing = 4 };

		var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		line.Children.Add(new TextBlock { Text = request.Read ? "○" : "●", Foreground = request.Read ? Host.Theme.Muted : ToneBrush("warn"), VerticalAlignment = VerticalAlignment.Center });
		line.Children.Add(new TextBlock { Text = TypeName(request.Type), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
		line.Children.Add(new TextBlock { Text = request.At.ToLocalTime().ToString("ddd d MMM, HH:mm", CultureInfo.CurrentCulture), Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center });

		if (request.Done) {
			line.Children.Add(new TextBlock { Text = "done", Foreground = ToneBrush("good"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
		}

		card.Children.Add(line);

		// Plain text, selectable: never markup.
		card.Children.Add(new TextBlock { Text = request.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MaxWidth = 700, Opacity = request.Done ? 0.6 : 1 });

		var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 2, 0, 0) };
		buttons.Children.Add(MakeButton(request.Read ? "Mark unread" : "Mark read", () => { agent.Requests.SetRead(request.Id, !request.Read); Show(force: true); }));
		buttons.Children.Add(MakeButton(request.Done ? "Reopen" : "Done", () => { agent.Requests.SetDone(request.Id, !request.Done); Show(force: true); }));
		buttons.Children.Add(MakeButton("Copy text", () => Copy(request.Text)));

		buttons.Children.Add(MakeButton("Delete", async () => {
			if (await ConfirmAsync("Delete this request?", "It is removed from this PC. This can't be undone.", "Delete")) {
				agent.Requests.Delete(request.Id);
				Show(force: true);
			}
		}));

		card.Children.Add(buttons);

		return new Border {
			Child = card,
			Padding = new Thickness(10, 8, 10, 8),
			CornerRadius = new CornerRadius(4),
			BorderThickness = new Thickness(1),
			BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 128, 128, 128)),
			Background = request.Read ? null : ToneBrush("warn", 0x1A)
		};
	}

	// --- helpers ----------------------------------------------------------------------------------------------------

	private static string TypeName(string type) => type switch {
		"theme" => "A new look",
		"feature" => "A feature",
		"problem" => "A problem",
		_ => "Something else"
	};

	private static string Local(DateTimeOffset at) {
		var local = at.ToLocalTime();
		return local.Date == DateTime.Today ? local.ToString("HH:mm", CultureInfo.CurrentCulture) : local.ToString("MMM d", CultureInfo.CurrentCulture);
	}

	private static Button MakeButton(string label, Action click) => MakeButton(label, () => { click(); return Task.CompletedTask; });

	private static Button MakeButton(string label, Func<Task> click) {
		var button = new Button { Content = label, Height = 26, MinHeight = 0, Padding = new Thickness(10, 0, 10, 0), FontSize = 12 };
		button.Click += async (_, _) => await click();
		return button;
	}

	private async Task<bool> ConfirmAsync(string title, string text, string ok) {
		var dialog = new ContentDialog {
			Title = title,
			Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
			PrimaryButtonText = ok,
			CloseButtonText = "Cancel",
			XamlRoot = tableHost.XamlRoot
		};

		try {
			return await dialog.ShowAsync() == ContentDialogResult.Primary;
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			// Another dialog is open.
			return false;
		}
	}

	private void Copy(string text) {
		try {
			var package = new DataPackage();
			package.SetText(text);
			Clipboard.SetContent(package);
			Host.Report("Copied. Paste it wherever you want it (nothing was sent anywhere).");
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			Host.Report("Couldn't reach the clipboard.", isError: true);
		}
	}

	private Windows.UI.Color ToneColor(string tone) => tone switch {
		"good" => ColorOf(Host.Theme.Success, 0x3F, 0xB9, 0x50),
		"bad" => ColorOf(Host.Theme.Danger, 0xF8, 0x51, 0x49),
		"warn" => Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xA5, 0x3B),
		_ => Windows.UI.Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)
	};

	private static Windows.UI.Color ColorOf(Brush brush, byte red, byte green, byte blue) =>
		brush is SolidColorBrush solid ? solid.Color : Windows.UI.Color.FromArgb(0xFF, red, green, blue);

	private SolidColorBrush ToneBrush(string tone, byte alpha = 0xFF) {
		var color = ToneColor(tone);
		return new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, color.R, color.G, color.B));
	}
}
