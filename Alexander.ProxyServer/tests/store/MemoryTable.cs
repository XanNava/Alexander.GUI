using Alexander.ProxyServer;

namespace StoreTests;

// A DynamoDB stand-in for the tests: the same rules for the few operations the relay uses (conditional updates are atomic, a
// query is one partition in sort-key order), and a yield at the start of each call so that tasks which should overlap really do
// interleave. Not a model of DynamoDB's limits or its eventual consistency - the real table is tested for that (ALX_TEST_TABLE).
public sealed class MemoryTable : IRelayTable {
	private readonly object gate = new();
	private readonly Dictionary<(string, string), Row> rows = [];

	public int Reads, Writes;

	public async Task<Row?> GetAsync(string pk, string sk, bool consistent = false, CancellationToken token = default) {
		await Task.Yield();

		lock (gate) {
			Reads++;
			return rows.TryGetValue((pk, sk), out var row) ? new Row(row) : null;
		}
	}

	public async Task<IReadOnlyList<Row>> QueryAsync(string pk, bool consistent = true, CancellationToken token = default) {
		await Task.Yield();

		lock (gate) {
			Reads++;
			return rows.Where(pair => pair.Key.Item1 == pk).OrderBy(pair => pair.Key.Item2, StringComparer.Ordinal).Select(pair => new Row(pair.Value)).ToList();
		}
	}

	public async Task PutAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0) {
		await Task.Yield();

		lock (gate) {
			Writes++;
			rows[(pk, sk)] = Make(pk, sk, values, ttlSeconds);
		}
	}

	public async Task<bool> PutIfAbsentAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0) {
		await Task.Yield();

		lock (gate) {
			Writes++;

			if (rows.ContainsKey((pk, sk))) {
				return false;
			}

			rows[(pk, sk)] = Make(pk, sk, values, ttlSeconds);
			return true;
		}
	}

	public async Task<Row?> UpdateAsync(string pk, string sk, IReadOnlyDictionary<string, object> set, Condition? when = null, long ttlSeconds = 0) {
		await Task.Yield();

		lock (gate) {
			Writes++;
			rows.TryGetValue((pk, sk), out var row);

			if (when is { } condition) {
				var has = row is not null && row.TryGetValue(condition.Field, out _);

				if (condition.Value is null ? has : !has || !Same(row![condition.Field], condition.Value)) {
					return null;
				}
			}

			row ??= rows[(pk, sk)] = new Row { ["pk"] = pk, ["sk"] = sk };

			foreach (var (name, value) in set) {
				row[name] = value;
			}

			if (ttlSeconds > 0) {
				row["ttl"] = (double)ttlSeconds;
			}

			return new Row(row);
		}
	}

	public async Task<Row> AddAsync(string pk, string sk, IReadOnlyDictionary<string, double> add, long ttlSeconds = 0) {
		await Task.Yield();

		lock (gate) {
			Writes++;

			if (!rows.TryGetValue((pk, sk), out var row)) {
				row = rows[(pk, sk)] = new Row { ["pk"] = pk, ["sk"] = sk };
			}

			foreach (var (name, value) in add) {
				row[name] = row.D(name) + value;
			}

			if (ttlSeconds > 0) {
				row["ttl"] = (double)ttlSeconds;
			}

			return new Row(row);
		}
	}

	public async Task DeleteAsync(string pk, string sk) {
		await Task.Yield();

		lock (gate) {
			Writes++;
			rows.Remove((pk, sk));
		}
	}

	private static Row Make(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds) {
		var row = new Row { ["pk"] = pk, ["sk"] = sk };

		foreach (var (name, value) in values) {
			row[name] = value;
		}

		if (ttlSeconds > 0) {
			row["ttl"] = (double)ttlSeconds;
		}

		return row;
	}

	private static bool Same(object a, object b) =>
		a is string x && b is string y ? x == y : a is not string && b is not string && Convert.ToDouble(a) == Convert.ToDouble(b);
}
