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

// Whether a line of output is a warning or an error - counted once per
// line, however many such words it has; an error line isn't also counted
// as a warning. Build summaries that say there are none ("0 Error(s)",
// "no warnings") don't count. A line the window marks as an error
// (the Shell's error output) is one.
internal static partial class Severity {
	public const int None = 0;
	public const int Warning = 1;
	public const int Error = 2;

	[System.Text.RegularExpressions.GeneratedRegex(@"\b(?:0|no)\s+(?:warnings?|errors?)(?:\(s\))?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
	private static partial System.Text.RegularExpressions.Regex NoneSaid();

	[System.Text.RegularExpressions.GeneratedRegex(@"\b(?:errors?|err|fail(?:ed|s|ure)?|exceptions?|fatal|unhandled)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
	private static partial System.Text.RegularExpressions.Regex ErrorWords();

	[System.Text.RegularExpressions.GeneratedRegex(@"\b(?:warn(?:ing|ings)?|wrn)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
	private static partial System.Text.RegularExpressions.Regex WarningWords();

	// Where the warning and error words are in text (what Of counts), to
	// highlight them: start, length and which.
	public static IEnumerable<(int Start, int Length, int Level)> Words(string text) {
		// Blanked, not removed, so positions stay where they are in text.
		var said = NoneSaid().Replace(text, match => new string(' ', match.Length));

		foreach (System.Text.RegularExpressions.Match match in ErrorWords().Matches(said)) {
			yield return (match.Index, match.Length, Error);
		}

		foreach (System.Text.RegularExpressions.Match match in WarningWords().Matches(said)) {
			yield return (match.Index, match.Length, Warning);
		}
	}

	public static int Of(string text, CommandLineKind kind) {
		if (kind == CommandLineKind.Echo) {
			return None;
		}

		if (kind == CommandLineKind.Error) {
			return Error;
		}

		var said = NoneSaid().Replace(text, " ");
		return ErrorWords().IsMatch(said) ? Error : WarningWords().IsMatch(said) ? Warning : None;
	}
}

// Command window - logic: what you see and type into in a command window.
// The GUI's CommandPanel keeps the Shell, the output and the history, and
// shows this inside itself (IPanelHost.CommandSession is that window), so
// this reloads while the Shell keeps running. Not in View > Panels: it
// only makes sense inside a command window.
//
// The output: search (only matching lines, each match highlighted;
// Aa for match case), lines that slide sideways, picking and copying lines.
// The input: Enter runs, ↑/↓ history, and the Shell's suggestions as grey
// text after the caret (Tab takes the next word, Shift+Tab the next
// suggestion, Shift+Space all of it, Esc dismisses).
[Panel("command", "Command window", Xaml = "Command/CommandWindowPanel.xaml", IsTool = false, Listed = false, Icon = 0xE756, Group = PanelGroup.Application)]
public sealed class CommandWindowPanel : PanelLogic {
	private const double DragThreshold = 6;
	private const double WheelStep = 48;
	private const int MaxMarksPerLine = 200;

	private ICommandSession? session;

	private Grid headerBar = null!;
	private TextBlock headerText = null!;
	private TextBlock searchCount = null!;
	private TextBox searchBox = null!;
	private ToggleButton matchCase = null!;
	private ToggleButton highlightOnly = null!;
	private Button previousMatch = null!;
	private Button nextMatch = null!;
	private Button copyButton = null!;
	private Button restartButton = null!;
	private Button viewsButton = null!;
	private ListView output = null!;
	private TextBlock measurer = null!;
	private Grid inputBar = null!;
	private TextBlock prompt = null!;
	private TextBox input = null!;
	private Grid ghostHost = null!;
	private TextBlock ghost = null!;
	private readonly Run ghostTyped = new();
	private readonly Run ghostRest = new();
	private readonly TranslateTransform ghostScroll = new();
	private ScrollViewer? inputScroller;
	private Brush? matchBrush;
	private Brush? errorWordBrush;
	private Brush? warningWordBrush;

	// Every line (allLines) and the ones shown: all, or the search's matches.
	private readonly List<OutputLine> allLines = [];
	private ObservableCollection<OutputLine> lines = [];
	private OutputLine? currentCommand;   // the latest command: new output goes under it

	// The start-up entry's own line (not one of the window's): the Shell and
	// Core starting go under it, collapsed until opened.
	private readonly CommandLine startSource = new("Shell start-up", CommandLineKind.Echo);

	// The commands whose output is hidden (by the window's own lines, so it
	// lasts through a theme change; a reload of this panel forgets it).
	private readonly HashSet<CommandLine> collapsed = new(ReferenceEqualityComparer.Instance);

	// Worker-run groups already folded once (TerminalGroups), so a rebuild
	// doesn't fold one you opened.
	private readonly HashSet<CommandLine> autoFolded = new(ReferenceEqualityComparer.Instance);

	public CommandWindowPanel() {
		collapsed.Add(startSource);
	}
	private string search = "";
	private FontFamily font = new("Consolas");
	private double fontSize = 13;

	private int historyIndex;
	private IReadOnlyList<string> candidates = [];
	private int candidateIndex;
	private int completionRequest;
	private int copyFeedback;

	// What the highlighting has done (read in the GUI's state snapshot).
	private int rowsPrepared;
	private int rowsWaitedFor;
	private int rowsNotFound;
	private int marksPainted;
	private string lastPaint = "";

	private Action<IReadOnlyList<CommandLine>, int>? onLinesAdded;
	private Action? onLinesCleared;
	private Action? onStateChanged;

	protected override void OnAttached() {
		headerBar = Part<Grid>("HeaderBar");
		headerText = Part<TextBlock>("HeaderText");
		searchCount = Part<TextBlock>("SearchCount");
		searchBox = Part<TextBox>("SearchBox");
		matchCase = Part<ToggleButton>("MatchCase");
		highlightOnly = Part<ToggleButton>("HighlightOnly");
		previousMatch = Part<Button>("PreviousMatch");
		nextMatch = Part<Button>("NextMatch");
		copyButton = Part<Button>("CopyButton");
		restartButton = Part<Button>("RestartButton");
		viewsButton = Part<Button>("ViewsButton");
		output = Part<ListView>("Output");
		measurer = Part<TextBlock>("Measurer");
		inputBar = Part<Grid>("InputBar");
		prompt = Part<TextBlock>("Prompt");
		input = Part<TextBox>("Input");
		ghostHost = Part<Grid>("GhostHost");
		ghost = Part<TextBlock>("Ghost");
		Brush? Resource(string key) => View.Resources.TryGetValue(key, out var found) ? found as Brush : null;

		matchBrush = Resource("MatchBrush");
		errorWordBrush = Resource("ErrorWordBrush");
		warningWordBrush = Resource("WarningWordBrush");

		session = Host.CommandSession;

		if (session is null) {
			headerText.Text = "This view belongs inside a command window (File > New command window).";
			input.IsEnabled = false;
			return;
		}

		ApplyLook();
		Host.ThemeChanged += () => {
			ApplyLook();
			Rebuild();
		};

		HookHeader();
		HookOutput();
		HookInput();
		WireOutputArea();
		HookWorkers();
		HookColumnDrag();
		WatchListScroll();
		HookTimes();
		HookSystem();

		// The window's own events: unhooked in Dispose (only the host's are
		// dropped by themselves), so a replaced generation can unload.
		onLinesAdded = OnLinesAdded;
		onLinesCleared = () => {
			allLines.Clear();
			lines.Clear();
			collapsed.Clear();
			currentCommand = null;

			// The worker list stays (it isn't the window's output).
			LoadWorkers();
			ShowMatching();
			UpdateTimes();
		};
		onStateChanged = () => {
			ShowState();
			UpdateTimes();   // a command may have finished
		};
		session.LinesAdded += onLinesAdded;
		session.LinesCleared += onLinesCleared;
		session.StateChanged += onStateChanged;

		// Not shown until the list has settled at the newest output (below):
		// otherwise the first frames are rows still being built (black, or
		// the top of the output) before it jumps to the end.
		output.Opacity = 0;
		Rebuild();
		ShowState();

		// Docking re-parents the window: back at the newest output, typing.
		View.Loaded += (_, _) => {
			RevealWhenSettled();
			input.Focus(FocusState.Programmatic);
		};

		// Loading (the Shell starting, Core building) takes no input and disables the window,
		// which drops the keyboard focus: typing again when it's over.
		Host.Input.BlockedChanged += () => {
			if (!Host.Input.IsBlocked) {
				input.Focus(FocusState.Programmatic);
			}
		};

		// Never left hidden, whatever happens to the events above.
		_ = Task.Delay(700).ContinueWith(_ => View.DispatcherQueue.TryEnqueue(() => output.Opacity = 1), TaskScheduler.Default);
	}

	// The output hidden, scrolled to the end once the list has laid out its
	// rows, painted, then shown - no flash of half-built rows or a jump.
	private void RevealWhenSettled() {
		output.Opacity = 0;
		ScrollToEnd();
		var queue = View.DispatcherQueue;

		queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => {
			output.UpdateLayout();
			ScrollToEnd();

			queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => {
				RepaintShownRows();
				output.Opacity = 1;
			});
		});
	}

	// --- the output's bar (like the Worker window's) ------------------------------

	private const string OutputAreaKey = "command.outputArea";
	private const double MinOutputHeight = 60;

	internal sealed class OutputAreaState {
		public double? Height { get; set; }
		public bool Minimized { get; set; }
	}

	// OutputGrip: drag to set the output's height (up = taller; the room
	// left goes above it, under the input). OutputMinimize folds it to its
	// bar. Clear empties this window's output; History opens the folder's
	// .terminal.log. Size and folding are kept (for every command window).
	private void WireOutputArea() {
		if (View is not Grid { RowDefinitions.Count: >= 5 } root) {
			return;
		}

		var state = Host.LoadState<OutputAreaState>(OutputAreaKey);
		var spaceRow = root.RowDefinitions[2];
		var outputRow = root.RowDefinitions[4];
		var defaultHeight = outputRow.Height;
		var defaultSpace = spaceRow.Height;

		// Folded, the bar goes up under the input line (the room left is
		// below it); open, the output fills down from the bar as before.
		void Apply() {
			if (OptionalPart<FrameworkElement>("OutputBox") is { } box) {
				box.Visibility = state.Minimized ? Visibility.Collapsed : Visibility.Visible;
			}

			spaceRow.Height = state.Minimized ? new GridLength(0) : defaultSpace;
			outputRow.Height = state.Minimized ? new GridLength(1, GridUnitType.Star)
				: state.Height is { } height ? new GridLength(height)
				: defaultHeight;

			if (OptionalPart<Button>("OutputMinimize") is { } button) {
				// Like the command groups: ▾ open, ▸ folded.
				button.Content = state.Minimized ? "▸" : "▾";
				ToolTipService.SetToolTip(button, state.Minimized ? "Show the output again" : "Fold the output up to this line");
			}

			if (OptionalPart<FrameworkElement>("OutputGrip") is { } gripBar) {
				gripBar.Visibility = state.Minimized ? Visibility.Collapsed : Visibility.Visible;
			}
		}

		if (OptionalPart<Button>("OutputMinimize") is { } minimize) {
			minimize.Click += (_, _) => {
				state.Minimized = !state.Minimized;
				Apply();
				Host.SaveState(OutputAreaKey, state);

				if (!state.Minimized) {
					ScrollToEnd();
				}
			};
		}

		if (OptionalPart<Button>("ClearOutput") is { } clear) {
			clear.Click += (_, _) => session?.ClearLines();
		}

		if (OptionalPart<Button>("OutputHistory") is { } history) {
			history.Click += (_, _) => {
				var log = Host.ActiveFolder is { Length: > 0 } folder ? Path.Combine(folder, ".terminal.log") : null;

				if (log is not null && File.Exists(log)) {
					PanelActions.OpenInEditor(Host, log);
				} else {
					Host.Report(log is null ? "No folder yet, so there's no .terminal.log to open." : $"There's no .terminal.log in {Path.GetDirectoryName(log)} yet.", isError: false);
				}
			};
		}

		// Dragging the bar above the output: up makes it taller.
		if (OptionalPart<FrameworkElement>("OutputGrip") is { } grip) {
			double? startY = null;
			var startHeight = 0.0;

			grip.PointerPressed += (_, e) => {
				startY = e.GetCurrentPoint(root).Position.Y;
				startHeight = OptionalPart<FrameworkElement>("OutputBox")?.ActualHeight ?? 200;
				grip.CapturePointer(e.Pointer);
				e.Handled = true;
			};

			grip.PointerMoved += (_, e) => {
				if (startY is not { } from) {
					return;
				}

				var most = Math.Max(MinOutputHeight, root.ActualHeight - headerBar.ActualHeight - inputBar.ActualHeight - 50);
				state.Height = Math.Clamp(startHeight - (e.GetCurrentPoint(root).Position.Y - from), MinOutputHeight, most);
				state.Minimized = false;
				Apply();
				e.Handled = true;
			};

			void EndDrag(PointerRoutedEventArgs e) {
				if (startY is null) {
					return;
				}

				startY = null;
				grip.ReleasePointerCapture(e.Pointer);
				Host.SaveState(OutputAreaKey, state);
			}

			grip.PointerReleased += (_, e) => EndDrag(e);
			grip.PointerCaptureLost += (_, e) => EndDrag(e);

			// Double-click: back to filling the window.
			grip.DoubleTapped += (_, _) => {
				state.Height = null;
				state.Minimized = false;
				Apply();
				Host.SaveState(OutputAreaKey, state);
			};
		}

		Apply();
	}

	public override void Dispose() {
		timesTimer?.Stop();
		systemTimer?.Stop();

		if (session is not null) {
			session.LinesAdded -= onLinesAdded;
			session.LinesCleared -= onLinesCleared;
			session.StateChanged -= onStateChanged;
		}

		Workers.WorkerFile.ResultSaved -= OnWorkerSavedAnyThread;
		workersTimer?.Stop();
		workersWatcher?.Dispose();
		workersWatcher = null;
		base.Dispose();
	}

	// --- the services and the desktop (first in the output) --------------------------

	// Two groups above the worker list, kept up to date by themselves:
	//   [svc] services - what the Shell is running (the game capture, the
	//                    encoder, folder services...): a row each, with a
	//                    dot (running / off / can't) and what it's doing.
	//   [app] desktop  - the applications with a window on the desktop: a
	//                    facade over each (its name, state, memory, title,
	//                    and what Alexander knows about it).
	// Like the worker rows they aren't the window's lines: they stay when it
	// is cleared and are left out of trimming. They're read only while this is
	// the window showing and Alexander is in front - never while you're in a game.
	private readonly List<OutputLine> systemRows = [];
	private readonly HashSet<OutputLine> systemRowSet = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<string, OutputLine> systemByKey = new(StringComparer.Ordinal);
	private readonly Dictionary<string, bool> systemFolded = new(StringComparer.Ordinal);
	private List<DesktopAppInfo> desktopApps = [];
	private bool desktopKnown;
	private string systemShape = "";
	private OutputLine? servicesHeading;
	private OutputLine? desktopHeading;
	private DispatcherTimer? systemTimer;
	private int systemBusy;

	private void HookSystem() {
		systemTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
		systemTimer.Tick += (_, _) => _ = RefreshSystemAsync();
		systemTimer.Start();
		_ = RefreshSystemAsync();
	}

	private bool IsActiveWindow() {
		return SessionFolder() is { } folder && string.Equals(Host.ActiveFolder, folder, StringComparison.OrdinalIgnoreCase);
	}

	private async Task RefreshSystemAsync() {
		if (!IsActiveWindow() || !DesktopFeed.AlexanderIsInFront() || Interlocked.Exchange(ref systemBusy, 1) == 1) {
			return;
		}

		List<DesktopAppInfo>? apps = null;

		try {
			apps = await DesktopFeed.FetchAsync(Host, CancellationToken.None);
		}
		finally {
			var fetched = apps;

			if (!View.DispatcherQueue.TryEnqueue(() => {
				try {
					if (fetched is not null) {
						desktopApps = fetched;
						desktopKnown = true;
					}

					ApplySystem();
				}
				finally {
					Interlocked.Exchange(ref systemBusy, 0);
				}
			})) {
				Interlocked.Exchange(ref systemBusy, 0);
			}
		}
	}

	private List<DesktopAppInfo> SortedApps() {
		return [.. desktopApps.OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase)];
	}

	// What there is now: the same rows only say it differently (in place); other rows are made again.
	private void ApplySystem() {
		var services = Host.ServiceWorkers;
		var apps = SortedApps();

		if (ShapeOf(services, apps) != systemShape) {
			RememberSystemFolds();
			LoadSystemGroups();
			SyncShown();
			return;
		}

		UpdateSystemTexts(services, apps);
	}

	// The same services and apps: the rows say it differently, in place.
	private void UpdateSystemTexts(IReadOnlyList<ServiceWorker> services, List<DesktopAppInfo> apps) {
		if (servicesHeading is not null) {
			servicesHeading.Text = ServicesHeading(services);
		}

		if (desktopHeading is not null) {
			desktopHeading.Text = DesktopHeading(apps);
		}

		foreach (var service in services) {
			if (systemByKey.TryGetValue("s:" + service.Name, out var row)) {
				row.Text = ServiceText(service);
				row.Suffix = ServiceSuffix(service);
			}
		}

		foreach (var app in apps) {
			if (systemByKey.TryGetValue("a:" + app.Key, out var row)) {
				row.Suffix = AppSuffix(app);
			}
		}
	}

	private string ShapeOf(IReadOnlyList<ServiceWorker> services, List<DesktopAppInfo> apps) {
		return string.Join('\n', services.Select(service => "s:" + service.Name))
			+ "\n"
			+ (desktopKnown ? string.Join('\n', apps.Select(app => "a:" + app.Key)) : "-");
	}

	private void RememberSystemFolds() {
		if (servicesHeading is not null) {
			systemFolded["svc"] = servicesHeading.Collapsed;
		}

		if (desktopHeading is not null) {
			systemFolded["app"] = desktopHeading.Collapsed;
		}
	}

	private static string ServicesHeading(IReadOnlyList<ServiceWorker> services) {
		var running = services.Count(service => service.IsRunning);
		return $"[svc] services · {running} of {services.Count} running";
	}

	private static string DesktopHeading(List<DesktopAppInfo> apps) {
		return $"[app] desktop · {apps.Count} application{(apps.Count == 1 ? "" : "s")}";
	}

	private static string ServiceText(ServiceWorker service) {
		var dot = service.Status switch {
			"Running" => "●",
			"Faulted" => "✕",
			_ => "○"
		};

		return $"{dot} {service.Name}";
	}

	private static string ServiceSuffix(ServiceWorker service) {
		return $"{service.Type} · {service.Status.ToLowerInvariant()}" + (service.Folder.Length > 0 ? $" · {service.Folder}" : "");
	}

	private static string AppSuffix(DesktopAppInfo app) {
		var text = app.State;

		if (app.Windows > 1) {
			text += $" · {app.Windows} windows";
		}

		text += $" · {app.MemoryMb:N0} MB";

		if (app.Title.Length > 0 && !string.Equals(app.Title, app.Name, StringComparison.OrdinalIgnoreCase)) {
			text += $" · {app.Title}";
		}

		return app.Note is { } note ? $"{text} · {note}" : text;
	}

	// The two groups afresh, first in allLines (the worker rows go under them).
	private void LoadSystemGroups() {
		// The same services and apps as when the rows were made, in the same look: the same rows, put back where they
		// were (their text brought up to date) - so the list doesn't draw them again.
		var madeFor = CurrentLook();

		if (systemRows.Count > 0 && systemMadeFor == madeFor && ShapeOf(Host.ServiceWorkers, SortedApps()) == systemShape) {
			allLines.RemoveAll(systemRowSet.Contains);
			allLines.InsertRange(0, systemRows);
			workerRowSet.UnionWith(systemRows);
			UpdateSystemTexts(Host.ServiceWorkers, SortedApps());
			return;
		}

		var old = new HashSet<OutputLine>(systemRows, ReferenceEqualityComparer.Instance);
		allLines.RemoveAll(old.Contains);
		workerRowSet.ExceptWith(old);
		systemRows.Clear();
		systemRowSet.Clear();
		systemByKey.Clear();
		servicesHeading = null;
		desktopHeading = null;

		var theme = Host.Theme;
		var services = Host.ServiceWorkers;
		var apps = SortedApps();

		OutputLine Heading(string text, string key, bool foldedByDefault) {
			// A group that has a look of its own (GroupLooks: "svc", "app") draws its heading as a table's header line.
			var look = GroupLooks.Has(Host, key) ? GroupLooks.For(Host, key) : null;

			var row = new OutputLine(new CommandLine(text, CommandLineKind.Echo), text, look?.HeaderText ?? theme.Accent, FontWeights.SemiBold, font, fontSize, null, Severity.None) {
				Backdrop = look?.Header ?? theme.Background,
				RowBackground = look?.Header,
				FixedCounts = true
			};

			row.Collapsed = systemFolded.TryGetValue(key, out var folded) ? folded : foldedByDefault;
			systemRows.Add(row);
			return row;
		}

		void Child(OutputLine heading, string key, string text, string suffix) {
			var row = new OutputLine(new CommandLine(text, CommandLineKind.Output), text, theme.Text, FontWeights.Normal, font, fontSize, heading, Severity.None) {
				Depth = 1,
				Suffix = suffix
			};

			Count(row, +1);
			systemRows.Add(row);
			systemByKey[key] = row;
		}

		if (services.Count > 0) {
			servicesHeading = Heading(ServicesHeading(services), "svc", foldedByDefault: false);

			foreach (var service in services) {
				Child(servicesHeading, "s:" + service.Name, ServiceText(service), ServiceSuffix(service));
			}
		}

		if (desktopKnown) {
			desktopHeading = Heading(DesktopHeading(apps), "app", foldedByDefault: true);

			foreach (var app in apps) {
				Child(desktopHeading, "a:" + app.Key, app.Name, AppSuffix(app));
			}
		}

		systemShape = ShapeOf(services, apps);
		systemMadeFor = madeFor;
		systemRowSet.UnionWith(systemRows);
		workerRowSet.UnionWith(systemRows);
		allLines.InsertRange(0, systemRows);
	}

	// --- the worker list (at the top of the output) ------------------------------

	// Every worker (.wrk) in this window's folder, as a folded group at the
	// top: its name, version and last run, with its saved ERR / TODO / Q
	// counts at the right (WorkerFile.Summary). Its output - the last run in
	// its log - is read only when you first open it. Kept up to date as
	// workers are saved, added or removed, and when the folder changes.
	// These rows aren't the window's lines: they're the panel's own, kept
	// first in allLines (workerRows) and left out of trimming.
	private readonly List<OutputLine> workerRows = [];
	private readonly HashSet<OutputLine> workerRowSet = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<string, DateTimeOffset?> workerRunsSeen = new(StringComparer.OrdinalIgnoreCase);
	private string? workersFolder;
	private FileSystemWatcher? workersWatcher;
	private Microsoft.UI.Dispatching.DispatcherQueueTimer? workersTimer;

	// What gets read for this window: its Shell's folder (the header's first part).
	private string? SessionFolder() {
		var folder = session?.Header.Split("   ·   ")[0].Trim();
		return folder is { Length: > 0 } && Directory.Exists(folder) ? folder : null;
	}

	private bool IsWorkerRow(OutputLine row) => workerRowSet.Contains(row);

	private void HookWorkers() {
		Workers.WorkerFile.ResultSaved += OnWorkerSavedAnyThread;
		workersTimer = View.DispatcherQueue.CreateTimer();
		workersTimer.Interval = TimeSpan.FromMilliseconds(400);
		workersTimer.IsRepeating = false;
		workersTimer.Tick += (_, _) => RefreshWorkers();
	}

	private void OnWorkerSavedAnyThread(string path) {
		if (workersFolder is { } folder && string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), folder, StringComparison.OrdinalIgnoreCase)) {
			View.DispatcherQueue.TryEnqueue(() => workersTimer?.Start());
		}
	}

	// Watches the folder for workers added, removed, renamed or saved from outside.
	private void WatchWorkers(string? folder) {
		workersWatcher?.Dispose();
		workersWatcher = null;

		if (folder is null) {
			return;
		}

		try {
			var watcher = new FileSystemWatcher(folder, "*" + Workers.WorkerFile.Extension) {
				IncludeSubdirectories = false,
				NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
			};

			void Changed(object sender, FileSystemEventArgs e) => View.DispatcherQueue.TryEnqueue(() => workersTimer?.Start());

			watcher.Created += Changed;
			watcher.Deleted += Changed;
			watcher.Changed += Changed;
			watcher.Renamed += (sender, e) => Changed(sender, e);
			watcher.EnableRaisingEvents = true;
			workersWatcher = watcher;
		}
		catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException) {
			// Not watched: the list still updates on saves made here.
		}
	}

