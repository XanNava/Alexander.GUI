using Alexander.Gui.Chrome;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Windows.Graphics;

namespace Alexander.Gui;

// The docking model. Each window (main, plus any floating ones) has a
// tree of:
//   SplitNode - children side by side (Horizontal) or stacked (Vertical),
//               sized by star weights, with draggable splitters between;
//   TabGroup  - panels shown as tabs, one visible at a time.
//
// Uno has no docking control, so this is a small one: DockManager owns
// the trees and every operation on them; DockHost (one per window)
// draws a tree and turns tab drags into Dock/Float calls.

internal enum DockZone {
	Center,
	Left,
	Right,
	Top,
	Bottom
}

internal abstract class DockNode {
	public SplitNode? Parent { get; set; }
}

internal sealed class SplitNode(Orientation orientation) : DockNode {
	public Orientation Orientation { get; } = orientation;
	public List<DockNode> Children { get; } = [];
	public List<double> Sizes { get; } = [];

	public void Insert(int index, DockNode child, double size) {
		Children.Insert(index, child);
		Sizes.Insert(index, size);
		child.Parent = this;
	}

	public void RemoveAt(int index) {
		Children[index].Parent = null;
		Children.RemoveAt(index);
		Sizes.RemoveAt(index);
	}

	public void Replace(DockNode old, DockNode replacement) {
		var index = Children.IndexOf(old);
		Children[index] = replacement;
		replacement.Parent = this;
		old.Parent = null;
	}
}

internal sealed class TabGroup : DockNode {
	public List<IPanel> Items { get; } = [];
	public IPanel? Selected { get; set; }

	// Grouped (stacked) tabs: runs of tabs (next to each other in Items)
	// drawn as one tab - a folder icon and the one in front (the last one
	// picked). A tab dropped onto another joins its group; clicking the
	// group's tab drops down its tabs to pick from.
	public Dictionary<IPanel, TabStack> StackOf { get; } = new(ReferenceEqualityComparer.Instance);

	public TabStack? StackFor(IPanel panel) => StackOf.TryGetValue(panel, out var stack) ? stack : null;

	// A stack's tabs, in tab order.
	public List<IPanel> Members(TabStack stack) => Items.Where(panel => StackFor(panel) == stack).ToList();

	// Takes a panel out of its stack; a stack left with one tab is no stack.
	public void Unstack(IPanel panel) {
		if (!StackOf.Remove(panel, out var stack)) {
			return;
		}

		var left = StackOf.Where(pair => pair.Value == stack).Select(pair => pair.Key).ToList();

		if (left.Count <= 1) {
			foreach (var only in left) {
				StackOf.Remove(only);
			}

			return;
		}

		if (stack.Front == panel) {
			stack.Front = Items.FirstOrDefault(left.Contains) ?? left[0];
		}
	}
}

// One stack of tabs in a group: which one is in front.
internal sealed class TabStack(IPanel front) {
	public IPanel Front { get; set; } = front;

	// Its name (right-click > Rename group), and whether its row of tabs is
	// open under the strip (one group per tab group at a time).
	public string Name { get; set; } = "Group";
	public bool Open { get; set; }

	// Its own icon (a hex code point of Segoe MDL2 Assets) and colour (#RRGGBB); null = the folder
	// and the theme's own (right-click > Icon and colour…, StackLooks).
	public string? Icon { get; set; }
	public string? Color { get; set; }
}

internal sealed partial class DockManager {
	private readonly List<DockHost> floating = [];

	private readonly IWorkbench workbench;

	private TabGroup? lastDocumentGroup;
	private bool closingAll;

	public DockManager(IWorkbench workbench, Window mainWindow) {
		this.workbench = workbench;
		Main = new DockHost(this, mainWindow, isMain: true) { Root = new TabGroup() };
	}

	public DockHost Main { get; }

	public GuiTheme Theme => workbench.Theme;

	public GuiSettings Settings => workbench.Settings;

	// A tab bar for one group of tabs: the hot-loaded one (the Alexander.Gui.Chrome project), or the
	// plain one (BasicTabBar) while there is none - not built yet, or it won't build or load.
	public ITabBar CreateBar(ITabBarHost host) {
		return workbench.HotChrome.Factory?.Create(host) ?? new BasicTabBar(host);
	}

	// The tab bar was rebuilt: every window makes its bars again from the new one.
	public void ChromeReloaded() {
		foreach (var host in Hosts) {
			host.ReplaceBars();
		}
	}

	// A file in the document service for its extension (the Text editor takes text): the notepad button's.
	public bool OpenDocument(string path) {
		return workbench.OpenDocument(path);
	}

	// A panel left the layout for good (its tab was closed).
	public event Action<IPanel>? PanelClosed;

