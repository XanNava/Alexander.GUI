namespace Alexander.ProxyServer;

// One row of the shared table: its key (pk, sk) and a few attributes. A value is a string or a number (double).
public sealed class Row : Dictionary<string, object> {
	public Row() : base(StringComparer.Ordinal) { }

	public Row(IReadOnlyDictionary<string, object> values) : base(values, StringComparer.Ordinal) { }

	public string Pk => S("pk");

	public string Sk => S("sk");

	public string S(string name) => TryGetValue(name, out var value) && value is string text ? text : "";

	public double D(string name) =>
		TryGetValue(name, out var value) ? value switch { double d => d, long l => l, int i => i, string s when double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed, _ => 0 } : 0;

	public long L(string name) => (long)D(name);
}

// "this attribute equals this" (or, with a null value, "this attribute doesn't exist yet") - what an update needs to be safe
// when two instances reach for the same row.
public readonly record struct Condition(string Field, object? Value) {
	public static Condition Absent(string field) => new(field, null);

	public static Condition Is(string field, object value) => new(field, value is int i ? (double)i : value is long l ? (double)l : value);
}

// What the shared store needs from a database: rows by (pk, sk), a few atomic operations, and a time to live. The DynamoDB
// adapter (DynamoTable) is the real one; the tests use an in-memory one, so the logic above it can be run against several
// "instances" without a cloud. `ttlSeconds` is an absolute time (Unix seconds) after which the database may drop the row.
public interface IRelayTable {
	Task<Row?> GetAsync(string pk, string sk, bool consistent = false, CancellationToken token = default);

	// Every row of a partition, sort key ascending.
	Task<IReadOnlyList<Row>> QueryAsync(string pk, bool consistent = true, CancellationToken token = default);

	Task PutAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0);

	// False when the row already exists.
	Task<bool> PutIfAbsentAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0);

	// Sets attributes (the row is made if it isn't there). With `when`, only if the condition holds: null = it didn't.
	// Otherwise the whole row as it is now.
	Task<Row?> UpdateAsync(string pk, string sk, IReadOnlyDictionary<string, object> set, Condition? when = null, long ttlSeconds = 0);

	// Adds to number attributes (atomically, creating them), and returns the row as it is now.
	Task<Row> AddAsync(string pk, string sk, IReadOnlyDictionary<string, double> add, long ttlSeconds = 0);

	Task DeleteAsync(string pk, string sk);
}
