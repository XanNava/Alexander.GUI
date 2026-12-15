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

public sealed partial class CommandWindowPanel
{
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
		var count = search.Length == 0 ? 0 : allLines.Count(line => !ReferenceEquals(line, tailRow) && Matches(line.Text));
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

		var matches = allLines.Where(line => !ReferenceEquals(line, tailRow) && Matches(line.Text)).ToList();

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
