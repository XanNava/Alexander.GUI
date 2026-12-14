namespace Alexander.ProxyServer;

// What the relay remembers with, chosen by Relay__Store: "memory" (default), "dynamodb" or "file" (a relay run at home: one file under Relay__DataDir).
// Everything else in the program talks to these through the interfaces in Contracts.cs.
public sealed record RelayStores(IStateChannels State, ICommandQueue Commands, IRelayState Relay, SharedUsage? Usage, IGuestBook Guests, IAccessBook Access, IDisposable? Owned = null) {
	// One process, its own memory.
	public static RelayStores Memory(RelayOptions options) => new(new StateChannels(), new CommandQueue(options), new RelayState(options), null, new GuestBook(), new AccessBook(new LocalTable()));

	// Every instance over one table.
	public static RelayStores Shared(IRelayTable table, RelayOptions options, UsageMeter meter, Action<string>? log = null, TimeSpan? pull = null, TimeSpan? push = null) =>
		new(new SharedStateChannels(table), new SharedCommandQueue(table, options), new SharedRelayState(table, options, pull, push), new SharedUsage(table, meter, log), new SharedGuestBook(table, null, pull, push), new AccessBook(table, pull), table as IDisposable);

	public static RelayStores Create(RelayOptions options, UsageMeter meter, Action<string> log) {
		switch (options.Store.Trim().ToLowerInvariant()) {
			case "" or "memory":
				return Memory(options);

			case "dynamodb":
#if DYNAMO_STORE
				return Shared(DynamoTable.Connect(options.Table, options.Region, options.DynamoEndpoint), options, meter, log);
#else
				// Failing here, loudly, beats quietly keeping everything in one instance's memory - the very thing the shared store is for.
				throw new InvalidOperationException("Relay__Store=dynamodb needs the build with the DynamoDB package (dotnet publish -p:CloudHost=lambda, or -p:WithDynamo=true): this build doesn't have it.");
#endif

			case "file":
				// One instance, this PC's disk: the people the relay knows and their requests outlast a restart; nothing goes to a cloud.
				if (options.DataDir.Trim().Length == 0) {
					throw new InvalidOperationException("Relay__Store=file needs Relay__DataDir (the folder the table file lives in).");
				}

				return Shared(new FileTable(Path.Combine(options.DataDir.Trim(), "relay-table.json"), log), options, meter, log);

			default:
				throw new InvalidOperationException($"Relay__Store={options.Store} is not known: use memory, dynamodb or file.");
		}
	}
}
