using Alexander.Gui.Chrome;
using Alexander.Gui.Panels;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.Graphics;

namespace Alexander.Gui;

internal sealed partial class DockHost
{
	// --- the tab bar -----------------------------------------------------------

	// A bar for the group: the hot-loaded one (the Alexander.Gui.Chrome project), or the plain one when
	// there is none yet or it won't make one. It draws nothing until RefreshBar gives it the model.
	private void MakeBar(GroupView groupView) {
		ITabBar bar;

		try {
			bar = manager.CreateBar(groupView.BarHost);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			Diagnostics.Report("Making a tab bar", exception, quiet: true);
			bar = new BasicTabBar(groupView.BarHost);
		}

		PlaceBar(groupView, bar);
	}

	private static void PlaceBar(GroupView groupView, ITabBar bar) {
		if (groupView.Bar is { } old) {
			groupView.View.Children.Remove(old.Visual);
		}

		groupView.Bar = bar;
		Detach(bar.Visual);
		groupView.View.Children.Insert(0, bar.Visual);
	}

	// The tab bar's code was rebuilt (ChromeCatalog.Reloaded): every group gets a bar from the new one.
	public void ReplaceBars() {
		foreach (var groupView in groupViews.ToList()) {
			MakeBar(groupView);
			RefreshBar(groupView);
		}
	}

	// Gives the group's bar what it should show now. A bar that throws is swapped for the plain one, so
	// a mistake in the tab bar's code never leaves the group without tabs.
	private void RefreshBar(GroupView groupView) {
		var model = BuildModel(groupView);

		try {
			groupView.Bar.Update(model);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException && groupView.Bar is not BasicTabBar) {
			Diagnostics.Report("Drawing a tab bar", exception, quiet: true);
			PlaceBar(groupView, new BasicTabBar(groupView.BarHost));
			groupView.Bar.Update(model);
		}
	}

	private TabBarModel BuildModel(GroupView groupView) {
		var group = groupView.Group;

		static TabEntry Entry(IPanel panel) {
			return new TabEntry(panel, panel.Title, panel.TabIcon);
		}

		var tabs = group.Items.Where(panel => group.StackFor(panel) is null).Select(Entry).ToList();

		var stacks = group.Items
			.Select(group.StackFor)
			.OfType<TabStack>()
			.Distinct()
			.Select(stack => {
				var members = group.Members(stack);

				return new TabStackEntry(
					stack,
					stack.Name,
					stack.Icon,
					stack.Color,
					stack.Open,
					[.. members.Select(Entry)],
					members.Contains(stack.Front) ? stack.Front : members[0],
					group.Items.FirstOrDefault(members.Contains) ?? members[0]);
			})
			.ToList();

		var theme = manager.Theme;

		return new TabBarModel(
			tabs,
			stacks,
			group.Selected,
			manager.Settings.TabOverflow == "rows",
			new TabTheme(
				theme.ElementTheme == ElementTheme.Dark,
				theme.Background,
				theme.Surface,
				theme.Border,
				theme.Text,
				theme.Muted,
				theme.Accent,
				theme.AccentWash,
				theme.Transparent,
				theme.SystemTone,
				theme.ApplicationTone,
				theme.AutomationTone),
			ToolsFor(group));
	}

	// --- what the bar's tabs do --------------------------------------------------------

	// A click (or a double-click) on a group's tab opens it and keeps it open; picking one of the main
	// tabs closes it. Dragging it moves the whole group, the way a tab moves.
	private void AttachBarDrag(TabGroup group, FrameworkElement tab, object key) {
		switch (key) {
			case IPanel panel:
				AttachTabDrag(tab, group, panel);
				break;

			case TabStack stack when group.Members(stack) is { Count: > 0 } members:
				AttachTabDrag(
					tab,
					group,
					members.Contains(stack.Front) ? stack.Front : members[0],
					onClick: _ => manager.OpenStack(group, stack),
					onDrop: position => DropStack(group, stack, position),
					previewTitle: stack.Name);
				break;
		}
	}

	// --- what the bar reports of a drag (ITabDragHost) ----------------------------------

	// The panel a drag of this tab moves (a group's tab: its front tab, standing for all its tabs) and the
	// title its preview window shows (null: the panel's own). Null when the key names nothing to move.
	private (IPanel Panel, string? Title)? TabDragSubject(TabGroup group, object key) {
		switch (key) {
			case IPanel panel:
				return (panel, null);

			case TabStack stack when group.Members(stack) is { Count: > 0 } members:
				return (members.Contains(stack.Front) ? stack.Front : members[0], stack.Name);

			default:
				return null;
		}
	}

