using System.Globalization;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alexander.Gui.Panels.Relay;

// The dialog that makes a user (a friend's token), shared by the Relay panel ("Add a user...") and the Users panel (approving an access request,
// where the name is the one the requester typed): a label and how many days the token is good for. What it makes is FriendStore.Create's business.
internal static class FriendDialogs {
	// Null when cancelled.
	public static async Task<(string Label, int Days)?> AskAsync(XamlRoot? root, string title, string intro, string primary, string prefillLabel = "") {
		var label = new TextBox { PlaceholderText = "Who is it for? (e.g. Dave)", MaxLength = 60, MinWidth = 320, Text = prefillLabel };
		var days = new TextBox { Text = FriendStore.DefaultDays.ToString(CultureInfo.InvariantCulture), MaxLength = 3, Width = 80 };
		var form = new StackPanel { Spacing = 8, MaxWidth = 460 };
		form.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap });
		form.Children.Add(new TextBlock { Text = "Label (only you see it)", FontSize = 12, Opacity = 0.7 });
		form.Children.Add(label);
		form.Children.Add(new TextBlock { Text = "Good for how many days (1 to 365)", FontSize = 12, Opacity = 0.7 });
		form.Children.Add(days);

		var dialog = new ContentDialog { Title = title, Content = form, PrimaryButtonText = primary, CloseButtonText = "Cancel", XamlRoot = root };

		if (await ShowAsync(dialog) != ContentDialogResult.Primary) {
			return null;
		}

		return (label.Text, int.TryParse(days.Text, out var number) ? number : FriendStore.DefaultDays);
	}

	public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog) {
		try {
			return await dialog.ShowAsync();
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) {
			// Another dialog is open.
			return ContentDialogResult.None;
		}
	}
}
