namespace Alexander.Gui.Panels;

// The script ClaudeApp runs (Windows PowerShell 5.1): everything that touches
// the Claude app's window. Kept as text so it reloads with the panels; ClaudeApp
// writes it to %TEMP%\Alexander\claude-app and starts it with -Action / -Request /
// -Result. To try it by hand: save Text as a .ps1 and run it with -Action status.
internal static class ClaudeAppScript {
	public const string Text = """
# Alexander's driver for the Claude desktop app's window (Windows PowerShell 5.1).
#   -Action status : is it open, is Claude responding, is there a prompt box
#   -Action read   : the open chat's text, and what came after your last message
#   -Action send   : paste the request's files and text into the prompt box, press
#                    Enter, wait until Claude has finished, then read its reply
# The request is a JSON file {text, files[], timeoutSeconds}; the answer is written
# to -Result as JSON {ok, error, open, title, busy, canSend, reply, all, timedOut}.
# Finding things and reading goes through UI Automation (no mouse); sending is real
# input: the window comes to the front, the prompt box gets the focus, Ctrl+V, Enter.
# The front is only borrowed for that: right after Enter it goes back to the window that had it,
# and Claude answers behind it (never minimized: a minimized window isn't drawn, so its chat
# stops updating). If the chat then shows no sign of life, or the list has to be scrolled to read
# a long reply, Claude comes forward again - and the front goes back once the reply is read.
param([string]$Action = 'status', [string]$Request = '', [string]$Result = '')

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class AlexanderWindows {
	[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
	[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
	[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int how);
	[DllImport("user32.dll")] public static extern bool IsIconic(IntPtr window);
	[DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
	[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
	[DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
}
"@

$AE = [System.Windows.Automation.AutomationElement]
$CT = [System.Windows.Automation.ControlType]
$Walker = [System.Windows.Automation.TreeWalker]::RawViewWalker
$EP = [System.Windows.Automation.Text.TextPatternRangeEndpoint]
$NoScroll = [System.Windows.Automation.ScrollPattern]::NoScroll
$BusyNames = @('Claude is responding', 'Currently streaming message')
$StopNames = @('Stop', 'Stop response', 'Stop generating', 'Interrupt')

function Write-Answer($answer) {
	$json = $answer | ConvertTo-Json -Depth 4 -Compress
	if ($Result) { [System.IO.File]::WriteAllText($Result, $json, (New-Object System.Text.UTF8Encoding($false))) } else { $json }
}

function Find-Window {
	Get-Process -Name 'claude' -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero } | Select-Object -First 1
}

# What matters in the window: the prompt box, the page, the message list, your
# last message, and whether Claude is still responding.
function Get-State($root) {
	$cache = New-Object System.Windows.Automation.CacheRequest
	$cache.Add($AE::NameProperty); $cache.Add($AE::ControlTypeProperty); $cache.Add($AE::ClassNameProperty)
	$scope = $cache.Activate()

	try { $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) }
	finally { $scope.Dispose() }

	# Usage: the usage button's name, as the app words it ("Usage: 12% of 5-hour limit").
	# Users: every message of yours the list holds now (its element and how it starts);
	# Gaps: the "Load earlier / later messages" buttons, where the list leaves messages out;
	# Scroll: what scrolls the list.
	$state = @{ Edit = $null; Doc = $null; Messages = $null; LastUser = $null; Busy = $false; Usage = $null; Count = $all.Count; Users = @(); Gaps = @(); Scroll = $null; Numbered = @{}; MaxNumber = 0 }

	foreach ($el in $all) {
		try { $c = $el.Cached; $name = $c.Name; $type = $c.ControlType; $class = $c.ClassName } catch { continue }

		# The prompt box is the one named "Prompt": an open document's editor is the same kind of box, and must never be pasted into.
		if ($type -eq $CT::Edit -and $name -eq 'Prompt') { $state.Edit = $el; $state.EditSure = $true }
		elseif ($type -eq $CT::Edit -and -not $state.EditSure -and ($class -match 'ProseMirror' -or $state.Edit -eq $null)) { $state.Edit = $el }
		elseif ($type -eq $CT::Document -and $state.Doc -eq $null) {
			# The page itself: the document that gives its text.
			$found = $null
			if ($el.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$found)) { $state.Doc = $el }
		}

		if ($name -eq 'Chat messages') { $state.Messages = $el }
		elseif ($name -like 'Show message actions for You said*') {
			$state.LastUser = $el
			try { $state.Users += @{ El = $Walker.GetParent($el); Said = ($name -replace '^Show message actions for You said:?\s*', '') } } catch { }
		}
		elseif ($type -eq $CT::Button -and $name -match '^Load (earlier|later) messages$') { $state.Gaps += $el }
		elseif ($name -match '^Message (\d+)$') {
			# Every message in the list is "Message n", counted from the chat's first.
			$number = [int]$Matches[1]
			$state.Numbered[$number] = $el
			if ($number -gt $state.MaxNumber) { $state.MaxNumber = $number }
		}
		elseif ($type -eq $CT::Button -and $name -like 'Usage:*') { $state.Usage = $name }
		elseif ($BusyNames -contains $name) { $state.Busy = $true }
		elseif ($type -eq $CT::Button -and $StopNames -contains $name) { $state.Busy = $true }
	}

	if ($state.LastUser) { try { $state.LastUser = $Walker.GetParent($state.LastUser) } catch { $state.LastUser = $null } }

	# The page the list is on: the window can hold other pages too (an artifact
	# or the browser pane beside the chat), and only the list's own gives its text.
	if ($state.Messages) {
		try {
			$at = $Walker.GetParent($state.Messages)
			for ($up = 0; $up -lt 60 -and $at -ne $null; $up++) {
				$found = $null
				if ($at.Current.ControlType -eq $CT::Document -and $at.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$found)) { $state.Doc = $at; break }
				$at = $Walker.GetParent($at)
			}
		}
		catch { }
	}

	# The list's scroller: the first thing above it that scrolls up and down.
	if ($state.Messages) {
		try {
			$at = $state.Messages
			for ($up = 0; $up -lt 4 -and $at -ne $null -and -not $state.Scroll; $up++) {
				$found = $null
				if ($at.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$found) -and $found.Current.VerticallyScrollable) { $state.Scroll = $found }
				$at = $Walker.GetParent($at)
			}
		}
		catch { }
	}

	return $state
}

function Flat($text) {
	if ($text -eq $null) { return '' }
	return (([string]$text) -replace '\s+', ' ').Trim().TrimEnd([char]0x2026, '.').Trim()
}

# Your message among the ones the list holds now: the last one that starts like
# needle (compared as text, spaces evened out); without a needle, the last one.
# MineNumber (set by a send): the sent message's number in the list - the one after
# the last there was before sending. That's it, whatever its text shows as (a long
# paste shows as an attachment, so its text can't be compared).
$script:MineNumber = 0

function Find-Mine($state, $needle) {
	if ($script:MineNumber -gt 0) {
		if ($state.Numbered.ContainsKey($script:MineNumber)) { return $state.Numbered[$script:MineNumber] }
		return $null
	}

	for ($index = $state.Users.Count - 1; $index -ge 0; $index--) {
		$user = $state.Users[$index]
		if (-not $needle) { return $user.El }

		$said = Flat $user.Said
		$length = [Math]::Min(40, [Math]::Min($said.Length, $needle.Length))
		if ($length -gt 0 -and $said.Substring(0, $length) -eq $needle.Substring(0, $length)) { return $user.El }
	}

	return $null
}

# The list's text in the pieces it holds (between its "Load ... messages" gaps).
# The piece with your message starts after it (Mine).
function Get-Pieces($state, $mine) {
	$pieces = @()
	$pattern = $state.Doc.GetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern)
	$whole = $pattern.RangeFromChild($state.Messages)
	$cuts = @()
	foreach ($gap in $state.Gaps) { try { $cuts += , ($pattern.RangeFromChild($gap)) } catch { } }
	$own = $null
	if ($mine) { try { $own = $pattern.RangeFromChild($mine) } catch { } }

	for ($index = 0; $index -le $cuts.Count; $index++) {
		try {
			$range = $whole.Clone()
			if ($index -gt 0) { $range.MoveEndpointByRange($EP::Start, $cuts[$index - 1], $EP::End) }
			if ($index -lt $cuts.Count) { $range.MoveEndpointByRange($EP::End, $cuts[$index], $EP::Start) }
			$piece = @{ Mine = $false; Text = '' }

			if ($own -and $own.CompareEndpoints($EP::Start, $range, $EP::Start) -ge 0 -and $own.CompareEndpoints($EP::End, $range, $EP::End) -le 0) {
				$range.MoveEndpointByRange($EP::Start, $own, $EP::End)
				$piece.Mine = $true
			}

			$piece.Text = Clean-Reply ($range.GetText(-1))
			$pieces += , $piece
		}
		catch { }
	}

	return , $pieces
}

# Where more carries on from have: the longest run of have's last lines found
# in more (with a real line in it, not just blanks or a word). Null: no overlap.
function Find-Overlap($have, $more) {
	$most = [Math]::Min(60, [Math]::Min($have.Count, $more.Count))

	for ($run = $most; $run -ge 1; $run--) {
		$from = $have.Count - $run
		$solid = $false
		for ($k = 0; $k -lt $run; $k++) { if ($have[$from + $k].Trim().Length -gt 8) { $solid = $true; break } }
		if (-not $solid) { continue }

		for ($at = 0; $at + $run -le $more.Count; $at++) {
			$same = $true
			for ($k = 0; $k -lt $run; $k++) { if ($have[$from + $k] -cne $more[$at + $k]) { $same = $false; break } }
			if ($same) { return @{ Run = $run; Next = $at + $run } }
		}
	}

	return $null
}

# Claude's whole reply, however long. The list only holds the messages near what
# shows, so: scroll up a page at a time (as the wheel would, through UI Automation
# - the mouse isn't touched) until your message is in it - found by comparing its
# text with needle - then back down a page at a time, adding what each page brings
# after what's already been read. The list is left at the bottom.
# notSaid: how the last message of yours started before this one was sent (a new
# last one is then yours even if its text shows differently, e.g. as a paste).
# What follows your message in the list as it is now. Null when it isn't there, or
# is only kept on its own - a gap straight after it (the list can hold one message
# apart from the ones near what shows).
function Get-After($state, $mine) {
	if (-not $mine) { return $null }
	$pieces = Get-Pieces $state $mine

	for ($index = 0; $index -lt $pieces.Count; $index++) {
		if ($pieces[$index].Mine) {
			if (-not $pieces[$index].Text -and $index -lt $pieces.Count - 1) { return $null }
			return , ([string[]]($pieces[$index].Text -split "`n"))
		}
	}

	return $null
}

# Scrolls the list to target (a percentage) and looks at it again. If it isn't
# there afterwards - a whole page off - someone else scrolled it meanwhile (you,
# by accident): counted (Moved), and it's put back and looked at again.
function Go-To($root, $state, $target, $result) {
	# Scrolling the list only shows the messages it moves to when the window is drawn: a send that has
	# to read a long reply brings Claude forward for it (read and status never move windows).
	Bring-Front

	for ($try = 0; $try -lt 4; $try++) {
		try { $state.Scroll.SetScrollPercent($NoScroll, $target) } catch { return $state }
		Start-Sleep -Milliseconds 350
		$state = Get-State $root
		if (-not $state.Scroll) { return $state }

		$now = $state.Scroll.Current
		if ([Math]::Abs($now.VerticalScrollPercent - $target) -le [Math]::Max(3, $now.VerticalViewSize)) { return $state }

		$result.Moved++
		Start-Sleep -Milliseconds 700
	}

	return $state
}

function Collect-Reply($root, $state, $needle, $notSaid) {
	$result = @{ Found = $false; Reply = $null; Pages = 0; Moved = 0; Trace = '' }
	if (-not ($state.Messages -and $state.Doc)) { return $result }

	$mine = Find-Mine $state $needle
	if (-not $mine -and $notSaid -ne $null -and $state.Users.Count -gt 0 -and (Flat $state.Users[-1].Said) -ne $notSaid) { $mine = $state.Users[-1].El }
	$after = Get-After $state $mine
	$moved = $false

	try {
		# Up, until your message is there (or there's nothing further up).
		$loads = 0
		$passed = 0
		while (-not $after -and $state.Scroll -and $result.Pages -lt 150) {
			$now = $state.Scroll.Current

			if ($now.VerticalScrollPercent -le 0.01) {
				$earlier = $state.Gaps | Where-Object { $_.Current.Name -eq 'Load earlier messages' } | Select-Object -First 1
				if (-not $earlier -or $loads -ge 30) { break }
				try { $earlier.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { break }
				$loads++
				Start-Sleep -Milliseconds 350
				$state = Get-State $root
			} else {
				$state = Go-To $root $state ([Math]::Max(0, $now.VerticalScrollPercent - $now.VerticalViewSize * 0.8)) $result
			}

			$moved = $true
			$result.Pages++

			# Its number is known and the list is already showing messages from before
			# it, without it: it won't turn up further up.
			if ($script:MineNumber -gt 0 -and -not $state.Numbered.ContainsKey($script:MineNumber) -and ($state.Numbered.Keys | Where-Object { $_ -lt $script:MineNumber })) {
				$passed++
				if ($passed -ge 3) { break }
			}

			$after = Get-After $state (Find-Mine $state $needle)
			if ($state.Scroll) { $result.Trace += "up:$([int]$state.Scroll.Current.VerticalScrollPercent)%/$($state.Users.Count) " }
		}

		if (-not $after) { return $result }

		$result.Found = $true
		$lines = New-Object System.Collections.Generic.List[string]
		$lines.AddRange([string[]]$after)

		# Down to the end, adding what comes after what's been read.
		# good: where the list was when what it showed last fitted on to what's been
		# read. A page that doesn't fit on (you scrolled it away mid-read, or it jumped)
		# is left out: back to good, and on from there in smaller steps.
		$misses = 0
		$good = if ($state.Scroll) { $state.Scroll.Current.VerticalScrollPercent } else { 100 }

		for ($page = 0; $page -lt 400 -and $state.Scroll; $page++) {
			$now = $state.Scroll.Current
			if ($misses -eq 0 -and $now.VerticalScrollPercent -ge 99.5) { break }

			$from = if ($misses -gt 0) { $good } else { $now.VerticalScrollPercent }
			$step = $now.VerticalViewSize * $(if ($misses -gt 0) { 0.4 } else { 0.8 })
			$state = Go-To $root $state ([Math]::Min(100, $from + $step)) $result
			$moved = $true
			if (-not $state.Scroll) { break }

			# Your message is still in the list: what follows it is everything so far.
			$again = Get-After $state (Find-Mine $state $needle)

			if ($again -and $again.Count -ge $lines.Count) {
				$lines.Clear()
				$lines.AddRange([string[]]$again)
				$result.Trace += "down:whole/$($lines.Count) "
				$misses = 0
				$good = $state.Scroll.Current.VerticalScrollPercent
				continue
			}

			$best = $null; $bestLines = $null
			foreach ($piece in (Get-Pieces $state $null)) {
				$more = [string[]]($piece.Text -split "`n")
				$overlap = Find-Overlap $lines $more
				if ($overlap -and (-not $best -or $overlap.Run -gt $best.Run)) { $best = $overlap; $bestLines = $more }
			}

			if ($best) {
				$misses = 0
				$good = $state.Scroll.Current.VerticalScrollPercent
				for ($k = $best.Next; $k -lt $bestLines.Count; $k++) { $lines.Add($bestLines[$k]) }
				$result.Trace += "down:+$($bestLines.Count - $best.Next)(overlap $($best.Run)) "
			} else {
				$misses++
				$result.Trace += "down:miss "
				if ($misses -ge 6) { break }
			}
		}

		$result.Reply = Clean ($lines -join "`n")
		return $result
	}
	finally {
		if ($moved -and $state.Scroll) { try { $state.Scroll.SetScrollPercent($NoScroll, 100) } catch { } }
	}
}

# The page is only described once something asks for it: wait for it to show up.
function Get-ReadyState($root) {
	for ($try = 0; $try -lt 6; $try++) {
		$state = Get-State $root
		if ($state.Doc -and $state.Edit) { return $state }
		Start-Sleep -Milliseconds 1200
	}
	return $state
}

function Get-Text($doc, $el) {
	if (-not $el) { return '' }

	try {
		$pattern = $doc.GetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern)
		if ([System.Windows.Automation.Automation]::Compare($doc, $el)) { return $pattern.DocumentRange.GetText(-1) }
		return $pattern.RangeFromChild($el).GetText(-1)
	}
	catch {
		# No text range for it: the names of the text inside, a line each.
		$texts = $el.FindAll([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Text)))
		return (($texts | ForEach-Object { $_.Current.Name }) -join "`n")
	}
}

# The chat as text, and what came after your last message in it (null: can't tell).
function Read-Chat($state) {
	$container = if ($state.Messages) { $state.Messages } else { $state.Doc }
	$chat = @{ All = (Get-Text $state.Doc $container); Reply = $null }

	if ($state.Messages -and $state.LastUser) {
		try {
			$pattern = $state.Doc.GetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern)
			$range = $pattern.RangeFromChild($state.Messages)
			$mine = $pattern.RangeFromChild($state.LastUser)
			$range.MoveEndpointByRange([System.Windows.Automation.Text.TextPatternRangeEndpoint]::Start, $mine, [System.Windows.Automation.Text.TextPatternRangeEndpoint]::End)
			$chat.Reply = $range.GetText(-1)
		}
		catch { $chat.Note = $_.Exception.Message }
	} else {
		$chat.Note = "no marked last message (list: $([bool]$state.Messages), yours: $([bool]$state.LastUser))"

		# The list only holds the messages near what's showing: after a long
		# answer yours has scrolled out of it, and what it holds is all reply.
		if ($state.Messages) { $chat.Reply = $chat.All }
	}

	return $chat
}

# Without a marked last message: what's new since before sending, after the
# last line of what was sent.
function Get-NewText($before, $after, $sent) {
	$same = 0
	$max = [Math]::Min($before.Length, $after.Length)
	while ($same -lt $max -and $before[$same] -eq $after[$same]) { $same++ }
	$fresh = $after.Substring($same)

	$last = ($sent -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 } | Select-Object -Last 1)
	if ($last) {
		if ($last.Length -gt 60) { $last = $last.Substring($last.Length - 60) }
		$at = $fresh.LastIndexOf($last, [System.StringComparison]::Ordinal)
		if ($at -ge 0) { $fresh = $fresh.Substring($at + $last.Length) }
	}

	return $fresh
}

function Clean($text) {
	if ($text -eq $null) { return '' }
	return (($text -replace "`r`n", "`n") -replace "\n{3,}", "`n`n").Trim()
}

# A reply without what's only there for screen readers (the "You said" button's
# label, the "Claude responded: ..." summary) and the marks left by pictures.
function Clean-Reply($text) {
	$mark = [string][char]0xFFFC
	$lines = (Clean $text) -split "`n" | Where-Object { $_ -notmatch 'message actions for You said:' -and $_ -notmatch '^Claude responded: ' -and $_ -notmatch '^Use the up and down arrow keys to move between messages' -and $_.Trim() -ne $mark }
	return Clean (($lines -join "`n").Replace($mark, ''))
}

function Get-Clipboard-Kept {
	try {
		if ([System.Windows.Forms.Clipboard]::ContainsFileDropList()) { return @{ Kind = 'files'; Value = [System.Windows.Forms.Clipboard]::GetFileDropList() } }
		if ([System.Windows.Forms.Clipboard]::ContainsImage()) { return @{ Kind = 'image'; Value = [System.Windows.Forms.Clipboard]::GetImage() } }
		if ([System.Windows.Forms.Clipboard]::ContainsText()) { return @{ Kind = 'text'; Value = [System.Windows.Forms.Clipboard]::GetText() } }
	}
	catch { }
	return @{ Kind = 'none' }
}

function Set-Clipboard-Kept($kept) {
	try {
		switch ($kept.Kind) {
			'files' { [System.Windows.Forms.Clipboard]::SetFileDropList($kept.Value) }
			'image' { [System.Windows.Forms.Clipboard]::SetImage($kept.Value) }
			'text' { if ($kept.Value) { [System.Windows.Forms.Clipboard]::SetText($kept.Value) } }
			default { [System.Windows.Forms.Clipboard]::Clear() }
		}
	}
	catch { }
}

# A background process may only bring a window forward right after input: a tap of Alt.
function Show-Window($handle) {
	if ([AlexanderWindows]::IsIconic($handle)) { [void][AlexanderWindows]::ShowWindow($handle, 9) }

	for ($try = 0; $try -lt 4; $try++) {
		[AlexanderWindows]::keybd_event(0x12, 0, 0, [UIntPtr]::Zero)
		[AlexanderWindows]::keybd_event(0x12, 0, 2, [UIntPtr]::Zero)
		[void][AlexanderWindows]::SetForegroundWindow($handle)
		Start-Sleep -Milliseconds 250
		if ([AlexanderWindows]::GetForegroundWindow() -eq $handle) { return $true }
	}

	return $false
}

# --- the front is borrowed, not kept -------------------------------------------------------
# Previous: the window that had the front when Claude was brought forward (zero: Claude had it
# already, or nobody). Brought: Claude is in front because of us, and the front is still to go back.
# MayFront: only a send moves windows - status and read never do. WasMinimized: Claude was minimized
# when the send began, so it goes back to that at the end.
$script:Previous = [IntPtr]::Zero
$script:Brought = $false
$script:MayFront = $false
$script:WasMinimized = $false

# A minimized window isn't drawn, and a chat that isn't drawn stops updating: put it back, but
# without the focus and under every other window, so what you're working in stays where it is.
# (HWND_BOTTOM = 1; NOSIZE | NOMOVE | NOACTIVATE = 0x13; SW_SHOWNOACTIVATE = 4.)
function Keep-Open($handle) {
	if ([AlexanderWindows]::IsIconic($handle)) {
		[void][AlexanderWindows]::ShowWindow($handle, 4)
		[void][AlexanderWindows]::SetWindowPos($handle, [IntPtr]1, 0, 0, 0, 0, 0x13)
	}
}

# Claude to the front, noting what had it (to give it back). Only for a send.
function Bring-Front {
	if (-not $script:MayFront) { return }

	$now = [AlexanderWindows]::GetForegroundWindow()
	if ($now -eq $handle) { return }

	if ($now -ne [IntPtr]::Zero) { $script:Previous = $now }
	$script:Brought = $true
	[void](Show-Window $handle)
}

# The front back to the window that had it - but only while Claude still has it: if you've gone
# somewhere else yourself, that stays.
function Give-Back {
	$previous = $script:Previous
	$script:Previous = [IntPtr]::Zero
	$script:Brought = $false

	if ($previous -ne [IntPtr]::Zero -and [AlexanderWindows]::IsWindow($previous) -and -not [AlexanderWindows]::IsIconic($previous) -and [AlexanderWindows]::GetForegroundWindow() -eq $handle) {
		[void](Show-Window $previous)
	}
}

try {
	$process = Find-Window

	if (-not $process) {
		Write-Answer @{ ok = ($Action -eq 'status'); open = $false; error = "The Claude app isn't open (no window)." }
		exit 0
	}

	$handle = $process.MainWindowHandle
	$root = $AE::FromHandle($handle)
	$state = Get-ReadyState $root

	if ($Action -eq 'status') {
		Write-Answer @{ ok = $true; open = $true; title = $process.MainWindowTitle; busy = $state.Busy; canSend = [bool]$state.Edit; usage = $state.Usage; numbers = (($state.Numbered.Keys | Sort-Object) -join ","); yours = (($state.Users | ForEach-Object { $_.El.Current.Name + "=" + (Flat $_.Said).Substring(0, [Math]::Min(24, (Flat $_.Said).Length)) }) -join " | ") }
		exit 0
	}

	if ($Action -eq 'read') {
		$chat = Read-Chat $state
		$reply = Clean-Reply $chat.Reply
		$needle = if ($Request) { Flat ([string](Get-Content -LiteralPath $Request -Raw -Encoding UTF8 | ConvertFrom-Json).text) } else { $null }
		$whole = Collect-Reply $root $state $needle $null
		if ($whole.Found -and $whole.Reply) { $reply = $whole.Reply }
		Write-Answer @{ ok = $true; open = $true; busy = $state.Busy; all = (Clean $chat.All); reply = $reply; note = $chat.Note; usage = $state.Usage; pages = $whole.Pages; found = $whole.Found; scrolledByYou = $whole.Moved; trace = $whole.Trace }
		exit 0
	}

	if ($Action -ne 'send') { throw "Unknown action '$Action'." }

	$ask = Get-Content -LiteralPath $Request -Raw -Encoding UTF8 | ConvertFrom-Json
	$text = [string]$ask.text
	$files = @($ask.files | Where-Object { $_ -and (Test-Path -LiteralPath $_) })
	$timeout = if ($ask.timeoutSeconds) { [int]$ask.timeoutSeconds } else { 1800 }

	if (-not $text.Trim() -and $files.Count -eq 0) { throw 'Nothing to send.' }
	if (-not $state.Edit) { throw "Couldn't find the prompt box in the Claude window (open a chat or a session in it)." }

	# One send at a time, whichever Alexander window asks.
	$turn = New-Object System.Threading.Mutex($false, 'Local\AlexanderClaudeWindow')
	try { [void]$turn.WaitOne([TimeSpan]::FromSeconds($timeout)) } catch [System.Threading.AbandonedMutexException] { }

	try {
		# Claude is still answering something: wait for that first.
		$waited = [System.Diagnostics.Stopwatch]::StartNew()
		while ($state.Busy) {
			if ($waited.Elapsed.TotalSeconds -gt [Math]::Min($timeout, 300)) { throw 'Claude is still responding in its window. Nothing was sent.' }
			Start-Sleep -Milliseconds 1500
			$state = Get-State $root
		}

		$before = Clean (Read-Chat $state).All
		# The list at its end, so the last message's number is the chat's last.
		if ($state.Scroll -and $state.Scroll.Current.VerticalScrollPercent -lt 99) {
			try { $state.Scroll.SetScrollPercent($NoScroll, 100) } catch { }
			Start-Sleep -Milliseconds 400
			$state = Get-State $root
		}

		$notSaid = if ($state.Users.Count -gt 0) { Flat $state.Users[-1].Said } else { '' }
		$lastNumber = $state.MaxNumber
		$kept = Get-Clipboard-Kept


		# From here the front is borrowed: the window that has it now gets it back (Give-Back).
		$script:MayFront = $true
		$script:WasMinimized = [AlexanderWindows]::IsIconic($handle)
		$frontNow = [AlexanderWindows]::GetForegroundWindow()
		if ($frontNow -ne $handle -and $frontNow -ne [IntPtr]::Zero) { $script:Previous = $frontNow }
		$script:Brought = $true

		try {
			if (-not (Show-Window $handle)) { throw "Couldn't bring the Claude window to the front. Nothing was sent." }

			$state.Edit.SetFocus()
			Start-Sleep -Milliseconds 250

			if ($files.Count -gt 0) {
				$list = New-Object System.Collections.Specialized.StringCollection
				foreach ($file in $files) { [void]$list.Add((Resolve-Path -LiteralPath $file).ProviderPath) }
				[System.Windows.Forms.Clipboard]::SetFileDropList($list)
				[System.Windows.Forms.SendKeys]::SendWait('^v')
				Start-Sleep -Milliseconds (1500 + 400 * $files.Count)
			}

			if ($text.Trim()) {
				[System.Windows.Forms.Clipboard]::SetText($text, [System.Windows.Forms.TextDataFormat]::UnicodeText)
				[System.Windows.Forms.SendKeys]::SendWait('^v')
				Start-Sleep -Milliseconds ([Math]::Min(4000, 500 + [int]($text.Length / 50)))
			}

			# Enter only goes to Claude, and only with something in the box (a long
			# paste may become an attachment, which leaves the box empty).
			if ([AlexanderWindows]::GetForegroundWindow() -ne $handle) { throw 'The Claude window lost the focus while pasting. Nothing was sent - what was pasted is still in its prompt box.' }

			if ($files.Count -eq 0 -and $text.Length -lt 2000 -and -not (Clean (Get-Text $state.Edit $state.Edit))) {
				throw "The text didn't arrive in Claude's prompt box. Nothing was sent."
			}

			[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
			Start-Sleep -Milliseconds 400
		}
		finally {
			Set-Clipboard-Kept $kept

		}

		# Sent: the front goes back at once, and Claude answers behind it.
		Give-Back

		# Wait for Claude to start, then to have finished: not responding and the
		# chat's text the same, three looks in a row. In the background the chat is only
		# as alive as the window is drawn (Keep-Open puts a minimized one back). No sign of
		# life - nothing new 8 seconds after sending, or a busy chat whose text hasn't moved
		# for 30 seconds - means it isn't being drawn: Claude comes forward and stays there
		# until its reply is read.
		$clock = [System.Diagnostics.Stopwatch]::StartNew()
		$started = $false
		$quiet = 0
		$lastLength = -1
		$lastSeen = $before
		$still = 0
		$timedOut = $false

		while ($true) {
			Start-Sleep -Milliseconds 1500
			Keep-Open $handle
			$state = Get-State $root
			$chat = Read-Chat $state
			$length = $chat.All.Length
			$seen = Clean $chat.All

			if ($state.Busy -or $seen -ne $before) { $started = $true }

			if ($seen -ne $lastSeen) { $still = 0 } else { $still++ }
			$lastSeen = $seen

			if ($started -and -not $state.Busy -and $length -eq $lastLength) { $quiet++ } else { $quiet = 0 }
			$lastLength = $length

			if (-not $script:Brought -and (($still -ge 5 -and -not $started) -or ($still -ge 20 -and $state.Busy))) { Bring-Front }

			if ($quiet -ge 3) { break }
			if (-not $started -and $clock.Elapsed.TotalSeconds -gt 30) {
				# Say what's to be seen, so the cause shows: the box still holding the text means Enter didn't send it.
				$leftover = ''
				try { $leftover = (Clean (Get-Text $state.Edit $state.Edit)).Length } catch { }
				$front = [AlexanderWindows]::GetForegroundWindow() -eq $handle
				throw "Claude didn't start answering: the message may still be in its prompt box (the box holds $leftover characters; the Claude window is $(if ($front) { 'in front' } else { 'not in front' }); it showed $($chat.All.Length) characters of chat, $($before.Length) before sending)."
			}
			if ($clock.Elapsed.TotalSeconds -gt $timeout) { $timedOut = $true; break }
		}

		$all = Clean $chat.All
		$reply = Clean-Reply $chat.Reply
		if (-not $reply) { $reply = Clean-Reply (Get-NewText $before $all $text) }

		# The whole reply, from the message just sent on - scrolling back to it if
		# the answer was long enough to push it out of the list.
		# By its number when the list numbers its messages; else by its text.
		$script:MineNumber = if ($state.Numbered.Count -gt 0 -or $lastNumber -gt 0) { $lastNumber + 1 } else { 0 }
		$whole = Collect-Reply $root $state (Flat $text) $notSaid

		if (-not $whole.Found -and $script:MineNumber -gt 0) {
			$script:MineNumber = 0
			$state = Get-State $root
			$byText = Collect-Reply $root $state (Flat $text) $notSaid
			$byText.Trace = "by number $($lastNumber + 1): no. " + $whole.Trace + ' | by text: ' + $byText.Trace
			$whole = $byText
		}
		if ($whole.Found -and $whole.Reply) { $reply = $whole.Reply }

		Write-Answer @{ ok = $true; open = $true; reply = $reply; all = $all; timedOut = $timedOut; usage = $state.Usage; pages = $whole.Pages; found = $whole.Found; scrolledByYou = $whole.Moved; trace = $whole.Trace }
	}
	finally {
		# The front back (when Claude was brought forward again to be read), and Claude minimized
		# again if it was before the send - unless you're looking at it.
		try { if ($script:Brought) { Give-Back } } catch { }
		try { if ($script:WasMinimized -and [AlexanderWindows]::GetForegroundWindow() -ne $handle) { [void][AlexanderWindows]::ShowWindow($handle, 7) } } catch { }
		try { $turn.ReleaseMutex() } catch { }
	}
}
catch {
	Write-Answer @{ ok = $false; open = $true; error = $_.Exception.Message; line = $_.InvocationInfo.ScriptLineNumber }
}
""";
}
