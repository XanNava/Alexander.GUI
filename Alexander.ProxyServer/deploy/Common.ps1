# Shared by the deploy scripts, Tools\Relay.ps1 and the smoke test. Dot-source it:  . "$PSScriptRoot\Common.ps1"
# Keys are made HERE, on the PC. The cloud only ever gets their hashes; the keys themselves go into DPAPI-protected files
# that only this Windows user can open (the same protection Alexander uses for its AI keys and the phone's keys).
# Nothing in this file talks to a cloud.

Set-StrictMode -Version Latest

function ConvertTo-Base64Url([byte[]]$Bytes) {
	[Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function New-RandomBytes([int]$Count) {
	$bytes = New-Object byte[] $Count
	$random = [Security.Cryptography.RandomNumberGenerator]::Create()

	try {
		$random.GetBytes($bytes)
	}
	finally {
		$random.Dispose()
	}

	, $bytes
}

function Get-RelayKeyHash([string]$Key) {
	$sha = [Security.Cryptography.SHA256]::Create()

	try {
		ConvertTo-Base64Url ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Key)))
	}
	finally {
		$sha.Dispose()
	}
}

# One access key: alxr_<id>_<256 random bits>. Key = the secret (shown once, protected on disk); Hash goes to the relay.
function New-RelayKey([string]$Label, [string[]]$Scopes, [int]$Days = 0) {
	$alphabet = 'abcdefghijklmnopqrstuvwxyz0123456789'
	$id = -join ((New-RandomBytes 8) | ForEach-Object { $alphabet[$_ % $alphabet.Length] })
	$key = 'alxr_' + $id + '_' + (ConvertTo-Base64Url (New-RandomBytes 32))

	[pscustomobject]@{
		Id      = $id
		Label   = $Label
		Scopes  = $Scopes
		Key     = $key
		Hash    = Get-RelayKeyHash $key
		Expires = if ($Days -gt 0) { [DateTime]::UtcNow.AddDays($Days).ToString('yyyy-MM-dd''T''HH:mm:ss''Z''') } else { $null }
	}
}

# What the relay is given for one key: hashes only, never the key.
function ConvertTo-RelayKeyRecord($Key) {
	$record = [ordered]@{ id = $Key.Id; label = $Key.Label; scopes = @($Key.Scopes); hash = $Key.Hash }

	if ($Key.Expires) {
		$record.expires = $Key.Expires
	}

	[pscustomobject]$record
}

# The four keys one target needs: the PC's agent, the admin key (logs and key list - PC only), the phone's, and the home-screen widget's.
# The widget's is scope "read" only: it can look at the state, never send a command - and it is its own key, so it can be revoked on its own.
function New-RelayKeySet([string]$Target, [int]$PhoneDays = 365) {
	$agent = New-RelayKey "$Target agent" @('agent')
	$admin = New-RelayKey "$Target admin" @('admin')
	$phone = New-RelayKey "$Target phone" @('read', 'command') $PhoneDays
	$widget = New-RelayKey "$Target widget" @('read') $PhoneDays

	[pscustomobject]@{
		Agent    = $agent
		Admin    = $admin
		Phone    = $phone
		Widget   = $widget
		KeysJson = (ConvertTo-Json -InputObject @(foreach ($key in $agent, $admin, $phone, $widget) { ConvertTo-RelayKeyRecord $key }) -Compress)
	}
}

# For a relay that is already running: its key list (Relay__KeysJson as the cloud has it - JSON, or base64 / base64url of it) with a widget key added,
# so the other keys, and the phone paired with them, stay exactly as they are. Returns the new key and the new list, or $null when the list already
# has a widget key (pass -Rotate to replace it: the old one stops working).
function Add-RelayWidgetKey([string]$ExistingKeys, [string]$Target, [switch]$Rotate, [int]$Days = 365) {
	$text = $ExistingKeys.Trim()

	if (-not $text.StartsWith('[')) {
		$padded = $text.Replace('-', '+').Replace('_', '/')

		while ($padded.Length % 4 -ne 0) {
			$padded += '='
		}

		$text = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($padded))
	}

	$label = "$Target widget"

	# Windows PowerShell 5.1 hands a JSON array over as ONE object: piping it is what makes it a list of records (a one-key list included).
	$parsed = ConvertFrom-Json $text
	$records = @($parsed | ForEach-Object { $_ })

	if (@($records | Where-Object { $_.label -eq $label }).Count -gt 0 -and -not $Rotate) {
		return $null
	}

	$widget = New-RelayKey $label @('read') $Days

	# Rebuilt one by one (not passed through as parsed) so a single scope stays a list and nothing is dropped.
	$list = @(foreach ($record in ($records | Where-Object { $_.label -ne $label })) {
		$copy = [ordered]@{ id = [string]$record.id; label = [string]$record.label; scopes = @($record.scopes | ForEach-Object { [string]$_ }); hash = [string]$record.hash }

		if ($record.PSObject.Properties['expires'] -and $record.expires) {
			$copy.expires = [string]$record.expires
		}

		[pscustomobject]$copy
	})
	$list += ConvertTo-RelayKeyRecord $widget

	[pscustomobject]@{ Widget = $widget; KeysJson = (ConvertTo-Json -InputObject @($list) -Compress) }
}