	// The folder's workers, in the Workers list's order (saved per folder),
	// then the rest by name.
	private List<string> WorkerPaths(string folder) {
		List<string> files;

		try {
			files = Directory.EnumerateFiles(folder, "*" + Workers.WorkerFile.Extension).ToList();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return [];
		}

		var key = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
		var order = Host.LoadState<Workers.WorkerOrderState>("workers.order").Folders.TryGetValue(key, out var names) ? names : [];

		return files
			.OrderBy(file => order.FindIndex(name => string.Equals(name, Path.GetFileName(file), StringComparison.OrdinalIgnoreCase)) is var at and >= 0 ? at : int.MaxValue)
			.ThenBy(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	// The workers with their summaries, each sub-worker right under its
	// parent (as the Workers list shows them).
	private List<(string Path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) Info)> WorkersInOrder(string folder) {
		var all = WorkerPaths(folder)
			.Select(path => (Path: path, Info: Workers.WorkerFile.ReadSummary(path)))
			.Where(item => item.Info is not null)
			.Select(item => (item.Path, Info: item.Info!.Value))
			.ToList();

		// As in the Workers list: a sub-worker split off a TODO item of a
		// version of its parent that isn't the one shown now is left out (and
		// whatever is under it) - it comes back when that version does.
		var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var parent in all.Where(item => all.Any(other => string.Equals(other.Info.Parent, Path.GetFileName(item.Path), StringComparison.OrdinalIgnoreCase)))) {
			try {
				var elsewhere = Workers.WorkerFile.OtherVersionSubs(Workers.WorkerFile.Load(parent.Path));
				hidden.UnionWith(all
					.Where(child => string.Equals(child.Info.Parent, Path.GetFileName(parent.Path), StringComparison.OrdinalIgnoreCase) && elsewhere.Contains(Path.GetFileName(child.Path)))
					.Select(child => Path.GetFileName(child.Path)));
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
				// Unreadable: its sub-workers stay shown.
			}
		}

		for (var grew = hidden.Count > 0; grew;) {
			var before = hidden.Count;
			hidden.UnionWith(all.Where(item => item.Info.Parent is { } above && hidden.Contains(above)).Select(item => Path.GetFileName(item.Path)));
			grew = hidden.Count > before;
		}

		all = all.Where(item => !hidden.Contains(Path.GetFileName(item.Path))).ToList();

		var names = all.Select(item => Path.GetFileName(item.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var ordered = new List<(string Path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) Info)>();
		var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		void Place((string Path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) Info) item) {
			if (!placed.Add(item.Path)) {
				return;
			}

			ordered.Add(item);

			foreach (var child in all.Where(other => string.Equals(other.Info.Parent, Path.GetFileName(item.Path), StringComparison.OrdinalIgnoreCase))) {
				Place(child);
			}
		}

		// Top-level ones (or whose parent isn't here), in order; each brings its sub-workers.
		foreach (var item in all.Where(item => item.Info.Parent is null || !names.Contains(item.Info.Parent))) {
			Place(item);
		}

		// Anything left (a loop of parents): at the end.
		foreach (var item in all) {
			Place(item);
		}

		return ordered;
	}

	// Every worker, sub-workers too (indented under their parent): "[wrk] name".
	private static string WorkerHeading(string name, bool disabled, int depth, Workers.WorkerSummary summary) {
		// The rest (version, last run, on/off, counts) is in its columns at the right.
		return $"{TerminalGroups.WorkerPrefix}{name}";
	}

	private static void ApplySummary(OutputLine heading, Workers.WorkerSummary summary) {
		heading.Errors = summary.Errors;
		heading.Todos = summary.Todos;
		heading.Questions = summary.Questions;
	}

	// The worker rows afresh (start, a new folder, workers added / removed):
	// put first in allLines. The caller shows the list. Each worker is a
	// group: its sub-workers first (groups too, one deeper), then "Output"
	// last - its last run, read when Output is first opened.
	private void LoadWorkers() {
		RememberSystemFolds();
		LoadWorkerRows();
		LoadSystemGroups();
	}

