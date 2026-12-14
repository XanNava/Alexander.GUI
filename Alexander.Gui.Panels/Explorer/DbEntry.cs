using Alexander.Gui.Panels.Database;

using Microsoft.UI.Xaml;

namespace Alexander.Gui.Panels.Explorer;

// What a row of a database is, inside the Folders tree.
public enum DbPart {
	Database,   // a .adb file: a storage folder whose data objects are its tables
	Group,      // a group of tables (the concept or service they stand for together), or a heading of the database
	Table,
	Column,
	Detail,     // one line of information (a relation, a key link, when it was made)
	Worker      // a .wrk file: a worker, a grouping of its steps, versions, questions and what is left to do (FoldersPanel.Workers.cs)
}

// A database - or something it is made of - in the folder tree (a TreeViewNode's Content, next to FolderEntry).
// A database expands like a folder: its Keys table (the root), then its groups with their tables, then what ties
// them together (relations, key links, attachments) and what the file says about itself. A table expands into its
// columns. Picking a database, a table or a column shows it in the Database panel.
public sealed class DbEntry(DbPart part, string label, string file, string? table = null) : TreeEntry(label) {
	public DbPart Part { get; } = part;

	// The database file this row is of (or in).
	public string File { get; } = file;

	// The table it is (or is a column of).
	public string? Table { get; } = table;

	// Set on a database row: what kind it is ("alexander", "panel" or null for an ordinary one).
	public string? Kind { get; set; }

	public bool IsDatabase => Part == DbPart.Database;

	public bool IsWorker => Part == DbPart.Worker;

	public Task? Loading { get; set; }

	// A database's rows once read, kept for the menu.
	internal DbSummary? Summary { get; set; }

	// A few words at the row's right, and what they stand for.
	private string info = "";
	private string? infoTip;
	private string glyph = "";
	private bool hasFilter;

	public string Info {
		get => info;
		set {
			if (info != value) {
				info = value;
				Raise(nameof(InfoText));
				Raise(nameof(InfoVisibility));
			}
		}
	}

	public string? Tip {
		get => infoTip;
		set {
			if (infoTip != value) {
				infoTip = value;
				Raise(nameof(InfoTip));
			}
		}
	}

	public string Symbol {
		get => glyph;
		set {
			if (glyph != value) {
				glyph = value;
				Raise(nameof(Glyph));
				Raise(nameof(GlyphVisibility));
			}
		}
	}

	// The database is one of the filters (the search mark beside the name).
	public bool HasFilter {
		get => hasFilter;
		set {
			if (hasFilter != value) {
				hasFilter = value;
				Raise(nameof(FilterVisibility));
			}
		}
	}

	public override string Glyph => glyph;
	public override Visibility GlyphVisibility => glyph.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
	public override string InfoText => info;
	public override string? InfoTip => infoTip;
	public override Visibility InfoVisibility => info.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
	public override Visibility FilterVisibility => hasFilter && IsDatabase ? Visibility.Visible : Visibility.Collapsed;
}