# DPAPI for the current Windows user, as base64 - what Alexander's agent reads back with the same protection.
function Protect-ForCurrentUser([string]$Text) {
	Add-Type -AssemblyName System.Security
	[Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($Text), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser))
}

function Unprotect-ForCurrentUser([string]$Base64) {
	Add-Type -AssemblyName System.Security
	[Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([Convert]::FromBase64String($Base64), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser))
}

function Get-RelayFolder {
	Join-Path $env:APPDATA 'Alexander\Gui\relay'
}

# The PC's signing secret for phone commands: made once, shared by every target (the relay never sees it).
function Get-OrNewSignSecret {
	$folder = Get-RelayFolder
	New-Item -ItemType Directory -Force $folder | Out-Null
	$file = Join-Path $folder 'sign.bin'

	if (Test-Path $file) {
		return Unprotect-ForCurrentUser (Get-Content $file -Raw).Trim()
	}

	$secret = ConvertTo-Base64Url (New-RandomBytes 32)
	Set-Content -Path $file -Value (Protect-ForCurrentUser $secret) -Encoding ascii
	$secret
}

# Hands a deployed target to Alexander: a file in relay\inbox that the agent reads, protects and deletes. The keys inside are
# DPAPI-protected already - nothing readable is left on disk.
# -PublicUrl: for a relay on this PC (Kind "local"), the https address phones and friends reach it by (Tailscale); Alexander itself talks to $Url (loopback).
function Write-RelayInbox([string]$Name, [string]$Kind, [string]$Url, $KeySet, $Limits, [string]$PublicUrl = '') {
	$folder = Join-Path (Get-RelayFolder) 'inbox'
	New-Item -ItemType Directory -Force $folder | Out-Null

	$entry = [ordered]@{
		version    = 1
		name       = $Name
		kind       = $Kind
		url        = $Url.TrimEnd('/')
		agentKeyId = $KeySet.Agent.Id
		agentKey   = Protect-ForCurrentUser $KeySet.Agent.Key
		adminKeyId = $KeySet.Admin.Id
		adminKey   = Protect-ForCurrentUser $KeySet.Admin.Key
		phoneKeyId = $KeySet.Phone.Id
		phoneKey   = Protect-ForCurrentUser $KeySet.Phone.Key
		limits     = $Limits
	}

	if ($KeySet.PSObject.Properties['Widget'] -and $KeySet.Widget) {
		$entry.widgetKeyId = $KeySet.Widget.Id
		$entry.widgetKey = Protect-ForCurrentUser $KeySet.Widget.Key
	}

	if ($PublicUrl) {
		$entry.publicUrl = $PublicUrl.TrimEnd('/')
	}

	$file = Join-Path $folder ("{0}.json" -f ($Name -replace '[^A-Za-z0-9._-]', '_'))
	Set-Content -Path $file -Value (ConvertTo-Json -InputObject $entry -Depth 5) -Encoding ascii
	$file
}

# A widget key for a server Alexander already has (what -Update leaves): the agent adds it to that server's entry and deletes the file.
function Write-RelayInboxWidget([string]$Name, $WidgetKey) {
	$folder = Join-Path (Get-RelayFolder) 'inbox'
	New-Item -ItemType Directory -Force $folder | Out-Null

	$entry = [ordered]@{
		version     = 1
		name        = $Name
		widgetKeyId = $WidgetKey.Id
		widgetKey   = Protect-ForCurrentUser $WidgetKey.Key
	}

	$file = Join-Path $folder ("{0}.widget.json" -f ($Name -replace '[^A-Za-z0-9._-]', '_'))
	Set-Content -Path $file -Value (ConvertTo-Json -InputObject $entry -Depth 3) -Encoding ascii
	$file
}

