# Runs the relay on THIS PC, for testing at home: no cloud, no AWS login, no cost. Run from anywhere:
#
#   .\Deploy-Local.ps1                  shows what it WOULD do, does nothing
#   .\Deploy-Local.ps1 -Go              installs it and starts it: a new target "alexander-local" (new keys, protected for this Windows user)
#                                       handed to Alexander, which picks it up by itself (Relay panel)
#   .\Deploy-Local.ps1 -Go -Update      new code, the same keys, data and pairing; it is restarted
#   .\Deploy-Local.ps1 -Start | -Stop | -Status
#   .\Deploy-Local.ps1 -Go -Remove      stops it and deletes the installed copy (add -Purge to delete its data too: the people it knows, usage counts)
#
# It is the same relay program as on AWS (Alexander.ProxyServer), run with Relay__Store=file: its table - the people it knows (their key hashes, names,
# visits), what they wrote, access requests, usage counts - is ONE file on this PC (relay\local\data\relay-table.json), not a DynamoDB table. The list
# of friends itself stays in Alexander (friends.json): the PC gives it to the relay each time it connects, as it does with any relay.
#
# Where it listens: 127.0.0.1 only (this PC). Alexander reaches it there. Phones and friends need an https address, because the page's key handling
# (WebCrypto) only works on https or localhost: give -PublicUrl, the address a Tailscale "serve" puts in front of it, e.g.
#   tailscale serve --bg --https=8443 http://127.0.0.1:47940       then   -PublicUrl https://<this-pc>.<your-tailnet>.ts.net:8443
# This script never runs tailscale for you and never opens a firewall port. Without -PublicUrl the relay works from this PC's own browser
# (http://127.0.0.1:47940/ - friend page, access form and phone app all included) and nothing else can reach it.
#
# The web files (the phone app, the friend page, the looks) are served straight from Alexander.UI.Mobile\web in this folder tree, so an edit shows after
# a reload, without a deploy. Everything it keeps is under %AppData%\Alexander\Gui\relay\local\ : app\ (the published relay), data\ (its table and usage),
# relay-local.json (name, port, the keys as HASHES: no key is in it), relay.pid, relay.log. Needs the .NET SDK here (to publish it once, or with -Update).
[CmdletBinding()]
param(
	[string]$Name = 'alexander-local',
	[ValidateRange(1024, 65535)] [int]$Port = 47940,
	[string]$PublicUrl = '',
	[switch]$Update,
	[switch]$Start,
	[switch]$Stop,
	[switch]$Status,
	[switch]$Remove,
	[switch]$Purge,
	[switch]$Go
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Common.ps1"

if ($Name -notmatch '^[A-Za-z][A-Za-z0-9_-]{0,38}$') {
	throw '-Name must be letters, digits, - and _.'
}

$root = Join-Path (Get-RelayFolder) 'local'
$app = Join-Path $root 'app'
$data = Join-Path $root 'data'
$settingsFile = Join-Path $root 'relay-local.json'
$pidFile = Join-Path $root 'relay.pid'
$logFile = Join-Path $root 'relay.log'
$project = Join-Path (Get-RelaySourceRoot) 'Alexander.ProxyServer\Alexander.ProxyServer.csproj'
$webRoot = Join-Path (Get-RelaySourceRoot) 'Alexander.UI.Mobile\web'
$utf8 = New-Object Text.UTF8Encoding($false)

function Read-LocalSettings {
	if (Test-Path $settingsFile) { Get-Content $settingsFile -Raw | ConvertFrom-Json } else { $null }
}

# The relay process this script started: the pid in relay.pid, but only if that process is really our copy of the relay (the pid may have been reused).
function Get-LocalRelayProcess {
	if (-not (Test-Path $pidFile)) { return $null }
	$id = 0
	if (-not [int]::TryParse((Get-Content $pidFile -Raw).Trim(), [ref]$id)) { return $null }
	$process = Get-Process -Id $id -ErrorAction SilentlyContinue
	if (-not $process) { return $null }
	$line = (Get-CimInstance Win32_Process -Filter "ProcessId = $id" -ErrorAction SilentlyContinue).CommandLine
	if ($line -and $line -like "*$app*Alexander.ProxyServer.dll*") { $process } else { $null }
}

function Stop-LocalRelay {
	$process = Get-LocalRelayProcess
	if ($process) {
		Write-Host "  Stopping the relay (process $($process.Id)) ..."
		# It writes its table file a couple of seconds after a change: give a change that has just happened time to be written.
		Start-Sleep -Seconds 3
		Stop-Process -Id $process.Id -ErrorAction SilentlyContinue
		$process.WaitForExit(15000) | Out-Null
	}
	Remove-Item $pidFile -ErrorAction SilentlyContinue
}

function Start-LocalRelay($Settings) {
	if (Get-LocalRelayProcess) { Write-Host '  It is already running.'; return }

	if (Get-NetTCPConnection -LocalPort $Settings.port -State Listen -ErrorAction SilentlyContinue) {
		throw "Port $($Settings.port) is in use by something else. Pick another with -Port (a new install) or stop that program."
	}

	if ((Test-Path $logFile) -and (Get-Item $logFile).Length -gt 5MB) {
		Move-Item $logFile "$logFile.old" -Force
	}

	New-Item -ItemType Directory -Force $data | Out-Null
	$keys = [pscustomobject]@{ KeysJson = $Settings.keysJson }
	$relayEnv = Get-RelayEnv $Settings.name $keys (Resolve-RelayLimits 'local' -1 -1 -1 -1) @() @{
		Relay__Store          = 'file'
		Relay__DataDir        = $data
		Relay__WebRoot        = $webRoot
		Relay__LogToConsole   = 'true'
		ASPNETCORE_URLS       = "http://127.0.0.1:$($Settings.port)"
		ASPNETCORE_ENVIRONMENT = 'Production'
		DOTNET_NOLOGO         = '1'
	}

	# Start-Process hands this script's environment to the child: set it here, start, put it back.
	$saved = @{}
	foreach ($key in $relayEnv.Keys) { $saved[$key] = [Environment]::GetEnvironmentVariable($key); [Environment]::SetEnvironmentVariable($key, [string]$relayEnv[$key]) }

	try {
		$process = Start-Process -FilePath 'dotnet' -ArgumentList "`"$(Join-Path $app 'Alexander.ProxyServer.dll')`"" -WorkingDirectory $app -WindowStyle Hidden -PassThru `
			-RedirectStandardOutput $logFile -RedirectStandardError "$logFile.err"
	}
	finally {
		foreach ($key in $relayEnv.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
	}

	Set-Content -Path $pidFile -Value $process.Id -Encoding ascii
	Write-Host "  Started (process $($process.Id)), listening on http://127.0.0.1:$($Settings.port)"
}

function Test-PublicUrl([string]$Text) {
	if (-not $Text) { return '' }
	$uri = $null
	if (-not [Uri]::TryCreate($Text.Trim(), [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https' -or $uri.UserInfo -or ($uri.AbsolutePath -ne '/') -or $uri.Query -or $uri.Fragment) {
		throw '-PublicUrl must be a plain https address like https://my-pc.my-tailnet.ts.net:8443 (no path, no login in it).'
	}
	$uri.GetLeftPart([UriPartial]::Authority).ToLowerInvariant()
}

# ---- the small commands -----------------------------------------------------------------------------------------------------------------

if ($Status) {
	$settings = Read-LocalSettings
	if (-not $settings) { Write-Host 'Not installed. Run: .\Deploy-Local.ps1 -Go'; return }
	$process = Get-LocalRelayProcess
	Write-Host ("Local relay '{0}': {1}" -f $settings.name, $(if ($process) { "running (process $($process.Id))" } else { 'NOT running (start it: .\Deploy-Local.ps1 -Start)' }))
	Write-Host "  on this PC:  http://127.0.0.1:$($settings.port)/"
	if ($settings.publicUrl) { Write-Host "  public:      $($settings.publicUrl)/  (phones and friends; needs the tailscale serve in front of it)" } else { Write-Host '  public:      none set (only this PC can reach it; -Go -Update -PublicUrl <https address> sets one)' }
	$table = Join-Path $data 'relay-table.json'
	if (Test-Path $table) { Write-Host ("  table file:  {0} ({1:N0} bytes, changed {2})" -f $table, (Get-Item $table).Length, (Get-Item $table).LastWriteTime) } else { Write-Host '  table file:  none yet (it is made after the first change)' }
	if ($process) { Write-Host ("  answers /healthz: {0}" -f $(if (Wait-RelayHealthy "http://127.0.0.1:$($settings.port)" 5) { 'yes' } else { 'NO' })) }
	if (Test-Path $logFile) { Write-Host '  last log lines:'; Get-Content $logFile -Tail 6 | ForEach-Object { Write-Host "    $_" } }
	return
}

if ($Stop) {
	Stop-LocalRelay
	Write-Host '  Stopped. Alexander shows the local relay as down until you start it again (.\Deploy-Local.ps1 -Start).'
	return
}

if ($Start) {
	$settings = Read-LocalSettings
	if (-not $settings) { throw 'Not installed. Run: .\Deploy-Local.ps1 -Go' }
	Start-LocalRelay $settings
	if (-not (Wait-RelayHealthy "http://127.0.0.1:$($settings.port)" 60)) { throw "It did not answer /healthz in a minute. Look at $logFile and $logFile.err" }
	Write-Host '  Up.'
	return
}

if ($Remove) {
	Write-Host "Local relay - remove ($(if ($Go) { 'doing it' } else { 'dry run: add -Go to do it' }))"
	if (-not $Go) {
		$what = if ($Purge) { "$app and $data (its table: the people it knows, usage counts)" } else { "$app (its data in $data stays; -Purge deletes that too)" }
		Write-Host "  - stop the relay, delete $what"
		return
	}
	Stop-LocalRelay
	Remove-Item $app -Recurse -Force -ErrorAction SilentlyContinue
	if ($Purge) { Remove-Item $data -Recurse -Force -ErrorAction SilentlyContinue; Remove-Item $settingsFile -ErrorAction SilentlyContinue }
	Write-Host '  Removed. The target is still in Alexander (Relay panel): delete or switch it off there. Its keys now open nothing.'
	return
}

# ---- install / update --------------------------------------------------------------------------------------------------------------------

$existing = Read-LocalSettings
$public = Test-PublicUrl $PublicUrl

if ($existing -and -not $Update) {
	throw "The local relay is already installed ('$($existing.name)'). Use -Update to put new code in (keys, data and pairing stay), or -Remove first for a fresh start (a new install makes new keys, and a paired phone would have to pair again)."
}

if ($Update -and -not $existing) {
	throw 'Nothing to update: it is not installed. Run without -Update.'
}

$settings = if ($Update) { $existing } else { $null }
$publicGiven = $PSBoundParameters.ContainsKey('PublicUrl')
$title = if ($Update) { 'update' } else { 'install' }
Write-Host "Local relay '$(if ($settings) { $settings.name } else { $Name })' on this PC - $title ($(if ($Go) { 'doing it' } else { 'dry run: add -Go to do it' }))"
Write-Host ''
Write-Host '  Steps:'
Write-Host "  - publish the relay (dotnet publish Alexander.ProxyServer.csproj -c Release, framework-dependent) into $app"
if ($Update) { Write-Host '  - stop the running relay first (a normal close: it writes its table file), start it again afterwards; keys, data and pairing stay' }
else {
	Write-Host '  - make a new set of keys (agent, admin, phone, widget): only their hashes go into the relay''s settings; the keys themselves are protected for this Windows user'
	Write-Host "    and handed to Alexander ($(Join-Path (Get-RelayFolder) 'inbox')), as the AWS script does"
}
Write-Host "  - run it hidden on http://127.0.0.1:$(if ($settings) { $settings.port } else { $Port }) with Relay__Store=file, its table under $data"
Write-Host '  - wait for /healthz'
if ($publicGiven) { Write-Host "  - tell Alexander the public address for phones and friends: $(if ($public) { $public } else { '(none: take it away)' })" }

if (-not $Go) {
	Write-Host ''
	Write-Host '  Nothing was done. Add -Go.'
	return
}

Assert-Tool 'dotnet' 'Install the .NET SDK (https://dotnet.microsoft.com/download).'
New-Item -ItemType Directory -Force $root | Out-Null
$build = Join-Path $env:TEMP ("alexander-relay-local-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))

try {
	Write-Host ''
	Write-Host '  Publishing ...'
	& dotnet publish $project -c Release -o $build --self-contained false -v:q -nologo
	if ($LASTEXITCODE -ne 0 -or -not (Test-Path (Join-Path $build 'Alexander.ProxyServer.dll'))) { throw 'dotnet publish failed (see above).' }

	if ($Update) { Stop-LocalRelay }

	Remove-Item $app -Recurse -Force -ErrorAction SilentlyContinue
	New-Item -ItemType Directory -Force $app | Out-Null
	Copy-Item (Join-Path $build '*') $app -Recurse -Force
}
finally {
	Remove-Item $build -Recurse -Force -ErrorAction SilentlyContinue
}

$keySet = $null

if ($Update) {
	if ($publicGiven) { $settings | Add-Member -NotePropertyName publicUrl -NotePropertyValue $public -Force }
}
else {
	$keySet = New-RelayKeySet $Name
	$settings = [pscustomobject]@{ name = $Name; port = $Port; publicUrl = $public; keysJson = $keySet.KeysJson; made = (Get-Date).ToString('s') }
}

[IO.File]::WriteAllText($settingsFile, (ConvertTo-Json -InputObject $settings -Depth 4), $utf8)
Start-LocalRelay $settings
$url = "http://127.0.0.1:$($settings.port)"

if (-not (Wait-RelayHealthy $url 90)) {
	throw "The relay did not answer /healthz in 90 seconds. Look at $logFile and $logFile.err"
}

if ($keySet) {
	$limits = Resolve-RelayLimits 'local' -1 -1 -1 -1
	$file = Write-RelayInbox $settings.name 'local' $url $keySet $limits $settings.publicUrl
	Write-Host "  Up. The keys were protected for this Windows user and handed to Alexander: $file" -ForegroundColor Green
	Write-Host '  Alexander picks the file up by itself (Relay panel). Then: turn the target on there (and the AWS one off while you test at home, or pin this one).'
}
else {
	Write-Host '  Up, with the new code. Nothing changes in Alexander: the keys and the address are the same.' -ForegroundColor Green

	if ($publicGiven) {
		$file = Write-RelayInboxPublicUrl $settings.name $public
		Write-Host "  The public address was handed to Alexander as well: $file"
	}
}

Write-Host "  Open on this PC: $url/   (the friend page: $url/friend, the access form: $url/access)"

if ($settings.publicUrl) {
	Write-Host "  For phones and friends: $($settings.publicUrl)/   (needs: tailscale serve --bg --https=<port> $url)"
}
else {
	Write-Host '  Phones and friends need an https address in front of it (see the top of this script): set up the tailscale serve, then: .\Deploy-Local.ps1 -Go -Update -PublicUrl https://<address>'
}
