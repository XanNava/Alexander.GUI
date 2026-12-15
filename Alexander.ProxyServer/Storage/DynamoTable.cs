#if DYNAMO_STORE
using System.Globalization;

using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace Alexander.ProxyServer;

// IRelayTable on one DynamoDB table (keys: pk and sk, both strings; a time to live on the attribute "ttl"). Credentials and region
// come from the host (on Lambda: the function's role and AWS_REGION) - nothing is configured here. Every attribute name goes
// through a placeholder, so no name can collide with one of DynamoDB's reserved words.
//
// Cost notes (the free tier is 25 read and 25 write units a second, always): a read of up to 4 KB is 1 unit (0.5 when not
// consistent), a write of up to 1 KB is 1 unit. The relay keeps its rows small on purpose (see SharedStateChannels and
// SharedCommandQueue) and asks for the cheap read wherever a slightly old answer is fine.
public sealed class DynamoTable : IRelayTable {
	private readonly IAmazonDynamoDB client;
	private readonly string table;

	public DynamoTable(IAmazonDynamoDB client, string table) {
		this.client = client;
		this.table = table;
	}

	public static DynamoTable Connect(string table, string region = "", string endpoint = "") {
		var config = new AmazonDynamoDBConfig();

		if (region.Length > 0) {
			config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
		}

		if (endpoint.Length > 0) {
			config.ServiceURL = endpoint;
		}

		return new DynamoTable(new AmazonDynamoDBClient(config), table);
	}

	public async Task<Row?> GetAsync(string pk, string sk, bool consistent = false, CancellationToken token = default) {
		var response = await client.GetItemAsync(new GetItemRequest { TableName = table, Key = Key(pk, sk), ConsistentRead = consistent }, token).ConfigureAwait(false);
		return response.Item is { Count: > 0 } item ? ToRow(item) : null;
	}

	public async Task<IReadOnlyList<Row>> QueryAsync(string pk, bool consistent = true, CancellationToken token = default) {
		var rows = new List<Row>();
		Dictionary<string, AttributeValue>? start = null;

		do {
			var response = await client.QueryAsync(new QueryRequest {
				TableName = table,
				KeyConditionExpression = "#pk = :pk",
				ExpressionAttributeNames = new Dictionary<string, string> { ["#pk"] = "pk" },
				ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":pk"] = new() { S = pk } },
				ConsistentRead = consistent,
				ExclusiveStartKey = start
			}, token).ConfigureAwait(false);

			if (response.Items is not null) {
				rows.AddRange(response.Items.Select(ToRow));
			}

