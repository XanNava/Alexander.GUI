using System.Text.Json.Nodes;

namespace Alexander.Gui.Panels;

// The groups of a MiniDock, with no visuals: which tabs sit together, in what order, which one of a group is
// open, and how the groups are split and sized. A tab is in exactly one group, always; a group is never empty;
// a split has two children at least and never holds a split running the same way (they are merged). Every
// change leaves it so (Normalize), and it saves and loads as JSON.
internal sealed class DockTree {
	public enum Zone { Center, Left, Right, Top, Bottom }

	// The least weight a group can have in its split (one part in ten thousand, the smallest share that is saved).
	public const double MinSize = 0.0001;

	public abstract class Node {
		public Split? Parent;
	}

	// A group: its tabs in order, and the one shown.
	public sealed class Leaf : Node {
		public List<string> Tabs = [];
		public string? Selected;
	}

	// Groups side by side (Horizontal) or stacked, with a weight each.
	public sealed class Split(bool horizontal) : Node {
		public bool Horizontal = horizontal;
		public List<Node> Children = [];
		public List<double> Sizes = [];
	}

	private readonly List<string> ids;

	// ids: every tab there is, in their first order.
	public DockTree(IEnumerable<string> ids) {
		this.ids = [.. ids];
		Root = Normalize(Default());
	}

	public Node Root { get; private set; }

	public IEnumerable<Leaf> Leaves() => Leaves(Root);

	public Leaf? LeafOf(string id) => Leaves().FirstOrDefault(leaf => leaf.Tabs.Contains(id));

	// Every tab in one group, in their first order (the one in the first group's front stays in front).
	public void Reset() {
		var shown = Leaves().First().Selected;
		Root = Normalize(Default());

		if (shown is not null) {
			Select(shown);
		}
	}

	// Opens a tab in its group. False when it was open already (or there is no such tab).
	public bool Select(string id) {
		if (LeafOf(id) is not { } leaf || leaf.Selected == id) {
			return false;
		}

		leaf.Selected = id;
		return true;
	}

	// Takes a tab out of its group and puts it in target: as the tab at index (Center), or alone in a new group beside
	// it (the other zones). The tab becomes the open one of the group it lands in. Nothing happens when the tab is
	// the only one in the group it would land beside or in (there's nowhere else for it to go).
	public bool Move(string id, Leaf target, Zone zone, int index) {
		if (LeafOf(id) is not { } source || !Leaves().Contains(target)) {
			return false;
		}

		if (source == target) {
			var current = source.Tabs.IndexOf(id);

			if (source.Tabs.Count == 1 || (zone == Zone.Center && (index == current || index == current + 1))) {
				return false;
			}
		}

		var fromIndex = source.Tabs.IndexOf(id);
		source.Tabs.RemoveAt(fromIndex);

		if (source.Selected == id) {
			source.Selected = source.Tabs.Count == 0 ? null : source.Tabs[Math.Min(fromIndex, source.Tabs.Count - 1)];
		}

		if (zone == Zone.Center) {
			var slot = source == target && index > fromIndex ? index - 1 : index;
			target.Tabs.Insert(Math.Clamp(slot, 0, target.Tabs.Count), id);
			target.Selected = id;
		}
		else {
			InsertBeside(target, new Leaf { Tabs = [id], Selected = id }, zone);
		}

		Root = Normalize(Root);
		return true;
	}

	// --- keeping it in shape ----------------------------------------------------------------------

	private Leaf Default() {
		return new Leaf { Tabs = [.. ids], Selected = ids.Count > 0 ? ids[0] : null };
	}

	private static IEnumerable<Leaf> Leaves(Node node) {
		if (node is Leaf leaf) {
			yield return leaf;
			yield break;
		}

		foreach (var child in ((Split)node).Children) {
			foreach (var found in Leaves(child)) {
				yield return found;
			}
		}
	}

	// The tree as it should be: no empty group, no split of one, no split directly in a split running the same
	// way; every tab in exactly one group (the missing ones join the first); parents set.
	private Node Normalize(Node? node) {
		if (node is not null) {
			// A tab that isn't one, or is there twice, goes (before the empty groups do).
			var seen = new HashSet<string>();

			foreach (var leaf in Leaves(node)) {
				leaf.Tabs.RemoveAll(id => !ids.Contains(id) || !seen.Add(id));
			}

			node = Prune(node);
		}

		node ??= new Leaf();

		var present = Leaves(node).SelectMany(leaf => leaf.Tabs).ToHashSet();
		var missing = ids.Where(id => !present.Contains(id)).ToList();

		if (missing.Count > 0) {
			Leaves(node).First().Tabs.AddRange(missing);
		}

		foreach (var leaf in Leaves(node)) {
			if (leaf.Selected is null || !leaf.Tabs.Contains(leaf.Selected)) {
				leaf.Selected = leaf.Tabs.FirstOrDefault();
			}
		}

		Relink(node, null);
		return node;
	}