	private void LoadWorkerRows() {
		var folder = SessionFolder();

		if (!string.Equals(folder, workersFolder, StringComparison.OrdinalIgnoreCase)) {
			workersFolder = folder;
			WatchWorkers(folder);
		}

		// What the last rows were, to hand back where they still stand for the same thing (see rowsMadeFor).
		var madeFor = CurrentLook();
		var sameLook = rowsMadeFor == madeFor;
		var kept = new Dictionary<string, OutputLine>(StringComparer.OrdinalIgnoreCase);
		var keptInner = new Dictionary<OutputLine, List<OutputLine>>(ReferenceEqualityComparer.Instance);
		var keptRuns = new Dictionary<string, DateTimeOffset?>(workerRunsSeen, StringComparer.OrdinalIgnoreCase);
		var carried = new HashSet<OutputLine>(ReferenceEqualityComparer.Instance);
		rowsKept = 0;
		rowsNew = 0;

		if (sameLook) {
			foreach (var old in workerRows) {
				if (KeptKey(old) is { } oldKey) {
					kept[oldKey] = old;
				}
			}

			// An Output that was read: the lines under it (its TL;DRs, responses...).
			foreach (var oldOutput in workerRows.Where(row => row.IsWorkerOutput && !row.Lazy).ToList()) {
				keptInner[oldOutput] = workerRows.Where(row => row.IsInside(oldOutput)).ToList();
			}
		}

		allLines.RemoveAll(workerRowSet.Contains);
		workerRows.Clear();
		workerRowSet.Clear();
		workerRunsSeen.Clear();
		workerInfos.Clear();
		workerLedger = null;
		workerSum = null;
		workerAdd = null;

		if (!sameLook) {
			workersLook = null;
		}

		if (folder is null) {
			return;
		}

		var theme = Host.Theme;
		var all = WorkersInOrder(folder);
		var names = all.Select(item => Path.GetFileName(item.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		void AddWorker(string path, (string Name, bool Disabled, string? Parent, Workers.WorkerSummary Summary) info, OutputLine? parent, int depth) {
			if (!placed.Add(path)) {
				return;
			}

			var text = WorkerHeading(WorkerLabel(path), info.Disabled, depth, info.Summary);
			OutputLine heading;

			if (kept.TryGetValue("h|" + path, out var keptHeading)) {
				// The same worker: its place, text and counts are set again below.
				heading = keptHeading;
				heading.Command = parent;
				heading.Depth = depth;
				heading.Text = text;
				heading.Children = 0;
				rowsKept++;
			} else {
				heading = new OutputLine(new CommandLine(text, CommandLineKind.Echo), text, theme.Accent, FontWeights.SemiBold, font, fontSize, parent, Severity.None) {
					Backdrop = theme.Background,
					WorkerPath = path,
					FixedCounts = true,
					Depth = depth
				};

				rowsNew++;
			}

			heading.Collapsed = !openWorkers.Contains(OpenKey(heading));
			info.Summary.Stats = Workers.WorkerLog.StatsOf(path, GapCap);
			ApplySummary(heading, info.Summary);
			workerInfos[heading] = (info.Disabled, info.Summary);
			workerRunsSeen[path] = info.Summary.LastRun;
			workerRows.Add(heading);

			if (parent is not null) {
				Count(heading, +1);
			}

			// Its prompt (a text box and a play button), above its Output.
			var prompt = kept.TryGetValue("p|" + path, out var keptPrompt)
				? keptPrompt
				: new OutputLine(new CommandLine("prompt", CommandLineKind.Output), "prompt", theme.Accent, FontWeights.Normal, font, fontSize, heading, Severity.None) {
					Backdrop = theme.Background,
					PromptWorker = path,
					Depth = depth + 1
				};

			prompt.Command = heading;
			prompt.Depth = depth + 1;
			var (promptText, settingsSet) = WorkerPromptInfo(path);
			prompt.ShowPrompt(promptText);
			prompt.PromptEdited = text => SetWorkerPrompt(path, text);
			prompt.ShowGear(openSettings.Contains(path), settingsSet);
			Count(prompt, +1);
			workerRows.Add(prompt);

			// Its gear is open: the settings of its first AI step, in a row of their own under the prompt.
			if (openSettings.Contains(path)) {
				var settings = kept.TryGetValue("s|" + path, out var keptSettings)
					? keptSettings
					: new OutputLine(new CommandLine("settings", CommandLineKind.Output), "settings", theme.Accent, FontWeights.Normal, font, fontSize, heading, Severity.None) {
						Backdrop = theme.Background,
						SettingsWorker = path,
						Depth = depth + 1
					};

				settings.Command = heading;
				settings.Depth = depth + 1;
				Count(settings, +1);
				workerRows.Add(settings);
			}

			// Its Output first (read when opened), then its sub-workers.
			List<OutputLine>? inner = null;
			OutputLine output;

			if (kept.TryGetValue("o|" + path, out var keptOutput)) {
				output = keptOutput;
				var sameDepth = output.Depth == depth + 1;
				output.Command = heading;
				output.Depth = depth + 1;
				output.Collapsed = !openWorkers.Contains(OpenKey(output));

				// Read, shown, and its log not changed since (no new run): the lines under it are still right - they
				// come back as they were, with their TL;DRs and counts. Anything else: read again when it is shown.
				if (!output.Lazy && !output.Collapsed && sameDepth && keptInner.TryGetValue(output, out inner)
					&& keptRuns.TryGetValue(path, out var ran) && ran == info.Summary.LastRun) {
					carried.Add(output);
				} else {
					inner = null;

					if (!output.Lazy) {
						output.HasTldr = false;
						output.Children = 0;
						output.Warnings = 0;
						output.Errors = 0;
						output.Cost = 0;
						output.ShownVersion = null;
						output.Lazy = true;
					}
				}

				output.Empty = !HasWorkerLog(path);
			} else {
				output = new OutputLine(new CommandLine("Output", CommandLineKind.Echo), "Output", theme.Accent, FontWeights.SemiBold, font, fontSize, heading, Severity.None) {
					Backdrop = theme.Background,
					WorkerPath = path,
					IsWorkerOutput = true,
					Lazy = true,
					Empty = !HasWorkerLog(path),
					Depth = depth + 1
				};

				output.Collapsed = !openWorkers.Contains(OpenKey(output));
			}

			Count(output, +1);
			workerRows.Add(output);

			if (inner is not null) {
				workerRows.AddRange(inner);
			} else if (!output.Collapsed) {
				workerRows.AddRange(WorkerOutputRows(output));
			}

			foreach (var child in all.Where(other => string.Equals(other.Info.Parent, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))) {
				AddWorker(child.Path, child.Info, heading, depth + 1);
			}
		}

		// Top-level ones (or whose parent isn't here), in order; each brings its sub-workers.
		foreach (var (path, info) in all.Where(item => item.Info.Parent is null || !names.Contains(item.Info.Parent))) {
			AddWorker(path, info, null, 0);
		}

		// Anything left (a loop of parents): at the top level.
		foreach (var (path, info) in all) {
			AddWorker(path, info, null, 0);
		}

		// The ledger: what each column is, above the workers; then the sum
		// row, which holds the top-level workers (and so everything under them).
		if (workerRows.Count > 0) {
			// The header line, drawn like a database table's (the group's look: Shared\GroupLooks.cs).
			var look = WorkersLook;

			var ledger = kept.TryGetValue("ledger", out var keptLedger)
				? keptLedger
				: new OutputLine(new CommandLine(LedgerText, CommandLineKind.Notice), LedgerText, look.HeaderText, FontWeights.SemiBold, font, fontSize, null, Severity.None) {
					Backdrop = look.Header,
					RowBackground = look.Header
				};

			var tops = workerRows.Where(row => row.Command is null && row.WorkerPath is not null && !row.IsWorkerOutput).ToList();
			var sumText = $"[wrk] all {workerInfos.Count} worker{(workerInfos.Count == 1 ? "" : "s")}";
			OutputLine sum;

			if (kept.TryGetValue("sum", out var keptSum)) {
				sum = keptSum;
				sum.Text = sumText;
				sum.Children = 0;
			} else {
				sum = new OutputLine(new CommandLine(sumText, CommandLineKind.Echo), sumText, theme.Accent, FontWeights.SemiBold, font, fontSize, null, Severity.None) {
					Backdrop = theme.Background,
					FixedCounts = true,
					Depth = 0
				};
			}

			sum.Collapsed = openWorkers.Contains(SumClosedKey);

			foreach (var top in tops) {
				top.Command = sum;
				Count(top, +1);
			}

			// The blank line at the end, with a + (the add line of a database table): a click makes a new worker.
			var add = kept.TryGetValue("add", out var keptAdd)
				? keptAdd
				: new OutputLine(new CommandLine("add", CommandLineKind.Output), "", theme.Muted, FontWeights.Normal, font, fontSize, sum, Severity.None) {
					Backdrop = theme.Background,
					IsAddLine = true,
					AddBrush = look.Add,
					Depth = 0
				};

			add.Command = sum;
			workerRows.Add(add);
			workerRows.Insert(0, sum);
			workerRows.Insert(0, ledger);
			workerLedger = ledger;
			workerSum = sum;
			workerAdd = add;
		}

		workerRowSet.UnionWith(workerRows);
		allLines.InsertRange(0, workerRows);

		// Outputs open already: their TL;DRs back (as opening one does) - but not those whose rows were handed back
		// whole, with their TL;DRs.
		foreach (var open in workerRows.Where(row => row.IsWorkerOutput && !row.Lazy && !carried.Contains(row)).ToList()) {
			ApplyCachedTldrs(open);
		}

		rowsMadeFor = madeFor;

		// Laid out once the rows are in place (it places the cost and time
		// slots too): before, the worker rows only got theirs at the next
		// update, up to 15 s later.
		LayoutWorkerCells();
		UpdatePromptWidths();
	}

	// --- a worker's prompt (its first AI step's instruction) --------------------------

	// Each prompt box fills its row to the right: the output's width less the
	// indent, the fold slot, the "prompt" label, the ▶, the ERR room and a scrollbar.
	private void UpdatePromptWidths() {
		var available = output.ActualWidth;

		if (available <= 0) {
			return;
		}

		// The boxes end where the table does (its last column - and its sheet scrolls, so that may be past the panel's
		// right edge), not at the panel's right edge.
		if (columnsTotal > 0) {
			available = columnsAt.Err + Math.Ceiling(fontSize * 0.6 * 7 + 16) + 32;
		}

		foreach (var row in workerRows.Where(row => row.PromptWorker is not null)) {
			var label = Math.Ceiling(row.Size * 0.6 * 6);
			var play = Math.Ceiling(row.Size * 0.6) + 16;
			var gear = Math.Ceiling(row.Size) + 14 + 6;
			var used = 16 + row.Depth * 18 + 24 + label + play + gear + 12 + row.ErrorSlotWidth + 20;
			row.PromptWidth = Math.Max(160, available - used);
		}
	}

	// Read once per change of the file (the terminal rebuilds its rows often).
	private readonly Dictionary<string, (DateTime Written, string Prompt, bool SettingsSet)> promptCache = new(StringComparer.OrdinalIgnoreCase);

	// The workers whose gear (at the end of the prompt row) is open: their settings row shows under it.
	// Kept when the rows are made again (the terminal does that often), not between sessions.
	private readonly HashSet<string> openSettings = new(StringComparer.OrdinalIgnoreCase);

	private static string PromptOf(Workers.WorkerFile file) {
		return file.Commands.SelectMany(command => command.Blocks).FirstOrDefault(block => block.Kind == Workers.BlockKinds.Ai)?.Text ?? "";
	}

	private string WorkerPrompt(string path) => WorkerPromptInfo(path).Prompt;

	// The prompt, and whether its step has settings of its own (the gear shows blue).
	private (string Prompt, bool SettingsSet) WorkerPromptInfo(string path) {
		try {
			var written = File.GetLastWriteTimeUtc(path);

			if (promptCache.TryGetValue(path, out var known) && known.Written == written) {
				return (known.Prompt, known.SettingsSet);
			}

			var file = Workers.WorkerFile.Load(path);
			var prompt = PromptOf(file);
			var set = Workers.AiStepSettingsStore.FirstAiStep(file)?.Settings is { IsDefault: false };
			promptCache[path] = (written, prompt, set);
			return (prompt, set);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return ("", false);
		}
	}

	// Keep a prompt in the .wrk: the first AI step's instruction. A worker with
	// none gets one - the first command if it's still empty, else a new one.
	private void SetWorkerPrompt(string path, string text) {
		try {
			var file = Workers.WorkerFile.Load(path);

			if (file.Commands.SelectMany(command => command.Blocks).FirstOrDefault(block => block.Kind == Workers.BlockKinds.Ai) is { } block) {
				if (block.Text == text) {
					return;
				}

				block.Text = text;
			}
			else if (text.Trim().Length == 0) {
				return;
			}
			else if (file.Commands.Count > 0 && file.Commands[0].Blocks.All(part => part.Text.Trim().Length == 0)) {
				file.Commands[0].Blocks = [new Workers.CommandBlock { Kind = Workers.BlockKinds.Ai, Text = text }];
			}
			else {
				file.Commands.Add(new Workers.WorkerCommand { Blocks = [new Workers.CommandBlock { Kind = Workers.BlockKinds.Ai, Text = text }] });
			}

			file.Save(path);
			promptCache.Remove(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			Host.Report($"Couldn't keep the prompt of {Path.GetFileNameWithoutExtension(path)}: {exception.Message}", isError: true);
		}
	}

	// ▶: keep what's typed, then run the worker in the Worker window.
	private void PlayWorker(OutputLine promptRow, FrameworkElement play) {
		var path = promptRow.PromptWorker!;

		for (var at = VisualTreeHelper.GetParent(play); at is not null and not ListViewItem; at = VisualTreeHelper.GetParent(at)) {
			if (at is Panel panel && panel.Children.OfType<TextBox>().FirstOrDefault(box => box.Tag is "prompt") is { } box) {
				SetWorkerPrompt(path, box.Text);
				break;
			}
		}

		Host.Shared.Post(Workers.WorkerKeys.Selected, path);
		Host.ShowPanel("worker");
		Host.Shared.Post(Workers.WorkerKeys.RunRequest, $"{path}|{DateTime.UtcNow.Ticks}");
	}

	// The gear on a prompt row: show or hide the settings row under it. The rows are made again (a
	// beat later, so the click that did it has finished with the row it was on).
	private void ToggleSettings(string path) {
		if (!openSettings.Remove(path)) {
			openSettings.Add(path);
		}

		View.DispatcherQueue.TryEnqueue(() => {
			LoadWorkers();
			SyncShown();
		});
	}

	// A worker's settings row (SettingsWorker): the line of toggles for its first AI step in the row's
	// "aisettings" part - the same line (Workers.AiStepSettingsLine) the Worker window has under an AI
	// step, reading and writing the same settings in the .wrk. Another row (or none, a recycled one):
	// the part is emptied.
	private void FillSettings(Grid row, OutputLine? line) {
		if (Body(row)?.Children.OfType<Border>().FirstOrDefault(part => part.Tag is "aisettings") is not { } host) {
			return;
		}

		if (line?.SettingsWorker is not { } path) {
			host.Child = null;
			return;
		}

		var settings = Workers.AiStepSettingsStore.Read(path, out var hasStep);

		if (!hasStep) {
			host.Child = new TextBlock {
				Text = "This worker has no AI step yet - type a prompt above first.",
				FontFamily = line.Font, FontSize = line.Size, Foreground = line.Brush, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center
			};

			return;
		}

		host.Child = new Workers.AiStepSettingsLine(
			() => Workers.AiStepSettingsStore.Read(path, out _),
			changed => {
				if (!Workers.AiStepSettingsStore.Write(path, changed)) {
					Host.Report($"Couldn't keep the settings of {Path.GetFileNameWithoutExtension(path)}.", isError: true);
				}

				promptCache.Remove(path);

				// The gear on its prompt row turns blue (or not) as the settings do.
				foreach (var prompt in workerRows.Where(candidate => string.Equals(candidate.PromptWorker, path, StringComparison.OrdinalIgnoreCase))) {
					prompt.ShowGear(openSettings.Contains(path), changed is { IsDefault: false });
				}
			},
			() => Workers.WorkerFile.ReadPermissions(path),
			line.Font, line.Size, line.Brush).Element;
	}

	// A worker's name as the Workers list shows it: its file's name, whole -
	// a sub-worker's too ("Test package… - New worker", not just "New worker").
	private static string ListName(string path) {
		return Path.GetFileNameWithoutExtension(path);
	}

	// How many letters of its step a sub-worker's file name keeps before the … (WorkerFile.CreatePlanStep and Split), and
	// the most a label shows of a step.
	private const int StepNameLetters = 40;
	private const int MaxLabelChars = 400;

	// What a worker is called in the table: its file name - except a sub-worker made from a step (a plan's, a split TODO),
	// whose file name has only the first 40 letters of the step and ends in "…": its label gives the whole step, so the
	// text fills its column and the column cuts it with its own … where the column ends (a wider column shows more). The
	// step is its AI step's instruction as it stands (read with the prompt rows, cached by the file's write time). A
	// worker whose name no longer starts its step (renamed, its step edited) keeps its file name. Only what is shown
	// changes: renaming, opening and running go by the file's path, never by this label.
	private string WorkerLabel(string path) {
		var name = ListName(path);

		if (!name.EndsWith('…')) {
			return name;
		}

		// The step as the file name was made from it: file name characters out, spaces collapsed.
		var invalid = Path.GetInvalidFileNameChars();
		var step = new string(WorkerPrompt(path).Trim().Select(character => invalid.Contains(character) ? ' ' : character).ToArray());
		step = string.Join(' ', step.Split(' ', StringSplitOptions.RemoveEmptyEntries));

		if (step.Length <= StepNameLetters) {
			return name;
		}

		var kept = step[..StepNameLetters].TrimEnd();
		var stem = name[..^1];

		if (!stem.EndsWith(kept, StringComparison.Ordinal)) {
			return name;
		}

		return stem[..^kept.Length] + (step.Length <= MaxLabelChars ? step : step[..MaxLabelChars].TrimEnd() + "…");
	}

	// What's remembered as open: a worker by its path, its Output by "path|output".
	private static string OpenKey(OutputLine heading) {
		return heading.IsWorkerOutput ? heading.WorkerPath + "|output" : heading.WorkerPath ?? "";
	}

	// How the worker runner writes what you say to the AI's thread
	// (WorkerRunner: a reply; your answers to its questions, after its list
	// of them).
	private const string ReplyMark = "    you reply: ";
	private const string AnswerMark = "    ? ";
	private const string AsksMark = "    ? the AI asks ";
	private const string YourAnswerMark = "      your answer: ";
	private const int ResponseChars = 140;

	// A worker's current output: its thread as it stands - the last run you
	// started ("Run …") and the replies and resumes after it (else its last
	// command result), one row per line under its Output. Each thing you
	// said to the AI (a reply, a round of answers) starts a "[rsp]" group
	// there, holding everything up to the next one - folded but for the
	// latest, each with its own TL;DR. Read now, the first time Output is
	// opened.
	private List<OutputLine> WorkerOutputRows(OutputLine output) {
		output.Lazy = false;
		var theme = Host.Theme;
		var rows = new List<OutputLine>();
		var entries = output.WorkerPath is { } path ? Workers.WorkerLog.Read(path) : [];
		var runs = entries.Where(entry => entry.Type == Workers.WorkerLogEntry.RunType).ToList();
		var from = runs.FindLastIndex(entry => entry.Title?.StartsWith("Run ", StringComparison.Ordinal) == true);
		var shown = runs.Count > 0 ? runs.Skip(Math.Max(0, from)).ToList() : entries.Count > 0 ? [entries[^1]] : [];
		var last = shown.FirstOrDefault();

		// What the Output's TL;DRs are kept by: the run that started the thread.
		output.OutputDate = last?.At;

		OutputLine? response = null;
		var responses = new List<OutputLine>();

		void Add(string text, Brush brush) {
			var owner = response ?? output;
			var source = new CommandLine(text, CommandLineKind.Output);
			var row = new OutputLine(source, text, brush, FontWeights.Normal, font, fontSize, owner, Severity.Of(text, CommandLineKind.Output)) {
				Depth = owner.Depth + 1
			};

			Count(row, +1);

			// In a response: the Output counts it too (all its lines, errors, cost).
			if (!ReferenceEquals(owner, output)) {
				output.Children++;

				if (row.Severity == Severity.Error) {
					output.Errors++;
				} else if (row.Severity == Severity.Warning) {
					output.Warnings++;
				}

				if (AiCost.Of(text) is { } spent) {
					output.Cost += spent;
				}
			}

			rows.Add(row);
		}

		static string Clip(string text) {
			return text.Length > ResponseChars ? text[..(ResponseChars - 1)] + "…" : text;
		}

		// A new response: its heading under the Output; what follows goes in it.
		void Respond(Workers.WorkerLogEntry entry, int number, string what) {
			var key = $"rsp:{entry.At:o}#{number}";
			var text = Clip(TerminalGroups.ResponsePrefix + what);
			response = null;

			var heading = new OutputLine(new CommandLine(text, CommandLineKind.Echo), text, theme.Accent, FontWeights.SemiBold, font, fontSize, output, Severity.None) {
				Backdrop = theme.Background,
				ResponseWorker = output.WorkerPath,
				ResponseKey = key,
				StateKey = $"rsp|{output.WorkerPath}|{key}",
				Depth = output.Depth + 1
			};

			Count(heading, +1);
			rows.Add(heading);
			responses.Add(heading);
			response = heading;
		}

		// An earlier version: its conversation (the worker's own file).
		if (output.ShownVersion is { } number && output.WorkerPath is { } file) {
			output.Empty = false;

			try {
				var past = VersionedStep(Workers.WorkerFile.Load(file))?.PastThreads?.FirstOrDefault(thread => thread.Number == number);

				if (past is null) {
					Add($"(version {number} isn't in the worker any more)", theme.Muted);
					return rows;
				}

				output.OutputDate = past.Started ?? past.Ended;
				Add($"v{number}: {(past.Started is { } started ? started.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") : "?")} to {past.Ended.LocalDateTime:yyyy-MM-dd HH:mm:ss}", theme.Muted);

				foreach (var entry in past.Entries) {
					Add(entry.Role == Workers.ThreadEntry.Ai ? "AI:" : "You:", entry.Role == Workers.ThreadEntry.Ai ? theme.Accent : theme.Muted);

					foreach (var text in entry.Text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n')) {
						Add("  " + text, theme.Text);
					}
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
				Add($"(couldn't read version {number}: {exception.Message})", theme.Muted);
			}

			return rows;
		}

		output.Empty = last is null;

		if (last is null) {
			Add("(nothing in its log yet - run it in the Worker window)", theme.Muted);
			return rows;
		}

		foreach (var entry in shown) {
			// Each run's heading is the Output's, not the response before it.
			response = null;
			Add($"{entry.At.LocalDateTime:yyyy-MM-dd HH:mm:ss}  {(entry.Type == Workers.WorkerLogEntry.RunType ? entry.Title : $"command {entry.Index + 1}: {entry.Command} (exit {entry.Exit})")}", theme.Muted);

			var said = 0;
			List<string>? answers = null;

			foreach (var line in entry.Output.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n')) {
				if (line.StartsWith(ReplyMark, StringComparison.Ordinal)) {
					Respond(entry, said++, line[ReplyMark.Length..].Trim());
					answers = null;
				} else if (line.StartsWith(AnswerMark, StringComparison.Ordinal) && !line.StartsWith(AsksMark, StringComparison.Ordinal)) {
					// A round of answers: "? question" / "your answer: …" pairs.
					if (answers is null) {
						Respond(entry, said++, "your answers");
						answers = [];
					}
				} else if (answers is not null && line.StartsWith(YourAnswerMark, StringComparison.Ordinal)) {
					answers.Add(line[YourAnswerMark.Length..].Trim());
					response!.Text = Clip($"{TerminalGroups.ResponsePrefix}{answers.Count} answer{(answers.Count == 1 ? "" : "s")}: {string.Join(" / ", answers)}");
				} else {
					answers = null;
				}

				Add(line, theme.Text);
			}
		}

		// Folded but for the latest - or as you left each.
		for (var index = 0; index < responses.Count; index++) {
			responses[index].Collapsed = !IsOpen(responses[index].StateKey!, index == responses.Count - 1);
		}

		return rows;
	}

	// An Output's TL;DRs made before come back: its responses', then its own.
	private void ApplyCachedTldrs(OutputLine output) {
		foreach (var response in workerRows.Where(row => row.ResponseKey is not null && row.IsInside(output)).ToList()) {
			ApplyCachedTldr(response, show: false);
		}

		ApplyCachedTldr(output, show: false);
	}

	// Opening a worker's Output for the first time: its output is read and
	// put under it.
	private void LoadWorkerOutputIfNeeded(OutputLine heading) {
		if (!heading.Lazy || !heading.IsWorkerOutput) {
			return;
		}

		var rows = WorkerOutputRows(heading);
		var at = workerRows.IndexOf(heading);
		workerRows.InsertRange(at + 1, rows);
		workerRowSet.UnionWith(rows);
		allLines.InsertRange(allLines.IndexOf(heading) + 1, rows);
		ApplyCachedTldrs(heading);
		UpdateTimes();

		// The new rows are in the sheet: where it is scrolled to.
		PlaceColumns();
	}

	// --- TL;DR (Shared\OutputTldr) -------------------------------------------------

	// A group's own output, as text (what its TL;DR is of).
	private string GroupText(OutputLine group) {
		return string.Join('\n', allLines.Where(row => row.IsInside(group) && !row.IsCommand && !row.IsTldr).Select(row => row.Text));
	}

	// A group's lines flagged as errors (what ERR counts), in order.
	private List<string> ErrorLines(OutputLine group) {
		return allLines.Where(row => row.IsInside(group) && !row.IsCommand && !row.IsTldr && row.Severity == Severity.Error).Select(row => row.Text).ToList();
	}

	// A third of the output's width, in characters (at least OutputTldr.MinLine).
	private int TldrLineChars() {
		measurer.FontFamily = font;
		measurer.FontSize = fontSize;
		measurer.FontWeight = FontWeights.Normal;
		measurer.Text = new string('0', 20);
		measurer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
		var charWidth = measurer.DesiredSize.Width > 0 ? measurer.DesiredSize.Width / 20 : fontSize * 0.6;
		return Math.Max(OutputTldr.MinLine, (int)(output.ActualWidth / 3 / charWidth) - 7);
	}

	// The TL;DR button: one AI request for this group's output (a worker's
	// Output is read first), then its TL;DR goes in as the group's first row.
	private async Task MakeTldrAsync(OutputLine group) {
		if (group.TldrState is "TL;DR…") {
			return;
		}

		if (group.IsWorkerOutput && group.Lazy) {
			LoadWorkerOutputIfNeeded(group);
		}

		var text = GroupText(group);

		if (text.Trim().Length == 0) {
			group.TldrState = "nothing to sum up";
			return;
		}

		group.TldrState = "TL;DR…";

		try {
			// Again (it has one): a new version, not the one kept.
			var result = await OutputTldr.MakeAsync(Host, text, TldrLineChars(), CancellationToken.None, fresh: group.HasTldr, errorLines: ErrorLines(group));

			// A worker's run: kept in the worker too (the first time, with any made before).
			if (RunKey(group) is { } run && RunWorker(group) is { } workerPath) {
				var kept = Workers.WorkerFile.ReadTldrs(workerPath, run);
				var serialized = OutputTldr.Serialize(result);
				Workers.WorkerFile.AddTldrs(workerPath, run, kept.Count == 0 ? OutputTldr.Stored(Host, text) : kept.Any(version => version.SequenceEqual(serialized)) ? [] : [serialized]);
			}

			group.TldrState = null;
			group.TldrCount = TldrVersionsOf(group, text).Count;
			group.TldrIndex = group.TldrCount - 1;
			ReplaceTldr(group, result);
		}
		catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException or TimeoutException) {
			group.TldrState = "TL;DR failed";
			Host.Report($"TL;DR failed: {exception.Message}", isError: true);
		}
	}

	// Its TL;DR as the group's first row: "TL;DR <one line>", folded; inside
	// it the points, then "Full output" (folded) with the group's lines.
	private void ApplyTldr(OutputLine group, TldrResult result, bool show) {
		if (group.HasTldr) {
			return;
		}

		var theme = Host.Theme;
		// Its lines go under "Full output"; its responses ([rsp]) stay its
		// own, after the TL;DR, so each still shows (with its own TL;DR).
		var lines = allLines.Where(row => ReferenceEquals(row.Command, group) && row.ResponseKey is null).ToList();
		var responses = allLines.Where(row => ReferenceEquals(row.Command, group) && row.ResponseKey is not null).ToList();
		var depth = group.Depth;

		// Its rows' open/closed state is kept by the output they sum up.
		var key = "tldr:" + OutputTldr.KeyOf(GroupText(group))[..16];

		var line = new OutputLine(new CommandLine("TL;DR", CommandLineKind.Echo), $"TL;DR  {result.Line}", theme.Accent, FontWeights.SemiBold, font, fontSize, group, Severity.None) {
			Backdrop = theme.Background,
			IsTldr = true,
			Depth = depth + 1,
			StateKey = key + "|line",
			Collapsed = !IsOpen(key + "|line", false),
			Suffix = $"{(group.OutputDate ?? result.Made).LocalDateTime:yyyy-MM-dd HH:mm}",
			Cost = result.Cost ?? 0,
			CostUnknown = result.Cost is null
		};

		var rows = new List<OutputLine> { line };

		foreach (var point in result.Points) {
			rows.Add(new OutputLine(new CommandLine(point, CommandLineKind.Output), $"• {point}", theme.Text, FontWeights.Normal, font, fontSize, line, Severity.Of(point, CommandLineKind.Output)) {
				IsTldr = true,
				Depth = depth + 2
			});
		}

		// Each error line: its explanation, opening to the line itself (the
		// same lines, in the same order, as ErrorLines sent for explaining -
		// a response's inside it too).
		var errorLines = allLines.Where(row => row.IsInside(group) && !row.IsCommand && !row.IsTldr && row.Severity == Severity.Error).ToList();

		if (result.Errors.Count > 0 && errorLines.Count > 0) {
			var errorsGroup = new OutputLine(new CommandLine("Errors", CommandLineKind.Echo), $"Errors ({errorLines.Count})", theme.Danger, FontWeights.SemiBold, font, fontSize, line, Severity.None) {
				Backdrop = theme.Background,
				IsTldr = true,
				Depth = depth + 2,
				StateKey = key + "|errors",
				Collapsed = !IsOpen(key + "|errors", AutoShowErrors)
			};

			rows.Add(errorsGroup);

			for (var index = 0; index < errorLines.Count; index++) {
				var explained = index < result.Errors.Count ? result.Errors[index] : "(not explained)";
				var error = new OutputLine(new CommandLine(explained, CommandLineKind.Echo), $"✕ {explained}", theme.Danger, FontWeights.Normal, font, fontSize, errorsGroup, Severity.None) {
					Backdrop = theme.Background,
					IsTldr = true,
					Depth = depth + 3,
					StateKey = key + $"|err{index}",
					Collapsed = !IsOpen(key + $"|err{index}", false)
				};

				var original = new OutputLine(new CommandLine(errorLines[index].Text, CommandLineKind.Output), errorLines[index].Text, theme.Muted, FontWeights.Normal, font, fontSize, error, Severity.None) {
					IsTldr = true,
					Depth = depth + 4
				};

				error.Children = 1;
				rows.Add(error);
				rows.Add(original);
			}

			errorsGroup.Children = errorLines.Count;
		}

		var full = new OutputLine(new CommandLine("Full output", CommandLineKind.Echo), "Full output", theme.Muted, FontWeights.SemiBold, font, fontSize, line, Severity.None) {
			Backdrop = theme.Background,
			IsTldr = true,
			Depth = depth + 2,
			StateKey = key + "|full",
			Collapsed = !IsOpen(key + "|full", false)
		};

		rows.Add(full);
		line.Children = rows.Count(row => ReferenceEquals(row.Command, line));

		// The group's lines move under "Full output" (a response with its own).
		foreach (var moved in lines) {
			Reparent(moved, full, depth + 3);
			full.Children++;

			if (moved.IsCommand) {
				full.Errors += moved.Errors;
				full.Warnings += moved.Warnings;
			} else if (moved.Severity == Severity.Error) {
				full.Errors++;
			} else if (moved.Severity == Severity.Warning) {
				full.Warnings++;
			}
		}

		allLines.InsertRange(allLines.IndexOf(group) + 1, rows);

		// In the worker list: the TL;DR's rows are the list's too.
		if (workerRowSet.Contains(group)) {
			workerRows.InsertRange(workerRows.IndexOf(group) + 1, rows);
			workerRowSet.UnionWith(rows);
		}

		// The responses after everything else in it (the TL;DR and its Full
		// output), in their order, each with what's inside it.
		foreach (var response in responses) {
			MoveToEnd(allLines, group, response);

			if (workerRowSet.Contains(group)) {
				MoveToEnd(workerRows, group, response);
			}
		}

		group.HasTldr = true;

		// Its rows' cost slots at once (not at the next update).
		PlaceSlots();

		if (!show) {
			return;
		}

		// Shown: the group open, its TL;DR line in place of its lines.
		if (Filtering) {
			ShowMatching(keepAtEnd: false);
		} else if (group.Collapsed) {
			ToggleCollapsed(group);
		} else {
			foreach (var moved in this.lines.Where(row => row.IsInside(group)).ToList()) {
				this.lines.Remove(moved);
			}

			// Its TL;DR rows that show (some may be remembered open).
			if (this.lines.IndexOf(group) is >= 0 and var at) {
				for (var index = allLines.IndexOf(group) + 1; index < allLines.Count && allLines[index].IsInside(group); index++) {
					if (allLines[index].AllOpen) {
						this.lines.Insert(++at, allLines[index]);
					}
				}
			}
		}
	}

	// A TL;DR made before for exactly this output comes back (no request).
	private void ApplyCachedTldr(OutputLine group, bool show) {
		if (group.HasTldr || group.IsTldr || group.FixedCounts || !group.IsCommand) {
			return;
		}

		var text = GroupText(group);

		if (text.Trim().Length > 0 && TldrVersionsOf(group, text) is { Count: > 0 } versions) {
			group.TldrCount = versions.Count;
			group.TldrIndex = versions.Count - 1;
			ApplyTldr(group, versions[^1], show);
		}
	}

	// Which run of a worker its Output shows - what its TL;DRs are kept by in
	// the worker: "run:<when it ran>", or "v<n>" for an earlier conversation;
	// a response under it: "rsp:<when its run ended>#<which>".
	private static string? RunKey(OutputLine group) {
		return group.ResponseKey is { } response ? (group.ResponseWorker is null ? null : response)
			: !group.IsWorkerOutput || group.WorkerPath is null ? null
			: group.ShownVersion is { } number ? $"v{number}"
			: group.OutputDate is { } at ? "run:" + at.ToString("o")
			: null;
	}

	// The worker whose file keeps the group's TL;DRs (its Output's, or a response's).
	private static string? RunWorker(OutputLine group) {
		return group.WorkerPath ?? group.ResponseWorker;
	}

	// A group's TL;DR versions: a worker run's from the worker (made before
	// they were kept there: from the TL;DR store, then copied into the
	// worker), anything else's from the TL;DR store (by its text).
	private List<TldrResult> TldrVersionsOf(OutputLine group, string text) {
		if (RunKey(group) is { } run && RunWorker(group) is { } workerPath) {
			if (Workers.WorkerFile.ReadTldrs(workerPath, run) is { Count: > 0 } kept) {
				return OutputTldr.FromStored(kept, TldrLineChars());
			}

			if (OutputTldr.Stored(Host, text) is { Count: > 0 } earlier) {
				Workers.WorkerFile.AddTldrs(workerPath, run, earlier);
			}
		}

		return OutputTldr.Versions(Host, text, TldrLineChars()).ToList();
	}

	// Another version in place of the one shown (or the first).
	private void ReplaceTldr(OutputLine group, TldrResult result) {
		RemoveTldr(group);
		ApplyTldr(group, result, show: true);
	}

	// Its TL;DR rows go; its lines go back under it (shown, when it's open).
	private void RemoveTldr(OutputLine group) {
		if (!group.HasTldr) {
			return;
		}

		// Its own TL;DR's rows - not those of a group inside it (a response's).
		var tldrRows = allLines.Where(row => row.IsTldr && ReferenceEquals(TldrOwner(row), group)).ToList();
		var full = tldrRows.FirstOrDefault(row => row.Text == "Full output");
		var moved = full is null ? [] : allLines.Where(row => ReferenceEquals(row.Command, full)).ToList();
		var depth = workerRowSet.Contains(group) ? group.Depth + 1 : group.Depth;

		// Shown again below (what's open), in their places.
		foreach (var row in lines.Where(row => row.IsInside(group)).ToList()) {
			lines.Remove(row);
		}

		foreach (var row in moved) {
			Reparent(row, group, depth);
		}

		foreach (var row in tldrRows) {
			allLines.Remove(row);
			workerRows.Remove(row);
			workerRowSet.Remove(row);
		}

		group.HasTldr = false;

		if (!Filtering && !group.Collapsed && group.AllOpen && lines.IndexOf(group) is >= 0 and var at) {
			for (var index = allLines.IndexOf(group) + 1; index < allLines.Count && allLines[index].IsInside(group); index++) {
				if (allLines[index].AllOpen) {
					lines.Insert(++at, allLines[index]);
				}
			}
		}

		PlaceSlots();
	}

	// A row inside group, with what's inside it, moved to the end of group's rows.
	private static void MoveToEnd(List<OutputLine> list, OutputLine group, OutputLine row) {
		var moving = list.Where(other => ReferenceEquals(other, row) || other.IsInside(row)).ToList();
		var set = new HashSet<OutputLine>(moving, ReferenceEqualityComparer.Instance);
		list.RemoveAll(set.Contains);

		var end = list.IndexOf(group) + 1;

		while (end < list.Count && list[end].IsInside(group)) {
			end++;
		}

		list.InsertRange(end, moving);
	}

	// A TL;DR row's group: the first row above it that isn't a TL;DR's own.
	private static OutputLine? TldrOwner(OutputLine row) {
		var owner = row.Command;

		while (owner is { IsTldr: true }) {
			owner = owner.Command;
		}

		return owner;
	}

	// A row moves into another group, at depth: whatever is inside it (a
	// response's lines, its TL;DR) moves with it, keeping its indent under it.
	private void Reparent(OutputLine row, OutputLine group, int depth) {
		var shift = depth - row.Depth;

		if (row.IsCommand && shift != 0) {
			foreach (var inner in allLines.Where(other => other.IsInside(row))) {
				inner.Depth += shift;
			}
		}

		row.Command = group;
		row.Depth = depth;
	}

	// The versions chip: every TL;DR made for this output - pick one.
	private void ShowTldrVersions(OutputLine group, FrameworkElement anchor) {
		var text = GroupText(group);
		var versions = TldrVersionsOf(group, text);
		var menu = new MenuFlyout();

		for (var index = versions.Count - 1; index >= 0; index--) {
			var version = versions[index];
			var pick = index;
			var item = new ToggleMenuFlyoutItem {
				Text = $"v{index + 1}  {version.Made.LocalDateTime:yyyy-MM-dd HH:mm}  {OutputTldr.Fit(version.Line, 60)}",
				IsChecked = index == group.TldrIndex
			};

			item.Click += (_, _) => {
				group.TldrIndex = pick;
				ReplaceTldr(group, version);
			};

			menu.Items.Add(item);
		}

		menu.ShowAt(anchor);
	}

	// --- a worker's versions (its version cell) --------------------------------------

	// The worker heading a cell belongs to.
	private static OutputLine? WorkerOf(FrameworkElement cell) {
		for (var at = VisualTreeHelper.GetParent(cell); at is not null; at = VisualTreeHelper.GetParent(at)) {
			if (at is FrameworkElement { DataContext: OutputLine { WorkerPath: not null, IsWorkerOutput: false } heading }) {
				return heading;
			}
		}

		return null;
	}

	// The AI step whose versions a worker shows (the one that ran last).
	private static Workers.WorkerCommand? VersionedStep(Workers.WorkerFile file) {
		return file.Commands.Where(command => command.IsAi && command.LastRun is not null).OrderByDescending(command => command.LastRun).FirstOrDefault()
			?? file.Commands.FirstOrDefault(command => command.IsAi);
	}

	// Its versions: the latest run, and each earlier conversation - picking
	// one shows it under the worker's Output (the worker isn't changed).
	private void ShowWorkerVersions(OutputLine worker, FrameworkElement anchor) {
		Workers.WorkerFile file;

		try {
			file = Workers.WorkerFile.Load(worker.WorkerPath!);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			Host.Report($"Couldn't read {Path.GetFileNameWithoutExtension(worker.WorkerPath)}: {exception.Message}", isError: true);
			return;
		}

		// A worker with versions of its own: they're the list - picking one
		// switches the worker and all its sub-workers (WorkerVersions).
		if (file.Versions is { Count: > 0 }) {
			var own = new MenuFlyout();
			var current = Workers.WorkerVersions.Current(file);

			foreach (var version in Workers.WorkerVersions.List(file).Reverse()) {
				var item = new ToggleMenuFlyoutItem {
					Text = $"v{version.Number}  {version.Created.LocalDateTime:yyyy-MM-dd HH:mm}{(version.From is { } from ? "  · " + from : "")}",
					IsChecked = version.Number == current
				};

				var number = version.Number;
				var path = worker.WorkerPath!;

				item.Click += (_, _) => {
					if (number == current) {
						return;
					}

					try {
						Workers.WorkerVersions.Switch(path, number);
						Host.Report($"{Path.GetFileNameWithoutExtension(path)}: switched to v{number}, its sub-workers too.", isError: false);
					}
					catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
						Host.Report($"Couldn't switch: {exception.Message}", isError: true);
					}

					LoadWorkers();
					SyncShown();
				};

				own.Items.Add(item);
			}

			own.ShowAt(anchor);
			return;
		}

		if (VersionedStep(file) is not { } step) {
			return;
		}

		var output = workerRows.FirstOrDefault(row => row.IsWorkerOutput && ReferenceEquals(row.Command, worker));
		var menu = new MenuFlyout();

		void Add(string text, int? version) {
			var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = output?.ShownVersion == version };
			item.Click += (_, _) => ShowWorkerVersion(worker, output, version);
			menu.Items.Add(item);
		}

