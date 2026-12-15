using System.Text;
using System.Text.RegularExpressions;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

using Windows.System;

namespace Alexander.Gui.Panels.Editor;

// What the editor remembers between reloads and restarts: the open files
// (in tab order) and which one was showing.
internal sealed class EditorState {
	public List<string> Files { get; set; } = [];
	public string? Active { get; set; }
}

// Text editor - logic. Files open in tabs (PanelKeys.EditorOpen from any
// panel, PanelActions.OpenInEditor). Reading shows the text with important
// words picked out (errors red, warnings amber, successes green, times
// grey - the brushes are in the .xaml); Edit switches to plain text you
// can change, and Save (Ctrl+S) writes it back with the file's own
// encoding and line endings. A file that changes on disk while unchanged
// here (a log being written) is shown again by itself, staying at the end
// if you were there.
[Panel(PanelActions.EditorId, "Text editor", Xaml = "Editor/TextEditorPanel.xaml", IsTool = false, Icon = 0xE70F, Group = PanelGroup.Application,
	Documents = ".txt;.log;.md;.json;.wrk;.xml;.cs;.xaml;.csproj;.props;.ps1;.bat;.cmd;.sh;.ini;.cfg;.yml;.yaml;.csv;*")]
public sealed partial class TextEditorPanel : PanelLogic {
	private const string StateKey = "editor";

	// Bigger files open without highlights (one run per word would be slow);
	// much bigger ones don't open here at all.
	private const long MaxHighlighted = 1_000_000;
	private const long MaxOpened = 20_000_000;

	private sealed class OpenFile(string path) {
		public string Path { get; } = path;
		public string Text { get; set; } = "";      // as on disk, line breaks as \n
		public string? Draft { get; set; }          // your changes, not saved yet
		public bool Dirty => Draft is not null && Draft != Text;
		public string NewLine { get; set; } = Environment.NewLine;
		public Encoding Encoding { get; set; } = new UTF8Encoding(false);
		public long Size { get; set; }
		public bool Binary { get; set; }            // not text: shown as ASCII, read-only
		public bool ChangedOnDisk { get; set; }
		public DateTime IgnoreChangesUntil { get; set; }
		public FileSystemWatcher? Watcher { get; set; }
		public int ReloadVersion;
	}

	[GeneratedRegex(@"(?<error>\b(?:errors?|fail(?:ed|s|ure|ing)?|exceptions?|fatal|refus(?:ed|al)|denied|crash(?:ed)?|unhandled)\b)" +
		@"|(?<warning>\b(?:warn(?:ing|ings)?|stopped|time(?:d)? ?out|deprecated|skipped)\b)" +
		@"|(?<good>\b(?:succeeded|success(?:ful)?|passed|done|ready|reloaded|saved)\b)" +
		@"|(?<time>\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:[+-]\d{2}:\d{2}|Z)?)",
		RegexOptions.IgnoreCase | RegexOptions.Multiline)]
	private static partial Regex Highlights();

	private readonly List<OpenFile> files = [];
	private OpenFile? active;
	private bool editing;
	private bool showingBox;   // while EditBox.Text is being set by code
	private int showVersion;   // which text is to be shown (Activate soon)
	private bool disposed;

	private StackPanel tabs = null!;
	private TextBlock filePath = null!;
	private ToggleButton editToggle = null!;
	private Button save = null!;
	private ScrollViewer viewScroll = null!;
	private TextBlock viewText = null!;
	private ScrollViewer editScroll = null!;
	private TextBox editBox = null!;
	private TextBlock status = null!;
	private TextBlock emptyText = null!;