	private static Node? Prune(Node node) {
		if (node is Leaf leaf) {
			return leaf.Tabs.Count == 0 ? null : leaf;
		}

		var split = (Split)node;
		var children = new List<Node>();
		var sizes = new List<double>();

		for (var index = 0; index < split.Children.Count; index++) {
			var kept = Prune(split.Children[index]);

			if (kept is null) {
				continue;
			}

			var size = Math.Max(MinSize, index < split.Sizes.Count ? split.Sizes[index] : 1);

			if (kept is Split inner && inner.Horizontal == split.Horizontal) {
				var total = Math.Max(1e-9, inner.Sizes.Sum());

				for (var at = 0; at < inner.Children.Count; at++) {
					children.Add(inner.Children[at]);
					sizes.Add(size * Math.Max(MinSize, inner.Sizes[at]) / total);
				}
			}
			else {
				children.Add(kept);
				sizes.Add(size);
			}
		}

		if (children.Count == 0) {
			return null;
		}

		if (children.Count == 1) {
			return children[0];
		}

		split.Children = children;
		split.Sizes = sizes;
		return split;
	}

	private static void Relink(Node node, Split? parent) {
		node.Parent = parent;

		if (node is Split split) {
			foreach (var child in split.Children) {
				Relink(child, split);
			}
		}
	}

	// A new group beside target (in its split when that runs the same way, else in a split of two).
	private void InsertBeside(Leaf target, Leaf created, Zone zone) {
		var horizontal = zone is Zone.Left or Zone.Right;
		var before = zone is Zone.Left or Zone.Top;

		if (target.Parent is { } parent && parent.Horizontal == horizontal) {
			var index = parent.Children.IndexOf(target);
			var half = parent.Sizes[index] / 2;
			var at = before ? index : index + 1;

			parent.Sizes[index] = half;
			parent.Children.Insert(at, created);
			parent.Sizes.Insert(at, half);
			return;
		}

		var split = new Split(horizontal) { Children = before ? [created, target] : [target, created], Sizes = [1, 1] };

		if (target.Parent is { } above) {
			above.Children[above.Children.IndexOf(target)] = split;
		}
		else {
			Root = split;
		}
	}

	// --- saving and loading -------------------------------------------------------------------------

	public string Save() => ToJson(Root).ToJsonString();

	// Loads a saved layout; the default when the text is empty or isn't one. Tabs it doesn't know are dropped, tabs it
	// doesn't mention join the first group.
	public void Load(string? text) {
		Node? loaded = null;

		if (!string.IsNullOrWhiteSpace(text)) {
			try {
				loaded = FromJson(JsonNode.Parse(text), []);
			}
			catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or FormatException) {
				loaded = null;
			}
		}

		Root = Normalize(loaded ?? Default());
	}

	private static JsonNode ToJson(Node node) {
		if (node is Leaf leaf) {
			var names = new JsonArray();

			foreach (var id in leaf.Tabs) {
				names.Add(id);
			}

			return new JsonObject { ["tabs"] = names, ["shown"] = leaf.Selected };
		}

		var split = (Split)node;
		var children = new JsonArray();
		var sizes = new JsonArray();
		var shares = Shares(split.Sizes);

		for (var index = 0; index < split.Children.Count; index++) {
			children.Add(ToJson(split.Children[index]));
			sizes.Add(shares[index] / (double)Whole);
		}

		return new JsonObject { ["horizontal"] = split.Horizontal, ["sizes"] = sizes, ["children"] = children };
	}

	private const int Whole = 10000;

	// The sizes as whole parts of 10000 that add up to exactly 10000 (none under 1), so what is saved loads back and
	// saves again as the same text.
	private static int[] Shares(IReadOnlyList<double> sizes) {
		var total = Math.Max(1e-9, sizes.Sum());
		var shares = sizes.Select(size => Math.Max(1, (int)Math.Round(size / total * Whole))).ToArray();
		var largest = Array.IndexOf(shares, shares.Max());
		shares[largest] += Whole - shares.Sum();
		return shares;
	}

	private Node? FromJson(JsonNode? json, HashSet<string> used) {
		if (json is not JsonObject obj) {
			return null;
		}

		if (obj["tabs"] is JsonArray names) {
			var leaf = new Leaf();

			foreach (var item in names) {
				if (item?.GetValue<string>() is { } id && ids.Contains(id) && used.Add(id)) {
					leaf.Tabs.Add(id);
				}
			}

			var shown = obj["shown"]?.GetValue<string>();
			leaf.Selected = shown is not null && leaf.Tabs.Contains(shown) ? shown : leaf.Tabs.FirstOrDefault();
			return leaf;
		}

		if (obj["children"] is JsonArray children) {
			var split = new Split(obj["horizontal"]?.GetValue<bool>() ?? true);
			var sizes = obj["sizes"] as JsonArray;

			for (var index = 0; index < children.Count; index++) {
				if (FromJson(children[index], used) is not { } child) {
					continue;
				}

				var size = sizes is not null && index < sizes.Count ? sizes[index]?.GetValue<double>() ?? 1 : 1;
				split.Children.Add(child);
				split.Sizes.Add(size > 0 ? size : 1);
			}

			return split;
		}

		return null;
	}
}
