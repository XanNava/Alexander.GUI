using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace StoreTests;

// Empties a DynamoDB test table between runs (only ever called for a table whose name ends in "-test").
public static class Emptier {
	public static async Task Empty(string table, string region) {
		var config = new AmazonDynamoDBConfig();

		if (region.Length > 0) {
			config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
		}

		using var client = new AmazonDynamoDBClient(config);
		Dictionary<string, AttributeValue>? start = null;

		do {
			var page = await client.ScanAsync(new ScanRequest { TableName = table, ProjectionExpression = "pk, sk", ExclusiveStartKey = start });

			foreach (var item in page.Items ?? []) {
				await client.DeleteItemAsync(new DeleteItemRequest { TableName = table, Key = new Dictionary<string, AttributeValue> { ["pk"] = item["pk"], ["sk"] = item["sk"] } });
			}

			start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
		}
		while (start is not null);
	}
}
