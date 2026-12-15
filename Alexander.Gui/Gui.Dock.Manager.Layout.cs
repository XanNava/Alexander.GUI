using Alexander.Gui.Chrome;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Windows.Graphics;

namespace Alexander.Gui;

internal sealed partial class DockManager
{
	// --- docking --------------------------------------------------------

	// Moves panel next to (or into) target. Center joins target as a tab,
	// at index when given (a drop on the tab strip), else at the end; within
	// its own group, Center with an index reorders the tabs.
	public void Dock(IPanel panel, TabGroup target, DockZone zone, int? index = null) {
		if (Find(panel) is not { } found) {
			return;
		}

		var (sourceHost, sourceGroup) = found;

		if (sourceGroup == target && zone == DockZone.Center) {
			if (index is { } position) {
				Reorder(sourceHost, target, panel, position);
			}

			return;
		}

		if (sourceGroup == target && target.Items.Count == 1) {
			return;
		}

		var targetHost = HostOf(target);

		if (targetHost is null) {
			return;
		}

		Remove(panel);

		if (zone == DockZone.Center) {
			target.Items.Insert(Math.Clamp(index ?? target.Items.Count, 0, target.Items.Count), panel);
			target.Selected = panel;
		} else {
			var group = new TabGroup();
			group.Items.Add(panel);
			group.Selected = panel;
			SplitAt(targetHost, target, group, zone, addedFraction: 0.5);
		}

		Refresh(sourceHost);

		if (targetHost != sourceHost) {
			Refresh(targetHost);
		}
	}

	private static void Reorder(DockHost host, TabGroup group, IPanel panel, int position) {
		var from = group.Items.IndexOf(panel);

		// position counts the panel itself; after taking it out, every
		// slot past it moves down by one.
		var to = Math.Clamp(position > from ? position - 1 : position, 0, group.Items.Count - 1);

		// Moved on its own: out of any stack it was in.
		group.Unstack(panel);
		group.Selected = panel;

		if (to == from) {
			host.Render();
			return;
		}

		group.Items.RemoveAt(from);
		group.Items.Insert(to, panel);
		host.Render();
	}

	// The size a panel's own window gets (and its drag preview shows).
	public static SizeInt32 FloatSize(IPanel panel) {
		return new SizeInt32 {
			Width = (int)Math.Max(480, panel.Element.ActualWidth),
			Height = (int)Math.Max(320, panel.Element.ActualHeight)
		};
	}

	// Moves panel into a new window of its own - with its outer corner at
	// position (screen pixels) when given, as for a tab dropped outside.
	// A panel already alone in a floating window just moves that window.
	public void Float(IPanel panel, PointInt32? position = null) {
		if (Find(panel) is not { } found) {
			return;
		}

		var (host, _) = found;

		if (!host.IsMain && Groups(host.Root).Sum(group => group.Items.Count) == 1) {
			if (position is { } moveTo) {
				MoveWindow(host.Window, moveTo);
			}

			return;
		}

		var size = FloatSize(panel);

		Remove(panel);
		Refresh(host);

		var group = new TabGroup();
		group.Items.Add(panel);
		group.Selected = panel;
		OpenFloating(group, size.Width, size.Height, position);
	}

	// AppWindow.Move where the desktop host supports it; on Windows, Win32
	// otherwise (found by a temporary title).
	private static void MoveWindow(Window window, PointInt32 position) {
		try {
			window.AppWindow.Move(position);
			return;
		}
		catch {
			// Fall through.
		}

		if (!NativeWindows.Supported) {
			return;
		}

		var title = window.Title;
		var marker = $"Alexander move {Guid.NewGuid():N}";

		try {
			window.Title = marker;

			if (NativeWindows.Find(marker) is var handle && handle != IntPtr.Zero) {
				NativeWindows.MoveTo(handle, position.X, position.Y);
			}
		}
		finally {
			window.Title = title;
		}
	}

	// Joins panel to another window as a tab, in that window's first group
	// that's showing something. Its old window closes if left empty.
	public void MoveTo(IPanel panel, DockHost host) {
		var groups = Groups(host.Root).ToList();
		var target = groups.FirstOrDefault(group => group.Selected is not null) ?? groups.FirstOrDefault();

		if (target is null) {
			return;
		}

		Dock(panel, target, DockZone.Center);

		if (!host.IsMain) {
			host.Window.Activate();
		}
	}

	// Moves a panel from a floating window back into the main one.
	public void DockToMain(IPanel panel) {
		if (Find(panel) is not { } found || found.Host.IsMain) {
			return;
		}

		var host = found.Host;

		Remove(panel);
		Refresh(host);
		PlaceInMain(panel);
		Main.Render();
	}

	// --- persistence ----------------------------------------------------

	public DockLayoutState Capture() {
		return new DockLayoutState {
			Root = CaptureNode(Main.Root),
			Floating = floating
				.Where(host => host.Root is not null)
				.Select(host => new FloatingState {
					Root = CaptureNode(host.Root),
					Width = host.ActualWidth,
					Height = host.ActualHeight
				})
				.ToList()
		};
	}

