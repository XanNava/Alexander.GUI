using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Alexander.Gui.Panels.Editor;

// Text editor - the Format view (what you see is what you get). A note (.txt / .md / .todo) is shown as it reads:
// headings big, **bold** bold with no stars, "- [ ]" a real tick box (click it), bullets, numbers, quotes, code.
// Click a line and it turns into its plain text to edit (the caret in it); Enter starts the next list item,
// Backspace at the start of a line takes its marker off (then joins the line before), Up / Down go to the
// line above / below, Ctrl+B / Ctrl+I / Ctrl+Z / Ctrl+Y work, and the bar above has the rest. The file stays
// plain text: only the marks are in it, so it opens anywhere. Read and Edit are still there, and are the ones
// that select across lines. The note the notepad button makes opens in this view.
public sealed partial class TextEditorPanel {
	// A bigger note shows slowly as one row each: it stays in Read / Edit.
	private const int MaxLiveLines = 1500;
	private const int MaxLiveChars = 300_000;
	private const int MaxUndo = 300;

	private sealed class LiveRow(string text) {
		public string Text { get; set; } = text;
		public bool InFence { get; set; }                  // inside a ``` block
		public FrameworkElement? Element { get; set; }      // what shows: the drawn line, or the box while it's the one being edited
	}

	private sealed record LiveSnapshot(string[] Lines, int Row, int Caret);

	private bool live;                                      // the Format view is the one showing
	private readonly List<LiveRow> rows = [];
	private LiveRow? activeRow;
	private TextBox? activeBox;
	private OpenFile? liveFile;                             // the file the rows show, and the text they add up to
	private string liveText = "";
	private bool syncing;                                   // while code sets the box's text
	private readonly List<LiveSnapshot> undoList = [];
	private readonly List<LiveSnapshot> redoList = [];
	private LiveRow? lastTypedRow;
	private DateTime lastTyped;
	private VirtualKey lastHandledKey;
	private long lastHandledAt;
	private int autosaveVersion;

	private ToggleButton? formatToggle;
	private FrameworkElement? formatBar;
	private ScrollViewer? liveScroll;
	private StackPanel? liveStack;

	// For the state snapshot (%AppData%\Alexander\Gui\app-state.json): what the Format view is doing.
	private string liveStatus = "";

	private void AttachFormat() {
		formatToggle = OptionalPart<ToggleButton>("FormatToggle");
		formatBar = OptionalPart<FrameworkElement>("FormatBar");
		liveScroll = OptionalPart<ScrollViewer>("LiveScroll");
		liveStack = OptionalPart<StackPanel>("LiveStack");

		if (liveScroll is not null) {
			ScrollArea.Apply(liveScroll, Host);
		}

		if (formatToggle is not null) {
			formatToggle.Click += (_, _) => SetLive(formatToggle.IsChecked == true);
		}

		Hook("FmtBold", () => WrapActive("**"));
		Hook("FmtItalic", () => WrapActive("*"));
		Hook("FmtStrike", () => WrapActive("~~"));
		Hook("FmtCode", () => WrapActive("`"));
		Hook("FmtHeading", () => ChangeActive(LiveFormat.CycleHeading));
		Hook("FmtBullet", () => ChangeActive(LiveFormat.ToggleBullet));
		Hook("FmtTask", () => ChangeActive(LiveFormat.ToggleTask));
		Hook("FmtDone", () => ChangeActive(LiveFormat.ToggleDone));
		Hook("FmtIndent", () => ChangeActive(LiveFormat.Indent));
		Hook("FmtOutdent", () => ChangeActive(LiveFormat.Outdent));
		Hook("FmtUndo", Undo);
		Hook("FmtRedo", Redo);
	}

	private void Hook(string name, Action act) {
		if (OptionalPart<Button>(name) is { } button) {
			button.Click += (_, _) => act();
		}
	}

	private bool CanFormat(OpenFile file) {
		return liveStack is not null && !file.Binary && LiveFormat.Applies(file.Path);
	}

	private static bool LiveFits(string text) {
		return text.Length <= MaxLiveChars && text.Count(character => character == '\n') < MaxLiveLines;
	}

