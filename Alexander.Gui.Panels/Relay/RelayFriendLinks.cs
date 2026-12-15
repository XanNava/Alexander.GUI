using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Relay;

// Get link: the link of a user, whenever the owner wants it - from the Relay panel's user row and from the Users panel. The link
// (<relay>/f/<id>.<key>.<signing secret>, like a shared document's link: whoever opens it is in; links made before are /friend?k=alxg1.<code> and
// /friend#alxg1.<code> and still work) opens that user's page on a phone or any browser, already signed in. The Users panel lists the addresses it was used from.
//
//   * A user made since links are kept has their key on this PC (protected for this Windows user, like their signing secret), so the same link
//     is shown again, as often as asked. The relay still gets only the hash.
//   * A user made before that (or whose link was taken away) has none to show: Get link makes a NEW link for the same user - the same id, so their
//     name, what is shared with them, their look and what they wrote all stay - and the link they had stops working. That is asked first.
//   * Remove link (Users panel) takes the link away and keeps the user. Revoke (Relay panel) removes the user as well.
// What FriendStore does to the keys is its business (LinkCode, NewLink, RemoveLink); this is the asking and the showing. The code is never
// logged or written anywhere but the clipboard when the owner presses Copy.
internal static class FriendLinks {
	// The address a user opens: the relay in use (or the first one that is on), then the kind of link that relay's page reads (FriendLinkKindAsync): /f/<token> - one
	// short piece in the path, which a chat app, a mail app or a browser does not cut up (the older ?k= and # links were cut up now and then, and a friend was left on a
	// stale key) - or, for a relay that was not updated yet, the older link, which every page reads.
	public static async Task<string> AddressAsync(RelayAgent agent, List<(string Name, string Url)> targets, string code) {
		var first = targets.FirstOrDefault(target => target.Name == agent.Status().Active);
		var url = first.Url ?? targets[0].Url;
		var kind = await agent.FriendLinkKindAsync(url, CancellationToken.None);

		if (kind == "p" && FriendStore.TokenOf(code) is { } token) {
			return $"{url}/f/{token}";
		}

		return $"{url}/friend{(kind == "#" ? "#" : "?k=")}{code}";
	}

	// What to tell the owner about sending it, which depends on where the key sits in the link.
	public static string SendAdvice(string link, string who) => link.Contains("/f/", StringComparison.Ordinal)
		? $"Anyone who has this link sees what you share with {who} and can use their page, like with a shared document: send it only to them, in a message to just them. Every address that opens it is listed under the user in the Users panel, where you can block one. A chat app that makes link previews on its own servers (Discord, Slack, Telegram's cloud chats) would open it too."
		: link.Contains("/friend?k=", StringComparison.Ordinal)
			? $"Send it to them yourself, in a message to just them. The key is in the address, so an app that makes link previews on its own servers (Discord, Slack, Telegram's cloud chats) would open it too. Anyone who has the link sees what you share with {who} and can use their page."
			: $"Send it as plain text in a normal message (not an email, and not a link-preview card: those can cut off everything after the #). Anyone who has it sees what you share with {who} and can use their page.";

	// The whole "Get link": shows the link kept for the user, or (after asking) makes a new one and shows that. True when something changed, so the
	// caller draws its list again.
	public static async Task<bool> GetAsync(XamlRoot? root, RelayAgent agent, string friendId, Action<string, string> copy, Action<string, bool> report) {
		var friend = agent.Friends.Get(friendId);

		if (friend is null) {
			report("That user isn't there any more.", true);
			return false;
		}

		var who = friend.Display.Length > 0 ? friend.Display : friend.Label;
		var targets = agent.FriendTargets();

		if (targets.Count == 0) {
			report("No server is turned on to point the link at: turn one on in the Relay panel.", true);
			return false;
		}

		var changed = false;
		var code = agent.Friends.LinkCode(friendId, targets);

		if (code is null) {
			// Nothing kept to show. With a link that works now, making another ends it: asked first. With none (taken away), nothing is lost.
			if (!friend.LinkOff) {
				var text = $"Alexander can't show the link {who} was given: it was made before links were kept, so only a hash of it exists. This makes a NEW link for {who}. "
					+ "Their name, what you share with them and their look stay, but the link they have now stops working within a few seconds, so give them this one."
					+ (friend.Active(DateTimeOffset.UtcNow) ? "" : $" Their time had run out: they get {FriendStore.DefaultDays} days again.");

				if (!await ConfirmAsync(root, $"Make a new link for {who}?", text, "Make a new link")) {
					return false;
				}
			}

			var (made, error) = agent.Friends.NewLink(friendId, targets);

			if (made is null) {
				report($"No link made: {error}.", true);
				return false;
			}

			agent.Note($"friend {friendId}: a new link was made");
			code = made;
			changed = true;
		}

		await ShowLinkAsync(root, who, await AddressAsync(agent, targets, code), copy);
		return changed;
	}

	// Takes the link away (after asking): nothing opens their page any more, the user stays. True when it was done.
	public static async Task<bool> RemoveAsync(XamlRoot? root, RelayAgent agent, string friendId, Action<string, bool> report) {
		var friend = agent.Friends.Get(friendId);

		if (friend is null) {
			return false;
		}

		var who = friend.Display.Length > 0 ? friend.Display : friend.Label;

		if (!await ConfirmAsync(root, $"Remove the link of {who}?",
			$"Their link stops working within a few seconds, on every server. {who} stays in your list with what you share with them, and Get link makes a new link whenever you want one. (Revoke, in the Relay panel, removes the user as well.)", "Remove the link")) {

			return false;
		}

		if (!agent.Friends.RemoveLink(friendId)) {
			report("That user isn't there any more.", true);
			return false;
		}

		agent.Note($"friend {friendId}: the link was removed");
		report($"The link of {who} is removed.", false);
		return true;
	}

	// The link in a dialog; each copy closes it and it comes back until Done.
	private static async Task ShowLinkAsync(XamlRoot? root, string who, string link, Action<string, string> copy) {
		var box = new TextBox { Text = link, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = false, MinWidth = 420, MaxHeight = 120 };
		var content = new StackPanel { Spacing = 8, MaxWidth = 480 };

		content.Children.Add(new TextBlock {
			Text = $"The link for {who}. Open it on a phone (or any browser) and their page shows, signed in. It is kept on this PC, protected for your Windows account; Get link shows it again, and Remove link (in the Users panel) ends it.",
			TextWrapping = TextWrapping.Wrap
		});

		content.Children.Add(box);

		content.Children.Add(new TextBlock {
			Text = SendAdvice(link, "this user"),
			TextWrapping = TextWrapping.Wrap,
			FontSize = 12,
			Opacity = 0.8
		});

		var dialog = new ContentDialog { Title = "Link", Content = content, PrimaryButtonText = "Copy link", CloseButtonText = "Done", XamlRoot = root };

		while (true) {
			var pressed = await FriendDialogs.ShowAsync(dialog);

			if (pressed == ContentDialogResult.Primary) {
				copy(link, "Link copied. Paste it into your message, then clear the clipboard.");
			}
			else {
				break;
			}
		}
	}

	private static async Task<bool> ConfirmAsync(XamlRoot? root, string title, string text, string ok) {
		var dialog = new ContentDialog {
			Title = title,
			Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
			PrimaryButtonText = ok,
			CloseButtonText = "Cancel",
			XamlRoot = root
		};

		return await FriendDialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
	}
}