# A command the user is shown before it runs (dry run) or that runs: native tools only, one line each.
function Invoke-Step([string]$Title, [scriptblock]$Run, [string]$Shown, [switch]$Go) {
	Write-Host ("  - {0}" -f $Title)
	Write-Host ("      {0}" -f $Shown) -ForegroundColor DarkGray

	if ($Go) {
		& $Run

		if ($LASTEXITCODE -ne 0) {
			throw "Step failed ($LASTEXITCODE): $Title"
		}
	}
}

function Assert-Tool([string]$Name, [string]$InstallHint) {
	if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
		throw "'$Name' is not installed or not on the PATH. $InstallHint"
	}
}

# A new public address for a server Alexander already has (what Deploy-Local.ps1 -Update leaves when it was given one): the agent sets it on that server's
# entry and deletes the file. An empty one takes the address away.
function Write-RelayInboxPublicUrl([string]$Name, [string]$PublicUrl) {
	$folder = Join-Path (Get-RelayFolder) 'inbox'
	New-Item -ItemType Directory -Force $folder | Out-Null
	$entry = [ordered]@{ version = 1; name = $Name; publicUrl = $PublicUrl.TrimEnd('/') }
	$file = Join-Path $folder ("{0}.public.json" -f ($Name -replace '[^A-Za-z0-9._-]', '_'))
	Set-Content -Path $file -Value (ConvertTo-Json -InputObject $entry -Depth 3) -Encoding ascii
	$file
}

function Wait-RelayHealthy([string]$Url, [int]$Seconds = 120) {
	$deadline = (Get-Date).AddSeconds($Seconds)

	while ((Get-Date) -lt $deadline) {
		try {
			$response = Invoke-WebRequest -Uri ($Url.TrimEnd('/') + '/healthz') -UseBasicParsing -TimeoutSec 15

			if ($response.StatusCode -eq 200 -and $response.Content -eq 'ok') {
				return $true
			}
		}
		catch {
			Start-Sleep -Seconds 5
		}
	}

	$false
}

# The folder that holds Alexander.ProxyServer and Alexander.UI.Mobile (Alexander.GUI): where the cloud builds from.
function Get-RelaySourceRoot {
	Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
}

function Get-RelayVersion {
	'1.0.0'
}

# What the relay's own meter stops at, per cloud: deliberately below the free tier, as I last understood it. These numbers are NOT
# confirmed against each provider's current page (IBM's pricing page gave no numbers when I looked): check the free-tier page of
# your provider and pass your own with -Requests / -BytesOut / -CpuSeconds / -AwakeSeconds. A 0 means "not counted".
function Resolve-RelayLimits([string]$Kind, [long]$Requests, [long]$BytesOut, [long]$CpuSeconds, [long]$AwakeSeconds) {
	$default = switch ($Kind) {
		'ibm' { @{ requests = 60000; bytesOut = 4000000000; cpuSeconds = 50000; awakeSeconds = 250000 } }
		'azure' { @{ requests = 1500000; bytesOut = 5000000000; cpuSeconds = 100000; awakeSeconds = 500000 } }
		'aws' { @{ requests = 800000; bytesOut = 5000000000; cpuSeconds = 100000; awakeSeconds = 500000 } }
		'local' { @{ requests = 0; bytesOut = 0; cpuSeconds = 0; awakeSeconds = 0 } }
		default { @{ requests = 0; bytesOut = 0; cpuSeconds = 0; awakeSeconds = 0 } }
	}

	[ordered]@{
		requests     = if ($Requests -ge 0) { $Requests } else { $default.requests }
		bytesOut     = if ($BytesOut -ge 0) { $BytesOut } else { $default.bytesOut }
		cpuSeconds   = if ($CpuSeconds -ge 0) { $CpuSeconds } else { $default.cpuSeconds }
		awakeSeconds = if ($AwakeSeconds -ge 0) { $AwakeSeconds } else { $default.awakeSeconds }
	}
}