	private void SetLive(bool on) {
		live = on && active is not null && CanFormat(active);

		if (on && !live) {
			Host.Report("The Format view is for text notes (.txt, .md, .todo).", isError: false);
		}

		if (live) {
			editing = false;
		}

		ShowActive();
	}

	// --- showing the rows ---------------------------------------------------------------

	private void ShowLive(OpenFile file) {
		var text = file.Draft ?? file.Text;

		// The rows already add up to this text (a Save, a switch back to the tab): keep them - and the line being edited.
		if (ReferenceEquals(liveFile, file) && liveText == text) {
			return;
		}

		ClearLive();
		var lines = text.Split('\n');
		var fences = LiveFormat.FenceStates(lines);

		for (var index = 0; index < lines.Length; index++) {
			var row = new LiveRow(lines[index]) { InFence = fences[index] };
			row.Element = RenderRow(row);
			rows.Add(row);
			liveStack!.Children.Add(row.Element);
		}

		liveFile = file;
		liveText = text;
		undoList.Clear();
		redoList.Clear();
		liveStatus = $"{rows.Count} lines";

		// The note from the notepad button: the caret is on its last line, ready to type.
		if (LiveFormat.IsNote(file.Path)) {
			ActivateRow(rows[^1], rows[^1].Text.Length);
		}
	}

	// Leaving the view (or a new text): the rows go; what was typed is already in the file's draft.
	private void ClearLive() {
		activeRow = null;
		activeBox = null;
		rows.Clear();
		liveStack?.Children.Clear();
		liveFile = null;
		liveText = "";
	}

	private void RebuildAll(int focus, int caret) {
		activeRow = null;
		activeBox = null;
		var fences = LiveFormat.FenceStates(rows.Select(row => row.Text).ToList());
		liveStack!.Children.Clear();

		for (var index = 0; index < rows.Count; index++) {
			rows[index].InFence = fences[index];
			rows[index].Element = RenderRow(rows[index]);
			liveStack.Children.Add(rows[index].Element!);
		}

		SyncDraft();

		if (focus >= 0 && focus < rows.Count) {
			ActivateRow(rows[focus], caret);
		}
	}

	// Rows add up to the file's draft (Save, the ● on the tab and the status line follow it).
	private void SyncDraft() {
		if (active is null || !ReferenceEquals(liveFile, active)) {
			return;
		}

		liveText = string.Join("\n", rows.Select(row => row.Text));
		active.Draft = liveText;
		ShowTabs();
		ShowStatus();
		ScheduleAutosave(active);
	}

	// A note from the notepad button saves itself a moment after the last change (and when its window goes), so
	// closing it never asks. Any other file is saved only by you (Save, Ctrl+S).
	private void ScheduleAutosave(OpenFile file) {
		if (!LiveFormat.IsNote(file.Path)) {
			return;
		}

		var mine = Interlocked.Increment(ref autosaveVersion);

		Task.Delay(1500).ContinueWith(_ => View.DispatcherQueue.TryEnqueue(() => {
			if (disposed || mine != Volatile.Read(ref autosaveVersion) || !files.Contains(file) || !file.Dirty) {
				return;
			}

			if (Save(file, quiet: true)) {
				ShowStatus();
			}
		}), TaskScheduler.Default);
	}

	// The window is going (closed, or the panels reload): a note's unsaved words are written first.
	private void FlushNotes() {
		foreach (var file in files.Where(file => file.Dirty && LiveFormat.IsNote(file.Path))) {
			try {
				Save(file, quiet: true);
			}
			catch (Exception exception) when (exception is InvalidOperationException or NullReferenceException) {
				// The visuals are gone already; the file itself was written before they were touched.
			}
		}
	}

	private void SwapElement(LiveRow row, FrameworkElement element) {
		var at = row.Element is null ? -1 : liveStack!.Children.IndexOf(row.Element);

		if (at >= 0) {
			liveStack!.Children[at] = element;
		}

		row.Element = element;
	}

	// --- drawing a line -----------------------------------------------------------------