	// resolve maps a ContentId to its (already created) panel, or null to
	// drop it. Returns the panels placed.
	public HashSet<IPanel> Restore(DockLayoutState state, Func<string, IPanel?> resolve) {
		var placed = new HashSet<IPanel>();

		Main.Root = Prune(RestoreNode(state.Root, resolve, placed)) ?? new TabGroup();
		Main.Render();

		foreach (var window in state.Floating) {
			if (Prune(RestoreNode(window.Root, resolve, placed)) is { } root) {
				OpenFloating(root, window.Width, window.Height);
			}
		}

		return placed;
	}

	// Closes floating windows without docking their panels back (shutdown).
	public void CloseFloatingWindows() {
		closingAll = true;

		foreach (var host in floating.ToList()) {
			host.Window.Close();
		}
	}

	// --- internals ------------------------------------------------------

	private (DockHost Host, TabGroup Group)? Find(IPanel panel) {
		foreach (var host in Hosts) {
			foreach (var group in Groups(host.Root)) {
				if (group.Items.Contains(panel)) {
					return (host, group);
				}
			}
		}

		return null;
	}

	private DockHost? HostOf(TabGroup group) {
		return Hosts.FirstOrDefault(host => Groups(host.Root).Contains(group));
	}

	// Where new documents go: the document group used last, else any group
	// holding documents, else an empty group, else a new one on the right.
	private TabGroup DocumentGroup() {
		var groups = Groups(Main.Root).ToList();

		if (lastDocumentGroup is { } last && groups.Contains(last)) {
			return last;
		}

		var group = groups.FirstOrDefault(candidate => candidate.Items.Any(panel => !panel.IsTool))
			?? groups.FirstOrDefault(candidate => candidate.Items.Count == 0);

		if (group is null) {
			group = new TabGroup();
			SplitAt(Main, Main.Root!, group, DockZone.Right, addedFraction: 0.75);
		}

		lastDocumentGroup = group;
		return group;
	}

	private void PlaceInMain(IPanel panel) {
		if (panel.IsTool) {
			var group = new TabGroup();
			group.Items.Add(panel);
			group.Selected = panel;
			SplitAt(Main, Main.Root!, group, DockZone.Left, addedFraction: 0.25);
		} else {
			var group = DocumentGroup();
			group.Items.Add(panel);
			group.Selected = panel;
		}
	}

	// Takes a panel out of whatever group holds it, collapsing groups and
	// splits that end up empty. Returns the host it came from.
	private DockHost? Remove(IPanel panel) {
		if (Find(panel) is not { } found) {
			return null;
		}

		var (host, group) = found;

		// Its element must leave the old container before it can go anywhere
		// else. Just its own: the rest stay on screen.
		host.DetachPanel(panel);

		group.Unstack(panel);
		group.Items.Remove(panel);

		if (group.Selected == panel) {
			group.Selected = group.Items.LastOrDefault();
		}

		if (group.Items.Count == 0) {
			RemoveNode(host, group);
		}

		return host;
	}

	private static void RemoveNode(DockHost host, DockNode node) {
		if (node.Parent is not { } parent) {
			// The root itself. The main window always keeps one (empty)
			// group, so there's somewhere to put documents.
			host.Root = host.IsMain ? new TabGroup() : null;
			return;
		}

		parent.RemoveAt(parent.Children.IndexOf(node));

		if (parent.Children.Count == 1) {
			var only = parent.Children[0];
			parent.RemoveAt(0);
			ReplaceNode(host, parent, only);
		}
	}

	private static void ReplaceNode(DockHost host, DockNode old, DockNode replacement) {
		if (old.Parent is { } parent) {
			parent.Replace(old, replacement);
		} else {
			replacement.Parent = null;
			host.Root = replacement;
		}
	}

	// Puts added beside target on the zone's side, taking addedFraction of
	// target's space - into the existing split if it runs the same way.
	private static void SplitAt(DockHost host, DockNode target, DockNode added, DockZone zone, double addedFraction) {
		var orientation = zone is DockZone.Left or DockZone.Right ? Orientation.Horizontal : Orientation.Vertical;
		var before = zone is DockZone.Left or DockZone.Top;

		if (target.Parent is { } parent && parent.Orientation == orientation) {
			var index = parent.Children.IndexOf(target);
			var size = parent.Sizes[index];
			parent.Sizes[index] = size * (1 - addedFraction);
			parent.Insert(before ? index : index + 1, added, size * addedFraction);
			return;
		}

		var split = new SplitNode(orientation);
		ReplaceNode(host, target, split);
		split.Insert(0, before ? added : target, before ? addedFraction : 1 - addedFraction);
		split.Insert(1, before ? target : added, before ? 1 - addedFraction : addedFraction);
	}

	private void Refresh(DockHost host) {
		if (!host.IsMain && host.Root is null) {
			// Its last panel left: the window goes.
			floating.Remove(host);
			host.Window.Close();
		} else {
			host.Render();
		}
	}

