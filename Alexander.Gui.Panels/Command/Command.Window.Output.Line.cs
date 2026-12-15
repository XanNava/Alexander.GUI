using System.Collections.ObjectModel;

using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Alexander.Gui.Panels.Command;

// One row as shown: one line of text (a message of several lines from
// the window becomes several rows, all with the same Source). Public, with
// plain properties, for the row template's {Binding}s.
//
// A command (its echo, or the start-up entry) counts the rows under it
// (Children) - and of those, the ones with warnings and errors - and can
// hide them (Collapsed). Every other row knows its command (Command).
public sealed class OutputLine(CommandLine source, string text, Brush brush, Windows.UI.Text.FontWeight weight, FontFamily font, double size,
	OutputLine? command, int severity) : System.ComponentModel.INotifyPropertyChanged {

	private int children;
	private int warnings;
	private int errors;
	private int todos;
	private int questions;
	private bool collapsed;
	private bool lazy;
	private string shownText = text;

	public CommandLine Source { get; } = source;

	// A worker's heading changes as the worker does (its version, last run).
	public string Text {
		get => shownText;
		set {
			if (shownText != value) {
				shownText = value;
				PropertyChanged?.Invoke(this, new(nameof(Text)));
				PropertyChanged?.Invoke(this, new(nameof(NameTip)));
			}
		}
	}

	// A worker heading (the terminal's worker list): its .wrk, and whether
	// its output is still to be read (it's read when first opened).
	public string? WorkerPath { get; init; }

	// The "Output" group under a worker (the last thing in it): opening it
	// reads the worker's last run.
	public bool IsWorkerOutput { get; init; }

	// The "prompt" row under a worker (above its Output): a text field with the
	// worker's AI prompt and a play button. PromptWorker is its .wrk (null on
	// every other row); PromptEdited is called when what's typed is kept
	// (the text box loses focus).
	public string? PromptWorker { get; init; }

	public Action<string>? PromptEdited { get; set; }

	private string promptText = "";

	public string PromptText {
		get => promptText;
		set {
			if (promptText != value) {
				promptText = value ?? "";
				PromptEdited?.Invoke(promptText);
			}
		}
	}

	// The text box's width: what's left of the row (the panel works it out as the
	// window is resized), so the box reaches to the right side.
	private double promptWidth = 420;

	public double PromptWidth {
		get => promptWidth;
		set {
			if (Math.Abs(promptWidth - value) >= 1) {
				promptWidth = value;
				PropertyChanged?.Invoke(this, new(nameof(PromptWidth)));
			}
		}
	}

	public void ShowPrompt(string text) {
		promptText = text;
		PropertyChanged?.Invoke(this, new(nameof(PromptText)));
	}

	public Visibility PromptVisibility => PromptWorker is null ? Visibility.Collapsed : Visibility.Visible;

	public Visibility PlainVisibility => PromptWorker is null && SettingsWorker is null ? Visibility.Visible : Visibility.Collapsed;

	// The row under a worker's prompt row while its gear (at the end of the prompt row) is open: the
	// line of toggles for the worker's first AI step - the same AiStepSettingsLine the Worker window
	// shows under an AI step. SettingsWorker is its .wrk (null on every other row); the panel puts the
	// line in the row's "aisettings" part when the row is made.
	public string? SettingsWorker { get; init; }

	public Visibility SettingsVisibility => SettingsWorker is null ? Visibility.Collapsed : Visibility.Visible;

	// The gear on a prompt row: lit while its settings row is showing, blue while the step has settings
	// of its own (set by the panel).
	private bool gearOpen;
	private bool gearSet;

	public void ShowGear(bool open, bool set) {
		if (gearOpen == open && gearSet == set) {
			return;
		}

		(gearOpen, gearSet) = (open, set);
		PropertyChanged?.Invoke(this, new(nameof(GearBackground)));
		PropertyChanged?.Invoke(this, new(nameof(GearForeground)));
	}

	public Brush GearBackground => gearOpen ? Workers.AiStepSettingsLine.OnBackground : Workers.AiStepSettingsLine.OffBackground;

	public Brush GearForeground => gearSet ? Workers.AiStepSettingsLine.SetForeground : Brush;

	// A response under a worker's Output ("[rsp] …"): something you said to the
	// AI's thread (a reply, or your answers to its questions), and everything
	// that happened after it. Its worker and its key there (ResponseKey):
	// its TL;DRs are kept in the worker by it, as the Output's are by its run.
	public string? ResponseWorker { get; init; }

	public string? ResponseKey { get; init; }

	// How deep in the worker list (sub-workers and Output go one deeper);
	// the row is indented by it.
	private int depth;

	public int Depth {
		get => depth;
		set {
			depth = value;
			PropertyChanged?.Invoke(this, new(nameof(Indent)));
			PropertyChanged?.Invoke(this, new(nameof(NameRoom)));
		}
	}

	// The row's indent; a row in the workers table's sheet is also moved left by how far the sheet is scrolled.
	public Thickness Indent => new(Depth * 18 - nameScrollX, 0, 0, 0);

	// The row's own background: clear (so the whole row takes a click), or a table header's.
	private static readonly Brush Clear = new SolidColorBrush(Windows.UI.Color.FromArgb(0x00, 0x00, 0x00, 0x00));

	private Brush? rowBackground;

	// (Null when set: the clear one.)
	public Brush? RowBackground {
		get => rowBackground ?? Clear;
		init => rowBackground = value;
	}

	// The last line of the workers table: a + where the arrow of a group goes, and cells with nothing in them.
	// Clicking it makes a new worker (the table's AddLine, as the database tables have).
	public bool IsAddLine { get; init; }

	public Brush? AddBrush { get; init; }

	public Visibility AddVisibility => IsAddLine ? Visibility.Visible : Visibility.Collapsed;

	// A TL;DR's own rows (its line, its points, "Full output") - not the
	// window's lines. HasTldr: this group has one. TldrState: the button's
	// text while it works or after it failed (else "TL;DR").
	public bool IsTldr { get; init; }

	private bool hasTldr;
	private string? tldrState;

	public bool HasTldr {
		get => hasTldr;
		set {
			hasTldr = value;
			Notify();
		}
	}

	// The TL;DR button: green once it has one (it was run), else the row's colour.
	private static readonly Brush TldrDoneText = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x36, 0xB3, 0x7E));
	private static readonly Brush TldrDoneBack = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, 0x36, 0xB3, 0x7E));
	private static readonly Brush TldrBack = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, 0x80, 0x80, 0x80));

	public Brush TldrForeground => HasTldr ? TldrDoneText : Brush;

	public Brush TldrBackground => HasTldr ? TldrDoneBack : TldrBack;

	public string? TldrState {
		get => tldrState;
		set {
			tldrState = value;
			Notify();
		}
	}

	// "TL;DR"; "⟳ TL;DR" once it has one (a new version).
	public string TldrLabel => TldrState ?? (HasTldr ? "⟳ TL;DR" : "TL;DR");

	// On a group of output (a command, Shell start-up, a worker's Output) -
	// not a worker heading.
	public Visibility TldrVisibility => IsCommand && !FixedCounts && !IsTldr && !Empty && Cells is null && (Children > 0 || Lazy)
		? Visibility.Visible
		: Visibility.Collapsed;

	// Its TL;DR versions: how many, and which one is shown - a drop-down.
	private int tldrCount;
	private int tldrIndex;

	public int TldrCount {
		get => tldrCount;
		set {
			tldrCount = value;
			Notify();
		}
	}

	public int TldrIndex {
		get => tldrIndex;
		set {
			tldrIndex = value;
			Notify();
		}
	}

	public string VersionLabel => $"v{TldrIndex + 1} ▾";

	public Visibility VersionVisibility => HasTldr && TldrCount > 0 ? Visibility.Visible : Visibility.Collapsed;

	// After the text, greyed: when it's from (a TL;DR: when its output ran, or was summed up).
	private string? suffix;

	public string? Suffix {
		get => suffix;
		set {
			suffix = value;
			PropertyChanged?.Invoke(this, new(nameof(Suffix)));
			PropertyChanged?.Invoke(this, new(nameof(SuffixVisibility)));
		}
	}

	public Visibility SuffixVisibility => string.IsNullOrEmpty(Suffix) ? Visibility.Collapsed : Visibility.Visible;

	// A worker's Output: when the output shown ran; and the version shown
	// (null: the latest run; a number: that past version's conversation).
	public DateTimeOffset? OutputDate { get; set; }

	public int? ShownVersion { get; set; }

	// Inside this group, however deep.
	public bool IsInside(OutputLine group) {
		for (var owner = Command; owner is not null; owner = owner.Command) {
			if (ReferenceEquals(owner, group)) {
				return true;
			}
		}

		return false;
	}

	// Shown when nothing it's in is folded.
	public bool AllOpen {
		get {
			for (var owner = Command; owner is not null; owner = owner.Command) {
				if (owner.Collapsed) {
					return false;
				}
			}

			return true;
		}
	}

	public bool Lazy {
		get => lazy;
		set {
			if (lazy != value) {
				lazy = value;
				Notify();
			}
		}
	}

	// A TL;DR's row (its line, Errors, an error, Full output): what its
	// open/closed state is remembered by, between reloads and restarts.
	public string? StateKey { get; init; }

	// Nothing to sum up (a worker's Output with no log yet): no TL;DR button.
	private bool empty;

	public bool Empty {
		get => empty;
		set {
			if (empty != value) {
				empty = value;
				Notify();
			}
		}
	}

	// Its ERR / TODO / Q counts come from the worker's saved summary, not
	// from the lines under it.
	public bool FixedCounts { get; init; }

	public int Todos {
		get => todos;
		set => Set(ref todos, value);
	}

	public int Questions {
		get => questions;
		set => Set(ref questions, value);
	}

	public string TodoText => $"TODO {Todos:N0}";

	public Visibility TodoVisibility => Todos > 0 && Cells is null ? Visibility.Visible : Visibility.Collapsed;

	public string QuestionText => $"Q {Questions:N0}";

	public Visibility QuestionVisibility => Questions > 0 && Cells is null ? Visibility.Visible : Visibility.Collapsed;
	public Brush Brush { get; } = brush;
	public Windows.UI.Text.FontWeight Weight { get; } = weight;
	public FontFamily Font { get; } = font;
	public double Size { get; } = size;
	// Its group (a TL;DR moves the lines under its "Full output").
	public OutputLine? Command { get; set; } = command;
	public bool IsCommand => Source.Kind == CommandLineKind.Echo;

	// 0 nothing, 1 a warning, 2 an error (Severity.Of).
	public int Severity { get; } = severity;

	// The output's background, under a command's WRN / ERR (none on others).
	public Brush? Backdrop { get; init; }

	public int Children {
		get => children;
		set => Set(ref children, value);
	}

	public int Warnings {
		get => warnings;
		set => Set(ref warnings, value);
	}

	public int Errors {
		get => errors;
		set => Set(ref errors, value);
	}

	public bool Collapsed {
		get => collapsed;
		set {
			if (collapsed != value) {
				collapsed = value;
				Notify();
			}
		}
	}

	// The arrow at the start of a command's line (▾ shown / ▸ hidden), and
	// while hidden, how many lines after the command's text.
	public string Toggle => Collapsed ? "▸" : "▾";

	public Visibility ToggleVisibility => IsCommand && (Children > 0 || Lazy) ? Visibility.Visible : Visibility.Collapsed;

	public string HiddenCount => $"{Children:N0} line{(Children == 1 ? "" : "s")}";

	// Not on a worker heading (what's under it is sub-workers and Output, not lines).
	public Visibility HiddenCountVisibility => IsCommand && Children > 0 && Collapsed && !FixedCounts ? Visibility.Visible : Visibility.Collapsed;

	// A line inside a group: a guide in the start slot - clicking it folds
	// the group (so an open one can be folded from anywhere in it).
	public Visibility GuideVisibility => !IsCommand && Command is not null && !IsAddLine ? Visibility.Visible : Visibility.Collapsed;

	public string WarningText => $"WRN {Warnings:N0}";

	public Visibility WarningVisibility => Warnings > 0 && Cells is null ? Visibility.Visible : Visibility.Collapsed;

	// A worker heading (and the ledger above them): its columns at the far
	// right - version, last run, on/off, ERR, TODO, Q - each as wide as the
	// widest value in that column, shaded in turn. Null on other rows.
	private IReadOnlyList<OutputCell>? cells;

	public IReadOnlyList<OutputCell>? Cells {
		get => cells;
		set {
			// The same cells again (the table is laid out after every change): nothing to draw again.
			if (cells is not null && value is not null && cells.SequenceEqual(value)) {
				return;
			}

			cells = value;
			PropertyChanged?.Invoke(this, new(nameof(Cells)));

			foreach (var name in new[] { nameof(NameRoom), nameof(NameTip), nameof(NameGripVisibility), nameof(NameGripMargin), nameof(NameGripBrush) }) {
				PropertyChanged?.Invoke(this, new(name));
			}

			Notify();
		}
	}

	// A row with columns (a worker, the ledger, the sum row, the + line): its name ends where its first column starts,
	// so a long name is cut there with an ellipsis and never runs into the columns. Any other row's text goes as
	// far as it needs. The name starts after the row's indent and the fold slot (20 + 4), and a few pixels are
	// left before the column.
	public double NameRoom => Cells is null ? double.PositiveInfinity : Math.Max(0, cellsLeft - scrollX + nameScrollX - Depth * 18 - 24 - 8);

	// The whole name, for the hover (a cut one can't be read otherwise) - on a worker's heading only.
	public string? NameTip => Cells is not null && WorkerPath is not null && !IsWorkerOutput ? Text : null;

	// The ledger (the header line) has a grip at the right edge of the names column, as its cells have at theirs:
	// drag it to make the names wider or narrower (Tag "namegrip"; the panel acts on it).
	private bool IsLedgerRow => Cells is { Count: > 0 } first && first[0].IsLedger;

	public Visibility NameGripVisibility => IsLedgerRow ? Visibility.Visible : Visibility.Collapsed;

	public Thickness NameGripMargin => new(Math.Max(0, cellsLeft - scrollX - 8), 0, 0, 0);

	public Brush? NameGripBrush => Cells is { Count: > 0 } first ? first[0].GripBrush : null;

	public string ErrorText => $"ERR {Errors:N0}";

	public Visibility ErrorVisibility => Errors > 0 && Cells is null ? Visibility.Visible : Visibility.Collapsed;

	// Every row ends with room for ERR (empty when there's none), so what's
	// left of it lines up on every row.
	public double ErrorSlotWidth => Math.Ceiling(Size * 0.6 * 7 + 16);

	// Where the columns sit in the row: from the left, after the longest worker name (the panel works it
	// out - PlaceColumns - and a column made narrower pulls the ones to its right in with it).
	// The Cells' left edge, the cost / time slots' (under those two columns) and the ERR room's, which
	// is after the last column. A row made later starts where the last placing put them (lastColumns).
	//
	// The workers table is a sheet that can be wider than the panel; scrolled sideways it moves left: every row in
	// the sheet (the worker rows and what is under them) by `scroll` - its names, chips, cells, slots and ERR room
	// together; any other row (a command you typed) keeps its text where it is and moves only its slots and ERR
	// room, by as much as the sheet can scroll, so they stay at the panel's right edge as they always did.
	private static (double Cells, double Slots, double Err, double Scroll) lastColumns = (300, 600, 700, 0);

	private double cellsLeft = lastColumns.Cells;
	private double slotsLeft = lastColumns.Slots;
	private double errLeft = lastColumns.Err;
	private double scrollX = lastColumns.Scroll;
	private double nameScrollX;

	public static void RememberColumns(double cells, double slots, double err, double scroll) => lastColumns = (cells, slots, err, scroll);

	public void PlaceColumns(double cells, double slots, double err, double scroll, bool inSheet) {
		var names = inSheet ? scroll : 0;

		if (cellsLeft == cells && slotsLeft == slots && errLeft == err && scrollX == scroll && nameScrollX == names) {
			return;
		}

		(cellsLeft, slotsLeft, errLeft, scrollX, nameScrollX) = (cells, slots, err, scroll, names);

		foreach (var name in new[] { nameof(Indent), nameof(CellsMargin), nameof(SlotsMargin), nameof(ErrMargin), nameof(ChipsWidth), nameof(ChipsMargin), nameof(NameRoom), nameof(NameGripMargin) }) {
			PropertyChanged?.Invoke(this, new(name));
		}
	}

	public Thickness CellsMargin => new(cellsLeft - scrollX, 0, 0, 0);

	public Thickness SlotsMargin => new(slotsLeft - scrollX, 0, 0, 0);

	public Thickness ErrMargin => new(errLeft - scrollX, 0, 0, 0);

	// The chips (TL;DR, version, counts) are right-aligned in the room before whatever comes first of the
	// row's columns: its cells, else its cost / time slots, else the ERR room. In the sheet the room moves with
	// the row (ChipsMargin); elsewhere it ends where the columns now do.
	public double ChipsWidth => Math.Max(0, (Cells is not null ? cellsLeft : SlotCells is not null ? slotsLeft : errLeft) - scrollX + nameScrollX);

	public Thickness ChipsMargin => new(-nameScrollX, 0, 0, 0);

	// A group of output (a command, a worker's Output) or a slow line: its
	// cost and time in cells as wide as the worker list's Cost and Time
	// columns, just left of the ERR room - so they line up under them.
	private IReadOnlyList<OutputCell>? slotCells;

	// What SlotCells were made from (texts and widths): made again only when it changes.
	public string? SlotKey { get; set; }

	// A TL;DR made before TL;DRs kept their cost: its price isn't known.
	public bool CostUnknown { get; init; }

	public IReadOnlyList<OutputCell>? SlotCells {
		get => slotCells;
		set {
			if (slotCells is not null && value is not null && slotCells.SequenceEqual(value)) {
				return;
			}

			slotCells = value;
			PropertyChanged?.Invoke(this, new(nameof(SlotCells)));
			Notify();
		}
	}

	// What the AI requests in it cost (its usage lines added up; a TL;DR:
	// its own request). Shown as a chip when there's any.
	private decimal cost;

	public decimal Cost {
		get => cost;
		set {
			if (cost != value) {
				cost = value;
				Notify();
			}
		}
	}

	public string CostText => AiCost.Money(Cost);

	// A TL;DR's own cost is always in its Cost slot (never this chip).
	public Visibility CostVisibility => Cost > 0 && Cells is null && SlotCells is null && !IsTldr ? Visibility.Visible : Visibility.Collapsed;

	// A command you sent: the time spent on it (WorkTime - its own, plus half
	// of the gap on each side). A chip.
	private TimeSpan? spent;

	public TimeSpan? Spent {
		get => spent;
		set {
			if (spent != value) {
				spent = value;
				Notify();
			}
		}
	}

	public string SpentText => Spent is { } time ? WorkTime.Format(time) : "";

	public Visibility SpentVisibility => Spent is { } time && time >= TimeSpan.FromSeconds(0.1) && Cells is null && SlotCells is null ? Visibility.Visible : Visibility.Collapsed;

	// A line of output: how long until the next one came (that step's time) -
	// shown when it's a second or more.
	private TimeSpan? took;

	public TimeSpan? Took {
		get => took;
		set {
			if (took != value) {
				took = value;
				Notify();
			}
		}
	}

	public string TookText => Took is { } time ? "+" + WorkTime.Format(time) : "";

	public Visibility TookVisibility => Took is { } time && time >= TimeSpan.FromSeconds(1) && SlotCells is null ? Visibility.Visible : Visibility.Collapsed;

	public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

	private void Set(ref int field, int value) {
		if (field != value) {
			field = value;
			Notify();
		}
	}

	private void Notify() {
		foreach (var name in new[] { nameof(Toggle), nameof(ToggleVisibility), nameof(HiddenCount), nameof(HiddenCountVisibility),
			nameof(TodoText), nameof(TodoVisibility), nameof(QuestionText), nameof(QuestionVisibility), nameof(WarningText), nameof(WarningVisibility), nameof(ErrorText), nameof(ErrorVisibility),
			nameof(TldrLabel), nameof(TldrVisibility), nameof(TldrForeground), nameof(TldrBackground), nameof(VersionLabel), nameof(VersionVisibility), nameof(CostText), nameof(CostVisibility),
			nameof(SpentText), nameof(SpentVisibility), nameof(TookText), nameof(TookVisibility), nameof(ChipsWidth) }) {
			PropertyChanged?.Invoke(this, new(name));
		}
	}
}

// One column of a worker heading (or of the ledger above them): its text,
// how wide the column is, its shade (columns and rows take turns, so each
// cell's edges show) and what it means (the hover tip).
// In the ledger (IsLedger - the table's header line, drawn like a database table's: bold header text) a cell has a
// grip at its right edge, in the group's grip colour (GripBrush): drag it to make that column (Column) wider or
// narrower; double-click to fit it again.
public sealed record OutputCell(string Text, double Width, Brush Background, Brush Foreground, FontFamily Font, double Size, string Tip,
	int Column = 0, bool IsLedger = false, Brush? GripBrush = null) {
	public Visibility GripVisibility => IsLedger ? Visibility.Visible : Visibility.Collapsed;

	public Windows.UI.Text.FontWeight Weight => IsLedger ? FontWeights.SemiBold : FontWeights.Normal;
}