	// The drag is held at position: mark where a drop would land, in whichever window is under it, or
	// show the window a drop outside them all would open.
	private void TabDragOver(TabGroup group, object key, Point position) {
		if (TabDragSubject(group, key) is not { } subject) {
			return;
		}

		ShowDragFeedback(position);
		UpdatePreview(subject.Panel, position, subject.Title);
	}

	// The drag ended at position: clear the marks, then move the tab (or all a group's tabs).
	private void TabDragDrop(TabGroup group, object key, Point position) {
		HideDragFeedback();

		if (TabDragSubject(group, key) is not { } subject) {
			return;
		}

		// Not inside the event: the drop rebuilds the strip this tab lives in.
		UiThread.Post(() => {
			if (key is not TabStack stack) {
				DropPanelSafely(subject.Panel, position);
				return;
			}

			try {
				DropStack(group, stack, position);
			}
			catch (Exception exception) {
				Diagnostics.Report("Docking a group of tabs", exception);
			}
		});
	}

	// A press that wasn't a drag: a tab shows (and takes the keyboard); a group's tab opens its row.
	private void TabDragClick(TabGroup group, object key) {
		if (TabDragSubject(group, key) is null) {
			return;
		}

		if (key is TabStack stack) {
			manager.OpenStack(group, stack);
			return;
		}

		if (key is IPanel panel) {
			Select(group, panel);
			panel.Element.Focus(FocusState.Programmatic);
		}
	}

	// A group of tabs got another icon and colour from the popup: the bar redraws it in place.
	private void SetStackLook(TabGroup group, object stackKey, string? icon, string? color) {
		if (stackKey is not TabStack stack) {
			return;
		}

		stack.Icon = icon;
		stack.Color = color;

		if (groupViews.FirstOrDefault(view => view.Group == group) is { } groupView) {
			RefreshBar(groupView);
		}
	}

	// A right-click menu: what is in it is decided here, how it looks is the bar's.
	private List<TabCommand> CommandsFor(TabGroup group, object key) {
		return key switch {
			IPanel panel => PanelCommands(group, panel),
			TabStack stack => StackCommands(group, stack),
			_ => []
		};
	}

	private List<TabCommand> PanelCommands(TabGroup group, IPanel panel) {
		var commands = new List<TabCommand> {
			new("Close", () => manager.RequestClose(panel).Forget("Closing a tab")),
			TabCommand.Separator
		};

		commands.Add(IsMain
			? new TabCommand("Float in a new window", () => manager.Float(panel))
			: new TabCommand("Dock in main window", () => manager.DockToMain(panel)));

		// The same as dragging onto another window, as a menu.
		var others = manager.Hosts.Where(host => host != this && host.Root is not null).ToList();

		if (others.Count > 0) {
			commands.Add(new TabCommand("Move to window", Children: [.. others.Select(host => new TabCommand(
				host.IsMain ? "Main window" : $"Window with {host.Describe()}",
				() => manager.MoveTo(panel, host)))]));
		}

		if (group.Items.Count > 1) {
			commands.Add(new TabCommand("Split right", () => manager.Dock(panel, group, DockZone.Right)));
			commands.Add(new TabCommand("Split down", () => manager.Dock(panel, group, DockZone.Bottom)));
		}

		// In a group: out of it, or the whole group apart.
		if (group.StackFor(panel) is { } stack) {
			commands.Add(TabCommand.Separator);
			commands.Add(new TabCommand($"Take {panel.Title} out of the group", () => manager.TakeOutOfStack(group, panel)));
			commands.Add(new TabCommand("Ungroup all", () => manager.Ungroup(group, stack)));
		}

		return commands;
	}

	// The group's drop-down: rename it, its icon and colour, every tab in it (the one showing ticked) -
	// pick one to show it; then take one out, close one, or ungroup them all.
	private List<TabCommand> StackCommands(TabGroup group, TabStack stack) {
		var members = group.Members(stack);

		var commands = new List<TabCommand> {
			new("Rename group…", () => RenameStackAsync(group, stack).Forget("Renaming a tab group")),
			new("Icon and colour…", Id: TabCommand.LookId),
			TabCommand.Separator
		};

		foreach (var member in members) {
			commands.Add(new TabCommand(member.Title, () => SelectAndFocus(group, member), Checked: ReferenceEquals(member, group.Selected)));
		}

		commands.Add(TabCommand.Separator);
		commands.Add(new TabCommand("Take out of the group", Children: [.. members.Select(member => new TabCommand(member.Title, () => manager.TakeOutOfStack(group, member)))]));
		commands.Add(new TabCommand("Close", Children: [.. members.Select(member => new TabCommand(member.Title, () => manager.Close(member)))]));
		commands.Add(new TabCommand("Ungroup all", () => manager.Ungroup(group, stack)));
		return commands;
	}