	private Brush? LiveBrush(string key, string? fallback = null) {
		if (View.Resources.TryGetValue(key, out var value) && value is Brush brush) {
			return brush;
		}

		if (fallback is null) {
			return null;
		}

		var hex = fallback.TrimStart('#');
		var alpha = hex.Length == 8 ? Convert.ToByte(hex[..2], 16) : (byte)255;
		hex = hex.Length == 8 ? hex[2..] : hex;
		return new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16)));
	}

	private FrameworkElement RenderRow(LiveRow row) {
		var info = LiveFormat.Classify(row.Text, row.InFence);

		var grid = new Grid {
			Tag = row,
			Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
			MinHeight = 24,
			Padding = new Thickness(6 + info.Indent * 7, 2, 6, 2),
			ColumnSpacing = 6
		};

		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

		// A click on the line (not its tick box) edits it.
		grid.Tapped += (_, _) => ActivateRow(row, row.Text.Length);

		void Put(FrameworkElement element, int column) {
			Grid.SetColumn(element, column);
			grid.Children.Add(element);
		}

		var dim = LiveBrush("TimeWord", "#808080");

		switch (info.Kind) {
			case LineKind.Blank:
				grid.MinHeight = 16;
				break;

			case LineKind.Heading: {
				var size = info.Level switch { 1 => 24, 2 => 19, 3 => 16, _ => 14 };
				grid.Padding = new Thickness(6, info.Level <= 2 ? 8 : 4, 6, 2);
				Grid.SetColumnSpan(LiveBlock(info.Content, size, Look.Bold, LiveBrush("HeadingWord", "#569CD6"), grid), 2);
				break;
			}

			case LineKind.Task: {
				var tick = new CheckBox {
					IsChecked = info.Done,
					MinWidth = 0,
					MinHeight = 0,
					Padding = new Thickness(0),
					Margin = new Thickness(0),
					VerticalAlignment = VerticalAlignment.Center
				};

				ToolTipService.SetToolTip(tick, "Tick it off (Ctrl+Enter does it from the keyboard)");
				tick.Tapped += (_, e) => e.Handled = true;
				tick.Click += (_, _) => TickRow(row);
				Put(tick, 0);
				Put(LiveBlock(info.Content, 14, info.Done ? Look.Strike : Look.None, info.Done ? dim : null), 1);
				break;
			}

			case LineKind.Bullet:
				Put(Marker("•", 14), 0);
				Put(LiveBlock(info.Content, 14, Look.None, null), 1);
				break;

			case LineKind.Numbered:
				Put(Marker(info.Level + ".", 14), 0);
				Put(LiveBlock(info.Content, 14, Look.None, null), 1);
				break;

			case LineKind.Quote: {
				var bar = new Border { Width = 3, Background = dim, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 1, 0, 1) };
				Put(bar, 0);
				Put(LiveBlock(info.Content, 14, Look.Italic, dim), 1);
				break;
			}

			case LineKind.Rule:
				Grid.SetColumnSpan(new Border { Height = 1, Background = dim, Opacity = 0.6, Margin = new Thickness(0, 10, 0, 10), VerticalAlignment = VerticalAlignment.Center }.AddTo(grid), 2);
				break;

			case LineKind.Fence:
				Grid.SetColumnSpan(new TextBlock { Text = row.Text.Trim(), FontFamily = new FontFamily("Consolas"), FontSize = 10, Opacity = 0.5 }.AddTo(grid), 2);
				grid.MinHeight = 16;
				break;

			case LineKind.Code:
				grid.Background = LiveBrush("CodeBackground", "#22808080");
				Grid.SetColumnSpan(new TextBlock { Text = row.Text.Length == 0 ? " " : row.Text, FontFamily = new FontFamily("Consolas"), FontSize = 12 }.AddTo(grid), 2);
				grid.MinHeight = 18;
				break;

			default:
				Grid.SetColumnSpan(LiveBlock(info.Content, 14, Look.None, null, grid), 2);
				break;
		}

		return grid;
	}

	private TextBlock Marker(string text, double size) {
		return new TextBlock {
			Text = text,
			FontSize = size,
			Foreground = LiveBrush("ActiveTab", "#3794FF"),
			VerticalAlignment = VerticalAlignment.Top,
			Margin = new Thickness(0, 0, 0, 0)
		};
	}

	// The line's words as runs: bold, italic, strike, code, links.
	private TextBlock LiveBlock(string text, double size, Look baseLook, Brush? brush, Grid? into = null) {
		var block = new TextBlock {
			FontSize = size,
			TextWrapping = TextWrapping.Wrap,
			VerticalAlignment = VerticalAlignment.Top,
			IsTextSelectionEnabled = false
		};

		if (brush is not null) {
			block.Foreground = brush;
		}

		foreach (var piece in LiveFormat.Inline(text)) {
			block.Inlines.Add(LiveRun(piece, baseLook, brush));
		}

		into?.Children.Add(block);
		return block;
	}

	private Run LiveRun(Piece piece, Look baseLook, Brush? brush) {
		var look = piece.Look | baseLook;
		var run = new Run { Text = piece.Text };

		if (look.HasFlag(Look.Bold)) {
			run.FontWeight = FontWeights.Bold;
		}

		if (look.HasFlag(Look.Italic)) {
			run.FontStyle = Windows.UI.Text.FontStyle.Italic;
		}

		var decorations = Windows.UI.Text.TextDecorations.None;

		if (look.HasFlag(Look.Strike)) {
			decorations |= Windows.UI.Text.TextDecorations.Strikethrough;
		}

		if (look.HasFlag(Look.Link)) {
			decorations |= Windows.UI.Text.TextDecorations.Underline;
		}

		if (decorations != Windows.UI.Text.TextDecorations.None) {
			run.TextDecorations = decorations;
		}

		if (look.HasFlag(Look.Code)) {
			run.FontFamily = new FontFamily("Consolas");
			run.Foreground = LiveBrush("CodeWord", "#CE9178");
		} else if (look.HasFlag(Look.Link)) {
			run.Foreground = LiveBrush("LinkWord", "#3794FF");
		} else if (brush is not null) {
			run.Foreground = brush;
		}

		return run;
	}

	// --- editing one line -----------------------------------------------------------------

	private void ActivateRow(LiveRow row, int caret) {
		if (liveStack is null || !rows.Contains(row)) {
			return;
		}

		if (ReferenceEquals(activeRow, row) && activeBox is { } already) {
			FocusBox(already, caret);
			return;
		}

		DeactivateRow();
		var box = MakeBox(row);
		SwapElement(row, box);
		activeRow = row;
		activeBox = box;
		FocusBox(box, caret);
	}

	// The line being edited goes back to a drawn line.
	private void DeactivateRow() {
		if (activeRow is not { } row || activeBox is not { } box) {
			return;
		}

		activeRow = null;
		activeBox = null;
		var wasFence = LiveFormat.IsFence(row.Text);
		row.Text = box.Text;

		// A line that became (or stopped being) a ``` line changes the lines after it.
		if (wasFence != LiveFormat.IsFence(row.Text)) {
			RebuildAll(-1, 0);
			return;
		}

		SwapElement(row, RenderRow(row));
	}

	private TextBox MakeBox(LiveRow row) {
		var wash = LiveBrush("ActiveLine", "#223794FF")!;
		var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

		var box = new TextBox {
			Text = row.Text,
			AcceptsReturn = false,
			TextWrapping = TextWrapping.Wrap,
			FontFamily = new FontFamily("Consolas"),
			FontSize = 12,
			MinHeight = 24,
			Padding = new Thickness(6, 4, 6, 4),
			BorderThickness = new Thickness(0),
			IsSpellCheckEnabled = false,
			Background = wash
		};

		// The box looks the same focused, hovered or not: a wash behind the line and no frame.
		foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" }) {
			box.Resources[key] = wash;
		}

		foreach (var key in new[] { "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" }) {
			box.Resources[key] = clear;
		}

		box.TextChanged += (_, _) => OnBoxChanged(row, box);
		box.PreviewKeyDown += (_, e) => OnBoxKey(row, box, e);
		box.KeyDown += (_, e) => OnBoxKey(row, box, e);
		return box;
	}

	private void FocusBox(TextBox box, int caret) {
		void Place() {
			if (!ReferenceEquals(activeBox, box)) {
				return;
			}

			box.Focus(FocusState.Programmatic);
			box.SelectionStart = Math.Clamp(caret, 0, box.Text.Length);
			box.SelectionLength = 0;
			box.StartBringIntoView();
		}

		box.Loaded += (_, _) => Place();
		View.DispatcherQueue.TryEnqueue(Place);
	}

	private static bool IsDown(VirtualKey key) {
		return Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
	}

	private void OnBoxChanged(LiveRow row, TextBox box) {
		// TextChanged can come after the code that set the text has finished: nothing new was typed then.
		if (syncing || !ReferenceEquals(activeRow, row) || box.Text == row.Text) {
			return;
		}

		// Line breaks that got in (dropped text): the lines are split here.
		if (box.Text.Contains('\r') || box.Text.Contains('\n')) {
			var pieces = Normalize(box.Text).Split('\n');
			PushUndo();
			ReplaceRow(row, pieces, pieces[^1].Length);
			return;
		}

		var now = DateTime.UtcNow;

		// A burst of typing in one line is one undo step.
		if (!ReferenceEquals(lastTypedRow, row) || (now - lastTyped).TotalMilliseconds > 1200) {
			PushUndo();
		}

		lastTypedRow = row;
		lastTyped = now;
		row.Text = box.Text;
		SyncDraft();
	}

	private void OnBoxKey(LiveRow row, TextBox box, KeyRoutedEventArgs e) {
		if (e.Handled || !ReferenceEquals(activeRow, row)) {
			return;
		}

		// Hooked as PreviewKeyDown and KeyDown (one of them may not be raised here): a key already
		// dealt with a few milliseconds ago by the other isn't done twice.
		if (e.Key == lastHandledKey && Environment.TickCount64 - lastHandledAt < 6) {
			e.Handled = true;
			return;
		}

		var ctrl = IsDown(VirtualKey.Control);
		var shift = IsDown(VirtualKey.Shift);
		var selecting = box.SelectionLength > 0;

		try {
			switch (e.Key) {
				case VirtualKey.Enter when ctrl:
					e.Handled = true;
					ChangeActive(LiveFormat.ToggleDone);
					break;

				case VirtualKey.Enter:
					e.Handled = true;
					Split(row, box);
					break;

				case VirtualKey.Back when !selecting && !ctrl:
					e.Handled = Backspace(row, box);
					break;

				case VirtualKey.Delete when !selecting && !ctrl && box.SelectionStart >= box.Text.Length:
					e.Handled = MergeNext(row, box);
					break;

				case VirtualKey.Up when !shift && !ctrl:
					e.Handled = true;
					Move(row, -1, box.SelectionStart);
					break;

				case VirtualKey.Down when !shift && !ctrl:
					e.Handled = true;
					Move(row, 1, box.SelectionStart);
					break;

				case VirtualKey.Tab:
					e.Handled = true;
					ChangeActive(shift ? LiveFormat.Outdent : LiveFormat.Indent);
					break;

				case VirtualKey.Escape:
					e.Handled = true;
					DeactivateRow();
					break;

				case VirtualKey.B when ctrl:
					e.Handled = true;
					WrapActive("**");
					break;

				case VirtualKey.I when ctrl:
					e.Handled = true;
					WrapActive("*");
					break;

				case VirtualKey.S when ctrl:
					e.Handled = true;
					SaveActive();
					break;

				case VirtualKey.Z when ctrl:
					e.Handled = true;

					if (shift) {
						Redo();
					} else {
						Undo();
					}

					break;

				case VirtualKey.Y when ctrl:
					e.Handled = true;
					Redo();
					break;

				case VirtualKey.V when ctrl && !shift:
					e.Handled = true;
					PasteAsync(row, box).Forget(Host, "Pasting into the note");
					break;
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or ArgumentOutOfRangeException) {
			Host.Report($"Format view: {exception.Message}", isError: true);
		}

		if (e.Handled) {
			lastHandledKey = e.Key;
			lastHandledAt = Environment.TickCount64;
		}
	}

	// The box's text and caret, set by code (not typed).
	private void SetBox(LiveRow row, TextBox box, string text, int caret) {
		syncing = true;

		try {
			box.Text = text;
		}
		finally {
			syncing = false;
		}

		row.Text = text;
		box.SelectionStart = Math.Clamp(caret, 0, text.Length);
		box.SelectionLength = 0;
		SyncDraft();
	}

	// Enter: the line breaks at the caret; a list goes on with the next item, and ends on an empty one.
	private void Split(LiveRow row, TextBox box) {
		var text = box.Text;
		var start = Math.Clamp(box.SelectionStart, 0, text.Length);
		var end = Math.Clamp(start + box.SelectionLength, start, text.Length);
		var before = text[..start];
		var after = text[end..];
		var info = LiveFormat.Classify(text, row.InFence);

		// Inside a code block a line is only text.
		string? next = null;
		var ends = false;

		if (info.Kind is not (LineKind.Code or LineKind.Fence)) {
			next = LiveFormat.Continue(before, out ends);
		}

		PushUndo();

		if (next is not null && ends && after.Length == 0) {
			SetBox(row, box, "", 0);
			return;
		}

		var made = (next ?? "") + after;
		var index = rows.IndexOf(row);
		SetBox(row, box, before, before.Length);

		if (LiveFormat.IsFence(text) || LiveFormat.IsFence(made)) {
			rows.Insert(index + 1, new LiveRow(made));
			RebuildAll(index + 1, (next ?? "").Length);
			return;
		}

		var added = new LiveRow(made) { InFence = row.InFence };
		DeactivateRow();
		rows.Insert(index + 1, added);
		added.Element = RenderRow(added);
		liveStack!.Children.Insert(index + 1, added.Element);
		ActivateRow(added, (next ?? "").Length);
		SyncDraft();
	}

	// Backspace at the start of a line: a marker (- [ ], 1., #, >) goes first, then the line joins the one above.
	private bool Backspace(LiveRow row, TextBox box) {
		var caret = box.SelectionStart;
		var info = LiveFormat.Classify(box.Text, row.InFence);

		if (caret > 0 && caret <= info.PrefixLength && info.Kind is LineKind.Heading or LineKind.Task or LineKind.Bullet or LineKind.Numbered or LineKind.Quote) {
			PushUndo();
			SetBox(row, box, box.Text[info.PrefixLength..], 0);
			return true;
		}

		if (caret > 0) {
			return false;
		}

		var index = rows.IndexOf(row);

		if (index <= 0) {
			return false;
		}

		PushUndo();
		var above = rows[index - 1];
		var joinAt = above.Text.Length;
		var fenced = LiveFormat.IsFence(above.Text) || LiveFormat.IsFence(box.Text);
		above.Text += box.Text;
		liveStack!.Children.Remove(row.Element!);
		rows.RemoveAt(index);
		activeRow = null;
		activeBox = null;

		if (fenced) {
			RebuildAll(index - 1, joinAt);
		} else {
			ActivateRow(above, joinAt);
			SyncDraft();
		}

		return true;
	}

	// Delete at the end of a line: the next line joins it.
	private bool MergeNext(LiveRow row, TextBox box) {
		var index = rows.IndexOf(row);

		if (index < 0 || index >= rows.Count - 1) {
			return false;
		}

		PushUndo();
		var below = rows[index + 1];
		var joinAt = box.Text.Length;
		var fenced = LiveFormat.IsFence(below.Text) || LiveFormat.IsFence(box.Text);
		liveStack!.Children.Remove(below.Element!);
		rows.RemoveAt(index + 1);
		SetBox(row, box, box.Text + below.Text, joinAt);

		if (fenced) {
			RebuildAll(index, joinAt);
		}

		return true;
	}

	private void Move(LiveRow row, int by, int caret) {
		var target = rows.IndexOf(row) + by;

		if (target >= 0 && target < rows.Count) {
			ActivateRow(rows[target], caret);
		}
	}

	// A tick box clicked on a drawn line.
	private void TickRow(LiveRow row) {
		PushUndo();
		row.Text = LiveFormat.ToggleDone(row.Text);
		SwapElement(row, RenderRow(row));
		SyncDraft();
	}

	// A line replaced by several (pasted text, dropped text).
	private void ReplaceRow(LiveRow row, IReadOnlyList<string> lines, int caretInLast) {
		var index = rows.IndexOf(row);

		if (index < 0) {
			return;
		}

		activeRow = null;
		activeBox = null;
		rows.RemoveAt(index);
		rows.InsertRange(index, lines.Select(line => new LiveRow(line)));
		RebuildAll(index + lines.Count - 1, caretInLast);
	}

	private async Task PasteAsync(LiveRow row, TextBox box) {
		var content = Clipboard.GetContent();

		if (!content.Contains(StandardDataFormats.Text)) {
			return;
		}

		var pasted = Normalize(await content.GetTextAsync());

		if (disposed || pasted.Length == 0 || !ReferenceEquals(activeRow, row)) {
			return;
		}

		var text = box.Text;
		var start = Math.Clamp(box.SelectionStart, 0, text.Length);
		var end = Math.Clamp(start + box.SelectionLength, start, text.Length);
		var parts = pasted.Split('\n');
		PushUndo();

		if (parts.Length == 1) {
			SetBox(row, box, text[..start] + parts[0] + text[end..], start + parts[0].Length);
			return;
		}

		var lines = new List<string> { text[..start] + parts[0] };
		lines.AddRange(parts[1..^1]);
		lines.Add(parts[^1] + text[end..]);
		ReplaceRow(row, lines, parts[^1].Length);
	}

	// --- the bar: the line being edited (or the last one) ---------------------------------

	private bool EnsureActive(out LiveRow row, out TextBox box) {
		if (activeRow is null && rows.Count > 0 && live) {
			ActivateRow(rows[^1], rows[^1].Text.Length);
		}

		row = activeRow!;
		box = activeBox!;
		return activeRow is not null && activeBox is not null
			&& LiveFormat.Classify(activeBox.Text, activeRow.InFence).Kind is not (LineKind.Fence or LineKind.Code);
	}

	private void ChangeActive(Func<string, string> change) {
		if (!EnsureActive(out var row, out var box)) {
			return;
		}

		var before = box.Text;
		var after = change(before);

		if (after == before) {
			box.Focus(FocusState.Programmatic);
			return;
		}

		PushUndo();
		SetBox(row, box, after, box.SelectionStart + after.Length - before.Length);
		box.Focus(FocusState.Programmatic);
	}

	private void WrapActive(string mark) {
		if (!EnsureActive(out var row, out var box)) {
			return;
		}

		var (line, start, length) = LiveFormat.Wrap(box.Text, box.SelectionStart, box.SelectionLength, mark, mark);
		PushUndo();
		SetBox(row, box, line, start);
		box.SelectionLength = Math.Clamp(length, 0, line.Length - box.SelectionStart);
		box.Focus(FocusState.Programmatic);
	}

	// --- undo -----------------------------------------------------------------------------

	private LiveSnapshot Capture() {
		return new LiveSnapshot([.. rows.Select(row => row.Text)], activeRow is null ? -1 : rows.IndexOf(activeRow), activeBox?.SelectionStart ?? 0);
	}

	private void PushUndo() {
		undoList.Add(Capture());
		redoList.Clear();

		if (undoList.Count > MaxUndo) {
			undoList.RemoveAt(0);
		}
	}

	private void Undo() {
		if (undoList.Count == 0 || liveStack is null) {
			return;
		}

		redoList.Add(Capture());
		Restore(undoList[^1]);
		undoList.RemoveAt(undoList.Count - 1);
	}

	private void Redo() {
		if (redoList.Count == 0 || liveStack is null) {
			return;
		}

		undoList.Add(Capture());
		Restore(redoList[^1]);
		redoList.RemoveAt(redoList.Count - 1);
	}

	private void Restore(LiveSnapshot snapshot) {
		lastTypedRow = null;
		rows.Clear();
		rows.AddRange(snapshot.Lines.Select(line => new LiveRow(line)));
		RebuildAll(snapshot.Row, snapshot.Caret);
	}
}

internal static class LiveElementExtensions {
	// Adds the element to the grid and gives it back.
	public static T AddTo<T>(this T element, Grid grid) where T : FrameworkElement {
		grid.Children.Add(element);
		return element;
	}
}