	// A panel was focused - for "active command window" tracking.
	public event Action<IPanel>? PanelFocused;

	public IEnumerable<DockHost> Hosts => floating.Prepend(Main);

	public IEnumerable<IPanel> Panels => Hosts.SelectMany(host => Groups(host.Root)).SelectMany(group => group.Items);

	public static IEnumerable<TabGroup> Groups(DockNode? node) {
		return node switch {
			TabGroup group => [group],
			SplitNode split => split.Children.SelectMany(Groups),
			_ => []
		};
	}

	// --- adding and removing ------------------------------------------

	// Folders over Files on the left, documents on the right.
	public void BuildDefault(IPanel explorer, IPanel? files = null) {
		var tools = new TabGroup();
		tools.Items.Add(explorer);
		tools.Selected = explorer;

		DockNode left = tools;

		if (files is not null) {
			var filesGroup = new TabGroup();
			filesGroup.Items.Add(files);
			filesGroup.Selected = files;

			var column = new SplitNode(Orientation.Vertical);
			column.Insert(0, tools, 0.6);
			column.Insert(1, filesGroup, 0.4);
			left = column;
		}

		var documents = new TabGroup();
		var root = new SplitNode(Orientation.Horizontal);
		root.Insert(0, left, 0.25);
		root.Insert(1, documents, 0.75);

		Main.Root = root;
		lastDocumentGroup = documents;
		Main.Render();
	}

	public void AddDocument(IPanel panel) {
		var group = DocumentGroup();
		group.Items.Add(panel);
		group.Selected = panel;
		Main.Render();
	}

	// A tool panel in a new group along one edge of the main window.
	public void AddTool(IPanel panel, DockZone side) {
		var group = new TabGroup();
		group.Items.Add(panel);
		group.Selected = panel;
		SplitAt(Main, Main.Root!, group, side, addedFraction: 0.25);
		Main.Render();
	}

	// A panel in a new group beside neighbour's group (in neighbour's window).
	public void AddBeside(IPanel panel, IPanel neighbour, DockZone zone) {
		if (Find(neighbour) is not { } found) {
			AddTool(panel, DockZone.Left);
			return;
		}

		var group = new TabGroup();
		group.Items.Add(panel);
		group.Selected = panel;
		SplitAt(found.Host, found.Group, group, zone, addedFraction: 0.4);
		found.Host.Render();
	}

	// The tab's ✕: a panel with unsaved work gets to say no (and ask) first.
	public async Task RequestClose(IPanel panel) {
		if (panel is IPanelClosing closing && !await closing.CanCloseAsync()) {
			return;
		}

		Close(panel);
	}

	// A document service's window (one per file): shown in that service's
	// group of tabs - the stack its other windows are in (made when the second
	// opens, named after the service) - and brought forward.
	public void AddToService(IPanel panel, IPanel? sibling, string groupName) {
		AddDocument(panel);

		if (sibling is not null && Find(sibling) is { } found) {
			Stack(panel, found.Group, sibling);

			if (found.Group.StackFor(panel) is { } stack && stack.Name.StartsWith("Group", StringComparison.Ordinal)) {
				stack.Name = groupName;
			}
		}

		Activate(panel);
	}

	public void Close(IPanel panel) {
		if (Remove(panel) is { } host) {
			Refresh(host);
		}

		PanelClosed?.Invoke(panel);
	}

	public void Activate(IPanel panel) {
		if (Find(panel) is not { } found) {
			return;
		}

		var (host, group) = found;

		host.Select(group, panel);

		if (!host.IsMain) {
			host.Window.Activate();
		}
	}

	public void Select(TabGroup group, IPanel panel) {
		group.Selected = panel;

		// Shown: it's the front of its group, and the group's row is open. One
		// of the main tabs (in no group): any open group closes.
		if (group.StackFor(panel) is { } stack) {
			stack.Front = panel;
			OpenOnly(group, stack);
		} else {
			foreach (var other in group.StackOf.Values.Distinct()) {
				other.Open = false;
			}
		}

		NoteFocus(group, panel);
	}

	// This group's row open, every other group's in the tab group closed.
	public static void OpenOnly(TabGroup group, TabStack stack) {
		foreach (var other in group.StackOf.Values.Distinct()) {
			other.Open = ReferenceEquals(other, stack);
		}
	}

	// Clicking a group's tab: its row of tabs opens (closing any other) and
	// its front tab shows - it stays open however often it's clicked (a
	// double-click too); picking one of the main tabs closes it (Select).
	public void OpenStack(TabGroup group, TabStack stack) {
		var members = group.Members(stack);
		var front = members.Contains(stack.Front) ? stack.Front : members.FirstOrDefault();
		OpenOnly(group, stack);

		if (front is not null && (group.Selected is null || !members.Contains(group.Selected))) {
			Activate(front);
			return;
		}

		HostOf(group)?.Render();
	}