	// Asks for the group's new name.
	private async Task RenameStackAsync(TabGroup group, TabStack stack) {
		if (XamlRoot is null) {
			return;
		}

		var box = new TextBox { Text = stack.Name, MinWidth = 280 };
		box.SelectAll();

		var dialog = new ContentDialog {
			Title = "Rename group",
			Content = box,
			PrimaryButtonText = "Rename",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary,
			XamlRoot = XamlRoot
		};

		if (await Diagnostics.ShowDialogAsync(dialog) == ContentDialogResult.Primary) {
			manager.RenameStack(group, stack, box.Text);
		}
	}

	// --- tab dragging -------------------------------------------------------

	// A tab drag ends on whichever arrives first: the tab's PointerReleased,
	// the host's (handledEventsToo - if the release is routed to wherever
	// the pointer is rather than to the tab holding capture), or the tab's
	// PointerCaptureLost. On Uno a release outside the capturing element
	// can arrive only as a lost capture, which used to cancel the drop.
	//
	// On Windows a lost capture while the button is still down (showing
	// the preview window can take it) isn't the end: the drag carries on
	// by polling the cursor and button until the real release.
	//
	// onDrop: what a drop does instead of moving panel (a group's tab moves
	// all its tabs); previewTitle: the preview window's title then.
	private void AttachTabDrag(FrameworkElement tab, TabGroup group, IPanel panel, Action<Point>? onClick = null, Action<Point>? onDrop = null, string? previewTitle = null) {
		var pressed = false;
		var dragging = false;
		var start = default(Point);
		var last = default(Point);
		Microsoft.UI.Dispatching.DispatcherQueueTimer? poller = null;

		// Screen cursor minus ToScreen(pointer): the window frame's offset,
		// measured on real pointer events so polling can convert back.
		Point? cursorOffset = null;

		void Track(Point position, bool fromPointer) {
			last = position;

			if (!dragging && (Math.Abs(last.X - start.X) > 8 || Math.Abs(last.Y - start.Y) > 8)) {
				dragging = true;
			}

			if (!dragging) {
				return;
			}

			if (fromPointer && NativeWindows.TryGetCursor(out var x, out var y) && ToScreen(position) is { } screen) {
				cursorOffset = new Point(x - screen.X, y - screen.Y);
			}

			ShowDragFeedback(position);
			UpdatePreview(panel, position, previewTitle);
		}

		void Finish(Point position, bool released) {
			if (!pressed) {
				return;
			}

			pressed = false;
			activeDragFinish = null;
			poller?.Stop();
			poller = null;

			if (dragging) {
				dragging = false;
				HideDragFeedback();

				// Not inside the event: the drop rebuilds the strip this
				// tab lives in.
				UiThread.Post(() => {
					if (onDrop is null) {
						DropPanelSafely(panel, position);
						return;
					}

					try {
						onDrop(position);
					}
					catch (Exception exception) {
						Diagnostics.Report("Docking a group of tabs", exception);
					}
				});
			} else if (released && onClick is not null) {
				onClick(position);
			} else if (released) {
				Select(group, panel);
				panel.Element.Focus(FocusState.Programmatic);
			}
		}

		void StartPolling() {
			if (poller is not null) {
				return;
			}

			poller = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
			poller.Interval = TimeSpan.FromMilliseconds(15);
			poller.Tick += (_, _) => {
				if (!NativeWindows.IsPrimaryButtonDown()) {
					Finish(last, released: true);
					return;
				}

				if (cursorOffset is { } offset
					&& NativeWindows.TryGetCursor(out var x, out var y)
					&& FromScreen(new Point(x - offset.X, y - offset.Y)) is { } local) {

					Track(local, fromPointer: false);
				}
			};

			poller.Start();
		}

		tab.PointerPressed += (_, e) => {
			var point = e.GetCurrentPoint(this);

			if (!point.Properties.IsLeftButtonPressed) {
				return;
			}

			pressed = true;
			dragging = false;
			cursorOffset = null;
			start = last = point.Position;
			activeDragFinish = Finish;
			tab.CapturePointer(e.Pointer);
			e.Handled = true;
		};

		tab.PointerMoved += (_, e) => {
			if (pressed) {
				Track(e.GetCurrentPoint(this).Position, fromPointer: true);
			}
		};

		tab.PointerReleased += (_, e) => {
			if (!pressed) {
				return;
			}

			// Finish first: releasing capture raises PointerCaptureLost.
			Finish(e.GetCurrentPoint(this).Position, released: true);
			tab.ReleasePointerCapture(e.Pointer);
			e.Handled = true;
		};

		tab.PointerCaptureLost += (_, _) => {
			if (pressed && dragging && cursorOffset is not null && NativeWindows.IsPrimaryButtonDown()) {
				StartPolling();
				return;
			}

			Finish(last, released: false);
		};
	}

