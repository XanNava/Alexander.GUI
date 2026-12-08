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

# The three keys one target needs: the PC's agent, the admin key (logs and key list - PC only) and the phone's.
function New-RelayKeySet([string]$Target, [int]$PhoneDays = 365) {
	$agent = New-RelayKey "$Target agent" @('agent')
	$admin = New-RelayKey "$Target admin" @('admin')
	$phone = New-RelayKey "$Target phone" @('read', 'command') $PhoneDays

	# What the relay is given: hashes only.
	$records = foreach ($key in $agent, $admin, $phone) {
		$record = [ordered]@{ id = $key.Id; label = $key.Label; scopes = @($key.Scopes); hash = $key.Hash }

		if ($key.Expires) {
			$record.expires = $key.Expires
		}

		[pscustomobject]$record
	}

	[pscustomobject]@{
		Agent    = $agent
		Admin    = $admin
		Phone    = $phone
		KeysJson = (ConvertTo-Json -InputObject @($records) -Compress)
	}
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
function Write-RelayInbox([string]$Name, [string]$Kind, [string]$Url, $KeySet, $Limits) {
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

	$file = Join-Path $folder ("{0}.json" -f ($Name -replace '[^A-Za-z0-9._-]', '_'))
	Set-Content -Path $file -Value (ConvertTo-Json -InputObject $entry -Depth 5) -Encoding ascii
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