	public void RenameStack(TabGroup group, TabStack stack, string name) {
		stack.Name = name.Trim().Length > 0 ? name.Trim() : stack.Name;
		HostOf(group)?.Render();
	}

	// Drops panel onto the tab onto (in target): it joins onto's stack (one
	// is made if there isn't one), behind the front tab, next to the others.
	public void Stack(IPanel panel, TabGroup target, IPanel onto) {
		if (ReferenceEquals(panel, onto) || Find(panel) is not { } found || !target.Items.Contains(onto)) {
			return;
		}

		if (target.StackFor(onto) is { } existing && target.StackFor(panel) == existing) {
			return;
		}

		var (sourceHost, _) = found;
		var targetHost = HostOf(target);

		if (targetHost is null) {
			return;
		}

		Remove(panel);

		// A new group: "Group", "Group 2"... - rename it with a right-click.
		var stack = target.StackFor(onto) ?? new TabStack(onto) {
			Name = target.StackOf.Values.Distinct().Count() is var count and > 0 ? $"Group {count + 1}" : "Group"
		};
		target.StackOf[onto] = stack;

		// Right after the stack's last tab, so a stack's tabs stay together.
		var last = target.Items.FindLastIndex(item => target.StackFor(item) == stack);
		target.Items.Insert(last + 1, panel);
		target.StackOf[panel] = stack;

		Refresh(sourceHost);

		if (targetHost != sourceHost) {
			Refresh(targetHost);
		}
	}

	// Takes panel out of its group of tabs: it stays in the tab strip, just
	// after the group (whose tabs stay together).
	public void TakeOutOfStack(TabGroup group, IPanel panel) {
		if (group.StackFor(panel) is not { } stack) {
			return;
		}

		group.Unstack(panel);

		if (group.Items.Any(item => group.StackFor(item) == stack)) {
			group.Items.Remove(panel);
			group.Items.Insert(group.Items.FindLastIndex(item => group.StackFor(item) == stack) + 1, panel);
		}

		HostOf(group)?.Render();
	}

	// Every tab of the group back to a tab of its own, where it is.
	public void Ungroup(TabGroup group, TabStack stack) {
		foreach (var member in group.Members(stack)) {
			group.StackOf.Remove(member);
		}

		HostOf(group)?.Render();
	}

	// A floating window holding nothing but panels that may be captured
	// (CaptureGuard.MayCapture - the AI usage windows) says so in its title,
	// and that title is what CaptureGuard leaves capturable. Any other tab
	// joining it makes it "Alexander" again, and blocked. After every Render.
	public void NoteCapturable() {
		var titles = new List<string>();

		foreach (var host in floating) {
			var panels = Groups(host.Root).SelectMany(group => group.Items).ToList();
			var open = panels.Count > 0 && panels.All(CaptureGuard.MayCapture);
			var title = open ? $"{string.Join(", ", panels.Select(panel => panel.Title))} - Alexander (can be captured)" : "Alexander";

			if (host.Window.Title != title) {
				host.Window.Title = title;
			}

			if (open) {
				titles.Add(title);
			}
		}

		CaptureGuard.SetOpenWindows(titles);
	}

	// --- moving a whole group of tabs (dragging its tab) ------------------

	// Moves a group of tabs, still one group, next to (or into) target: the
	// same places a single tab can go (Dock). In its own tab group, Center
	// with an index reorders it among the tabs.
	public void DockStack(TabGroup source, TabStack stack, TabGroup target, DockZone zone, int? index = null) {
		var members = source.Members(stack);

		if (members.Count == 0 || HostOf(source) is not { } sourceHost || HostOf(target) is not { } targetHost) {
			return;
		}

		if (source == target && zone == DockZone.Center) {
			if (index is { } position) {
				// position counts the group's own tabs; the ones before it go.
				var to = position - members.Count(member => source.Items.IndexOf(member) < position);
				source.Items.RemoveAll(members.Contains);
				source.Items.InsertRange(Math.Clamp(to, 0, source.Items.Count), members);
				sourceHost.Render();
			}

			return;
		}

		// Everything the tab group holds: there's nothing to split it from.
		if (source == target && members.Count == source.Items.Count) {
			return;
		}

		var front = members.Contains(stack.Front) ? stack.Front : members[0];
		TakeStack(sourceHost, source, members);

		if (zone == DockZone.Center) {
			target.Items.InsertRange(Math.Clamp(index ?? target.Items.Count, 0, target.Items.Count), members);
			PutStack(target, stack, members, front);
		} else {
			var group = new TabGroup();
			group.Items.AddRange(members);
			PutStack(group, stack, members, front);
			SplitAt(targetHost, target, group, zone, addedFraction: 0.5);
		}

		Refresh(sourceHost);

		if (targetHost != sourceHost) {
			Refresh(targetHost);
		}
	}

