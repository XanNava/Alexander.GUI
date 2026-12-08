# Keeps the git branch "running_Alexander" equal to the files of the running Alexander, and pushes it.
#
# What it does, for each repository (Alexander.GUI and Alexander, the Core / Shell / Services):
#   * looks at the working tree every few seconds; when it has changed and been quiet for a moment (you
#     stopped saving) it takes a SNAPSHOT of the files and commits it to the branch, then pushes the branch;
#   * never touches what you have checked out: no branch switch, no staging, no change to any file. The
#     snapshot is built with a temporary index and git plumbing (add -> write-tree -> commit-tree -> update-ref);
#   * leaves out local state: .vs, bin, obj, node_modules, .idea, packages, TestResults, *.user, *.suo, *.tmp,
#     *.log, *.cache, secrets-looking files (.env, *.pfx, *.pem, *.key), anything a .gitignore ignores, files over
#     2 MB - and any file that has key-shaped text in it (sk-..., alx_..., Bearer ..., private keys, "api_key": "...");
#     such a file is left out of the snapshot and named in the log, never pushed;
#   * the first snapshot of a branch that doesn't exist yet is a child of the commit you are on (HEAD); after that
#     the branch only ever moves forward (a normal push, never forced). A push that fails (offline, rejected) is
#     tried again later.
#
#   .\Tools\Sync-RunningBranch.ps1                 watch and keep pushing (a hidden window is fine)
#   .\Tools\Sync-RunningBranch.ps1 -Once           one snapshot of each repository now, then exit
#   .\Tools\Sync-RunningBranch.ps1 -Once -NoPush   the same, committed to the local branch only
#   .\Tools\Sync-RunningBranch.ps1 -Install        start with Windows (Startup folder shortcut) and start now
#   .\Tools\Sync-RunningBranch.ps1 -Uninstall      remove the shortcut and stop it
#   .\Tools\Sync-RunningBranch.ps1 -Stop           stop a running watcher
#   .\Tools\Sync-RunningBranch.ps1 -Status         is it running, and how the last snapshot of each repository went
#
# The log and status are in %LocalAppData%\Alexander\running-branch (sync.log, status.json).
param(
	[string[]]$Repo,
	[string]$Branch = 'running_Alexander',
	[string]$Remote = 'origin',
	[switch]$Once,
	[switch]$NoPush,
	[switch]$Install,
	[switch]$Uninstall,
	[switch]$Stop,
	[switch]$Status,
	[int]$PollSeconds = 10,
	[int]$QuietSeconds = 15,
	[int]$MaxWaitSeconds = 120,
	[int]$MinPushGapSeconds = 30,
	[string]$LogFolder = (Join-Path $env:LOCALAPPDATA 'Alexander\running-branch')
)

$ErrorActionPreference = 'Stop'
$gui = Split-Path -Parent $PSScriptRoot

if (-not $Repo) {
	$Repo = @($gui, (Join-Path (Split-Path -Parent $gui) 'Alexander'))
}

$SkipDirs = @('.git', '.vs', 'bin', 'obj', 'node_modules', '.idea', 'packages', 'TestResults')
$SkipFiles = @('*.user', '*.suo', '*.tmp', '*.log', '*.cache', '*.pfx', '*.pem', '*.key', '*.secret', '.env', '.env.*', 'secrets.json', 'Thumbs.db', '.DS_Store')
$MaxFileBytes = 2MB
$NoScan = @('.png', '.jpg', '.jpeg', '.gif', '.ico', '.webp', '.zip', '.dll', '.exe', '.pdb', '.woff', '.woff2')
$SecretPatterns = @(
	'sk-[A-Za-z0-9_\-]{20,}', 'sk-ant-[A-Za-z0-9_\-]{10,}', 'alx_[A-Za-z0-9_\-]{12,}', 'Bearer\s+[A-Za-z0-9._\-]{20,}',
	'-----BEGIN [A-Z ]*PRIVATE KEY-----', 'gh[pousr]_[A-Za-z0-9]{30,}', 'AKIA[0-9A-Z]{16}',
	'(?i)(api[_-]?key|secret|password|passwd|token)["'']?\s*[:=]\s*["''][^"'']{12,}["'']'
) | ForEach-Object { New-Object Text.RegularExpressions.Regex($_, 'Compiled') }