	// Where a window floated from a drop at position should put its outer
	// corner: so the cursor lands on its tab. Same screen space as
	// ToScreen (outer corners), so the frame offset cancels out.
	private PointInt32? FloatPosition(Point position) {
		if (ToScreen(position) is not { } screen) {
			return null;
		}

		var scale = XamlRoot?.RasterizationScale ?? 1;

		return new PointInt32 {
			X = (int)Math.Round(screen.X - TabGrip.X * scale),
			Y = (int)Math.Round(screen.Y - TabGrip.Y * scale)
		};
	}

	// Shows the preview while the pointer is outside every window.
	private void UpdatePreview(IPanel panel, Point position, string? title = null) {
		if (Locate(position) is not null || FloatPosition(position) is not { } corner) {
			preview?.Hide();
			return;
		}

		if (preview is null && !previewFailed) {
			var size = DockManager.FloatSize(panel);
			preview = DragPreview.TryCreate(manager.Theme, title ?? panel.Title, size.Width, size.Height);
			previewFailed = preview is null;
		}

		preview?.MoveTo(corner);

		if (preview is { Usable: false }) {
			preview.Close();
			preview = null;
			previewFailed = true;
		}
	}

	private void ClosePreview() {
		var hadPreview = preview is not null;
		preview?.Close();
		preview = null;
		previewFailed = false;

		// Showing it took activation from this window; give it back (the
		// drop activates wherever the tab lands after this).
		if (hadPreview) {
			Window.Activate();
		}
	}

	private void DropPanelSafely(IPanel panel, Point position) {
		try {
			DropPanel(panel, position);
		}
		catch (Exception exception) {
			Diagnostics.Report("Docking a tab", exception);
		}
	}

	// Where a tab dropped at position (this host's coordinates) would go:
	//   * on a group's tab strip - joins that group as a tab at the slot
	//     under the pointer (or reorders, in its own group); the middle of a
	//     tab stacks it onto that tab; on the group bar it joins the open group
	//     (both are the tab bar's to say: ITabBar.Locate);
	//   * in the outer quarter of a group's body - docks beside it;
	//   * in the middle of the body - joins it as the last tab.
	private DropTarget? HitTest(Point position) {
		foreach (var groupView in groupViews) {
			var bounds = Bounds(groupView.View);

			if (!bounds.Contains(position) || bounds.Width <= 0 || bounds.Height <= 0) {
				continue;
			}

			// The body starts under everything the bar draws (the strip and the group bar).
			var bar = Bounds(groupView.Bar.Visual);
			var stripBottom = bar.Height > 0 ? bar.Bottom : bounds.Y;
			var group = groupView.Group;

			if (groupView.Bar.Locate(position, this) is { } hit) {
				if (hit.Zone == TabBarZone.GroupBar) {
					// Into that group (a tab of it already: nothing).
					if (hit.OntoKey is IPanel showing) {
						return new DropTarget(group, DockZone.Center, hit.Marker, null, showing);
					}
				} else if (hit.OntoKey is IPanel onto) {
					// The middle half of a tab: stack onto it.
					return new DropTarget(group, DockZone.Center, hit.Marker, null, onto);
				} else {
					var index = hit.BeforeKey is IPanel before ? group.Items.IndexOf(before) : -1;
					return new DropTarget(group, DockZone.Center, hit.Marker, index >= 0 ? index : group.Items.Count);
				}
			}

			var body = new Rect(bounds.X, stripBottom, bounds.Width, Math.Max(1, bounds.Bottom - stripBottom));
			var nx = (position.X - body.X) / body.Width;
			var ny = (position.Y - body.Y) / body.Height;

			var zone = nx < 0.25 ? DockZone.Left
				: nx > 0.75 ? DockZone.Right
				: ny < 0.25 ? DockZone.Top
				: ny > 0.75 ? DockZone.Bottom
				: DockZone.Center;

			var area = zone switch {
				DockZone.Left => new Rect(bounds.X, bounds.Y, bounds.Width / 2, bounds.Height),
				DockZone.Right => new Rect(bounds.X + bounds.Width / 2, bounds.Y, bounds.Width / 2, bounds.Height),
				DockZone.Top => new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height / 2),
				DockZone.Bottom => new Rect(bounds.X, bounds.Y + bounds.Height / 2, bounds.Width, bounds.Height / 2),
				_ => bounds
			};

			return new DropTarget(group, zone, area, null);
		}