	// Drops a group of tabs onto the tab onto: its tabs join onto's group. Onto
	// a tab in no group, the new group keeps the dragged one's name.
	public void MergeStack(TabGroup source, TabStack stack, TabGroup target, IPanel onto) {
		if (target.StackFor(onto) == stack || !target.Items.Contains(onto)) {
			return;
		}

		var named = target.StackFor(onto) is null;

		foreach (var member in source.Members(stack)) {
			Stack(member, target, onto);
		}

		if (named && target.StackFor(onto) is { } made) {
			made.Name = stack.Name;
			made.Icon = stack.Icon;
			made.Color = stack.Color;
			HostOf(target)?.Render();
		}
	}

	// Moves a group of tabs into a new window of its own (at position, screen
	// pixels, when given). Already alone in a floating window: that window moves.
	public void FloatStack(TabGroup source, TabStack stack, PointInt32? position = null) {
		var members = source.Members(stack);

		if (members.Count == 0 || HostOf(source) is not { } host) {
			return;
		}

		if (!host.IsMain && Groups(host.Root).Sum(group => group.Items.Count) == members.Count) {
			if (position is { } moveTo) {
				MoveWindow(host.Window, moveTo);
			}

			return;
		}

		var front = members.Contains(stack.Front) ? stack.Front : members[0];
		var size = FloatSize(front);

		TakeStack(host, source, members);
		Refresh(host);

		var group = new TabGroup();
		group.Items.AddRange(members);
		PutStack(group, stack, members, front);
		OpenFloating(group, size.Width, size.Height, position);
	}

	// Takes a group's tabs out of their tab group together (Remove, for all).
	private static void TakeStack(DockHost host, TabGroup group, List<IPanel> members) {
		foreach (var member in members) {
			host.DetachPanel(member);
			group.StackOf.Remove(member);
			group.Items.Remove(member);
		}

		if (group.Selected is { } selected && members.Contains(selected)) {
			group.Selected = group.Items.LastOrDefault();
		}

		if (group.Items.Count == 0) {
			RemoveNode(host, group);
		}
	}

	// The tabs (already in group.Items) as that group again, open and showing.
	private static void PutStack(TabGroup group, TabStack stack, List<IPanel> members, IPanel front) {
		foreach (var member in members) {
			group.StackOf[member] = stack;
		}

		stack.Front = front;
		group.Selected = front;
		OpenOnly(group, stack);
	}

	public void NoteFocus(TabGroup group, IPanel panel) {
		if (!panel.IsTool && Groups(Main.Root).Contains(group)) {
			lastDocumentGroup = group;
		}

		PanelFocused?.Invoke(panel);
	}

	// After a theme change: every window redraws its frame.
	public void RenderAll() {
		foreach (var host in Hosts) {
			host.Render();
		}
	}

	public void UpdateTitle(IPanel panel) {
		foreach (var host in Hosts) {
			host.UpdateTitle(panel);
		}
	}

	// The panel's tab icon changed: its tab, wherever it is, draws it again.
	public void UpdateIcon(IPanel panel) {
		foreach (var host in Hosts) {
			host.UpdateIcon(panel);
		}
	}

	// Merges every split into its parent when they run the same way:
	// [[A | B] | C] becomes [A | B | C], each keeping its width. Nested,
	// the bar right of B would belong to the outer split and resize [A | B]
	// as a whole - moving the A|B bar too; flat, a bar only ever moves the
	// two panels beside it. Done before each draw, so every way a tree gets
	// built (docking, closing, a saved layout) ends up flat.
	public static void Flatten(DockNode? node) {
		if (node is not SplitNode split) {
			return;
		}

		for (var index = 0; index < split.Children.Count; index++) {
			Flatten(split.Children[index]);

			if (split.Children[index] is not SplitNode inner || inner.Orientation != split.Orientation) {
				continue;
			}

			var share = split.Sizes[index];
			var total = inner.Sizes.Sum();
			var children = inner.Children.ToList();
			var sizes = inner.Sizes.ToList();

			split.RemoveAt(index);

			while (inner.Children.Count > 0) {
				inner.RemoveAt(0);
			}

			for (var at = 0; at < children.Count; at++) {
				var size = total > 0 ? share * sizes[at] / total : share / children.Count;
				split.Insert(index + at, children[at], size);
			}

			// Its children are flat already; step past them.
			index += children.Count - 1;
		}
	}
}
