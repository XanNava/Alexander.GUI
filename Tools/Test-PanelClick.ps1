<#
.SYNOPSIS
  Clicks a row in the running Alexander GUI's Folders (Storage) tree with the real mouse and
  checks what the panel did, from the panel's own live events (PanelTrace).

.DESCRIPTION
  This TAKES OVER THE MOUSE for about two seconds: it brings Alexander to the front, moves the
  cursor onto the row, clicks (once, or twice with -Double) and puts the cursor back. Don't touch
  the mouse while it runs - moving it during the countdown cancels the test.

  How: it writes %AppData%\Alexander\Gui\panel-trace-on (turns the panel's tracing on), asks the
  panel for where its rows are (panel-trace-request -> panel-trace-rows.json), clicks the chosen
  row, asks again, and reads panel-trace.log. The tracing is switched off again at the end.

  Result: PASS when a single click on a collapsed folder opened it. FAIL prints the events the
  panel saw (pointer, tapped, item invoked, expanding) so you can see where it stopped.

  Screen capture: with -Capture, a picture of the Alexander window before and after goes to
  %TEMP%\Alexander\panel-test - but only if Settings > "Let Alexander be captured" is on:
  Alexander keeps all its windows out of screenshots otherwise (CaptureGuard), and this script
  doesn't change that setting.

.EXAMPLE
  .\Test-PanelClick.ps1 -DryRun            # shows what it would click, clicks nothing
  .\Test-PanelClick.ps1 -Folder "(Work)"   # clicks the row named (Work) once
  .\Test-PanelClick.ps1 -Double            # the first collapsed folder, double-clicked
#>
param(
	[string]$Folder = '',      # the row's text, or part of its path; default: the first collapsed folder with subfolders
	[switch]$Double,           # double-click instead of one click
	[int]$ClickX = 110,        # where in the row, in DIPs from its left edge (past the arrow and the icon)
	[int]$Countdown = 3,       # seconds to get your hand off the mouse
	[switch]$DryRun,           # only say where it would click
	[switch]$Capture           # pictures before and after (needs "Let Alexander be captured")
)

$ErrorActionPreference = 'Stop'

$gui = Join-Path $env:APPDATA 'Alexander\Gui'
$onFile = Join-Path $gui 'panel-trace-on'
$request = Join-Path $gui 'panel-trace-request'
$rowsFile = Join-Path $gui 'panel-trace-rows.json'
$logFile = Join-Path $gui 'panel-trace.log'
$out = Join-Path $env:TEMP 'Alexander\panel-test'
New-Item -ItemType Directory -Force $out | Out-Null

Add-Type -ReferencedAssemblies System.Drawing @'
using System;
using System.Runtime.InteropServices;

public static class AlexanderTestWin {
	[StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
	[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

	[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
	[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
	[DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT point);
	[DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
	[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
	[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int command);
	[DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr window, ref POINT point);
	[DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window, out RECT rect);
}
'@
Add-Type -AssemblyName System.Drawing

# Real pixels, not the virtualized ones a non-DPI-aware process gets.
[void][AlexanderTestWin]::SetProcessDPIAware()

function Get-Cursor {
	$p = New-Object AlexanderTestWin+POINT
	[void][AlexanderTestWin]::GetCursorPos([ref]$p)
	$p
}

function Click-Once {
	[AlexanderTestWin]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)   # left down
	Start-Sleep -Milliseconds 40
	[AlexanderTestWin]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)   # left up
}

function Get-Rows {
	Remove-Item $rowsFile -ErrorAction SilentlyContinue
	Set-Content $request 'rows' -Encoding ASCII
	for ($i = 0; $i -lt 40; $i++) {
		Start-Sleep -Milliseconds 250
		if (Test-Path $rowsFile) {
			Start-Sleep -Milliseconds 100
			return (Get-Content $rowsFile -Raw | ConvertFrom-Json)
		}
	}
	throw "The Folders panel didn't answer (no $rowsFile). Is the Storage panel open, and the GUI running the new panels?"
}

function Save-Window([IntPtr]$hwnd, [string]$name) {
	$rect = New-Object AlexanderTestWin+RECT
	[void][AlexanderTestWin]::GetClientRect($hwnd, [ref]$rect)
	$origin = New-Object AlexanderTestWin+POINT
	[void][AlexanderTestWin]::ClientToScreen($hwnd, [ref]$origin)
	$bitmap = New-Object System.Drawing.Bitmap $rect.Right, $rect.Bottom
	$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
	$graphics.CopyFromScreen($origin.X, $origin.Y, 0, 0, $bitmap.Size)
	$path = Join-Path $out $name
	$bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
	$graphics.Dispose()
	$bitmap.Dispose()
	$path
}

$process = Get-Process -Name 'Alexander.Gui' -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $process) { throw "Alexander.Gui isn't running (no window found)." }
$hwnd = $process.MainWindowHandle

$captureAllowed = $false
try {
	$settings = Get-Content (Join-Path $gui 'settings.json') -Raw | ConvertFrom-Json
	$captureAllowed = [bool]$settings.allowScreenCapture
} catch { }

if ($Capture -and -not $captureAllowed) {
	Write-Host "Capture skipped: Alexander keeps itself out of screenshots (Settings > Let Alexander be captured is off). The event check still runs." -ForegroundColor Yellow
	$Capture = $false
}

$saved = $null

try {
	Set-Content $onFile 'on' -Encoding ASCII
	Remove-Item $logFile -ErrorAction SilentlyContinue

	[void][AlexanderTestWin]::ShowWindow($hwnd, 9)   # restore if minimized
	[void][AlexanderTestWin]::SetForegroundWindow($hwnd)
	Start-Sleep -Milliseconds 400

	$before = Get-Rows
	Write-Host ("Rows seen: {0} (scale {1})" -f @($before.rows).Count, $before.scale)

	$rows = @($before.rows)
	if ($Folder) {
		$target = $rows | Where-Object { $_.folder -and ($_.text -eq $Folder -or $_.path -like "*$Folder*") } | Select-Object -First 1
	} else {
		$target = $rows | Where-Object { $_.folder -and $_.expandable -and -not $_.expanded } | Select-Object -First 1
	}
	if (-not $target) { throw "No matching row on screen. Rows: " + (($rows | ForEach-Object { $_.text }) -join ', ') }

	Write-Host ("Target: '{0}'  expanded={1}  path={2}" -f $target.text, $target.expanded, $target.path)

	$x = [Math]::Min($ClickX, [Math]::Max(10, $target.w - 40))
	$dipX = $target.x + $x
	$dipY = $target.y + $target.h / 2

	$origin = New-Object AlexanderTestWin+POINT
	[void][AlexanderTestWin]::ClientToScreen($hwnd, [ref]$origin)
	$screenX = [int]($origin.X + $dipX * $before.scale)
	$screenY = [int]($origin.Y + $dipY * $before.scale)
	Write-Host ("Click at window ({0:0},{1:0}) DIPs = screen ({2},{3})" -f $dipX, $dipY, $screenX, $screenY)

	if ($DryRun) { Write-Host 'Dry run: nothing clicked.'; return }

	# Hands off: moving the mouse now cancels the test.
	$start = Get-Cursor
	for ($left = $Countdown; $left -gt 0; $left--) {
		Write-Host ("Clicking in {0} s - hands off the mouse..." -f $left)
		Start-Sleep -Seconds 1
		$now = Get-Cursor
		if ([Math]::Abs($now.X - $start.X) + [Math]::Abs($now.Y - $start.Y) -gt 40) { throw 'The mouse moved: cancelled, nothing clicked.' }
	}

	$saved = Get-Cursor
	[void][AlexanderTestWin]::SetForegroundWindow($hwnd)
	Start-Sleep -Milliseconds 300
	if ($Capture) { Write-Host ('Picture: ' + (Save-Window $hwnd 'before.png')) }

	[void][AlexanderTestWin]::SetCursorPos($screenX, $screenY)
	Start-Sleep -Milliseconds 200
	Click-Once
	if ($Double) { Start-Sleep -Milliseconds 90; Click-Once }
	Start-Sleep -Milliseconds 1800

	if ($Capture) { Write-Host ('Picture: ' + (Save-Window $hwnd 'after.png')) }
	$after = Get-Rows
	$now = @($after.rows) | Where-Object { $_.path -eq $target.path -and $_.text -eq $target.text } | Select-Object -First 1

	Write-Host ''
	Write-Host 'What the panel saw:'
	$lines = if (Test-Path $logFile) { Get-Content $logFile } else { @() }
	if ($lines.Count -eq 0) { Write-Host '  (nothing - the click never reached the Folders panel)' -ForegroundColor Red }
	$lines | ForEach-Object { Write-Host "  $_" }

	# Did the click land where it was aimed?
	$pressed = $lines | Where-Object { $_ -match 'PointerPressed at \((\d+),(\d+)\)' } | Select-Object -First 1
	if ($pressed -and $pressed -match 'PointerPressed at \((\d+),(\d+)\)') {
		$gx = [int]$Matches[1]; $gy = [int]$Matches[2]
		if ([Math]::Abs($gx - $dipX) -gt 4 -or [Math]::Abs($gy - $dipY) -gt 4) {
			Write-Host ("  Note: aimed at ({0:0},{1:0}) but the panel got ({2},{3}) - the window origin is off, so the verdict below may be about another row." -f $dipX, $dipY, $gx, $gy) -ForegroundColor Yellow
		}
	}

	Write-Host ''
	if (-not $now) {
		Write-Host 'The row is no longer on screen after the click (the tree rebuilt or scrolled).' -ForegroundColor Yellow
	} elseif ($Double) {
		Write-Host ("Double click: '{0}' expanded {1} -> {2}" -f $target.text, $target.expanded, $now.expanded)
	} elseif ($now.expanded -ne $target.expanded) {
		Write-Host ("PASS: one click toggled '{0}' ({1} -> {2})." -f $target.text, $target.expanded, $now.expanded) -ForegroundColor Green
	} else {
		Write-Host ("FAIL: one click did not toggle '{0}' (still expanded={1})." -f $target.text, $now.expanded) -ForegroundColor Red
	}
}
finally {
	if ($saved) { [void][AlexanderTestWin]::SetCursorPos($saved.X, $saved.Y) }
	Remove-Item $onFile, $request -ErrorAction SilentlyContinue
}