		Add($"v{step.ThreadNumber ?? 1} (current) - its latest run{(step.LastRun is { } ran ? $", {ran.LocalDateTime:yyyy-MM-dd HH:mm}" : "")}", null);

		foreach (var past in (step.PastThreads ?? []).OrderByDescending(past => past.Number)) {
			Add($"v{past.Number} - {(past.Started is { } started ? started.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "?")} to {past.Ended.LocalDateTime:yyyy-MM-dd HH:mm}", past.Number);
		}

		menu.ShowAt(anchor);
	}

	// A version's output under the worker's Output, opened.
	private void ShowWorkerVersion(OutputLine worker, OutputLine? output, int? version) {
		if (output is null) {
			return;
		}

		if (!output.Collapsed) {
			ToggleCollapsed(output);
		}

		DropWorkerOutput(output);
		output.ShownVersion = version;
		output.Text = version is { } number ? $"Output (v{number})" : "Output";

		if (worker.Collapsed) {
			ToggleCollapsed(worker);
		}

		ToggleCollapsed(output);
	}

	// An Output's rows go (they're read again when it's next opened).
	private void DropWorkerOutput(OutputLine output) {
		var rows = workerRows.Where(row => row.IsInside(output)).ToList();
		output.HasTldr = false;

		foreach (var row in rows) {
			workerRows.Remove(row);
			workerRowSet.Remove(row);
			allLines.Remove(row);
			lines.Remove(row);
		}

		output.Children = 0;
		output.Warnings = 0;
		output.Errors = 0;

		// Its cost too: read again, it was added again (an Output showed
		// every run's cost since the list was made, not its own).
		output.Cost = 0;
		output.Lazy = true;
		output.Empty = output.WorkerPath is not { } path || !HasWorkerLog(path);
	}

	// Whether a worker has written a log (without reading it).
	private static bool HasWorkerLog(string workerPath) {
		try {
			var log = new FileInfo(Workers.WorkerLog.PathOf(workerPath));
			return log.Exists && log.Length > 0;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
			return true;
		}
	}

	// A worker was saved, added or removed: the same workers in the same
	// order are updated in place (heading, counts; an Output that's been
	// read is read again when its last run changed); otherwise the list is
	// made afresh.
	private void RefreshWorkers() {
		var folder = SessionFolder();
		var headings = workerRows.Where(row => row.WorkerPath is not null && !row.IsWorkerOutput).ToList();
		var known = folder is null ? [] : WorkersInOrder(folder);
		var parents = known.ToDictionary(item => item.Path, item => item.Info.Parent, StringComparer.OrdinalIgnoreCase);

		// Same workers, and each still under the same parent: in place.
		var same = string.Equals(folder, workersFolder, StringComparison.OrdinalIgnoreCase)
			&& headings.Count == known.Count
			&& headings.All(heading => parents.TryGetValue(heading.WorkerPath!, out var parent)
				&& string.Equals(parent, heading.Command?.WorkerPath is { } above ? Path.GetFileName(above) : null, StringComparison.OrdinalIgnoreCase));

		if (!same) {
			LoadWorkers();
			SyncShown();
			return;
		}

		var relayout = false;

		foreach (var heading in headings) {
			if (Workers.WorkerFile.ReadSummary(heading.WorkerPath!) is not { } info) {
				continue;
			}

			heading.Text = WorkerHeading(WorkerLabel(heading.WorkerPath!), info.Disabled, heading.Depth, info.Summary);
			info.Summary.Stats = Workers.WorkerLog.StatsOf(heading.WorkerPath!, GapCap);
			ApplySummary(heading, info.Summary);
			workerInfos[heading] = (info.Disabled, info.Summary);
			relayout = true;

			if (workerRunsSeen.TryGetValue(heading.WorkerPath!, out var seen) && seen == info.Summary.LastRun) {
				continue;
			}

			workerRunsSeen[heading.WorkerPath!] = info.Summary.LastRun;

			// Its Output, if it's been read: read the new run (folded,
			// dropped, opened again if it was open). Not read yet: its
			// TL;DR button shows once it has a log.
			if (workerRows.FirstOrDefault(row => row.IsWorkerOutput && row.Command == heading) is not { } output) {
				continue;
			}

			if (output.Lazy) {
				output.Empty = !HasWorkerLog(heading.WorkerPath!);
				continue;
			}

			var wasOpen = !output.Collapsed;

			if (wasOpen) {
				ToggleCollapsed(output);
			}

			DropWorkerOutput(output);

			if (wasOpen) {
				ToggleCollapsed(output);
			}
		}

		if (relayout) {
			LayoutWorkerCells();
		}

		if (Filtering) {
			ShowMatching(keepAtEnd: false);
		}
	}

	// --- the worker list's columns ---------------------------------------------------

	private const string LedgerText = "[wrk] workers";

	private readonly Dictionary<OutputLine, (bool Disabled, Workers.WorkerSummary Summary)> workerInfos = new(ReferenceEqualityComparer.Instance);
	private OutputLine? workerLedger;

	// Under the ledger: the [wrk] group's sum row - every worker's totals in
	// the columns; it holds the workers, so folding it hides them all.
	// Folded is remembered (openWorkers, SumClosedKey).
	private OutputLine? workerSum;
	private const string SumClosedKey = "[wrk]|closed";

	// The table's last line: a + that makes a new worker.
	private OutputLine? workerAdd;

	// Rows made again, not made new. Whenever the set of workers changes (one added, removed, renamed, moved) the
	// list is made again (LoadWorkerRows); a row that stands for the same thing - the same worker's heading,
	// prompt, settings, Output (and the lines under an Output whose log didn't change), the ledger, the sum
	// and the + line - is handed back as the same object. The output list keeps its container for it (its place, what is
	// picked, how far a line has slid) and only the rows that really changed are drawn again (SyncShown puts them in
	// the list one by one). Not across a change of look (a theme or font: the colours are in the rows, so every
	// one is made new).
	private readonly record struct LookToken(Brush Background, Brush Accent, Brush Text, Brush Muted, FontFamily Font, double Size);

	private LookToken? rowsMadeFor;
	private LookToken? systemMadeFor;

	// What the last LoadWorkerRows did (for the debug snapshot): rows handed back, rows made new.
	private int rowsKept;
	private int rowsNew;

	private LookToken CurrentLook() {
		var theme = Host.Theme;
		return new LookToken(theme.Background, theme.Accent, theme.Text, theme.Muted, font, fontSize);
	}

	// What a worker row stands for (null for the lines under an Output, which come and go with its log).
	private string? KeptKey(OutputLine row) {
		if (ReferenceEquals(row, workerLedger)) {
			return "ledger";
		}

		if (ReferenceEquals(row, workerSum)) {
			return "sum";
		}

		if (ReferenceEquals(row, workerAdd)) {
			return "add";
		}

		if (row.IsTldr) {
			return null;
		}

		if (row.PromptWorker is { } prompted) {
			return "p|" + prompted;
		}

		if (row.SettingsWorker is { } configured) {
			return "s|" + configured;
		}

		if (row.WorkerPath is not { } worker) {
			return null;
		}

		return row.IsWorkerOutput ? "o|" + worker : row.ResponseKey is null ? "h|" + worker : null;
	}

	// How the [wrk] table looks (its header line, shading, grips): the standard TableLook with this group's tint
	// over it - GroupLooks, "wrk". Made again with the rows (a new theme, a changed state).
	private TableLook? workersLook;

	private TableLook WorkersLook => workersLook ??= GroupLooks.For(Host, "wrk");

	// Column widths set by dragging the ledger's grips (column -> width), kept
	// for every command window; a column without one fits its widest value.
	// Which workers (and worker Outputs, "path|output") are open, kept for
	// every command window, so the list opens the same after a panels reload
	// or a restart. Workers are kept by their full path.
	private const string OpenWorkersKey = "command.openWorkers";

	internal sealed class OpenWorkersState {
		public List<string> Open { get; set; } = [];
	}

	private HashSet<string>? openWorkerSet;

	private HashSet<string> openWorkers => openWorkerSet ??= new(Host.LoadState<OpenWorkersState>(OpenWorkersKey).Open ?? [], StringComparer.OrdinalIgnoreCase);

	private void SaveOpenWorkers() {
		Host.SaveState(OpenWorkersKey, new OpenWorkersState { Open = openWorkers.Order(StringComparer.OrdinalIgnoreCase).ToList() });
	}

	// TL;DR rows opened or closed by hand ("tldr:<output's key>|line",
	// "|errors", "|err<n>", "|full" -> open), for every command window. At
	// most MaxRemembered: the oldest go first.
	private const string TldrOpenKey = "command.tldrOpen";
	private const int MaxRemembered = 2000;

	internal sealed class TldrOpenState {
		public Dictionary<string, bool> Open { get; set; } = [];
	}

	private TldrOpenState? tldrOpen;

	private TldrOpenState TldrOpen => tldrOpen ??= Host.LoadState<TldrOpenState>(TldrOpenKey);

	// Open as it was left, else the default.
	private bool IsOpen(string key, bool otherwise) {
		return TldrOpen.Open.TryGetValue(key, out var open) ? open : otherwise;
	}

	private void RememberOpen(string key, bool open) {
		var all = TldrOpen.Open;
		all.Remove(key);
		all[key] = open;

		foreach (var old in all.Keys.Take(Math.Max(0, all.Count - MaxRemembered)).ToList()) {
			all.Remove(old);
		}

		Host.SaveState(TldrOpenKey, TldrOpen);
	}

	private const string ColumnWidthsKey = "command.workerColumns";

	// Dragged widths by column: the column's number as text (a JSON object's keys are text either way, so what
	// was saved as numbers reads back the same), as TableColumns keeps them.
	internal sealed class ColumnWidthsState {
		public Dictionary<string, double> Widths { get; set; } = [];

		// The names column (the worker names, before the columns above) as dragged; null: automatic - as wide as the
		// longest name, as far as the panel has room.
		public double? Names { get; set; }
	}

	// The workers table's columns and their sizing (Shared\TableView.cs: the same grips as every TableView): its own
	// width per column is measured in LayoutWorkerCells, dragged widths live in ColumnWidths.Widths.
	private readonly TableColumns workerColumnSet = new();

	private ColumnWidthsState? columnWidths;

	private ColumnWidthsState ColumnWidths => columnWidths ??= Host.LoadState<ColumnWidthsState>(ColumnWidthsKey);

	// Dragging a column's grip: which column, from where, how wide it was.
	private int? dragColumn;
	private double dragFromX;
	private double dragFromWidth;

	// The names column (the worker names, left of the columns) is dragged by the ledger's first grip: it counts as column -1.
	private const int NamesColumn = -1;

	private void HookColumnDrag() {
		int? GripAt(object source) {
			for (var at = source as DependencyObject; at is not null and not ListViewItem; at = VisualTreeHelper.GetParent(at)) {
				if (at is FrameworkElement { Tag: "colgrip", DataContext: OutputCell cell }) {
					return cell.Column;
				}

				if (at is FrameworkElement { Tag: "namegrip" }) {
					return NamesColumn;
				}
			}

			return null;
		}

		output.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) => {
			if (GripAt(e.OriginalSource) is not { } pressed || !e.GetCurrentPoint(output).Properties.IsLeftButtonPressed) {
				return;
			}

			dragColumn = pressed;
			dragFromX = e.GetCurrentPoint(output).Position.X;
			dragFromWidth = pressed == NamesColumn ? columnsAt.Cells : workerColumnSet.WidthOf(pressed);
			output.CapturePointer(e.Pointer);
			e.Handled = true;
		}), handledEventsToo: true);

		output.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) => {
			if (dragColumn is not { } column) {
				return;
			}

			// The columns start at the left and a grip is at a column's right edge: dragging it right widens the
			// column (the ones to its right move right), left narrows it (they move left).
			var moved = e.GetCurrentPoint(output).Position.X - dragFromX;

			if (column == NamesColumn) {
				// The names: only where the columns start changes (they and what they cover move; nothing is made again).
				ColumnWidths.Names = Math.Round(Math.Max(MinNameColumn, dragFromWidth + moved));
				PlaceColumns();
			}
			else {
				workerColumnSet.Resize(column, dragFromWidth + moved);
				LayoutWorkerCells();
			}

			e.Handled = true;
		}), handledEventsToo: true);

		void EndDrag(PointerRoutedEventArgs e) {
			if (dragColumn is null) {
				return;
			}

			dragColumn = null;
			output.ReleasePointerCapture(e.Pointer);
			Host.SaveState(ColumnWidthsKey, ColumnWidths);
		}

		output.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) => EndDrag(e)), handledEventsToo: true);
		output.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, e) => EndDrag(e)), handledEventsToo: true);

		// Double-click a grip: that column fits its widest value again; again, it closes to a sliver; again, it opens
		// (as in every TableView).
		output.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, e) => {
			if (GripAt(e.OriginalSource) is { } grip) {
				if (grip == NamesColumn) {
					// The names: back to automatic - as wide as the longest name, as far as the panel has room.
					ColumnWidths.Names = null;
					columnsStart = null;
				}
				else {
					workerColumnSet.FitOrClose(grip);
				}

				Host.SaveState(ColumnWidthsKey, ColumnWidths);
				LayoutWorkerCells();
				e.Handled = true;
			}
		}), handledEventsToo: true);
	}

	// The columns at the right of each worker: its label in the ledger (cut
	// to the column's width), what it means (the ledger's hover tip), and
	// each worker's value and tip.
	private static readonly (string Label, string Meaning, Func<(bool Disabled, Workers.WorkerSummary Summary), string> Value, Func<(bool Disabled, Workers.WorkerSummary Summary), string> Tip)[] WorkerColumns = [
		("Version", "Version: the worker's own version once it has versions (New / Fork in the Worker window - every step and sub-worker together); before that, the conversation version of its AI step that ran last. - when it has none yet.",
			info => info.Summary.Version is { } version ? $"v{version} ▾" : "-",
			info => info.Summary.Version is not { } version ? "No AI step has run yet"
				: info.Summary.OwnVersion ? $"The worker's version {version} - click to switch it (and its sub-workers) to another"
				: $"Version {version} of its last-run AI step - click for its other versions"),
		("Last run", "Last run: when any of its commands last ran.",
			info => info.Summary.LastRun is { } ran ? ran.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "never",
			info => info.Summary.LastRun is { } ran ? $"Last ran {ran.LocalDateTime:dddd yyyy-MM-dd HH:mm:ss}" : "Never run"),
		("State", "State: on, or off (turned off with the eye: it won't run).",
			info => info.Disabled ? "off" : "on",
			info => info.Disabled ? "Turned off: it won't run, not even from another worker" : "On"),
		("Errors", "Errors: how many of its commands failed the last time they ran.",
			info => info.Summary.Errors.ToString("N0"),
			info => $"{info.Summary.Errors:N0} command{(info.Summary.Errors == 1 ? "" : "s")} failed last time"),
		("To do", "To do: TODO steps its AI steps left open.",
			info => info.Summary.Todos.ToString("N0"),
			info => $"{info.Summary.Todos:N0} open TODO step{(info.Summary.Todos == 1 ? "" : "s")}"),
		("Questions", "Questions: questions its AI steps asked that wait on your answer.",
			info => info.Summary.Questions.ToString("N0"),
			info => $"{info.Summary.Questions:N0} unanswered question{(info.Summary.Questions == 1 ? "" : "s")}"),
		("Cost", "Cost: what all its runs' AI requests cost (its log's usage lines added up; runs of its sub-workers from it included).",
			info => info.Summary.Cost is decimal spent and > 0 ? AiCost.Money(spent) : "-",
			info => info.Summary.Cost is decimal spent and > 0 ? $"Its runs' AI requests cost {AiCost.Money(spent)} in all" : "No AI request cost yet"),
		("Time", "Time: spent on its runs - each run's own time plus half of the gap before and after it (a gap longer than the gear's limit is a break; sleep mode never counts). Runs from before start times were kept count only their gaps.",
			info => info.Summary.Stats is { Time: var time } && time > TimeSpan.Zero ? WorkTime.Format(time) : "-",
			info => info.Summary.Stats is { Time: var time } && time > TimeSpan.Zero ? $"{WorkTime.Format(time)} spent on its runs (its own time plus half of each gap around them)" : "No time counted yet")
	];

	// The sum row's values, by column (as WorkerColumns): the latest run, how
	// many are on, the errors / TODOs / questions added up, and cost and time
	// of the runs each started (a sub-worker's run from its parent is in the
	// parent's - counted once, as under the output).
	private (string Text, string Tip)[] SumValues() {
		var infos = workerInfos.Values.ToList();
		var stats = infos.Select(info => info.Summary.Stats).OfType<Workers.WorkerLog.WorkerStats>().ToList();
		var last = infos.Max(info => info.Summary.LastRun);
		var on = infos.Count(info => !info.Disabled);
		var errors = infos.Sum(info => info.Summary.Errors);
		var todos = infos.Sum(info => info.Summary.Todos);
		var questions = infos.Sum(info => info.Summary.Questions);
		var cost = stats.Sum(worker => worker.DirectCost);
		var time = stats.Aggregate(TimeSpan.Zero, (sum, worker) => sum + worker.DirectTime);

		return [
			("", "All workers"),
			(last is { } ran ? ran.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "never", last is { } at ? $"The latest run of any of them: {at.LocalDateTime:dddd yyyy-MM-dd HH:mm:ss}" : "None has run"),
			($"{on}/{infos.Count}", $"{on} of {infos.Count} on"),
			(errors.ToString("N0"), $"{errors:N0} command{(errors == 1 ? "" : "s")} failed last time, in all"),
			(todos.ToString("N0"), $"{todos:N0} open TODO step{(todos == 1 ? "" : "s")} in all"),
			(questions.ToString("N0"), $"{questions:N0} unanswered question{(questions == 1 ? "" : "s")} in all"),
			(cost > 0 ? AiCost.Money(cost) : "-", $"What all their runs' AI requests cost ({AiCost.Money(cost)}) - each run once"),
			(time > TimeSpan.Zero ? WorkTime.Format(time) : "-", $"Time spent on all their runs ({WorkTime.Format(time)}) - each run once")
		];
	}

	// Every worker's columns, and the ledger's: each column as wide as its
	// widest value (the ledger's labels are cut to that), cells shaded in a
	// checkerboard so each column's and row's edges show.
	private void LayoutWorkerCells() {
		var theme = Host.Theme;
		var headings = workerRows.Where(workerInfos.ContainsKey).ToList();

		var values = headings.Select(heading => WorkerColumns.Select(column => column.Value(workerInfos[heading])).ToArray()).ToList();
		var sums = SumValues();
		var widths = Enumerable.Range(0, WorkerColumns.Length).Select(column => Math.Max(Math.Max(1, values.Count == 0 ? 1 : values.Max(row => row[column].Length)), sums[column].Text.Length)).ToArray();

		// Cost and Time are also the commands' (and Outputs') cost and time
		// slots: wide enough for theirs too, so they line up.
		widths[CostColumn] = Math.Max(widths[CostColumn], slotChars.Cost);
		widths[TimeColumn] = Math.Max(widths[TimeColumn], slotChars.Time);

		measurer.FontFamily = font;
		measurer.FontSize = fontSize;
		measurer.FontWeight = FontWeights.Normal;
		measurer.Text = new string('0', 20);
		measurer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
		var charWidth = measurer.DesiredSize.Width > 0 ? measurer.DesiredSize.Width / 20 : fontSize * 0.6;

		// The same shading as every TableView (Shared\TableView.cs), in this group's look (Shared\GroupLooks.cs).
		var look = WorkersLook;
		Brush Shade(int row, int column) => look.Shade(row, column);

		// Each column is as wide as its widest value, or as it was dragged to (TableColumns, shared with TableView).
		workerColumnSet.Widths = ColumnWidths.Widths;

		workerColumnSet.Set(WorkerColumns.Select((column, index) => new TableColumn {
			Key = index.ToString(),
			Header = column.Label,
			Tip = column.Meaning,
			Right = true,
			Width = Math.Ceiling(widths[index] * charWidth) + 12
		}));

		double Width(int column) => workerColumnSet.WidthOf(column);

		slotWidths = (Width(CostColumn), Width(TimeColumn));
		slotLaidOut = slotChars;

		// Where the columns start: after the longest worker name (the ledger's and the sum row's too), and how much
		// room they take, for PlaceColumns.
		var nameEnd = 0.0;

		foreach (var named in workerRows.Where(candidate => (candidate.WorkerPath is not null && !candidate.IsWorkerOutput) || ReferenceEquals(candidate, workerLedger) || ReferenceEquals(candidate, workerSum))) {
			// A worker counts by its file name, not its label (a sub-worker's label is its whole step, which may be
			// far longer): the automatic width is what the names always were, and a wider column shows more of a label.
			var chars = named.WorkerPath is { } worker ? TerminalGroups.WorkerPrefix.Length + ListName(worker).Length : named.Text.Length;
			nameEnd = Math.Max(nameEnd, 8 + named.Depth * 18 + 24 + chars * charWidth);
		}

		columnsNameEnd = nameEnd + 16;
		columnsTotal = Enumerable.Range(0, WorkerColumns.Length).Sum(Width);
		columnsBeforeCost = Enumerable.Range(0, CostColumn).Sum(Width);

		if (headings.Count == 0) {
			UpdateTimes();
			PlaceColumns();
			return;
		}

		// A label shows as much of itself as its column has room for (at least its widest value's length).
		string Label(string label, int column) {
			var room = Math.Max(1, (int)Math.Floor((Width(column) - 12) / charWidth));
			return label.Length <= room ? label : label[..room];
		}

		if (workerLedger is { } ledger) {
			ledger.Cells = WorkerColumns
				.Select((column, index) => new OutputCell(
					Label(column.Label, index),
					Width(index), look.Header, look.HeaderText, font, fontSize,
					column.Meaning + " (Drag the grey line to resize; double-click it to fit the column, again to close it.)", index, IsLedger: true, GripBrush: look.Grip))
				.ToList();
		}

		// The sum row: every worker's totals, in the same columns.
		if (workerSum is { } sumRow) {
			sumRow.Cells = sums
				.Select((sum, index) => new OutputCell(sum.Text, Width(index), Shade(1, index),
					sum.Text is "" or "0" or "-" ? theme.Muted : index == 3 ? theme.Danger : theme.Text, font, fontSize, sum.Tip, index))
				.ToList();
		}

		// Rows take turns by what's shown (a folded worker's sub-workers don't count).
		var shown = workerSum is null ? 0 : 1;

		for (var row = 0; row < headings.Count; row++) {
			var info = workerInfos[headings[row]];
			var rowIndex = headings[row].AllOpen ? ++shown : shown;

			headings[row].Cells = WorkerColumns
				.Select((column, index) => {
					var text = values[row][index];
					var quiet = text is "0" or "-" or "never" or "on";
					var foreground = index == 2 && info.Disabled ? theme.Danger
						: quiet ? theme.Muted
						: index == 3 ? theme.Danger
						: theme.Text;

					return new OutputCell(text, Width(index), Shade(rowIndex, index), foreground, font, fontSize, column.Tip(info), index);
				})
				.ToList();
		}

		// The add line at the end: the cells take their turn too, with nothing in them.
		if (workerAdd is { } addLine) {
			var addIndex = addLine.AllOpen ? ++shown : shown;

			addLine.Cells = WorkerColumns
				.Select((column, index) => new OutputCell("", Width(index), Shade(addIndex, index), theme.Muted, font, fontSize, "Add a worker to this folder: a new, empty one, opened in the Worker window", index))
				.ToList();
		}

		// The workers' totals under the output follow them.
		UpdateTimes();
		PlaceColumns();
	}

	// --- where the columns sit ------------------------------------------------------------

	// The workers table's columns start at the left, after the longest worker name, and run to the right:
	// make a column narrower and the ones to its right move in after it. (They used to sit at the panel's
	// right edge, so the ones to its left moved.) Cells, the cost / time slots of command rows and the ERR
	// room all follow the same starts, so they line up on every row. In a panel too narrow for the names and
	// the table both, the table keeps its room and covers the ends of the longest names, never starting
	// under MinNames - and what still doesn't fit (the table past the panel's right edge) scrolls sideways,
	// like a database table's: the whole sheet together (sheetOffset, up to sheetMax), by the bar under the
	// output (SheetScroll), Shift+wheel, a tilt wheel or dragging a row.
	private const double MinNames = 160;

	// The narrowest a dragged names column gets (the fold arrow and a few letters).
	private const double MinNameColumn = 56;
	private double columnsNameEnd = 300;
	private double columnsTotal;
	private double columnsBeforeCost;

	// Where the table starts is worked out when the panel's width or the names change - to fit the table as it is
	// then - and kept after that, so making a column narrower (or wider, or closing it) moves the columns to its
	// right and never the ones to its left, not even when the rows are made again.
	private double? columnsStart;
	private (double Width, double Names) columnsStartKey;
	private (double Cells, double Slots, double Err) columnsAt = (300, 600, 700);

	// How far the workers table is scrolled sideways, how far it can be, and how wide the rows' room is.
	private double sheetOffset;
	private double sheetMax;
	private double sheetView;
	private ScrollBar? sheetBar;
	private bool settingSheetBar;

	private void PlaceColumns() {
		var errorRoom = Math.Ceiling(fontSize * 0.6 * 7 + 16);

		// What a row can show: the output's width less its paddings and the list's scrollbar.
		sheetView = Math.Max(0, output.ActualWidth - 40);
		var key = (Math.Round(output.ActualWidth), Math.Round(columnsNameEnd));

		if (ColumnWidths.Names is { } dragged) {
			// The names column was dragged to a width: it stays that wide (whatever the panel's, the table scrolls).
			columnsStart = Math.Max(MinNameColumn, dragged);
			columnsStartKey = key;
		}
		else if (columnsStart is null || columnsStartKey != key) {
			var start = columnsNameEnd;

			if (output.ActualWidth > 0 && columnsTotal > 0) {
				start = Math.Min(start, sheetView - columnsTotal - errorRoom);
			}

			columnsStart = Math.Max(MinNames, start);
			columnsStartKey = key;
		}

		var cells = columnsStart.Value;
		columnsAt = (cells, cells + columnsBeforeCost, cells + columnsTotal);

		// The table past the right edge: the sheet scrolls by as much as that.
		sheetMax = output.ActualWidth > 0 && columnsTotal > 0 ? Math.Max(0, Math.Ceiling(columnsAt.Err + errorRoom - sheetView)) : 0;
		sheetOffset = Math.Clamp(sheetOffset, 0, sheetMax);
		OutputLine.RememberColumns(columnsAt.Cells, columnsAt.Slots, columnsAt.Err, sheetMax);

		// The sheet's rows move as scrolled; any other row's slots and ERR room stay at the panel's right edge.
		foreach (var row in allLines) {
			var inSheet = InSheet(row);
			row.PlaceColumns(columnsAt.Cells, columnsAt.Slots, columnsAt.Err, inSheet ? sheetOffset : sheetMax, inSheet);
		}

		ShowSheetBar();
		UpdatePromptWidths();
	}

	// The bar under the output (a template part, SheetScroll): only while the table is wider than the panel.
	private void ShowSheetBar() {
		if (sheetBar is null) {
			return;
		}

		// Only while there is a table to scroll: folded ([wrk] closed), it isn't shown.
		var show = sheetMax > 0 && workerSum is { Collapsed: false };
		sheetBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

		if (!show) {
			return;
		}

		settingSheetBar = true;

		try {
			sheetBar.Minimum = 0;
			sheetBar.Maximum = sheetMax;
			sheetBar.ViewportSize = Math.Max(1, sheetView);
			sheetBar.SmallChange = 48;
			sheetBar.LargeChange = Math.Max(48, sheetView * 0.8);
			sheetBar.Value = sheetOffset;
		}
		finally {
			settingSheetBar = false;
		}
	}

	// Scrolls the workers table (the bar, the wheel, a drag): the rows in the sheet move, nothing is made again.
	private void ScrollSheetTo(double offset) {
		var to = Math.Clamp(offset, 0, sheetMax);

		if (Math.Abs(to - sheetOffset) < 0.5) {
			return;
		}

		sheetOffset = to;

		foreach (var row in workerRowSet) {
			if (InSheet(row)) {
				row.PlaceColumns(columnsAt.Cells, columnsAt.Slots, columnsAt.Err, sheetOffset, inSheet: true);
			}
		}

		ShowSheetBar();
	}

	// The workers table's rows: the worker list's, and what is under them (not the [svc] and [app] groups, which
	// share the list but are tables of their own).
	private bool InSheet(OutputLine row) => workerRowSet.Contains(row) && !systemRowSet.Contains(row);

	// A row of the sheet, when the table has room to scroll: the wheel and a drag move the sheet, not the row's text.
	private bool CanScrollSheet(Grid row) => sheetMax > 0 && row.DataContext is OutputLine line && InSheet(line);

	// --- look ----------------------------------------------------------------

	private void ApplyLook() {
		var theme = Host.Theme;
		font = new FontFamily(theme.MonoFont);
		fontSize = session?.OutputFontSize ?? 13;

		View.RequestedTheme = theme.ElementTheme;
		headerBar.Background = theme.Surface;
		inputBar.Background = theme.Surface;
		output.Background = theme.Background;
		headerText.Foreground = theme.Muted;
		searchCount.Foreground = theme.Muted;
		prompt.Foreground = theme.Accent;

		foreach (var text in new[] { prompt, ghost, measurer }) {
			text.FontFamily = font;
			text.FontSize = fontSize;
		}

		input.FontFamily = font;
		input.FontSize = fontSize;
		ghostTyped.Foreground = theme.Transparent;
		ghostRest.Foreground = theme.Muted;
	}

	// The rows for the next line from the window - one per line of its
	// text - under the command before it. Output before any command (the
	// Shell and Core starting) goes under the start-up entry, which is
	// made first, collapsed until you open it.
	private IEnumerable<OutputLine> MakeLines(CommandLine line) {
		var theme = Host.Theme;
		var isCommand = line.Kind == CommandLineKind.Echo;

		if (!isCommand && currentCommand is null) {
			var startUp = Row(startSource, startSource.Text, theme.Accent, FontWeights.SemiBold, owner: null);
			startUp.Collapsed = collapsed.Contains(startSource);
			currentCommand = startUp;
			yield return startUp;
		}

		var brush = line.Kind switch {
			CommandLineKind.Error => theme.Danger,
			CommandLineKind.Echo => theme.Accent,
			CommandLineKind.Notice => theme.Muted,
			_ => theme.Text
		};

		if (isCommand) {
			// A worker run's output (terminal.group): folded when first shown;
			// after that it stays however you leave it.
			if (TerminalGroups.IsAutoFolded(line.Text) && autoFolded.Add(line)) {
				collapsed.Add(line);
			}

			var command = Row(line, line.Text, brush, FontWeights.SemiBold, owner: null);
			command.Collapsed = collapsed.Contains(line);
			currentCommand = command;
			yield return command;
			yield break;
		}

		foreach (var text in line.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')) {
			var row = Row(line, text, brush, FontWeights.Normal, currentCommand);
			Count(row, +1);
			yield return row;
		}
	}

	private OutputLine Row(CommandLine source, string text, Brush brush, Windows.UI.Text.FontWeight weight, OutputLine? owner) {
		return new OutputLine(source, text, brush, weight, font, fontSize, owner, Severity.Of(text, source.Kind)) {
			Backdrop = source.Kind == CommandLineKind.Echo ? Host.Theme.Background : null
		};
	}

	// A row under a command added (+1) or dropped (-1): its command's counts.
	private static void Count(OutputLine row, int by) {
		if (row.Command is not { } command) {
			return;
		}

		command.Children += by;

		// A worker heading's counts are the worker's own (its summary).
		if (command.FixedCounts) {
			return;
		}

		if (row.Severity == Severity.Error) {
			command.Errors += by;
		} else if (row.Severity == Severity.Warning) {
			command.Warnings += by;
		}

		// An AI request's usage line: what it cost goes on the command.
		if (AiCost.Of(row.Text) is { } spent) {
			command.Cost += by * spent;
		}
	}

	// Searching with only the matching lines shown (H off).
	private bool Filtering => search.Length > 0 && highlightOnly.IsChecked != true;

	// Shown: while filtering, every match (collapsed or not); otherwise
	// every line but those under a collapsed command.
	private bool Visible(OutputLine line) {
		return Filtering ? Matches(line.Text) : line.AllOpen;
	}

	// ▾ / ▸ after a command: hide or show the output under it, in place (the
	// list stays where it's scrolled to).
	private void ToggleCollapsed(OutputLine command) {
		command.Collapsed = !command.Collapsed;

		if (command.Collapsed) {
			collapsed.Add(command.Source);
		} else {
			collapsed.Remove(command.Source);
		}

		// A worker (or its Output) in the list: remembered open, and its
		// output read the first time Output is opened.
		if (command.WorkerPath is { } workerPath) {
			var key = OpenKey(command);

			var changed = command.Collapsed ? openWorkers.Remove(key) : openWorkers.Add(key);

			if (changed) {
				SaveOpenWorkers();
			}

			if (!command.Collapsed) {
				LoadWorkerOutputIfNeeded(command);
			}

			// Which workers show changed: their shading takes turns again.
			if (!command.IsWorkerOutput) {
				LayoutWorkerCells();
			}
		}

		// A TL;DR's row: remembered open or closed.
		if (command.StateKey is { } stateKey) {
			RememberOpen(stateKey, !command.Collapsed);
		}

		// The [wrk] sum row: folded is remembered (open is the default).
		if (ReferenceEquals(command, workerSum)) {
			if (command.Collapsed ? openWorkers.Add(SumClosedKey) : openWorkers.Remove(SumClosedKey)) {
				SaveOpenWorkers();
			}

			LayoutWorkerCells();
		}

		// While filtering, collapsing doesn't hide matches: nothing moves.
		if (Filtering || lines.IndexOf(command) is not (>= 0 and var at)) {
			return;
		}

		// Everything inside it (groups can hold groups: a worker's sub-workers
		// and Output) goes, or comes back where nothing it's in is folded.
		if (command.Collapsed) {
			while (at + 1 < lines.Count && lines[at + 1].IsInside(command)) {
				lines.RemoveAt(at + 1);
			}
		} else {
			var start = allLines.IndexOf(command);

			for (var index = start + 1; index < allLines.Count && allLines[index].IsInside(command); index++) {
				if (allLines[index].AllOpen) {
					lines.Insert(++at, allLines[index]);
				}
			}
		}

		UpdateSearchCount();
	}

	private void ShowState() {
		if (session is null) {
			return;
		}

		headerText.Text = session.Header;
		prompt.Text = session.Prompt;
		restartButton.Visibility = session.CanRestart ? Visibility.Visible : Visibility.Collapsed;

		// Another folder (/cd): its workers.
		if (!string.Equals(SessionFolder(), workersFolder, StringComparison.OrdinalIgnoreCase)) {
			LoadWorkers();
			ShowMatching();
		}
	}

	// --- header: search, copy, restart, views ------------------------------------

	private void HookHeader() {
		searchBox.TextChanged += (_, _) => {
			if (searchBox.Text != search) {
				search = searchBox.Text;
				ShowMatching();
			}
		};

		searchBox.KeyDown += (_, e) => {
			if (e.Key == VirtualKey.Escape && searchBox.Text.Length > 0) {
				searchBox.Text = "";
				e.Handled = true;
			} else if (e.Key == VirtualKey.Enter) {
				GoToMatch(forward: !KeyDown(VirtualKey.Shift));
				e.Handled = true;
			}
		};

		matchCase.Click += (_, _) => {
			if (search.Length > 0) {
				ShowMatching();
			}
		};

		highlightOnly.Click += (_, _) => {
			if (search.Length > 0) {
				// Keep the picked line in sight across the switch.
				var picked = output.SelectedItem as OutputLine;
				ShowMatching(keepAtEnd: picked is null);

				if (picked is not null && lines.Contains(picked)) {
					output.SelectedItem = picked;
					output.ScrollIntoView(picked);
				}
			}
		};

		previousMatch.Click += (_, _) => GoToMatch(forward: false);
		nextMatch.Click += (_, _) => GoToMatch(forward: true);

		copyButton.Click += (_, _) => CopyAllAsync().Forget(Host, "Copying output");
		restartButton.Click += (_, _) => session?.Restart();
		viewsButton.Click += (_, _) => ShowViewsMenu();

		if (OptionalPart<Button>("AddButton") is { } addButton) {
			addButton.Click += (_, _) => ShowAddMenu(addButton);
		}
	}

	// The + beside the input: Commands, Workers, Services, Utilities. Only
	// Workers > Create worker does anything yet.
	private void ShowAddMenu(FrameworkElement anchor) {
		var menu = new MenuFlyout();

		foreach (var name in (string[])["Commands", "Services", "Utilities"]) {
			menu.Items.Add(new MenuFlyoutItem { Text = name, IsEnabled = false });
		}

		var workers = new MenuFlyoutSubItem { Text = "Workers" };
		var create = new MenuFlyoutItem { Text = "Create worker" };
		ToolTipService.SetToolTip(create, "A new, empty worker (.wrk) in this window's folder, opened in the Worker window - like + in the Workers list.");
		create.Click += (_, _) => CreateWorker();
		workers.Items.Add(create);
		menu.Items.Insert(1, workers);
		menu.ShowAt(anchor);
	}

	private DateTime lastWorkerAdded = DateTime.MinValue;

	// As the Workers list's +: a new worker in this window's folder, picked and opened.
	private void CreateWorker() {
		if (SessionFolder() is not { } folder) {
			Host.Report("This window has no folder yet, so there's nowhere to make a worker.", isError: true);
			return;
		}

		try {
			var path = Workers.WorkerFile.CreateIn(folder);
			Workers.WorkerOrder.AppendLast(Host, path);
			Host.Shared.Post(Workers.WorkerKeys.Selected, path);
			Host.ShowPanel("worker");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't create a worker in {folder}: {exception.Message}", isError: true);
		}
	}

	// The worker a line belongs to: its own heading, or the one above it (its prompt, its Output, a
	// response, a line of its output). Null for the terminal's own lines.
	private static string? OwningWorkerPath(OutputLine? line) {
		for (var at = line; at is not null; at = at.Command) {
			if (at.WorkerPath is { } path) {
				return path;
			}
		}

		return null;
	}

	// A worker's whole output - every run, its sub-workers' too, the AI's answers in them - onto the
	// clipboard; or, when it's long (Terminal settings: Long copies), into a .txt in Alexander's clipboard
	// folder with its path copied.
	private async Task CopyWorkerOutputAsync(string workerPath) {
		var name = Path.GetFileNameWithoutExtension(workerPath);
		var subs = Workers.WorkerTree.WithSubWorkers(workerPath).Count - 1;
		var text = await Task.Run(() => Workers.WorkerTree.AllOutput(workerPath));
		var file = ClipboardFile.Copy(Host, text, $"output of {name}", CopyLimit);
		var what = $"the output of {name}{(subs > 0 ? $" and {subs} sub-worker{(subs == 1 ? "" : "s")}" : "")}";

		Host.Report(file is null
			? $"Copied {what}"
			: $"{what}: {text.Length:N0} characters, saved to {file} (its path is copied)", isError: false);
	}

	private async Task CopyAllAsync() {
		var text = string.Join(Environment.NewLine, session?.Lines.Select(line => line.Text) ?? []);
		var mine = ++copyFeedback;

		if (text.Length == 0) {
			copyButton.Content = "Nothing to copy";
		} else {
			var file = ClipboardFile.Copy(Host, text, "terminal output", CopyLimit);
			copyButton.Content = file is null ? "Copied ✓" : "Saved as .txt ✓";

			if (file is not null) {
				Host.Report($"The output is {text.Length:N0} characters - saved to {file} (its path is copied)", isError: false);
			}
		}

		await Task.Delay(1500);

		if (mine == copyFeedback) {
			copyButton.Content = "Copy";
		}
	}

	private void ShowViewsMenu() {
		var menu = new MenuFlyout();
		var views = session?.Views ?? [];

		if (views.Count == 0) {
			menu.Items.Add(new MenuFlyoutItem {
				Text = session?.IsReady == true ? "No service views" : "Waiting for the Shell…",
				IsEnabled = false
			});
		}

		foreach (var view in views) {
			var item = new MenuFlyoutItem { Text = view.Title };
			ToolTipService.SetToolTip(item, view.Description);
			item.Click += (_, _) => session?.OpenView(view.Id);
			menu.Items.Add(item);
		}

		menu.ShowAt(viewsButton);
	}

	// --- the tab bar: settings (the gear) and refresh ------------------------------

	private const string AutoShowErrorsKey = "autoShowErrors";

	private const string GapLimitKey = "gapLimit";

	public override PanelSettingsPage? SettingsPage { get; } = new("Terminal", PanelIcon.Gear, [
		new PanelSetting(AutoShowErrorsKey, "Auto show errors", "on", [
			new PanelSettingChoice("on", "On", "A TL;DR's Errors open by themselves"),
			new PanelSettingChoice("off", "Off", "They stay closed until you click them")
		], "In a TL;DR, its Errors (n). One you opened or closed by hand stays as you left it."),
		new PanelSetting(GapLimitKey, "Time between steps", "30", [
			new PanelSettingChoice("10", "Up to 10 minutes"),
			new PanelSettingChoice("30", "Up to 30 minutes"),
			new PanelSettingChoice("60", "Up to an hour"),
			new PanelSettingChoice("all", "All of it", "Every gap counts, however long")
		], "Half the time between two commands (or two runs of a worker) counts for each. A longer gap is a break. Sleep mode (top right of the window) never counts."),
		new PanelSetting(ClaudeAppKey, "Claude app", "on", [
			new PanelSettingChoice("on", "Use its window when it's open", "AI steps and TL;DRs are pasted into the chat showing in the Claude app, and its reply is read back - no API request"),
			new PanelSettingChoice("off", "Always the API", "The Claude app is left alone")
		], "For every window: workers' AI steps and TL;DRs. It takes the Claude window to the front only to paste and press Enter, then gives the front back to the window you were in and lets Claude answer behind it (a minimized window is put back, without the focus: it has to stay drawn). If the chat shows no sign of life, or a long reply has to be scrolled to be read, Claude comes forward again until it's read. The answer shows here once Claude has finished."),
		new PanelSetting(CopyLimitKey, "Long copies", ClipboardFile.DefaultLimit.ToString(), [
			new PanelSettingChoice("20000", "Over 20,000 characters"),
			new PanelSettingChoice("50000", "Over 50,000 characters"),
			new PanelSettingChoice("200000", "Over 200,000 characters"),
			new PanelSettingChoice("off", "Never", "Always the clipboard, however long")
		], "Copying more than this many characters (Copy all output, or picked lines) saves them as a .txt file in Alexander's clipboard folder (%AppData%\\Alexander\\clipboard) and copies the file's path instead - a huge paste freezes or cuts a chat box or an editor. Files there are cleared after a week.")
	]);

	private const string ClaudeAppKey = "claudeApp";

	private const string CopyLimitKey = "copyLimit";

	// The most characters Copy puts on the clipboard as text; more goes into a file (0: no limit).
	private int CopyLimit => ClipboardFile.LimitOf(Setting(CopyLimitKey));

	private bool AutoShowErrors => Setting(AutoShowErrorsKey) != "off";

	// The longest gap between steps that still counts as working (null: any).
	private TimeSpan? GapCap => int.TryParse(Setting(GapLimitKey), out var minutes) ? TimeSpan.FromMinutes(minutes) : null;

	protected override void OnSettingChanged(string key) {
		if (key == GapLimitKey) {
			LoadWorkers();
			SyncShown();
			UpdateTimes();
			return;
		}

		if (key == ClaudeAppKey) {
			ClaudeApp.Use = Setting(ClaudeAppKey) != "off";
			return;
		}

		if (key != AutoShowErrorsKey) {
			return;
		}

		// The TL;DRs shown now follow it too (all but those set by hand).
		foreach (var row in allLines.Where(row => row.StateKey is { } state && state.EndsWith("|errors", StringComparison.Ordinal) && !TldrOpen.Open.ContainsKey(state))) {
			row.Collapsed = !AutoShowErrors;
		}

		ShowMatching(keepAtEnd: false);
	}

	// --- time spent (WorkTime) and the totals under the output ---------------------

	private DispatcherTimer? timesTimer;
	private TextBlock? totals;

	// The worker list's Cost and Time columns (by place: the last two).
	private static int CostColumn => WorkerColumns.Length - 2;
	private static int TimeColumn => WorkerColumns.Length - 1;

	// The cost / time slots of command rows: how wide (LayoutWorkerCells
	// sets them with the columns), the longest texts they hold now, and the
	// longest the last layout made room for.
	private (double Cost, double Time) slotWidths = (60, 60);
	private (int Cost, int Time) slotChars;
	private (int Cost, int Time) slotLaidOut = (-1, -1);
	private bool updatingTimes;

	// A command row's (or a slow line's) cost and time, in cells lined up
	// under the worker list's Cost and Time columns; empty ones keep the room.
	private List<OutputCell> Slots(string cost, string time, string costTip, string timeTip) {
		var theme = Host.Theme;
		var green = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x36, 0xB3, 0x7E));

		return [
			new OutputCell(cost, slotWidths.Cost, theme.Transparent, green, font, fontSize, costTip, CostColumn),
			new OutputCell(time, slotWidths.Time, theme.Transparent, theme.Muted, font, fontSize, timeTip, TimeColumn)
		];
	}

	// Each command you sent (its echo, "cmd> …"): its time - from when it was
	// sent to when it finished (else its last line; still running: now),
	// plus half of the gap to the commands either side. Each line of output:
	// how long until the next came (that step's time). Then the totals line.
	private void UpdateTimes() {
		var cap = GapCap;
		var groups = new List<OutputLine>();
		var members = new Dictionary<OutputLine, List<OutputLine>>(ReferenceEqualityComparer.Instance);

		// One pass: each line under the top-level command it's in.
		foreach (var row in allLines) {
			if (row.IsTldr || workerRowSet.Contains(row)) {
				continue;
			}

			var top = row;

			while (top.Command is { } above) {
				top = above;
			}

			if (!top.IsCommand || !top.Source.Text.StartsWith("cmd> ", StringComparison.Ordinal)) {
				continue;
			}

			if (ReferenceEquals(top, row)) {
				groups.Add(row);
				members[row] = [];
			} else if (members.TryGetValue(top, out var list) && !row.IsCommand) {
				list.Add(row);
			}
		}

		var spans = new List<(DateTimeOffset Start, DateTimeOffset End)>(groups.Count);

		for (var index = 0; index < groups.Count; index++) {
			var group = groups[index];
			var start = group.Source.At;
			var output = members[group];
			var running = group.Source.Ended is null && index == groups.Count - 1 && session?.IsReady == true && output.Count == 0;
			var end = group.Source.Ended ?? (output.Count > 0 ? output.Max(row => row.Source.At) : running ? DateTimeOffset.Now : start);
			spans.Add((start, end > start ? end : start));

			// Each line: until the next one (the last: until the command ended).
			for (var at = 0; at < output.Count; at++) {
				var next = at + 1 < output.Count ? output[at + 1].Source.At : end;
				output[at].Took = WorkTime.Awake(output[at].Source.At, next);
			}
		}

		var times = WorkTime.Of(spans, cap);

		for (var index = 0; index < groups.Count; index++) {
			groups[index].Spent = times[index];
		}

		PlaceSlots();
		ShowTotals(groups, times);
	}

	// Every group of output (a command, a worker's Output, Shell start-up…)
	// shows its cost and time in the slots under the Cost and Time columns; a
	// slow line, its time there. The columns widen to the longest; then
	// everything is placed again at the new width.
	private void PlaceSlots() {
		var longest = (Cost: 0, Time: 0);

		foreach (var row in allLines) {
			string? cost = null, time = null;
			var costTip = "What the AI requests in it cost (its usage lines added up)";

			if (row.IsTldr && row.StateKey?.EndsWith("|line", StringComparison.Ordinal) == true) {
				// A TL;DR: what its own request cost.
				cost = row.Cost > 0 ? AiCost.Money(row.Cost) : row.CostUnknown ? "?" : "";
				time = "";
				costTip = row.CostUnknown
					? "Not known: this TL;DR was made before TL;DRs kept their cost (a new version - ⟳ TL;DR - keeps it)"
					: "What this TL;DR's AI request cost";
			} else if (row.IsCommand && !row.IsTldr && row.Cells is null && !row.FixedCounts && !ReferenceEquals(row, workerLedger)) {
				cost = row.Cost > 0 ? AiCost.Money(row.Cost) : "";
				time = row.Spent is { } spentTime && spentTime >= TimeSpan.FromSeconds(0.1) ? WorkTime.Format(spentTime) : "";
			} else if (!row.IsCommand && row.Took is { } took && took >= TimeSpan.FromSeconds(1)) {
				cost = "";
				time = "+" + WorkTime.Format(took);
			}

			if (cost is null || time is null) {
				if (row.SlotCells is not null) {
					row.SlotCells = null;
					row.SlotKey = null;
				}

				continue;
			}

			longest = (Math.Max(longest.Cost, cost.Length), Math.Max(longest.Time, time.Length));
			var key = $"{cost}|{time}|{slotWidths.Cost}|{slotWidths.Time}";

			if (row.SlotKey != key) {
				row.SlotKey = key;
				row.SlotCells = Slots(cost, time,
					cost.Length > 0 ? costTip : "",
					time.StartsWith('+') ? "How long until the next line came - this step's time"
						: "Time on it: its own, plus half of the gap before and after it (a gap longer than the gear's limit is a break; sleep mode never counts)");
			}
		}

		slotChars = longest;

		// Wider than the columns were laid out for: lay them out again (which places these again).
		if (slotChars != slotLaidOut && !updatingTimes) {
			updatingTimes = true;

			try {
				LayoutWorkerCells();
			}
			finally {
				updatingTimes = false;
			}
		}
	}

	// Under the output: this window's commands (how many, time, cost) and
	// its folder's workers (their own runs: time, cost); sleeping, if it is.
	private void ShowTotals(List<OutputLine> groups, List<TimeSpan> times) {
		if (totals is null) {
			return;
		}

		var commandTime = times.Aggregate(TimeSpan.Zero, (sum, time) => sum + time);
		var commandCost = groups.Sum(group => group.Cost);
		var stats = workerInfos.Values.Select(info => info.Summary.Stats).OfType<Workers.WorkerLog.WorkerStats>().ToList();
		var workerTime = stats.Aggregate(TimeSpan.Zero, (sum, worker) => sum + worker.DirectTime);
		var workerCost = stats.Sum(worker => worker.DirectCost);

		var text = $"Commands: {groups.Count:N0} · {WorkTime.Format(commandTime)} · {AiCost.Money(commandCost)}";

		if (stats.Count > 0) {
			text += $"      Workers here: {WorkTime.Format(workerTime)} · {AiCost.Money(workerCost)}";
			text += $"      Total: {WorkTime.Format(commandTime + workerTime)} · {AiCost.Money(commandCost + workerCost)}";
		}

		if (SleepLog.Sleeping) {
			text += "      Sleeping - time isn't counted";
		}

		totals.Text = text;
	}

	private void HookTimes() {
		totals = OptionalPart<TextBlock>("Totals");

		// A running command's time, and sleep starting or ending elsewhere.
		timesTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
		timesTimer.Tick += (_, _) => UpdateTimes();
		timesTimer.Start();

		Host.Shared.Posted += key => {
			if (key == SleepLog.SharedKey) {
				LoadWorkers();
				SyncShown();
				UpdateTimes();
			}
		};
	}

	// Refresh: the worker list read again (names, counts, costs, sub-workers).
	public override bool CanRefresh => true;

	public override Task RefreshAsync(CancellationToken cancellationToken) {
		LoadWorkers();
		SyncShown();
		return Task.CompletedTask;
	}

	// --- output ----------------------------------------------------------------

	private void HookOutput() {
		output.ItemsSource = lines;
		output.ContainerContentChanging += OnLineContainer;
		output.KeyDown += OnOutputKeyDown;
		output.SizeChanged += (_, _) => PlaceColumns();

		// The bar under the output scrolls the workers table sideways when it is wider than the panel.
		sheetBar = OptionalPart<ScrollBar>("SheetScroll");

		if (sheetBar is not null) {
			sheetBar.ValueChanged += (_, e) => {
				if (!settingSheetBar) {
					ScrollSheetTo(e.NewValue);
				}
			};
		}

		// A worker picked here (its row, or a row inside it - its Output, a
		// TL;DR): the Workers list narrows to it and its sub-workers. Anything
		// else picked (the sum row, a command): it shows them all again.
		output.SelectionChanged += (_, _) => {
			string? worker = null;

			for (var row = output.SelectedItem as OutputLine; row is not null; row = row.Command) {
				if (row.WorkerPath is { } file && !row.IsWorkerOutput && workerInfos.ContainsKey(row)) {
					worker = file;
					break;
				}
			}

			if (!string.Equals(Host.Shared.Read<string>(Workers.WorkerKeys.TerminalWorker), worker, StringComparison.OrdinalIgnoreCase)) {
				Host.Shared.Post(Workers.WorkerKeys.TerminalWorker, worker);
			}
		};

		// ▾ / ▸ after a command (the part tagged "toggle" in the row).
		output.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, e) => {
			for (var at = e.OriginalSource as DependencyObject; at is not null and not ListViewItem; at = VisualTreeHelper.GetParent(at)) {
				// The + line at the end of the workers table (any of its cells): a new worker.
				if (at is FrameworkElement { DataContext: OutputLine { IsAddLine: true } }) {
					// A double-click is two taps: one worker.
					if (DateTime.UtcNow - lastWorkerAdded > TimeSpan.FromSeconds(1.5)) {
						lastWorkerAdded = DateTime.UtcNow;
						CreateWorker();
					}

					e.Handled = true;
					return;
				}

				// The arrow or the "n lines" on a heading (or anything in its
				// start slot): fold / unfold it.
				// ▶ on a worker's prompt row: run the worker.
				if (at is FrameworkElement { Tag: "promptplay", DataContext: OutputLine { PromptWorker: not null } promptRow } play) {
					PlayWorker(promptRow, play);
					e.Handled = true;
					return;
				}

				// The gear after it: show or hide the row of settings under the prompt.
				if (at is FrameworkElement { Tag: "promptgear", DataContext: OutputLine { PromptWorker: { } gearWorker } }) {
					ToggleSettings(gearWorker);
					e.Handled = true;
					return;
				}

				// TL;DR: sum this group's output up (one AI request; again: a new version).
				if (at is FrameworkElement { Tag: "tldr", DataContext: OutputLine { IsCommand: true } summed }) {
					_ = MakeTldrAsync(summed);
					e.Handled = true;
					return;
				}

				// Its TL;DR versions: pick one.
				if (at is FrameworkElement { Tag: "tldrversion", DataContext: OutputLine { HasTldr: true } versioned } chip) {
					ShowTldrVersions(versioned, chip);
					e.Handled = true;
					return;
				}

				// A worker's version cell: its other versions.
				if (at is FrameworkElement { DataContext: OutputCell { Column: 0, IsLedger: false } } cell && WorkerOf(cell) is { } worker) {
					ShowWorkerVersions(worker, cell);
					e.Handled = true;
					return;
				}

				if (at is FrameworkElement { Tag: "toggle" or "fold", DataContext: OutputLine { IsCommand: true } command }) {
					ToggleCollapsed(command);
					e.Handled = true;
					return;
				}

				// The guide beside a line in an open group: fold that group,
				// and bring its heading into view.
				if (at is FrameworkElement { Tag: "fold", DataContext: OutputLine { Command: { Collapsed: false } owner } }) {
					ToggleCollapsed(owner);
					output.SelectedItems.Clear();
					output.SelectedItem = owner;
					output.ScrollIntoView(owner);
					e.Handled = true;
					return;
				}
			}
		}), handledEventsToo: true);

		// Right-click a line that isn't picked: it becomes the pick (as in a
		// file list); the menu then copies whatever's picked.
		output.AddHandler(UIElement.RightTappedEvent, new RightTappedEventHandler((_, e) => {
			// Which cell of a worker's row was clicked (for Edit value).
			rightClickedCell = null;

			for (var at = e.OriginalSource as DependencyObject; at is not null and not ListViewItem; at = VisualTreeHelper.GetParent(at)) {
				if (at is FrameworkElement { DataContext: OutputCell { IsLedger: false } } cell) {
					rightClickedCell = cell;
					break;
				}
			}

			if ((e.OriginalSource as FrameworkElement)?.DataContext is OutputLine line && !output.SelectedItems.Contains(line)) {
				output.SelectedItems.Clear();
				output.SelectedItem = line;
			}

			BuildOutputMenu().ShowAt(output, new FlyoutShowOptions { Position = e.GetPosition(output) });
			e.Handled = true;
		}), handledEventsToo: true);
	}

	// Every line again (start, theme change).
	private void Rebuild() {
		allLines.Clear();
		currentCommand = null;

		foreach (var line in session?.Lines ?? []) {
			allLines.AddRange(MakeLines(line));
		}

		// The worker list first (made afresh: a theme change re-colours it).
		workerRowSet.Clear();
		workerRows.Clear();
		LoadWorkers();

		// TL;DRs made before (for the same output) come back, without a request.
		foreach (var group in allLines.Where(row => row.IsCommand && !row.IsTldr && !row.FixedCounts).ToList()) {
			ApplyCachedTldr(group, show: false);
		}

		ShowMatching();
		UpdateTimes();
	}

	// A batch from the window: added, then the oldest trimmed (the window
	// has already done the same to its own list).
	private void OnLinesAdded(IReadOnlyList<CommandLine> batch, int trimmed) {
		foreach (var line in batch) {
			foreach (var row in MakeLines(line)) {
				allLines.Add(row);

				if (Visible(row)) {
					lines.Add(row);
				}
			}
		}

		var lostCollapsed = trimmed > 0 && Trim(trimmed);
		UpdateTimes();

		if (lostCollapsed) {
			ShowMatching();
			return;
		}

		UpdateSearchCount();
		ScrollToEnd();
	}

	// The rows of the window's oldest `count` lines (it dropped them) go too.
	// The start-up entry stays while anything is left under it. True when a
	// collapsed command went (what's left of its output shows again: the
	// caller shows the list afresh).
	private bool Trim(int count) {
		var gone = new HashSet<OutputLine>(ReferenceEqualityComparer.Instance);
		CommandLine? previous = null;
		var consumed = 0;

		foreach (var row in allLines) {
			if (ReferenceEquals(row.Source, startSource) || IsWorkerRow(row) || row.IsTldr) {
				continue;
			}

			// Rows of one window line are together; a new one is the next line.
			if (!ReferenceEquals(row.Source, previous)) {
				if (consumed == count) {
					break;
				}

				consumed++;
				previous = row.Source;
			}

			gone.Add(row);
		}

		var lostCollapsed = false;

		foreach (var row in gone) {
			Count(row, -1);

			if (row.IsCommand && row.Collapsed) {
				collapsed.Remove(row.Source);
				row.Collapsed = false;
				lostCollapsed = true;
			}
		}

		// The start-up entry, once nothing's under it (and output goes elsewhere).
		if (allLines.FirstOrDefault(row => ReferenceEquals(row.Source, startSource)) is { Children: 0 } startUp && currentCommand != startUp) {
			gone.Add(startUp);
		}

		allLines.RemoveAll(gone.Contains);

		// The shown rows are in the same order: the ones going are at the front.
		for (var index = 0; index < lines.Count;) {
			if (gone.Contains(lines[index])) {
				lines.RemoveAt(index);
			} else if (ReferenceEquals(lines[index].Source, startSource) || IsWorkerRow(lines[index]) || lines[index].IsTldr) {
				index++;
			} else {
				break;
			}
		}

		return lostCollapsed;
	}

	private void ScrollToEnd() {
		if (lines.Count > 0) {
			output.ScrollIntoView(lines[^1]);
		}
	}

	// For the debug snapshot: how the output list is scrolled (offset, how far it can go, the extent, the viewport), kept
	// up to date as it scrolls and resizes - so "where did the top rows go" can be answered from app-state.json.
	private string listScroll = "(not measured yet)";

	private void WatchListScroll() {
		static ScrollViewer? ScrollerIn(DependencyObject root) {
			for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++) {
				var child = VisualTreeHelper.GetChild(root, index);

				if (child is ScrollViewer own) {
					return own;
				}

				if (ScrollerIn(child) is { } inner) {
					return inner;
				}
			}

			return null;
		}

		ScrollViewer? scroller = null;
		var hooked = false;

		void Measure() {
			scroller ??= ScrollerIn(output);

			if (scroller is null) {
				listScroll = "(no ScrollViewer found in the output list)";
				return;
			}

			// The realized rows (the list builds only those in view): how many, the first one, and the tallest.
			var realized = output.ItemsPanelRoot?.Children.OfType<ListViewItem>().ToList() ?? [];
			var tallest = realized.OrderByDescending(item => item.ActualHeight).FirstOrDefault();
			string Name(ListViewItem? item) => item?.Content is OutputLine row ? row.Text[..Math.Min(28, row.Text.Length)] : "?";
			listScroll = $"offset {scroller.VerticalOffset:0} of {scroller.ScrollableHeight:0}, extent {scroller.ExtentHeight:0}, viewport {scroller.ViewportHeight:0}, list {output.ActualHeight:0}, items {lines.Count}; "
				+ $"realized {realized.Count} from '{Name(realized.FirstOrDefault())}' ({realized.FirstOrDefault()?.ActualHeight:0} px), tallest '{Name(tallest)}' ({tallest?.ActualHeight:0} px), together {realized.Sum(item => item.ActualHeight):0} px";

			if (!hooked) {
				hooked = true;
				scroller.ViewChanged += (_, _) => Measure();
			}
		}

		output.SizeChanged += (_, _) => Measure();
		View.Loaded += (_, _) => Measure();
		_ = Task.Delay(1500).ContinueWith(_ => View.DispatcherQueue.TryEnqueue(Measure), TaskScheduler.Default);
	}

	private MenuFlyout BuildOutputMenu() {
		var menu = new MenuFlyout();
		var picked = output.SelectedItems.Count;

		var copySelected = new MenuFlyoutItem {
			Text = picked == 1 ? "Copy line" : $"Copy {picked:N0} selected lines",
			IsEnabled = picked > 0
		};

		copySelected.Click += (_, _) => CopySelected();
		ToolTipService.SetToolTip(copySelected, "Ctrl+C. Pick lines with click, Ctrl+click and Shift+click");

		var copy = new MenuFlyoutItem { Text = "Copy all output" };

		// On a worker's line (its heading, prompt, Output, a response or a line of its output): all of that
		// worker's output - every run, its sub-workers' too, the AI's answers in them - not the whole terminal.
		var owners = output.SelectedItems.OfType<OutputLine>().Select(OwningWorkerPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		var ownWorker = owners.Count == 1 ? owners[0] : null;

		if (ownWorker is not null) {
			var subs = Workers.WorkerTree.WithSubWorkers(ownWorker).Count - 1;
			copy.Text = subs > 0 ? $"Copy all output of this worker (+ {subs} sub-worker{(subs == 1 ? "" : "s")})" : "Copy all output of this worker";
			ToolTipService.SetToolTip(copy, "Every run of this worker" + (subs > 0 ? ", and of its sub-workers under a heading each," : "") + " with the AI's answers in them. A long text is saved as a .txt in Alexander's clipboard folder, and its path is copied.");
			copy.Click += (_, _) => CopyWorkerOutputAsync(ownWorker).Forget(Host, "Copying a worker's output");
		} else {
			copy.Click += (_, _) => CopyAllAsync().Forget(Host, "Copying output");
		}

		var selectAll = new MenuFlyoutItem { Text = "Select all lines" };
		selectAll.Click += (_, _) => output.SelectAll();

		var clear = new MenuFlyoutItem { Text = "Clear" };
		clear.Click += (_, _) => session?.ClearLines();

		menu.Items.Add(copySelected);
		menu.Items.Add(copy);

		// On a worker's line: rename it (as its name in the Worker window does).
		if (picked == 1 && output.SelectedItems[0] is OutputLine { WorkerPath: { } workerPath, IsWorkerOutput: false, ResponseKey: null }) {
			var rename = new MenuFlyoutItem { Text = "Rename" };
			ToolTipService.SetToolTip(rename, "Rename this worker: its name is its file name.");
			rename.Click += (_, _) => RenameWorkerAsync(workerPath).Forget(Host, "Renaming a worker");
			menu.Items.Add(new MenuFlyoutSeparator());
			menu.Items.Add(rename);
		}

		// Edit value: a worker's prompt row, a [value] line, or a cell of a worker's row.
		var cell = rightClickedCell;
		var single = picked == 1 ? output.SelectedItems[0] as OutputLine : null;
		Func<Task>? edit = null;

		if (cell is { DataContext: OutputCell workerCell } && WorkerOf(cell) is { } cellWorker) {
			edit = () => EditCellAsync(cellWorker, workerCell, cell);
		}
		else if (single is { PromptWorker: { } promptPath } promptRow) {
			edit = () => EditPromptAsync(promptRow, promptPath);
		}
		else if (single is not null && single.Source.Text.StartsWith("[value] ", StringComparison.Ordinal)) {
			edit = () => EditValueLineAsync(single);
		}

		if (edit is not null) {
			var editValue = new MenuFlyoutItem { Text = "Edit value" };
			editValue.Click += (_, _) => edit().Forget(Host, "Editing a value");
			menu.Items.Add(new MenuFlyoutSeparator());
			menu.Items.Add(editValue);
		}

		menu.Items.Add(new MenuFlyoutSeparator());

		// Create: a line of its own in the output.
		var create = new MenuFlyoutSubItem { Text = "Create" };
		var image = new MenuFlyoutItem { Text = "Image…" };
		var value = new MenuFlyoutItem { Text = "Value…" };
		ToolTipService.SetToolTip(image, "Pick an image file, or paste one from the clipboard: printed here as a [file] line");
		ToolTipService.SetToolTip(value, "A name and a value: printed here as a [value] line");
		image.Click += (_, _) => CreateImageLineAsync().Forget(Host, "Creating an image line");
		value.Click += (_, _) => CreateValueLineAsync().Forget(Host, "Creating a value line");
		create.Items.Add(image);
		create.Items.Add(value);
		menu.Items.Add(create);

		menu.Items.Add(new MenuFlyoutSeparator());
		menu.Items.Add(selectAll);
		menu.Items.Add(clear);
		return menu;
	}

	// A box for one value: Ok gives the new text, Cancel null.
	private async Task<string?> AskValueAsync(string title, string current, bool multiline) {
		var box = new TextBox { Text = current, MinWidth = 460, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap };

		if (multiline) {
			box.MinHeight = 140;
			box.MaxHeight = 360;
		}

		box.SelectAll();

		var dialog = new ContentDialog {
			Title = title,
			Content = box,
			PrimaryButtonText = "Save",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		return await Host.ShowDialogAsync(dialog) == ContentDialogResult.Primary ? box.Text : null;
	}

	// The prompt of a worker, in a bigger box.
	private async Task EditPromptAsync(OutputLine row, string path) {
		if (await AskValueAsync($"Prompt of {Path.GetFileNameWithoutExtension(path)}", WorkerPrompt(path), multiline: true) is { } text) {
			SetWorkerPrompt(path, text);
			row.ShowPrompt(WorkerPrompt(path));
		}
	}

	// A [value] line made with Create > Value: "[value] name = text".
	private async Task EditValueLineAsync(OutputLine row) {
		var body = row.Source.Text["[value] ".Length..];
		var split = body.IndexOf(" = ", StringComparison.Ordinal);
		var label = split >= 0 ? body[..split] : "";
		var current = split >= 0 ? body[(split + 3)..] : body;

		if (await AskValueAsync(label.Length > 0 ? $"Edit {label}" : "Edit value", current, multiline: false) is not { } text) {
			return;
		}

		var index = allLines.IndexOf(row);

		if (index < 0) {
			return;
		}

		allLines.RemoveAt(index);
		allLines.InsertRange(index, MakeLines(new CommandLine(label.Length > 0 ? $"[value] {label} = {text}" : $"[value] {text}", CommandLineKind.Output)));
		ShowMatching(keepAtEnd: false);
	}

	// A cell of a worker's row. What's stored can be changed (State: on / off;
	// Version: its own pick list); the others are worked out from the worker's
	// runs, so there's nothing to set.
	private async Task EditCellAsync(OutputLine worker, OutputCell cell, FrameworkElement element) {
		var path = worker.WorkerPath!;

		switch (cell.Column) {
			case 2: {
				var current = workerInfos.TryGetValue(worker, out var info) && info.Disabled ? "off" : "on";

				if (await AskValueAsync($"State of {Path.GetFileNameWithoutExtension(path)} (on or off)", current, multiline: false) is not { } answer) {
					return;
				}

				switch (answer.Trim().ToLowerInvariant()) {
					case "on":
						Workers.WorkerEye.Toggle(Host, path, disabled: false);
						break;
					case "off":
						Workers.WorkerEye.Toggle(Host, path, disabled: true);
						break;
					default:
						Host.Report("A worker's state is on or off.", isError: true);
						break;
				}

				return;
			}
			case 0:
				ShowWorkerVersions(worker, element);
				return;
			default:
				Host.Report($"{cell.Text} is worked out from the worker's runs and steps, so it can't be set here - the Worker window changes what it comes from.", isError: false);
				return;
		}
	}

	// Rename a worker: its name is its file's name, so the file is moved, and
	// its log and the links other workers hold follow (as the Worker window does).
	private async Task RenameWorkerAsync(string path) {
		var box = new TextBox { Text = Path.GetFileNameWithoutExtension(path), MinWidth = 380 };
		box.SelectAll();

		var dialog = new ContentDialog {
			Title = "Rename worker",
			Content = box,
			PrimaryButtonText = "Rename",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		if (await Host.ShowDialogAsync(dialog) != ContentDialogResult.Primary) {
			return;
		}

		var name = box.Text.Trim().TrimEnd('.');

		if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) {
			Host.Report("The name is also the file name, so it can't be empty or use \\ / : * ? \" < > |.", isError: true);
			return;
		}

		var renamed = Path.Combine(Path.GetDirectoryName(path)!, name + Workers.WorkerFile.Extension);

		if (string.Equals(renamed, path, StringComparison.Ordinal)) {
			return;
		}

		if (!string.Equals(renamed, path, StringComparison.OrdinalIgnoreCase) && File.Exists(renamed)) {
			Host.Report($"There's already a {Path.GetFileName(renamed)} here.", isError: true);
			return;
		}

		try {
			var file = Workers.WorkerFile.Load(path);
			file.Name = name;
			file.Save(path);
			File.Move(path, renamed);
			Workers.WorkerLog.Rename(path, renamed);
			Workers.WorkerFile.LinksRenamed(path, renamed);

			if (string.Equals(Host.Shared.Read<string>(Workers.WorkerKeys.Selected), path, StringComparison.OrdinalIgnoreCase)) {
				Host.Shared.Post(Workers.WorkerKeys.Selected, renamed);
			}

			LoadWorkers();
			SyncShown();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			Host.Report($"Couldn't rename the worker: {exception.Message}", isError: true);
		}
	}

	// A line made here, shown like the window's own (kept until the output
	// is rebuilt: a theme change or the panel reloading).
	private void PrintLocal(string text) {
		OnLinesAdded([new CommandLine(text, CommandLineKind.Output)], 0);
	}

	private async Task CreateImageLineAsync() {
		var folder = Host.ActiveFolder is { Length: > 0 } active && Directory.Exists(active) ? active : Environment.CurrentDirectory;

		if (await ImagePicker.AskAsync(Host, folder, "Create an image line", "Create") is { } image) {
			PrintLocal($"[file] {image}");
		}
	}

	private async Task CreateValueLineAsync() {
		var name = new TextBox { PlaceholderText = "Name (optional)", MinWidth = 380 };
		var text = new TextBox { PlaceholderText = "Value", AcceptsReturn = false };
		var content = new StackPanel { Spacing = 8 };
		content.Children.Add(name);
		content.Children.Add(text);

		var dialog = new ContentDialog {
			Title = "Create a value line",
			Content = content,
			PrimaryButtonText = "Create",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		if (await Host.ShowDialogAsync(dialog) != ContentDialogResult.Primary || text.Text.Length == 0) {
			return;
		}

		var label = name.Text.Trim();
		PrintLocal(label.Length > 0 ? $"[value] {label} = {text.Text}" : $"[value] {text.Text}");
	}

	// The picked lines, in the order they're shown, onto the clipboard.
	private void CopySelected() {
		var picked = output.SelectedItems.OfType<OutputLine>().ToHashSet(ReferenceEqualityComparer.Instance);

		if (picked.Count > 0) {
			var text = string.Join(Environment.NewLine, lines.Where(picked.Contains).Select(line => line.Text));

			if (ClipboardFile.Copy(Host, text, "copied lines", CopyLimit) is { } file) {
				Host.Report($"{picked.Count:N0} lines, {text.Length:N0} characters - saved to {file} (its path is copied)", isError: false);
			}
		}
	}

	private static bool KeyDown(VirtualKey key) {
		return InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
	}

	private FrameworkElement? rightClickedCell;

	private void OnOutputKeyDown(object sender, KeyRoutedEventArgs e) {
		// Typing in a worker's prompt box: the box's own keys. Enter keeps it.
		if (e.OriginalSource is TextBox { Tag: "prompt" }) {
			if (e.Key == VirtualKey.Enter && !KeyDown(VirtualKey.Shift)) {
				output.Focus(FocusState.Programmatic);
				e.Handled = true;
			}

			return;
		}

		var ctrl = KeyDown(VirtualKey.Control);

		if (ctrl && e.Key == VirtualKey.C) {
			CopySelected();
			e.Handled = true;
		} else if (ctrl && e.Key == VirtualKey.A) {
			output.SelectAll();
			e.Handled = true;
		}
	}

	// --- search ----------------------------------------------------------------

	private StringComparison Comparison => matchCase.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

	private bool Matches(string text) {
		return search.Length == 0 || text.Contains(search, Comparison);
	}

	// Shows the lines that match (all without a search): a new list in one
	// go, rather than thousands of single changes.
	private void ShowMatching(bool keepAtEnd = true) {
		lines = new ObservableCollection<OutputLine>(allLines.Where(Visible));
		output.ItemsSource = lines;
		UpdateSearchCount();

		if (keepAtEnd) {
			ScrollToEnd();
		}

		// Rows the list kept for the same lines aren't redone by it.
		View.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RepaintShownRows);
	}

	// The same list as ShowMatching shows, but changed where it differs and nowhere else: the rows that are no longer
	// shown go, the new ones are put in at their places (a row moved is moved). The list keeps the containers of the
	// rest - its scroll place, what is picked, each line's slide - and draws only what changed. For the worker list
	// being made again (a worker added, removed, moved), where the rows are mostly the same objects (LoadWorkerRows
	// hands them back); a list that is mostly new goes through ShowMatching.
	private void SyncShown() {
		var want = allLines.Where(Visible).ToList();
		var have = new HashSet<OutputLine>(lines, ReferenceEqualityComparer.Instance);

		if (want.Count(have.Contains) < want.Count / 2) {
			ShowMatching(keepAtEnd: false);
			return;
		}

		var wanted = new HashSet<OutputLine>(want, ReferenceEqualityComparer.Instance);

		for (var index = lines.Count - 1; index >= 0; index--) {
			if (!wanted.Contains(lines[index])) {
				lines.RemoveAt(index);
			}
		}

		for (var index = 0; index < want.Count; index++) {
			if (index < lines.Count && ReferenceEquals(lines[index], want[index])) {
				continue;
			}

			var at = lines.IndexOf(want[index]);

			if (at > index) {
				lines.Move(at, index);
			} else {
				lines.Insert(index, want[index]);
			}
		}

		UpdateSearchCount();
	}

	// How many lines match (shown or not).
	private void UpdateSearchCount() {
		var count = search.Length == 0 ? 0 : allLines.Count(line => Matches(line.Text));
		searchCount.Text = search.Length == 0 ? "" : count == 1 ? "1 line" : $"{count:N0} lines";
		searchCount.Visibility = search.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
	}

	// ↑ / ↓ (Shift+Enter / Enter in the box): picks the previous / next line
	// with a match from the picked one (from the end / the start when none
	// is), round past either end. One under a collapsed command is shown by
	// opening that command. The count then says which match it is.
	private void GoToMatch(bool forward) {
		if (search.Length == 0) {
			return;
		}

		var matches = allLines.Where(line => Matches(line.Text)).ToList();

		if (matches.Count == 0) {
			searchCount.Text = "no lines";
			return;
		}

		var from = output.SelectedItem is OutputLine picked ? allLines.IndexOf(picked) : -1;
		OutputLine? target = null;

		if (from < 0) {
			target = forward ? matches[0] : matches[^1];
		} else {
			for (var step = 1; step <= allLines.Count && target is null; step++) {
				var index = ((from + (forward ? step : -step)) % allLines.Count + allLines.Count) % allLines.Count;

				if (Matches(allLines[index].Text)) {
					target = allLines[index];
				}
			}
		}

		if (target is null) {
			return;
		}

		if (!lines.Contains(target) && target.Command is { Collapsed: true } owner) {
			ToggleCollapsed(owner);
		}

		output.SelectedItems.Clear();
		output.SelectedItem = target;
		output.ScrollIntoView(target);
		searchCount.Text = $"{matches.IndexOf(target) + 1:N0} of {matches.Count:N0}";
	}

	private void RepaintShownRows() {
		for (var index = 0; index < lines.Count; index++) {
			if (output.ContainerFromIndex(index) is DependencyObject container && FindRow(container) is { } row) {
				PaintMatches(row, lines[index]);
			}
		}
	}

	// --- rows: highlights and sliding --------------------------------------------

	// Each row, when the list makes or reuses one. Its template may not be
	// built yet (a new row): then once it has loaded.
	private void OnLineContainer(ListViewBase sender, ContainerContentChangingEventArgs args) {
		if (args.ItemContainer is not { } container) {
			return;
		}

		var line = args.InRecycleQueue ? null : args.Item as OutputLine;

		if (FindRow(container) is { } row) {
			PrepareRow(row, line);
			return;
		}

		rowsWaitedFor++;

		void OnLoaded(object sender, RoutedEventArgs e) {
			container.Loaded -= OnLoaded;

			if (FindRow(container) is { } loaded) {
				PrepareRow(loaded, loaded.DataContext as OutputLine ?? container.Content as OutputLine ?? line);
			} else {
				rowsNotFound++;
			}
		}

		container.Loaded += OnLoaded;
	}

	// The row template's root (the Grid tagged "line"), searched for in the
	// container's visuals: ContentTemplateRoot isn't always set here.
	private static Grid? FindRow(DependencyObject container) {
		var pending = new Queue<DependencyObject>([container]);

		while (pending.TryDequeue(out var current)) {
			if (current is Grid { Tag: "line" or "hooked" } row) {
				return row;
			}

			for (var index = 0; index < VisualTreeHelper.GetChildrenCount(current); index++) {
				pending.Enqueue(VisualTreeHelper.GetChild(current, index));
			}
		}

		return null;
	}

	// The part that slides: the text with its highlights behind it (the Grid
	// in the row's StackPanel that slides - not the toggle's slot before it).
	private static Grid? Body(Grid row) {
		return row.Children.FirstOrDefault() is StackPanel panel
			? panel.Children.OfType<Grid>().FirstOrDefault(grid => grid.RenderTransform is TranslateTransform)
			: null;
	}

	private static TranslateTransform? Slider(Grid row) {
		return Body(row)?.RenderTransform as TranslateTransform;
	}

	// How far the text runs past the row's right edge.
	private static double Overflow(Grid row) {
		return Body(row) is { } body ? Math.Max(0, body.ActualWidth + body.ActualOffset.X - row.ActualWidth + 8) : 0;
	}

	private static void SetSlide(Grid row, double x) {
		if (Slider(row) is { } shift) {
			shift.X = Math.Clamp(x, -Overflow(row), 0);
		}
	}

	private void PrepareRow(Grid row, OutputLine? line) {
		rowsPrepared++;

		if (Slider(row) is { } shift) {
			shift.X = 0;
		}

		PaintMatches(row, line);
		FillSettings(row, line);

		if (row.Tag as string != "line") {
			return;
		}

		row.Tag = "hooked";

		// A row shown for another line: its highlights follow (and its settings line, on a settings row).
		row.DataContextChanged += (_, args) => {
			PaintMatches(row, args.NewValue as OutputLine);
			FillSettings(row, args.NewValue as OutputLine);
		};

		row.SizeChanged += (_, size) =>
			row.Clip = new RectangleGeometry { Rect = new Rect(0, 0, size.NewSize.Width, size.NewSize.Height) };

		// Shift+wheel, or a sideways (tilt) wheel: slide this line.
		row.PointerWheelChanged += (_, e) => {
			var point = e.GetCurrentPoint(row);
			var shiftHeld = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift);

			if (!shiftHeld && !point.Properties.IsHorizontalMouseWheel) {
				return;   // plain wheel: the list scrolls as usual
			}

			var delta = point.Properties.MouseWheelDelta;
			var by = (point.Properties.IsHorizontalMouseWheel ? -delta : delta) / 120.0 * WheelStep;

			// A row of the workers table (when it is wider than the panel): the whole table scrolls.
			if (CanScrollSheet(row)) {
				ScrollSheetTo(sheetOffset - by);
			} else {
				SetSlide(row, (Slider(row)?.X ?? 0) + by);
			}

			e.Handled = true;
		};

		// Press and drag sideways: slide it (a plain click still picks it).
		double? pressedAt = null;
		double startX = 0;
		double startSheet = 0;
		var dragging = false;
		var dragsSheet = false;

		row.PointerPressed += (_, e) => {
			var point = e.GetCurrentPoint(row);

			if (point.Properties.IsLeftButtonPressed) {
				pressedAt = point.Position.X;
				startX = Slider(row)?.X ?? 0;
				startSheet = sheetOffset;
				dragging = false;
			}
		};

		row.PointerMoved += (_, e) => {
			if (pressedAt is not { } from) {
				return;
			}

			var point = e.GetCurrentPoint(row);

			if (!point.Properties.IsLeftButtonPressed) {
				pressedAt = null;
				return;
			}

			var moved = point.Position.X - from;

			// A line whose text runs past the edge slides its text; any other row of the workers table (when it is
			// wider than the panel) scrolls the whole table.
			// (Not while a column's grip is being dragged: that press is the grip's.)
			if (!dragging && dragColumn is null && Math.Abs(moved) >= DragThreshold && (Overflow(row) > 0 || CanScrollSheet(row))) {
				dragsSheet = Overflow(row) <= 0;
				dragging = row.CapturePointer(e.Pointer);
			}

			if (dragging) {
				if (dragsSheet) {
					ScrollSheetTo(startSheet - moved);
				} else {
					SetSlide(row, startX + moved);
				}

				e.Handled = true;
			}
		};

		row.PointerReleased += (_, e) => {
			if (dragging) {
				row.ReleasePointerCapture(e.Pointer);
				e.Handled = true;
			}

			pressedAt = null;
			dragging = false;
		};

		row.PointerCaptureLost += (_, _) => {
			pressedAt = null;
			dragging = false;
		};
	}

	// Behind a shown line's text: its warning and error words (always, in
	// their colours - what WRN / ERR count), then over those, every search
	// match. Measured with the line's own font (Measurer, in the tree), each
	// edge taken with a "|" after it so trailing spaces count.
	private void PaintMatches(Grid row, OutputLine? line) {
		if (Body(row) is not { Children: [Canvas marks, ..] }) {
			lastPaint = "no Canvas in the row";
			return;
		}

		marks.Children.Clear();

		if (line is null) {
			return;
		}

		var words = line.Severity != Severity.None && !line.IsCommand
			? Severity.Words(line.Text).Take(MaxMarksPerLine).ToList()
			: [];

		if (search.Length == 0 && words.Count == 0) {
			return;
		}

		measurer.FontFamily = line.Font;
		measurer.FontSize = line.Size;
		measurer.FontWeight = line.Weight;

		double Width(string text) {
			measurer.Text = text;
			measurer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
			return measurer.DesiredSize.Width;
		}

		var bar = Width("|");
		var height = measurer.DesiredSize.Height;
		var measured = bar > 0;

		// Not measurable: the monospace font's usual advance instead.
		if (!measured) {
			height = Math.Ceiling(line.Size * 1.3);
		}

		double Edge(int at) {
			return at == 0 ? 0
				: measured ? Width(string.Concat(line.Text.AsSpan(0, at), "|")) - bar
				: at * line.Size * 0.6;
		}

		void Mark(int at, int length, Brush? brush) {
			var left = Edge(at);

			var mark = new Border {
				Width = Math.Max(2, Edge(at + length) - left),
				Height = height,
				CornerRadius = new CornerRadius(2),
				Background = brush
			};

			Canvas.SetLeft(mark, left);
			marks.Children.Add(mark);
		}

		foreach (var (start, length, level) in words) {
			Mark(start, length, level == Severity.Error ? errorWordBrush : warningWordBrush);
		}

		var comparison = Comparison;

		for (var at = search.Length == 0 ? -1 : line.Text.IndexOf(search, comparison);
			 at >= 0 && marks.Children.Count < MaxMarksPerLine;
			 at = line.Text.IndexOf(search, at + search.Length, comparison)) {

			Mark(at, search.Length, matchBrush);
		}

		marksPainted += marks.Children.Count;
		lastPaint = $"{marks.Children.Count} marks, bar {bar:0.#}px, line {height:0.#}px, measured {measured}";
	}

	// --- input -------------------------------------------------------------------

	private void HookInput() {
		ghost.Inlines.Add(ghostTyped);
		ghost.Inlines.Add(ghostRest);
		ghost.RenderTransform = ghostScroll;

		ghostHost.SizeChanged += (_, args) =>
			ghostHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height) };

		var window = session!;
		historyIndex = window.History.Count;

		// What was typed survives a reload (the window keeps it).
		input.Text = window.Draft;
		input.SelectionStart = input.Text.Length;

		input.PreviewKeyDown += OnInputKeyDown;
		input.TextChanged += (_, _) => {
			window.Draft = input.Text;
			RefreshCandidates();
		};
		input.SelectionChanged += (_, _) => UpdateGhost();
		input.Loaded += (_, _) => AttachGhost();
		input.SizeChanged += (_, _) => PlaceGhost();
	}

	private void OnInputKeyDown(object sender, KeyRoutedEventArgs e) {
		var shiftDown = KeyDown(VirtualKey.Shift);
		var history = session?.History ?? [];

		// Several lines typed: ↑/↓ move between them instead of history.
		var multiline = input.Text.Contains('\r') || input.Text.Contains('\n');

		switch (e.Key) {
			// Shift+Enter: a new line in the box (it grows); Enter runs it.
			case VirtualKey.Enter when shiftDown:
				break;

			case VirtualKey.Up or VirtualKey.Down when multiline:
				break;

			case VirtualKey.Enter:
				var text = input.Text;
				SetInput("");
				session?.Submit(text);
				historyIndex = session?.History.Count ?? 0;
				e.Handled = true;
				break;

			case VirtualKey.Up:
				if (historyIndex > 0 && historyIndex - 1 < history.Count) {
					historyIndex--;
					SetInput(history[historyIndex]);
				}

				e.Handled = true;
				break;

			case VirtualKey.Down:
				if (historyIndex < history.Count - 1) {
					historyIndex++;
					SetInput(history[historyIndex]);
				} else {
					historyIndex = history.Count;
					SetInput("");
				}

				e.Handled = true;
				break;

			// Tab takes the suggestion up to its next space (press again
			// for the next word); Shift+Tab moves to the next suggestion.
			// Handled either way, so Tab never moves focus out of the box.
			case VirtualKey.Tab:
				if (shiftDown) {
					CycleSuggestion();
				} else {
					AcceptSuggestion(whole: false);
				}

				e.Handled = true;
				break;

			// Right at the end of the text accepts like Tab; anywhere else
			// it just moves the caret.
			case VirtualKey.Right when GhostText.Length > 0:
				AcceptSuggestion(whole: false);
				e.Handled = true;
				break;

			// Shift+Space takes the whole suggestion plus a space.
			case VirtualKey.Space when shiftDown && GhostText.Length > 0:
				AcceptSuggestion(whole: true);
				e.Handled = true;
				break;

			// Escape dismisses a suggestion first, then clears the line.
			case VirtualKey.Escape:
				if (GhostText.Length > 0) {
					ClearCandidates();
				} else {
					SetInput("");
				}

				e.Handled = true;
				break;
		}
	}

	private void SetInput(string text) {
		input.Text = text;
		input.SelectionStart = text.Length;
	}

	// --- suggestions ---------------------------------------------------------------

	// The remainder of the current suggestion: empty unless the caret is
	// at the end of the text and the suggestion extends what's typed.
	private string GhostText {
		get {
			var typed = input.Text;

			if (candidates.Count == 0 || typed.Length == 0
				|| input.SelectionLength != 0 || input.SelectionStart != typed.Length) {
				return "";
			}

			var candidate = candidates[candidateIndex];

			return candidate.Length > typed.Length && candidate.StartsWith(typed, StringComparison.OrdinalIgnoreCase)
				? candidate[typed.Length..]
				: "";
		}
	}

	// Asks the Shell for candidates on every edit. Until the answer comes,
	// the previous candidates that still fit stay up, so the ghost text
	// doesn't flicker while typing; a late answer for older text is dropped.
	private void RefreshCandidates() {
		var typed = input.Text;
		var request = ++completionRequest;

		if (typed.Length == 0) {
			ClearCandidates();
			return;
		}

		var current = candidates.Count > 0 ? candidates[candidateIndex] : null;
		candidates = candidates.Where(candidate => candidate.StartsWith(typed, StringComparison.OrdinalIgnoreCase)).ToList();
		candidateIndex = IndexOrZero(candidates, current);
		UpdateGhost();

		RequestCandidatesAsync(typed, request).Forget(Host, "Completing");
	}

	private async Task RequestCandidatesAsync(string typed, int request) {
		if (session is null) {
			return;
		}

		var items = await session.CompleteAsync(typed);

		if (request != completionRequest || input.Text != typed) {
			return;
		}

		// Keep the suggestion you were looking at if it's still offered.
		var current = candidates.Count > 0 ? candidates[candidateIndex] : null;
		candidates = items;
		candidateIndex = IndexOrZero(items, current);
		UpdateGhost();
	}

	private static int IndexOrZero(IReadOnlyList<string> items, string? item) {
		for (var index = 0; item is not null && index < items.Count; index++) {
			if (items[index] == item) {
				return index;
			}
		}

		return 0;
	}

	private void ClearCandidates() {
		completionRequest++;
		candidates = [];
		candidateIndex = 0;
		UpdateGhost();
	}

	private void CycleSuggestion() {
		if (candidates.Count > 1) {
			candidateIndex = (candidateIndex + 1) % candidates.Count;
			UpdateGhost();
		}
	}

	// Takes the current suggestion up to and including its next space
	// (outside quotes), or all of it plus a space. Candidates may differ in
	// case from what was typed ("/LS" -> "/ls"): the candidate's spelling wins.
	private void AcceptSuggestion(bool whole) {
		if (GhostText.Length == 0) {
			return;
		}

		var candidate = candidates[candidateIndex];
		SetInput(whole ? candidate + " " : AcceptUpToNextSpace(input.Text, candidate));
	}

	private static string AcceptUpToNextSpace(string typed, string candidate) {
		var insideQuotes = typed.Count(character => character == '"') % 2 == 1;

		for (var index = typed.Length; index < candidate.Length; index++) {
			if (candidate[index] == '"') {
				insideQuotes = !insideQuotes;
			} else if (candidate[index] == ' ' && !insideQuotes) {
				return candidate[..(index + 1)];
			}
		}

		return candidate;
	}

	private void UpdateGhost() {
		var rest = GhostText;

		if (rest.Length == 0) {
			ghost.Visibility = Visibility.Collapsed;
			return;
		}

		ghostTyped.Text = input.Text;
		ghostRest.Text = rest;
		ghost.Visibility = Visibility.Visible;
	}

	// The TextBox draws its text inside a ScrollViewer (the template's
	// "ContentElement"); the ghost lines up with that, and follows it when
	// long text scrolls sideways.
	private void AttachGhost() {
		if (inputScroller is null && FindTextScroller(input) is { } scroller) {
			inputScroller = scroller;
			scroller.ViewChanged += (_, _) => ghostScroll.X = -scroller.HorizontalOffset;
			scroller.SizeChanged += (_, _) => PlaceGhost();
		}

		PlaceGhost();
	}

	private void PlaceGhost() {
		if (inputScroller is { } scroller) {
			var origin = scroller
				.TransformToVisual(input)
				.TransformPoint(new Point(scroller.Padding.Left, scroller.Padding.Top));

			ghost.Margin = new Thickness(origin.X, origin.Y, 0, 0);
			ghostScroll.X = -scroller.HorizontalOffset;
		} else {
			ghost.Margin = new Thickness(
				input.Padding.Left + input.BorderThickness.Left,
				input.Padding.Top + input.BorderThickness.Top,
				0,
				0);
		}
	}

	// The template part that holds the text; any ScrollViewer as a fallback.
	private static ScrollViewer? FindTextScroller(DependencyObject root) {
		ScrollViewer? fallback = null;
		var pending = new Queue<DependencyObject>([root]);

		while (pending.TryDequeue(out var current)) {
			if (current is ScrollViewer scroller) {
				if (scroller.Name == "ContentElement") {
					return scroller;
				}

				fallback ??= scroller;
			}

			for (var index = 0; index < VisualTreeHelper.GetChildrenCount(current); index++) {
				pending.Enqueue(VisualTreeHelper.GetChild(current, index));
			}
		}

		return fallback;
	}
}