New-Item -ItemType Directory -Force $LogFolder | Out-Null
New-Item -ItemType Directory -Force (Join-Path $LogFolder 'tmp') | Out-Null
$LogFile = Join-Path $LogFolder 'sync.log'
$StatusFile = Join-Path $LogFolder 'status.json'
$utf8 = New-Object Text.UTF8Encoding($false)

function Write-Log([string]$text) {
	$line = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $text"

	try {
		if ((Test-Path $LogFile) -and (Get-Item $LogFile).Length -gt 512KB) {
			Move-Item $LogFile (Join-Path $LogFolder 'sync.old.log') -Force
		}

		[IO.File]::AppendAllText($LogFile, $line + [Environment]::NewLine, $utf8)
	}
	catch {
		# Logging must never stop the sync.
	}

	Write-Host $line
}

# --- the other modes ---------------------------------------------------------------------------------------------

function Get-Watchers {
	Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" |
		Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -match 'Sync-RunningBranch\.ps1' -and $_.CommandLine -notmatch '-(Once|Status|Stop|Install|Uninstall)\b' }
}

$shortcut = Join-Path ([Environment]::GetFolderPath('Startup')) 'Alexander running_Alexander sync.lnk'

if ($Status) {
	$running = @(Get-Watchers)
	Write-Host "watcher running: $($running.Count -gt 0)  (process $($running.ProcessId -join ', '))"
	Write-Host "starts with Windows: $(Test-Path $shortcut)"

	if (Test-Path $StatusFile) {
		Get-Content $StatusFile -Raw
	}

	return
}

if ($Stop -or $Uninstall) {
	foreach ($watcher in Get-Watchers) {
		Stop-Process -Id $watcher.ProcessId -Force
		Write-Host "stopped process $($watcher.ProcessId)"
	}

	if ($Uninstall -and (Test-Path $shortcut)) {
		Remove-Item $shortcut -Force
		Write-Host "removed $shortcut"
	}

	return
}

if ($Install) {
	$arguments = '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $PSCommandPath + '"'
	$link = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
	$link.TargetPath = (Get-Command powershell.exe).Source
	$link.Arguments = $arguments
	$link.WorkingDirectory = $PSScriptRoot
	$link.WindowStyle = 7
	$link.Description = "Keeps the git branch $Branch equal to the running Alexander and pushes it"
	$link.Save()
	Write-Host "will start with Windows: $shortcut"

	if (@(Get-Watchers).Count -eq 0) {
		Start-Process powershell.exe -ArgumentList $arguments -WindowStyle Hidden
		Write-Host 'started now (hidden)'
	}
	else {
		Write-Host 'already running'
	}

	return
}

# --- git -------------------------------------------------------------------------------------------------------------