			start = response.LastEvaluatedKey is { Count: > 0 } next ? next : null;
		}
		while (start is not null);

		return rows;
	}

	public async Task PutAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0) =>
		await client.PutItemAsync(new PutItemRequest { TableName = table, Item = Item(pk, sk, values, ttlSeconds) }).ConfigureAwait(false);

	public async Task<bool> PutIfAbsentAsync(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds = 0) {
		try {
			await client.PutItemAsync(new PutItemRequest {
				TableName = table,
				Item = Item(pk, sk, values, ttlSeconds),
				ConditionExpression = "attribute_not_exists(#pk)",
				ExpressionAttributeNames = new Dictionary<string, string> { ["#pk"] = "pk" }
			}).ConfigureAwait(false);
			return true;
		}
		catch (ConditionalCheckFailedException) {
			return false;
		}
	}

	public async Task<Row?> UpdateAsync(string pk, string sk, IReadOnlyDictionary<string, object> set, Condition? when = null, long ttlSeconds = 0) {
		var expression = new Expression();
		var assignments = set.Select(pair => $"{expression.Name(pair.Key)} = {expression.Value(pair.Value)}").ToList();

		if (ttlSeconds > 0) {
			assignments.Add($"{expression.Name("ttl")} = {expression.Value((double)ttlSeconds)}");
		}

		var request = new UpdateItemRequest {
			TableName = table,
			Key = Key(pk, sk),
			UpdateExpression = "SET " + string.Join(", ", assignments),
			ReturnValues = ReturnValue.ALL_NEW
		};

		if (when is { } condition) {
			request.ConditionExpression = condition.Value is null
				? $"attribute_not_exists({expression.Name(condition.Field)})"
				: $"{expression.Name(condition.Field)} = {expression.Value(condition.Value)}";
		}

		request.ExpressionAttributeNames = expression.Names;
		request.ExpressionAttributeValues = expression.Values;

		try {
			var response = await client.UpdateItemAsync(request).ConfigureAwait(false);
			return ToRow(response.Attributes ?? []);
		}
		catch (ConditionalCheckFailedException) {
			return null;
		}
	}

	public async Task<Row> AddAsync(string pk, string sk, IReadOnlyDictionary<string, double> add, long ttlSeconds = 0) {
		var expression = new Expression();
		var update = "ADD " + string.Join(", ", add.Select(pair => $"{expression.Name(pair.Key)} {expression.Value(pair.Value)}"));

		if (ttlSeconds > 0) {
			update = $"SET {expression.Name("ttl")} = {expression.Value((double)ttlSeconds)} " + update;
		}

		var response = await client.UpdateItemAsync(new UpdateItemRequest {
			TableName = table,
			Key = Key(pk, sk),
			UpdateExpression = update,
			ExpressionAttributeNames = expression.Names,
			ExpressionAttributeValues = expression.Values,
			ReturnValues = ReturnValue.ALL_NEW
		}).ConfigureAwait(false);

		return ToRow(response.Attributes ?? []);
	}

	public async Task DeleteAsync(string pk, string sk) =>
		await client.DeleteItemAsync(new DeleteItemRequest { TableName = table, Key = Key(pk, sk) }).ConfigureAwait(false);

	// --- translation ---------------------------------------------------------------------------------------------------------

	private static Dictionary<string, AttributeValue> Key(string pk, string sk) => new() { ["pk"] = new AttributeValue { S = pk }, ["sk"] = new AttributeValue { S = sk } };

	private static Dictionary<string, AttributeValue> Item(string pk, string sk, IReadOnlyDictionary<string, object> values, long ttlSeconds) {
		var item = Key(pk, sk);

		foreach (var (name, value) in values) {
			item[name] = Attribute(value);
		}

		if (ttlSeconds > 0) {
			item["ttl"] = Attribute((double)ttlSeconds);
		}

		return item;
	}

	private static AttributeValue Attribute(object value) => value switch {
		string text => new AttributeValue { S = text },
		double number => new AttributeValue { N = number.ToString("R", CultureInfo.InvariantCulture) },
		long whole => new AttributeValue { N = whole.ToString(CultureInfo.InvariantCulture) },
		int small => new AttributeValue { N = small.ToString(CultureInfo.InvariantCulture) },
		_ => throw new ArgumentException("a row holds text and numbers only")
	};

	private static Row ToRow(Dictionary<string, AttributeValue> item) {
		var row = new Row();

		foreach (var (name, value) in item) {
			if (value.S is { } text) {
				row[name] = text;
			}
			else if (value.N is { } number && double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) {
				row[name] = parsed;
			}
		}

		return row;
	}

	// The placeholders of one request: the same attribute always gets the same name.
	private sealed class Expression {
		public Dictionary<string, string> Names { get; } = [];

		public Dictionary<string, AttributeValue> Values { get; } = [];

		private readonly Dictionary<string, string> named = [];

		public string Name(string attribute) {
			if (!named.TryGetValue(attribute, out var placeholder)) {
				placeholder = "#n" + named.Count;
				named[attribute] = placeholder;
				Names[placeholder] = attribute;
			}

			return placeholder;
		}

		public string Value(object value) {
			var placeholder = ":v" + Values.Count;
			Values[placeholder] = Attribute(value);
			return placeholder;
		}
	}
}
#endif
