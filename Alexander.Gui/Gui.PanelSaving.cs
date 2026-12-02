namespace Alexander.Gui;

// How a panel is kept from one run of Alexander to the next - the same for
// every kind of panel (command window, hot panel, service view, settings).
// A panel says which kind it is (SavedKind); everything else has a default
// it can override by declaring the member itself:
//   IsSaved  - whether it's in the saved layout at all (default: yes);
//   SaveTo   - its own fields on the record (default: none);
//   Capture  - the whole record (default: id, kind, title, then SaveTo).
// The main window saves every open panel this way (state.json "Panels",
// beside the dock layout that places them by ContentId) and brings each back
// by its kind (MainWindow.RestoreLayout).
//
// A panel isn't dropped from the layout because something it needs is away
// for a while (its Shell restarting, its code rebuilding): it stays, says
// what it's waiting for, and carries on when that's back - so what's saved
// is what you had open. Only closing it (or what owns it) removes it.
//
// What a hot panel's logic keeps for itself is separate: IPanelHost.LoadState
// / SaveState (Abstractions).
internal interface IPanelSaving {
	// Stable id: ties the panel to its place in the dock layout and its PanelState.
	string ContentId { get; }

	string Title { get; }

	// Which kind brings it back (PanelKinds).
	string SavedKind { get; }

	// In the saved layout? A panel that shouldn't come back says false.
	bool IsSaved => true;

	// Its own fields (which folder, which view, ...), added to the record.
	void SaveTo(PanelState state) {
	}

	// The record that's saved.
	PanelState Capture() {
		var state = new PanelState { ContentId = ContentId, Kind = SavedKind, Title = Title };
		SaveTo(state);
		return state;
	}
}