		return null;
	}

	private Rect Bounds(FrameworkElement element) {
		return element
			.TransformToVisual(this)
			.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
	}

	// --- across windows ------------------------------------------------------

	// Which window is under position (this host's coordinates, which run
	// past its edges while the tab holds the pointer), and where in it.
	// Other windows are found through screen coordinates; topmost guess:
	// floating windows before the main one.
	private (DockHost Host, Point Local)? Locate(Point position) {
		if (new Rect(0, 0, ActualWidth, ActualHeight).Contains(position)) {
			return (this, position);
		}

		if (ToScreen(position) is not { } screen) {
			return null;
		}

		foreach (var host in manager.Hosts.Reverse()) {
			if (host != this
				&& host.FromScreen(screen) is { } local
				&& new Rect(0, 0, host.ActualWidth, host.ActualHeight).Contains(local)) {

				return (host, local);
			}
		}

		return null;
	}

	// Screen pixels via the window's position. Every Alexander window has
	// the same frame, so measuring from the outer corner instead of the
	// client area cancels out between them. Null where the desktop host
	// can't report window positions.
	private Point? ToScreen(Point local) {
		try {
			var origin = Window.AppWindow.Position;
			var scale = XamlRoot?.RasterizationScale ?? 1;
			var inWindow = TransformToVisual(null).TransformPoint(local);
			return new Point(origin.X + inWindow.X * scale, origin.Y + inWindow.Y * scale);
		}
		catch {
			return null;
		}
	}

	private Point? FromScreen(Point screen) {
		try {
			var origin = Window.AppWindow.Position;
			var scale = XamlRoot?.RasterizationScale ?? 1;
			var inWindow = new Point((screen.X - origin.X) / scale, (screen.Y - origin.Y) / scale);
			return TransformToVisual(null).Inverse?.TransformPoint(inWindow);
		}
		catch {
			return null;
		}
	}

	private void ShowDragFeedback(Point position) {
		var located = Locate(position);

		if (hoverHost is not null && hoverHost != located?.Host) {
			hoverHost.HideDropTarget();
		}

		hoverHost = located?.Host;
		located?.Host.ShowDropTarget(located.Value.Local);
	}

	private void HideDragFeedback() {
		hoverHost?.HideDropTarget();
		hoverHost = null;
		HideDropTarget();
		ClosePreview();
	}

	private void ShowDropTarget(Point position) {
		if (HitTest(position) is not { } hit) {
			HideDropTarget();
			return;
		}

		Canvas.SetLeft(highlight, hit.Area.X);
		Canvas.SetTop(highlight, hit.Area.Y);
		highlight.Width = hit.Area.Width;
		highlight.Height = hit.Area.Height;
		highlight.Visibility = Visibility.Visible;
	}

	private void HideDropTarget() {
		highlight.Visibility = Visibility.Collapsed;
	}

	// Into a group of whichever window it was dropped on (this one or
	// another); outside every window, into a new window of its own.
	private void DropPanel(IPanel panel, Point position) {
		if (Locate(position) is not { } located) {
			manager.Float(panel, FloatPosition(position));
			return;
		}

		if (located.Host.HitTest(located.Local) is { } hit) {
			if (hit.StackOn is { } onto) {
				manager.Stack(panel, hit.Group, onto);
			} else {
				manager.Dock(panel, hit.Group, hit.Zone, hit.Index);
			}

			if (located.Host != this) {
				located.Host.Window.Activate();
			}
		}
	}

	// A group's tab dropped: all its tabs go where one tab would - onto a
	// tab, they join its group.
	private void DropStack(TabGroup group, TabStack stack, Point position) {
		if (Locate(position) is not { } located) {
			manager.FloatStack(group, stack, FloatPosition(position));
			return;
		}

		if (located.Host.HitTest(located.Local) is { } hit) {
			if (hit.StackOn is { } onto) {
				manager.MergeStack(group, stack, hit.Group, onto);
			} else {
				manager.DockStack(group, stack, hit.Group, hit.Zone, hit.Index);
			}

			if (located.Host != this) {
				located.Host.Window.Activate();
			}
		}
	}
}