	private DockHost OpenFloating(DockNode root, double width, double height, PointInt32? position = null) {
		var window = new Window { Title = "Alexander" };
		var host = new DockHost(this, window, isMain: false) { Root = root };

		window.Content = host;
		floating.Add(host);
		host.Render();

		// Closing a floating window docks its panels back rather than
		// closing them - a command window's Shell shouldn't vanish because
		// its window did.
		window.Closed += (_, _) => {
			floating.Remove(host);

			if (closingAll || host.Root is null) {
				return;
			}

			var panels = Groups(host.Root).SelectMany(group => group.Items).ToList();
			host.DetachPanels();
			host.Root = null;

			foreach (var panel in panels) {
				PlaceInMain(panel);
			}

			Main.Render();
		};

		try {
			window.AppWindow.Resize(new SizeInt32 {
				Width = (int)width,
				Height = (int)height
			});
		}
		catch {
			// Not supported on every desktop host; the default size is fine.
		}

		window.Activate();
		CaptureGuard.Apply();

		if (position is { } at) {
			MoveWindow(window, at);
		}

		return host;
	}

	private static DockNodeState? CaptureNode(DockNode? node) {
		return node switch {
			SplitNode split => new DockNodeState {
				Kind = "split",
				Horizontal = split.Orientation == Orientation.Horizontal,
				Sizes = [.. split.Sizes],
				Children = split.Children.Select(CaptureNode).OfType<DockNodeState>().ToList()
			},
			TabGroup group => new DockNodeState {
				Kind = "tabs",
				Panels = group.Items.Select(panel => panel.ContentId).ToList(),
				Selected = group.Selected is { } selected ? group.Items.IndexOf(selected) : 0,
				Stacks = CaptureStacks(group)
			},
			_ => null
		};
	}

	private static DockNode? RestoreNode(DockNodeState? state, Func<string, IPanel?> resolve, HashSet<IPanel> placed) {
		if (state is null) {
			return null;
		}

		if (state.Kind == "split") {
			var split = new SplitNode(state.Horizontal ? Orientation.Horizontal : Orientation.Vertical);

			for (var index = 0; index < state.Children.Count; index++) {
				if (RestoreNode(state.Children[index], resolve, placed) is { } child) {
					split.Insert(split.Children.Count, child, index < state.Sizes.Count ? state.Sizes[index] : 1);
				}
			}

			return split;
		}

		var group = new TabGroup();
		var byIndex = new Dictionary<int, IPanel>();

		for (var index = 0; index < state.Panels.Count; index++) {
			if (resolve(state.Panels[index]) is { } panel && placed.Add(panel)) {
				group.Items.Add(panel);
				byIndex[index] = panel;
			}
		}

		group.Selected = group.Items.ElementAtOrDefault(state.Selected) ?? group.Items.FirstOrDefault();

		// Stacks whose tabs came back (at least two of them).
		foreach (var saved in state.Stacks ?? []) {
			var members = saved.Members.Where(byIndex.ContainsKey).Select(index => byIndex[index]).ToList();

			if (members.Count < 2) {
				continue;
			}

			var front = byIndex.TryGetValue(saved.Front, out var kept) && members.Contains(kept) ? kept : members[0];
			var stack = new TabStack(front) {
				Name = saved.Name is { Length: > 0 } name ? name : "Group",
				Open = saved.Open,
				Icon = saved.Icon,
				Color = saved.Color
			};

			foreach (var member in members) {
				group.StackOf[member] = stack;
			}
		}

		return group;
	}

	// A group's stacks for the saved layout: each one's tabs (by their place
	// in Panels) and its front tab.
	private static List<TabStackState>? CaptureStacks(TabGroup group) {
		var stacks = group.Items
			.Select(group.StackFor)
			.OfType<TabStack>()
			.Distinct()
			.Select(stack => new TabStackState {
				Members = group.Items.Select((panel, index) => (panel, index)).Where(item => group.StackFor(item.panel) == stack).Select(item => item.index).ToList(),
				Front = group.Items.IndexOf(stack.Front),
				Name = stack.Name,
				Open = stack.Open,
				Icon = stack.Icon,
				Color = stack.Color
			})
			.ToList();

		return stacks.Count == 0 ? null : stacks;
	}

	// Drops empty groups and single-child splits left by panels that
	// didn't come back.
	private static DockNode? Prune(DockNode? node) {
		switch (node) {
			case TabGroup group:
				return group.Items.Count > 0 ? group : null;

			case SplitNode split:
				var kept = split.Children
					.Select((child, index) => (Child: Prune(child), Size: split.Sizes[index]))
					.Where(entry => entry.Child is not null)
					.ToList();

				if (kept.Count == 0) {
					return null;
				}

				if (kept.Count == 1) {
					kept[0].Child!.Parent = null;
					return kept[0].Child;
				}

				var rebuilt = new SplitNode(split.Orientation);

				foreach (var (child, size) in kept) {
					rebuilt.Insert(rebuilt.Children.Count, child!, size);
				}

				return rebuilt;

			default:
				return null;
		}
	}
}
