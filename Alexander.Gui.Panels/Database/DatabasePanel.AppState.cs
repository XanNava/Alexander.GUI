namespace Alexander.Gui.Panels.Database;

// Database - the application's own databases, and databases picked in Folders.
//
// Picking a database (or a table of it) in Folders posts a DatabaseRequest (PanelKeys.OpenDatabase): it is shown
// here, in that table. The Alexander database and the panel databases are made from the application's state
// (AlexanderStateDb) rather than by the user: they are brought up to date when one is opened (not again within a
// few seconds) and by ⟳, and edits made in them are not kept - the next rebuild writes them over.
public sealed partial class DatabasePanel {
	// The request being carried out (kept until it has opened: a Shell may not be ready yet), and the file the
	// last one asked for (a database that wasn't picked from the Storage folder, so no "no database there" note).
	private DatabaseRequest? pendingRequest;
	private string? requestedFile;

	private static bool IsSpecialFile(string? path) {
		try {
			return path is { Length: > 0 } && AlexanderStateDb.IsSpecial(path);
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			return false;
		}
	}

	private bool IsRequested(string? path) {
		return requestedFile is not null && path is not null && PanelKit.SamePath(requestedFile, path, Host.PathComparison);
	}

	// Another panel (Folders) posted a request to show a database.
	private void OnOpenRequest() {
		if (!disposed && DatabaseRequest.Read(Host) is { } request) {
			Do(() => OpenRequestAsync(request), "Opening the database");
		}
	}

	private async Task OpenRequestAsync(DatabaseRequest request) {
		pendingRequest = request;
		requestedFile = request.File;

		if (IsSpecialFile(request.File)) {
			await SyncSpecialAsync(force: false);
		}

		await OpenFileAsync(request.File);

		// The table asked for, when it isn't the one showing.
		if (request.Table is { Length: > 0 } wanted && info?.Table(wanted) is { } table && !table.Name.Equals(currentTable, StringComparison.OrdinalIgnoreCase)) {
			updatingBox = true;
			tableBox.SelectedItem = table.Name;
			updatingBox = false;
			await SelectTableAsync(table.Name);
		}

		pendingRequest = null;
	}

	// The databases made from the application's state, rebuilt from it. Not an error when it can't be (no Shell
	// ready, the GUI not answering): what is on disk is shown, with the reason on the status line.
	private async Task SyncSpecialAsync(bool force) {
		try {
			var result = await AlexanderStateDb.SyncAsync(Host, force);

			if (force) {
				Say(result.Summary);
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException) {
			SetStatus(exception.Message, error: true);
		}
	}

	// ⟳: a database made from the application's state is rebuilt first.
	private async Task RefreshDatabaseAsync() {
		if (IsSpecialFile(file)) {
			await SyncSpecialAsync(force: true);
		}

		await RefreshInfoAsync();
	}

	// With a Keys table over several groups, the Keys table is the root the visualizer fans from.
	private string DefaultFanRoot() {
		if (info?.Table("Keys") is { } keys && info.Tables.Select(table => table.Group ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count() > 2) {
			return keys.Name;
		}

		return currentTable ?? info?.Tables.FirstOrDefault()?.Name ?? "";
	}
}