# The relay's settings as environment variables. Nothing secret: the keys go in as hashes, as base64 so no CLI can mangle the quotes.
function Get-RelayEnv([string]$Name, $KeySet, $Limits, [string[]]$Peers, [hashtable]$Extra = @{}) {
	$result = [ordered]@{
		Relay__Name                       = $Name
		Relay__KeysJson                   = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes($KeySet.KeysJson))
		Relay__TrustProxy                 = 'true'
		Relay__Period                     = 'month'
		Relay__LogToConsole               = 'true'
		Relay__Limits__RequestsPerPeriod  = [string][long]$Limits.requests
		Relay__Limits__BytesOutPerPeriod  = [string][long]$Limits.bytesOut
		Relay__Limits__CpuSecondsPerPeriod = [string][long]$Limits.cpuSeconds
		Relay__Limits__AwakeSecondsPerPeriod = [string][long]$Limits.awakeSeconds
	}

	$list = (@($Peers) | Where-Object { $_ } | ForEach-Object { $_.TrimEnd('/') }) -join ','

	if ($list) {
		# Other relays: where phones are sent when this one is near a limit, and the pages that may call this one (so a phone that
		# loaded its page from another relay can still use this one).
		$result.Relay__Peers = $list
		$result.Relay__AllowedOrigins = $list
	}

	foreach ($key in $Extra.Keys) {
		$result[$key] = [string]$Extra[$key]
	}

	$result
}

# A folder with the Dockerfile at its root and just what the image needs (no bin, obj, tests): what Code Engine and Container Apps build from.
function New-RelayBuildContext {
	$root = Get-RelaySourceRoot
	$context = Join-Path ([IO.Path]::GetTempPath()) ('alexander-relay-build-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
	New-Item -ItemType Directory -Force $context | Out-Null
	robocopy (Join-Path $root 'Alexander.ProxyServer') (Join-Path $context 'Alexander.ProxyServer') /E /XD bin obj tests deploy /NFL /NDL /NJH /NJS /NP | Out-Null
	robocopy (Join-Path $root 'Alexander.UI.Mobile\web') (Join-Path $context 'Alexander.UI.Mobile\web') /E /NFL /NDL /NJH /NJS /NP | Out-Null
	Copy-Item (Join-Path $root 'Alexander.ProxyServer\Dockerfile') (Join-Path $context 'Dockerfile')
	$context
}

# A zip that Lambda (Linux) can unpack. Windows PowerShell 5.1's own zip writer puts backslashes in the entry names ("wwwroot\app.js" would
# become one file with that odd name, and the relay would lose its phone app) and no Unix permissions. Here the names use forward
# slashes, and the Unix mode (rw-r--r--, rwxr-xr-x for the program) goes in the high 16 bits of the external attributes.
function New-LambdaZip([string]$Folder, [string]$ZipPath) {
	Add-Type -AssemblyName System.IO.Compression
	Add-Type -AssemblyName System.IO.Compression.FileSystem
	$root = (Resolve-Path $Folder).Path.TrimEnd('\')

	if (Test-Path $ZipPath) {
		Remove-Item $ZipPath -Force
	}

	$archive = [IO.Compression.ZipFile]::Open($ZipPath, [IO.Compression.ZipArchiveMode]::Create)

	try {
		foreach ($file in Get-ChildItem $root -Recurse -File) {
			$name = $file.FullName.Substring($root.Length + 1).Replace('\', '/')
			$entry = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, [IO.Compression.CompressionLevel]::Optimal)
			$entry.ExternalAttributes = $(if ($file.Name -eq 'Alexander.ProxyServer') { 0x81ED0000 } else { 0x81A40000 })
		}
	}
	finally {
		$archive.Dispose()
	}
}

# After a deploy: wait for /healthz, then hand the new target to Alexander (its keys, protected for this Windows user).
function Complete-RelayDeploy([string]$Name, [string]$Kind, [string]$Url, $KeySet, $Limits) {
	Write-Host ''
	Write-Host "  Waiting for $Url to answer ..."

	if (-not (Wait-RelayHealthy $Url 240)) {
		throw "The relay at $Url did not answer /healthz in four minutes. Its keys were NOT saved (they are in memory only); look at the cloud's logs, then run this script again."
	}

	$file = Write-RelayInbox $Name $Kind $Url $KeySet $Limits
	Write-Host "  Up. The keys were protected for this Windows user and handed to Alexander: $file" -ForegroundColor Green
	Write-Host '  Alexander picks the file up by itself (Relay panel). Then: turn Relay on there, "Copy pairing code", paste it into the phone app at the relay address.'
	Write-Host '  For the home-screen widget: "Copy widget code" (a read-only key) and paste that into the widget app (Alexander.UI.Mobile\widget).'
	Write-Host "  Phone app: $($Url.TrimEnd('/'))/"
}