	protected override void OnAttached() {
		tabs = Part<StackPanel>("Tabs");
		filePath = Part<TextBlock>("FilePath");
		editToggle = Part<ToggleButton>("EditToggle");
		save = Part<Button>("Save");
		viewScroll = Part<ScrollViewer>("ViewScroll");
		viewText = Part<TextBlock>("ViewText");
		editScroll = Part<ScrollViewer>("EditScroll");
		editBox = Part<TextBox>("EditBox");
		status = Part<TextBlock>("Status");
		emptyText = Part<TextBlock>("EmptyText");

		// The shared drawn scroll bars (Templates/ScrollArea.xaml).
		ScrollArea.Apply(viewScroll, Host);
		ScrollArea.Apply(editScroll, Host);

		editToggle.Click += (_, _) => SetEditing(editToggle.IsChecked == true);
		save.Click += (_, _) => SaveActive();
		Part<Button>("Reload").Click += (_, _) => ReloadActiveAsync().Forget(Host, "Reloading");
		Part<Button>("ShowInFolders").Click += (_, _) => {
			if (active is not null) {
				PanelActions.ShowInFoldersAndFiles(Host, active.Path);
			}
		};

		editBox.TextChanged += (_, _) => {
			if (!showingBox && active is not null) {
				active.Draft = Normalize(editBox.Text);
				ShowTabs();
				ShowStatus();
			}

			TextArea.KeepCaretInView(editBox, editScroll);
		};

		editBox.SelectionChanged += (_, _) => TextArea.KeepCaretInView(editBox, editScroll);

		editBox.KeyDown += (_, e) => {
			var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
				.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

			if (ctrl && e.Key == VirtualKey.S) {
				SaveActive();
				e.Handled = true;
			}
		};

		AttachFormat();

		// A document service window: one file each (IPanelHost.OpenDocument), in
		// the Text editor's group of tabs - the group is the tab strip, so
		// this panel has none of its own. Without a file (View > Panels) it's
		// empty.
		if (Host.DocumentPath is { Length: > 0 } document) {
			Open(document);
		}
	}

	// The tab's ✕: unsaved changes ask first.
	public override async Task<bool> CanCloseAsync() {
		if (active is not { Dirty: true } file) {
			return true;
		}

		var dialog = new ContentDialog {
			Title = $"Save changes to {System.IO.Path.GetFileName(file.Path)}?",
			Content = file.Path,
			PrimaryButtonText = "Save",
			SecondaryButtonText = "Don't save",
			CloseButtonText = "Cancel",
			DefaultButton = ContentDialogButton.Primary
		};

		var answer = await Host.ShowDialogAsync(dialog);
		return answer == ContentDialogResult.Secondary || answer == ContentDialogResult.Primary && Save(file);
	}

	public override void Dispose() {
		FlushNotes();
		disposed = true;

		foreach (var file in files) {
			file.Watcher?.Dispose();
		}

		base.Dispose();
	}

	// --- opening and closing ------------------------------------------------

	private void Open(string path, bool activate = true, bool remember = true) {
		string full;

		try {
			full = System.IO.Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) {
			Host.Report($"Can't open \"{path}\": {exception.Message}", isError: true);
			return;
		}

		if (files.FirstOrDefault(file => PanelKit.SamePath(file.Path, full, Host.PathComparison)) is { } open) {
			if (activate && open != active) {
				Activate(open, soon: true);
			}

			return;
		}

		var opened = new OpenFile(full);

		try {
			Load(opened);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException) {
			Host.Report($"Can't open {full}: {exception.Message}", isError: true);
			return;
		}

		Watch(opened);
		files.Add(opened);

		// The notepad button's note opens as a note: the Format view, the caret ready to type.
		if (liveStack is not null && !opened.Binary && LiveFormat.Applies(full) && LiveFormat.IsNote(full)) {
			live = true;
			editing = false;
		}

		if (activate) {
			// A log: start at its end, where the latest is.
			Activate(opened, soon: true, toEnd: LooksLikeLog(full));
		} else {
			ShowTabs();
		}

		if (remember) {
			Remember();
		}
	}

	private async Task CloseAsync(OpenFile file) {
		if (file.Dirty) {
			var dialog = new ContentDialog {
				Title = $"Save changes to {System.IO.Path.GetFileName(file.Path)}?",
				Content = file.Path,
				PrimaryButtonText = "Save",
				SecondaryButtonText = "Don't save",
				CloseButtonText = "Cancel",
				DefaultButton = ContentDialogButton.Primary
			};

			var answer = await Host.ShowDialogAsync(dialog);

			if (answer == ContentDialogResult.None || answer == ContentDialogResult.Primary && !Save(file)) {
				return;
			}
		}

		file.Watcher?.Dispose();
		var index = files.IndexOf(file);
		files.Remove(file);

		if (active == file) {
			Activate(files.Count == 0 ? null : files[Math.Clamp(index, 0, files.Count - 1)]);
		} else {
			ShowTabs();
		}

		Remember();
	}

