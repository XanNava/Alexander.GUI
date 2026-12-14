namespace Alexander.Gui.Panels.Projects;

// Who sees which worker, worked out from lists - pure, with no files, no UI and no network, so it can be tried in a console project.
//
// A user is shown a worker when (any of):
//   * the worker lists them (its own user list: WorkerFile.Users);
//   * it is a sub-worker (WorkerFile.Parent, any depth) of a worker that is shown to them;
//   * a project that lists them lists the worker (and its `share` is not off).
// A friend's own explicit shares (the Relay panel's Workers... box) are separate and stay as they are; this only adds to them.
// Keys are the workers' full paths (compared without regard to case). A key that isn't a node is not a worker the phone layer can find, so
// it is never shown: the graph can only hand back what the caller knows about.
internal sealed record ShareNode(string Key, string? ParentKey, IReadOnlyCollection<string> Users);

internal sealed record ShareProject(string Name, IReadOnlyCollection<string> Users, IReadOnlyList<string> WorkerKeys);

internal sealed record ShareHit(string Key, string Why);

internal static class ShareGraph {
	// A friend never sees more than this many workers by way of lists (a runaway project can't make a huge page).
	public const int MaxHits = 120;

	public static List<ShareHit> For(string userId, IReadOnlyCollection<ShareNode> nodes, IReadOnlyCollection<ShareProject> projects) {
		var comparer = StringComparer.OrdinalIgnoreCase;

		// A key as the worker itself spells it, whichever way a list wrote it.
		var known = nodes.GroupBy(node => node.Key, comparer).ToDictionary(group => group.Key, group => group.First().Key, comparer);

		var children = nodes
			.Where(node => node.ParentKey is { Length: > 0 })
			.GroupBy(node => node.ParentKey!, comparer)
			.ToDictionary(group => group.Key, group => group.Select(node => node.Key).Order(comparer).ToList(), comparer);

		var hits = new List<ShareHit>();
		var seen = new HashSet<string>(comparer);

		// A worker and everything under it, breadth first; each worker once (a loop in the parents ends there), the first reason is kept.
		void Spread(string key, string why) {
			var queue = new Queue<(string Key, string Why)>();
			queue.Enqueue((key, why));

			while (queue.Count > 0 && hits.Count < MaxHits) {
				var (asked, reason) = queue.Dequeue();

				if (!known.TryGetValue(asked, out var current) || !seen.Add(current)) {
					continue;
				}

				hits.Add(new ShareHit(current, reason));

				if (children.TryGetValue(current, out var below)) {
					foreach (var child in below) {
						queue.Enqueue((child, "a sub-worker of " + System.IO.Path.GetFileNameWithoutExtension(current)));
					}
				}
			}
		}

		foreach (var node in nodes.Where(node => node.Users.Contains(userId, StringComparer.Ordinal)).OrderBy(node => node.Key, comparer)) {
			Spread(node.Key, "listed on the worker");
		}

		foreach (var project in projects.Where(project => project.Users.Contains(userId, StringComparer.Ordinal))) {
			foreach (var key in project.WorkerKeys) {
				Spread(key, "the project " + project.Name);
			}
		}

		return hits;
	}
}