function Quote-Arg([string]$value) {
	if ($value -eq '' -or $value -match '[\s"()]') {
		return '"' + (($value -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
	}

	return $value
}

# Runs git in a repository; never throws. Environment: extra variables for this one call (GIT_INDEX_FILE).
function Invoke-Git([string]$repo, [string[]]$arguments, [hashtable]$environment = @{}, [string]$stdin = $null) {
	$start = New-Object Diagnostics.ProcessStartInfo
	$start.FileName = 'git'
	$start.Arguments = ((@('-C', $repo) + $arguments) | ForEach-Object { Quote-Arg $_ }) -join ' '
	$start.UseShellExecute = $false
	$start.CreateNoWindow = $true
	$start.RedirectStandardOutput = $true
	$start.RedirectStandardError = $true
	$start.RedirectStandardInput = $null -ne $stdin
	$start.StandardOutputEncoding = [Text.Encoding]::UTF8
	$start.EnvironmentVariables['GIT_TERMINAL_PROMPT'] = '0'

	foreach ($name in $environment.Keys) {
		$start.EnvironmentVariables[$name] = $environment[$name]
	}

	$process = [Diagnostics.Process]::Start($start)
	$out = $process.StandardOutput.ReadToEndAsync()
	$err = $process.StandardError.ReadToEndAsync()

	if ($null -ne $stdin) {
		$process.StandardInput.Write($stdin)
		$process.StandardInput.Close()
	}

	$process.WaitForExit()
	[pscustomobject]@{ Code = $process.ExitCode; Out = $out.Result.TrimEnd(); Err = $err.Result.TrimEnd() }
}

# --- what is in the working tree -----------------------------------------------------------------------------

function Test-SkippedName([string]$name) {
	foreach ($pattern in $SkipFiles) {
		if ($name -like $pattern) {
			return $true
		}
	}

	return $false
}

# The files that could go in a snapshot: Rel (path from the repository, with /), Full, Length, Ticks. Too big ones are named in $big.
function Get-WorkFiles([string]$root, $big) {
	$found = New-Object 'Collections.Generic.List[object]'
	$stack = New-Object 'Collections.Generic.Stack[string]'
	$stack.Push($root)

	while ($stack.Count -gt 0) {
		$dir = $stack.Pop()

		try {
			foreach ($sub in [IO.Directory]::EnumerateDirectories($dir)) {
				# Not into local state, build output or links (a junction could lead anywhere).
				if ($SkipDirs -contains [IO.Path]::GetFileName($sub) -or ([IO.File]::GetAttributes($sub) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
					continue
				}

				$stack.Push($sub)
			}

			foreach ($path in [IO.Directory]::EnumerateFiles($dir)) {
				if (Test-SkippedName ([IO.Path]::GetFileName($path))) {
					continue
				}

				$info = New-Object IO.FileInfo $path
				$rel = $path.Substring($root.Length).TrimStart('\', '/').Replace('\', '/')

				if ($info.Length -gt $MaxFileBytes) {
					$big.Add($rel)
					continue
				}

				$found.Add([pscustomobject]@{ Rel = $rel; Full = $path; Length = $info.Length; Ticks = $info.LastWriteTimeUtc.Ticks })
			}
		}
		catch [IO.IOException], [UnauthorizedAccessException] {
			# A folder that can't be read has nothing to add.
		}
	}

	return $found
}

function Get-Fingerprint($files) {
	$text = ($files | Sort-Object Rel | ForEach-Object { "$($_.Rel)|$($_.Length)|$($_.Ticks)" }) -join "`n"
	$sha = [Security.Cryptography.SHA1]::Create()
	return [BitConverter]::ToString($sha.ComputeHash($utf8.GetBytes($text)))
}

# The first pattern a file's text matches, or null. Throws IOException when the file is locked (the cycle waits).
function Find-Secret($file) {
	if ($NoScan -contains [IO.Path]::GetExtension($file.Full).ToLowerInvariant()) {
		return $null
	}

	$bytes = [IO.File]::ReadAllBytes($file.Full)

	if ([Array]::IndexOf($bytes, [byte]0, 0, [Math]::Min(4096, $bytes.Length)) -ge 0) {
		return $null
	}

	$text = $utf8.GetString($bytes)

	foreach ($pattern in $SecretPatterns) {
		if ($pattern.IsMatch($text)) {
			return $pattern.ToString().Substring(0, [Math]::Min(14, $pattern.ToString().Length))
		}
	}

	return $null
}

# --- one snapshot of one repository ----------------------------------------------------------------------------

# Returns @{ Ok; Retry; Commit; Changed; Message; Skipped } - Retry: something was locked, look again soon.
function Save-Snapshot([string]$repo, [string]$label) {
	$result = @{ Ok = $true; Retry = $false; Commit = $null; Changed = $false; Message = ''; Skipped = @() }
	$ref = "refs/heads/$Branch"

	if ((Invoke-Git $repo @('rev-parse', '--git-dir')).Code -ne 0) {
		$result.Ok = $false
		$result.Message = 'not a git repository'
		return $result
	}

	$big = New-Object 'Collections.Generic.List[string]'
	$files = Get-WorkFiles $repo $big
	$skipped = New-Object 'Collections.Generic.List[string]'

	foreach ($name in $big) {
		$skipped.Add("$name (over 2 MB)")
	}

	# Anything a .gitignore says to ignore stays out (tracked or not).
	$ignored = @{}
	$check = Invoke-Git $repo @('check-ignore', '-z', '--stdin', '--no-index') @{} ((($files | ForEach-Object { $_.Rel }) -join "`0") + "`0")

	foreach ($path in ($check.Out -split "`0")) {
		if ($path) {
			$ignored[$path] = $true
		}
	}

	$kept = New-Object 'Collections.Generic.List[string]'

	foreach ($file in $files) {
		if ($ignored.ContainsKey($file.Rel)) {
			continue
		}

		try {
			if (Find-Secret $file) {
				$skipped.Add("$($file.Rel) (key-like text)")
				continue
			}
		}
		catch [IO.IOException] {
			# Being written right now: try again in a moment rather than leave it out of a snapshot.
			$result.Retry = $true
			$result.Message = "$($file.Rel) is locked"
			return $result
		}

		$kept.Add($file.Rel)
	}

	$result.Skipped = @($skipped)
	$work = Join-Path $LogFolder 'tmp'
	$name = ([IO.Path]::GetFileName($repo.TrimEnd('\', '/')) -replace '[^A-Za-z0-9_.-]', '_')
	$index = Join-Path $work "index-$name"
	$list = Join-Path $work "paths-$name"
	Remove-Item $index -Force -ErrorAction SilentlyContinue
	$environment = @{ GIT_INDEX_FILE = $index }

	if ($kept.Count -gt 0) {
		[IO.File]::WriteAllBytes($list, $utf8.GetBytes((($kept -join "`0") + "`0")))
		$add = Invoke-Git $repo @('--literal-pathspecs', 'add', ('--pathspec-from-file=' + $list), '--pathspec-file-nul') $environment

		if ($add.Code -ne 0) {
			$result.Ok = $false
			$result.Message = "git add failed: $($add.Err)"
			return $result
		}
	}

	$tree = Invoke-Git $repo @('write-tree') $environment
	Remove-Item $index, $list -Force -ErrorAction SilentlyContinue

	if ($tree.Code -ne 0 -or -not $tree.Out) {
		$result.Ok = $false
		$result.Message = "git write-tree failed: $($tree.Err)"
		return $result
	}

	$tip = Invoke-Git $repo @('rev-parse', '--verify', '-q', $ref)
	$parent = if ($tip.Code -eq 0) { $tip.Out } else { (Invoke-Git $repo @('rev-parse', '--verify', '-q', 'HEAD')).Out }

	if ($tip.Code -eq 0 -and (Invoke-Git $repo @('rev-parse', "$ref^{tree}")).Out -eq $tree.Out) {
		$result.Commit = $tip.Out
		return $result
	}

	# What changed, for the message.
	$counts = @{ A = 0; M = 0; D = 0 }
	$names = New-Object 'Collections.Generic.List[string]'

	if ($parent) {
		$diff = Invoke-Git $repo @('diff-tree', '-r', '--name-status', '--no-renames', "$parent^{tree}", $tree.Out)

		foreach ($line in ($diff.Out -split "`n")) {
			if ($line -match '^([AMD])\s+(.+)$') {
				$counts[$Matches[1]]++
				$names.Add($Matches[2].Trim())
			}
		}
	}

	$subject = "snapshot $label - $($counts.M) changed, $($counts.A) added, $($counts.D) removed"
	$body = @($subject, '')

	if ($tip.Code -ne 0) {
		$body += "First snapshot of $Branch, branched from the commit that was checked out."
		$body += ''
	}

	$body += ($names | Select-Object -First 25 | ForEach-Object { "  $_" })

	if ($names.Count -gt 25) {
		$body += "  ... and $($names.Count - 25) more"
	}

	$body += ''
	$body += 'Automatic snapshot of the working tree (local state left out) - Tools/Sync-RunningBranch.ps1.'
	$messageFile = Join-Path $work "message-$name"
	[IO.File]::WriteAllText($messageFile, ($body -join "`n") + "`n", $utf8)
	$commitArguments = @('commit-tree', $tree.Out, '-F', $messageFile)

	if ($parent) {
		$commitArguments += @('-p', $parent)
	}

	$commit = Invoke-Git $repo $commitArguments
	Remove-Item $messageFile -Force -ErrorAction SilentlyContinue

	if ($commit.Code -ne 0 -or -not $commit.Out) {
		$result.Ok = $false
		$result.Message = "git commit-tree failed: $($commit.Err)"
		return $result
	}

	# Compare-and-set: if the branch moved meanwhile (another snapshot), this one is dropped and the next cycle redoes it.
	$update = if ($tip.Code -eq 0) { Invoke-Git $repo @('update-ref', $ref, $commit.Out, $tip.Out) } else { Invoke-Git $repo @('update-ref', $ref, $commit.Out, '0000000000000000000000000000000000000000') }

	if ($update.Code -ne 0) {
		$result.Ok = $false
		$result.Retry = $true
		$result.Message = "git update-ref failed: $($update.Err)"
		return $result
	}

	$result.Commit = $commit.Out
	$result.Changed = $true
	$result.Message = $subject
	return $result
}

function Send-Branch([string]$repo) {
	$push = Invoke-Git $repo @('push', '--quiet', $Remote, "refs/heads/${Branch}:refs/heads/${Branch}")

	if ($push.Code -eq 0) {
		return @{ Ok = $true; Message = 'pushed' }
	}

	$first = ($push.Err -split "`n" | Where-Object { $_.Trim() } | Select-Object -First 2) -join ' / '
	return @{ Ok = $false; Message = "push failed: $first" }
}

# --- running -----------------------------------------------------------------------------------------------------

$mutex = New-Object Threading.Mutex($false, 'Local\AlexanderRunningBranchSync')

if (-not $mutex.WaitOne(0)) {
	Write-Host 'Another Sync-RunningBranch is running; it picks changes up by itself.'
	return
}

try {
	[Diagnostics.Process]::GetCurrentProcess().PriorityClass = [Diagnostics.ProcessPriorityClass]::BelowNormal
}
catch {
	# Not worth stopping for.
}

$states = @{}
$report = @{}

foreach ($path in $Repo) {
	$full = [IO.Path]::GetFullPath($path).TrimEnd('\', '/')
	# PushPending from the start: a snapshot committed earlier (or by -NoPush) that was never pushed goes now.
	$states[$full] = @{ Seen = $null; Dirty = $true; FirstDirty = [DateTime]::Now.AddSeconds(-$MaxWaitSeconds); LastChange = [DateTime]::Now.AddSeconds(-$QuietSeconds); LastCycle = [DateTime]::MinValue; PushPending = $true; Fatal = $false; LeftOutLogged = $null }
}

function Update-Report([string]$repo, $values) {
	if (-not $report.ContainsKey($repo)) {
		$report[$repo] = [ordered]@{}
	}

	foreach ($key in $values.Keys) {
		$report[$repo][$key] = $values[$key]
	}

	$all = [ordered]@{ updated = (Get-Date).ToString('o'); branch = $Branch; repos = $report }

	try {
		[IO.File]::WriteAllText($StatusFile, ($all | ConvertTo-Json -Depth 6), $utf8)
	}
	catch {
		# The status is a courtesy.
	}
}

function Run-Cycle([string]$repo) {
	$state = $states[$repo]
	$label = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
	$snap = Save-Snapshot $repo $label
	$state.LastCycle = [DateTime]::Now

	if ($snap.Retry) {
		Write-Log "[$repo] $($snap.Message) - trying again shortly"
		$state.Dirty = $true
		$state.LastChange = [DateTime]::Now
		return
	}

	if (-not $snap.Ok) {
		Write-Log "[$repo] snapshot failed: $($snap.Message)"
		Update-Report $repo @{ lastSnapshot = $label; error = $snap.Message }
		$state.Dirty = $false
		return
	}

	# Said once per change of the list, not at every cycle.
	$leftOut = ($snap.Skipped -join '|')

	if ($leftOut -ne $state.LeftOutLogged) {
		foreach ($skipped in $snap.Skipped) {
			Write-Log "[$repo] left out: $skipped"
		}

		$state.LeftOutLogged = $leftOut
	}

	if ($snap.Changed) {
		Write-Log "[$repo] $($snap.Message) -> $($snap.Commit.Substring(0, 8))"
		$state.PushPending = $true
	}

	$state.Dirty = $false
	$pushed = $null

	if ($state.PushPending -and -not $NoPush) {
		$sent = Send-Branch $repo

		if ($sent.Ok) {
			$state.PushPending = $false
			$state.LastPush = [DateTime]::Now
			Write-Log "[$repo] pushed $Branch"
			$pushed = (Get-Date).ToString('o')
		}
		else {
			Write-Log "[$repo] $($sent.Message) - will try again"
		}
	}

	$values = @{ lastSnapshot = $label; commit = $snap.Commit; leftOut = @($snap.Skipped); pushPending = $state.PushPending; error = $null }

	if ($pushed) {
		$values.lastPush = $pushed
	}

	Update-Report $repo $values
}

Write-Log "watching $($Repo.Count) repositor$(if ($Repo.Count -eq 1) { 'y' } else { 'ies' }) for branch $Branch (poll $PollSeconds s, quiet $QuietSeconds s)$(if ($NoPush) { ', not pushing' })"

try {
	do {
		foreach ($folder in @($states.Keys)) {
			$state = $states[$folder]

			if ($state.Fatal) {
				continue
			}

			if (-not (Test-Path -LiteralPath $folder)) {
				Write-Log "[$folder] folder not found - left alone"
				$state.Fatal = $true
				continue
			}

			$big = New-Object 'Collections.Generic.List[string]'
			$fingerprint = Get-Fingerprint (Get-WorkFiles $folder $big)
			$now = [DateTime]::Now

			if ($fingerprint -ne $state.Seen) {
				$state.Seen = $fingerprint

				if (-not $state.Dirty) {
					$state.Dirty = $true
					$state.FirstDirty = $now
				}

				$state.LastChange = $now
			}

			$quiet = ($now - $state.LastChange).TotalSeconds -ge $QuietSeconds
			$waited = ($now - $state.FirstDirty).TotalSeconds -ge $MaxWaitSeconds
			$rested = ($now - $state.LastCycle).TotalSeconds -ge $MinPushGapSeconds

			if ($state.Dirty -and ($quiet -or $waited) -and $rested) {
				Run-Cycle $folder
			}
			elseif ($state.PushPending -and -not $NoPush -and $rested) {
				Run-Cycle $folder
			}
		}

		if ($Once) {
			break
		}

		Start-Sleep -Seconds $PollSeconds
	} while ($true)
}
finally {
	$mutex.ReleaseMutex()
}