	// Which files are open is the layout's now (each window knows its file).
	private void Remember() {
	}

	private static bool LooksLikeLog(string path) {
		var name = System.IO.Path.GetFileName(path);
		return name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || name.Contains("log", StringComparison.OrdinalIgnoreCase);
	}

	// --- reading and writing ------------------------------------------------

	// Shared read access: a log being written can still be opened.
	private static void Load(OpenFile file) {
		var info = new FileInfo(file.Path);

		if (!info.Exists) {
			throw new IOException("It doesn't exist.");
		}

		if (info.Length > MaxOpened) {
			throw new InvalidOperationException($"it's {info.Length / 1_000_000:N0} MB - too big for the Text editor.");
		}

		byte[] bytes;

		using (var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
			using var copy = new MemoryStream();
			stream.CopyTo(copy);
			bytes = copy.ToArray();
		}

		file.Size = bytes.Length;
		file.ChangedOnDisk = false;
		file.Binary = IsBinary(bytes);

		if (file.Binary) {
			file.Encoding = new UTF8Encoding(false);
			file.NewLine = "\n";
			file.Text = AsAscii(bytes);
			return;
		}

		using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
		var raw = reader.ReadToEnd();

		file.Encoding = reader.CurrentEncoding;
		file.NewLine = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : raw.Contains('\n') ? "\n" : Environment.NewLine;
		file.Text = Normalize(raw);
	}

	// Not text (an image, a program...): a NUL byte, or many control
	// characters, near the start. A UTF-16 file (its BOM) is text.
	private static bool IsBinary(byte[] bytes) {
		if (bytes is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..]) {
			return false;
		}

		var sample = bytes.AsSpan(0, Math.Min(bytes.Length, 8000));
		var control = 0;

		foreach (var value in sample) {
			if (value == 0) {
				return true;
			}

			if (value < 0x20 && value is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0C or 0x1B)) {
				control++;
			}
		}

		return sample.Length > 0 && control * 10 > sample.Length;
	}

	// A binary file shown as text: each byte as its ASCII character, "."
	// where it isn't a printable one, in lines of BinaryLine bytes (its own
	// line breaks would make lines thousands long). The first MaxBinaryShown
	// bytes only - it's for a look, not for reading a whole image; and a
	// text view much taller than ~16,000px (about 1,000 lines) doesn't draw
	// properly here (a 1.5 MB image as text was 271,000px: the panel broke).
	private const int BinaryLine = 64;
	private const int MaxBinaryShown = 48 * 1024;

	private static string AsAscii(byte[] bytes) {
		var shown = Math.Min(bytes.Length, MaxBinaryShown);
		var text = new StringBuilder(shown + shown / BinaryLine + 64);

		for (var index = 0; index < shown; index++) {
			if (index > 0 && index % BinaryLine == 0) {
				text.Append('\n');
			}

			var value = bytes[index];
			text.Append(value is >= 0x20 and < 0x7F ? (char)value : '.');
		}

		if (shown < bytes.Length) {
			text.Append($"\n… the first {shown:N0} of {bytes.Length:N0} bytes shown");
		}

		return text.ToString();
	}

	// Line breaks as \n (a TextBox gives \r).
	private static string Normalize(string text) {
		return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
	}

	private void SaveActive() {
		if (active is not null && Save(active)) {
			ShowActive();
		}
	}

	// Your changes to disk, in the file's own encoding and line endings.
	private bool Save(OpenFile file, bool quiet = false) {
		if (file.Draft is not { } draft) {
			return true;
		}

		try {
			file.IgnoreChangesUntil = DateTime.UtcNow.AddSeconds(1);
			File.WriteAllText(file.Path, draft.Replace("\n", file.NewLine, StringComparison.Ordinal), file.Encoding);
			file.Text = draft;
			file.Draft = null;
			file.ChangedOnDisk = false;
			file.Size = new FileInfo(file.Path).Length;

			if (!quiet) {
				Host.Report($"Saved {file.Path}", isError: false);
			}

			ShowTabs();
			return true;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			Host.Report($"Couldn't save {file.Path}: {exception.Message}", isError: true);
			return false;
		}
	}

	private async Task ReloadActiveAsync() {
		if (active is not { } file) {
			return;
		}

		if (file.Dirty) {
			var dialog = new ContentDialog {
				Title = "Read the file again?",
				Content = "Your changes that aren't saved will be lost.",
				PrimaryButtonText = "Read it again",
				CloseButtonText = "Cancel"
			};

			if (await Host.ShowDialogAsync(dialog) != ContentDialogResult.Primary) {
				return;
			}
		}

		try {
			Load(file);
			file.Draft = null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException) {
			Host.Report($"Can't read {file.Path}: {exception.Message}", isError: true);
			return;
		}

		ShowTabs();
		ShowActive();
	}

	// Changes on disk: shown again by itself when there's nothing of yours
	// to lose; otherwise just noted (⟳ reads it again).
	private void Watch(OpenFile file) {
		try {
			var watcher = new FileSystemWatcher(System.IO.Path.GetDirectoryName(file.Path)!, System.IO.Path.GetFileName(file.Path)) {
				NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
			};

			watcher.Changed += (_, _) => ChangedOnDiskAsync(file).Forget(Host, "Following a file");
			watcher.Created += (_, _) => ChangedOnDiskAsync(file).Forget(Host, "Following a file");
			watcher.EnableRaisingEvents = true;
			file.Watcher = watcher;
		}
		catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException) {
			// Not followed; ⟳ still reads it again.
		}
	}

	// From a watcher thread: settle (writes come in bursts), then on the UI thread.
	private async Task ChangedOnDiskAsync(OpenFile file) {
		var mine = Interlocked.Increment(ref file.ReloadVersion);
		await Task.Delay(300);

		if (mine != Volatile.Read(ref file.ReloadVersion) || disposed) {
			return;
		}

		View.DispatcherQueue.TryEnqueue(() => {
			if (disposed || !files.Contains(file) || DateTime.UtcNow < file.IgnoreChangesUntil) {
				return;
			}

			if (file.Dirty) {
				file.ChangedOnDisk = true;

				if (file == active) {
					ShowStatus();
				}

				return;
			}

			var atEnd = file == active && viewScroll.VerticalOffset >= viewScroll.ScrollableHeight - 4;

			try {
				Load(file);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException) {
				return;
			}

			if (file == active && !editing) {
				var (x, y) = (viewScroll.HorizontalOffset, viewScroll.VerticalOffset);
				ShowActive();

				if (atEnd) {
					ScrollToEnd();
				} else {
					viewScroll.UpdateLayout();
					viewScroll.ChangeView(x, y, null, disableAnimation: true);
				}
			} else if (file == active) {
				ShowStatus();
			}
		});
	}

	// --- showing ------------------------------------------------------------

	// soon: the tabs, path and status first, and the text a moment later -
	// laying out a lot of text holds the UI thread, and the tabs should be
	// drawn (with the new one marked) before that, not after. toEnd: then
	// scroll to the end (a log).
	private void Activate(OpenFile? file, bool soon = false, bool toEnd = false) {
		active = file;
		ShowTabs();
		Remember();

		if (!soon || file is null) {
			ShowActive();

			if (toEnd) {
				ScrollToEnd();
			}

			return;
		}

		var mine = ++showVersion;
		filePath.Text = file.Path;
		ToolTipService.SetToolTip(filePath, file.Path);
		ShowStatus();
		ShowSoonAsync(mine, toEnd).Forget(Host, "Showing a file");
	}

	private async Task ShowSoonAsync(int version, bool toEnd) {
		// A frame or two, so the tabs are drawn first.
		await Task.Delay(30);

		View.DispatcherQueue.TryEnqueue(() => {
			if (disposed || version != showVersion) {
				return;   // switched again meanwhile, or shown already
			}

			ShowActive();

			if (toEnd) {
				ScrollToEnd();
			}
		});
	}

	private void SetEditing(bool on) {
		// A binary file can't be edited here (saving the ASCII would wreck it).
		editing = on && active?.Binary != true;

		if (editing) {
			live = false;   // Edit and Format are two ways to change the text: one at a time
		}

		ShowActive();

		if (editing) {
			editBox.Focus(FocusState.Programmatic);
		}
	}

	private void ShowActive() {
		showVersion++;   // a text still waiting to be shown (Activate soon) isn't needed now

		if (active?.Binary == true) {
			editing = false;
		}

		// Format is for text notes that aren't too big; anything else falls back to Read.
		if (live && (active is null || !CanFormat(active) || !LiveFits(active.Draft ?? active.Text))) {
			if (active is not null && CanFormat(active)) {
				Host.Report($"{System.IO.Path.GetFileName(active.Path)} is too big for the Format view - Read and Edit still work.", isError: false);
			}

			live = false;
		}

		editToggle.IsChecked = editing;
		var has = active is not null;
		emptyText.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
		filePath.Text = active?.Path ?? "";
		ToolTipService.SetToolTip(filePath, active?.Path);
		editToggle.IsEnabled = has && active?.Binary != true;

		if (formatToggle is not null) {
			formatToggle.IsChecked = live;
			formatToggle.IsEnabled = active is not null && CanFormat(active);
		}

		if (formatBar is not null) {
			formatBar.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
		}

		if (active is null) {
			viewText.Inlines.Clear();
			viewText.Text = "";
			SetBox("");
			ClearLive();
			viewScroll.Visibility = Visibility.Collapsed;
			editScroll.Visibility = Visibility.Collapsed;

			if (liveScroll is not null) {
				liveScroll.Visibility = Visibility.Collapsed;
			}

			ShowStatus();
			return;
		}

		var text = active.Draft ?? active.Text;

		if (live) {
			viewScroll.Visibility = Visibility.Collapsed;
			editScroll.Visibility = Visibility.Collapsed;
			liveScroll!.Visibility = Visibility.Visible;
			ShowLive(active);
		} else if (editing) {
			ClearLive();
			SetBox(text);
			viewScroll.Visibility = Visibility.Collapsed;
			editScroll.Visibility = Visibility.Visible;

			if (liveScroll is not null) {
				liveScroll.Visibility = Visibility.Collapsed;
			}
		} else {
			ClearLive();
			ShowHighlighted(text, active.Size <= MaxHighlighted && !active.Binary);
			editScroll.Visibility = Visibility.Collapsed;
			viewScroll.Visibility = Visibility.Visible;

			if (liveScroll is not null) {
				liveScroll.Visibility = Visibility.Collapsed;
			}
		}

		ShowStatus();
	}

	private void SetBox(string text) {
		showingBox = true;

		try {
			editBox.Text = text;
		}
		finally {
			showingBox = false;
		}
	}

	private void ScrollToEnd() {
		var scroll = editing ? editScroll : viewScroll;
		scroll.UpdateLayout();
		scroll.ChangeView(0, scroll.ScrollableHeight, null, disableAnimation: true);
	}

	// The text as runs: plain, with the important words in their colours.
	private void ShowHighlighted(string text, bool highlight) {
		viewText.Inlines.Clear();

		if (!highlight) {
			viewText.Text = text;
			return;
		}

		Brush? Brush(string key) => View.Resources.TryGetValue(key, out var value) ? value as Brush : null;

		var error = Brush("ErrorWord");
		var warning = Brush("WarningWord");
		var good = Brush("GoodWord");
		var time = Brush("TimeWord");
		var at = 0;

		foreach (Match match in Highlights().Matches(text)) {
			if (match.Index > at) {
				viewText.Inlines.Add(new Run { Text = text[at..match.Index] });
			}

			var run = new Run { Text = match.Value };
			var strong = match.Groups["error"].Success || match.Groups["warning"].Success;
			var color = match.Groups["error"].Success ? error
				: match.Groups["warning"].Success ? warning
				: match.Groups["good"].Success ? good
				: time;

			if (color is not null) {
				run.Foreground = color;
			}

			if (strong) {
				run.FontWeight = FontWeights.SemiBold;
			}

			viewText.Inlines.Add(run);
			at = match.Index + match.Length;
		}

		if (at < text.Length) {
			viewText.Inlines.Add(new Run { Text = text[at..] });
		}
	}

	private void ShowStatus() {
		save.IsEnabled = active?.Dirty == true;

		if (active is null) {
			status.Text = files.Count == 0 ? "" : "No file showing.";
			return;
		}

		if (active.Binary) {
			status.Text = $"{active.Size:N0} bytes · not text: each byte shown as its ASCII character (. where it isn't printable), {BinaryLine} to a line · read-only" +
				(active.ChangedOnDisk ? " · changed on disk - ⟳ to read it again" : "");
			return;
		}

		var text = active.Draft ?? active.Text;
		var lines = text.Length == 0 ? 0 : text.Count(character => character == '\n') + (text.EndsWith('\n') ? 0 : 1);
		var encoding = active.Encoding is UTF8Encoding utf8 ? (utf8.GetPreamble().Length > 0 ? "UTF-8 with BOM" : "UTF-8") : active.Encoding.WebName;
		var endings = active.NewLine == "\r\n" ? "CRLF" : "LF";

		status.Text = $"{lines:N0} lines · {encoding} · {endings} · " +
			(active.Dirty ? "changed - Save or Ctrl+S" : "saved") +
			(active.ChangedOnDisk ? " · changed on disk too - ⟳ to read it again" : "") +
			(!editing && !live && active.Size > MaxHighlighted ? " · too big to highlight" : "") +
			(live ? " · Format: click a line to edit it (Read and Edit select across lines)" : "");
	}

	// One tab per file: its name (● when changed), ✕ to close. The tabs are
	// made again only when the files change; otherwise (switching, a file
	// changed) the ones there are updated, so they never go blank while the
	// text redraws.
	private void ShowTabs() {
		var accent = View.Resources.TryGetValue("ActiveTab", out var value) ? value as Brush : null;
		var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

		var same = tabs.Children.Count == files.Count
			&& files.Select((file, index) => (tabs.Children[index] as FrameworkElement)?.Tag == file).All(match => match);

		if (!same) {
			MakeTabs();
		}

		for (var index = 0; index < files.Count; index++) {
			var file = files[index];

			if (tabs.Children[index] is Border { Child: StackPanel { Children: [Button name, ..] } } tab) {
				var label = System.IO.Path.GetFileName(file.Path) + (file.Dirty ? " ●" : "");

				if (name.Content as string != label) {
					name.Content = label;
				}

				tab.BorderBrush = file == active ? accent : transparent;
			}
		}
	}

	private void MakeTabs() {
		tabs.Children.Clear();

		foreach (var file in files) {
			var name = new Button {
				Content = System.IO.Path.GetFileName(file.Path) + (file.Dirty ? " ●" : ""),
				Padding = new Thickness(8, 0, 6, 1),
				MinHeight = 0,
				Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
				BorderThickness = new Thickness(0)
			};

			ToolTipService.SetToolTip(name, file.Path);
			name.Click += (_, _) => Activate(file, soon: true);

			var close = new Button {
				Content = "✕",
				FontSize = 10,
				Padding = new Thickness(4, 0, 4, 1),
				MinHeight = 0,
				MinWidth = 0,
				Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
				BorderThickness = new Thickness(0)
			};

			ToolTipService.SetToolTip(close, "Close (asks first if it's changed)");
			close.Click += (_, _) => CloseAsync(file).Forget(Host, "Closing a file");

			tabs.Children.Add(new Border {
				Tag = file,
				CornerRadius = new CornerRadius(4),
				BorderThickness = new Thickness(0, 0, 0, 2),
				Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { name, close } }
			});
		}
	}
}
