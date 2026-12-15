# The PC's side of the phone app: asks the running Alexander GUI's phone gateway to do things, the way the Link's
# key tool does - a line in %AppData%\Alexander\Gui\phone-request, the answer in phone-status.txt.
#
#   .\Tools\Phone.ps1 status
#   .\Tools\Phone.ps1 serve                       prints the one tailscale command that makes the app reachable from the phone
#   .\Tools\Phone.ps1 host pc.tail1234.ts.net     the name Tailscale gives this PC (used for notification links and the Host check)
#   .\Tools\Phone.ps1 enable | disable            start / stop listening (on 127.0.0.1 only; nothing is open to the network by this)
#   .\Tools\Phone.ps1 port 47640
#   .\Tools\Phone.ps1 pair                        an 8-digit code (5 minutes, once): the phone's "Set up" screen asks for it
#   .\Tools\Phone.ps1 reset-account               takes the account and every signed-in phone away (keys stay)
#   .\Tools\Phone.ps1 key home-script read,run 90   an API key for a script: kept protected for this Windows user, never printed
#   .\Tools\Phone.ps1 key-show home-script        copies it to the clipboard (-Print writes it to the console instead)
#   .\Tools\Phone.ps1 revoke-key home-script | revoke-sessions
#   .\Tools\Phone.ps1 push-init https://ntfy.sh   the push service (ntfy); a hard-to-guess topic is made for you. -WithToken asks for an access token
#   .\Tools\Phone.ps1 push-show                   the topic to subscribe to in the ntfy app (console only; anyone who knows it can read the alerts)
#   .\Tools\Phone.ps1 push-test                   the one test notification - the only command here that sends anything
#
# Nothing secret is ever written to phone-status.txt or any log: pairing codes (short-lived) and file paths only.
param(
	[Parameter(Position = 0)][string]$Command = 'status',
	[Parameter(Position = 1)][string]$First,
	[Parameter(Position = 2)][string[]]$Second,	# "read,run" unquoted is a list in PowerShell; the scopes are joined back below
	[Parameter(Position = 3)][string]$Third,
	[switch]$Print,
	[switch]$WithToken
)

$ErrorActionPreference = 'Stop'
$gui = Join-Path $env:APPDATA 'Alexander\Gui'
$phone = Join-Path $gui 'phone'
$labelPattern = '^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$'

function Send-PhoneRequest([string]$Text) {
	if (-not (Test-Path $gui)) {
		throw "$gui doesn't exist: has the Alexander GUI ever run on this PC?"
	}

	$request = Join-Path $gui 'phone-request'
	$status = Join-Path $gui 'phone-status.txt'
	$before = if (Test-Path $status) { (Get-Item $status).LastWriteTimeUtc } else { [datetime]::MinValue }
	[System.IO.File]::WriteAllText($request, $Text)
	$until = (Get-Date).AddSeconds(20)

	while ((Get-Date) -lt $until) {
		Start-Sleep -Milliseconds 250

		if ((Test-Path $status) -and ((Get-Item $status).LastWriteTimeUtc -gt $before)) {
			Start-Sleep -Milliseconds 100
			return (Get-Content $status -Raw).Trim()
		}
	}

	throw 'No answer from the GUI in 20 seconds. Is it running? The phone gateway is picked up when the GUI restarts after it was installed.'
}

function Unprotect-PhoneBytes([byte[]]$Bytes) {
	try { Add-Type -AssemblyName System.Security -ErrorAction SilentlyContinue } catch { }

	try {
		return , [System.Security.Cryptography.ProtectedData]::Unprotect($Bytes, $null, [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
	}
	catch {
		throw "That can't be read by this Windows user (it was protected for the user that runs the GUI)."
	}
}

function Test-Label([string]$Label) {
	if ($Label -notmatch $labelPattern) {
		throw 'A key name is letters, digits, . _ - (up to 40).'
	}
}

switch ($Command.ToLowerInvariant()) {
	{ $_ -in 'status', 'enable', 'disable', 'pair', 'reset-account', 'revoke-sessions', 'push-test' } {
		Send-PhoneRequest $Command.ToLowerInvariant()
	}

	'host' {
		if (-not $First) { throw 'host needs the name Tailscale gave this PC (pc.tail1234.ts.net), or - for none.' }
		Send-PhoneRequest "host $First"
	}

	'port' {
		if (-not $First) { throw 'port needs a number (1024-65535).' }
		Send-PhoneRequest "port $First"
	}

	'serve' {
		$port = 47640
		$info = Join-Path $gui 'phone.json'

		if (Test-Path $info) {
			$port = (Get-Content $info -Raw | ConvertFrom-Json).port
		}

		Write-Output 'Run this once (it asks Tailscale to answer https on this PC''s tailnet name and hand the requests to the gateway, which listens on this PC only):'
		Write-Output ''
		Write-Output "  tailscale serve --bg --https=443 http://127.0.0.1:$port"
		Write-Output ''
		Write-Output 'It is NOT "tailscale funnel": nothing is opened to the internet. Check with: tailscale serve status'
		Write-Output 'Then: .\Tools\Phone.ps1 host <the name tailscale serve status shows>, and .\Tools\Phone.ps1 enable'
	}

	'key' {
		Test-Label $First
		if (-not $Second) { throw 'key <name> <read,run,edit> [days]' }
		$line = "key $First $($Second -join ',') $Third"
		Send-PhoneRequest $line.Trim()
	}

	'key-show' {
		Test-Label $First
		$file = Join-Path $phone "keys\$First.key"
		if (-not (Test-Path $file)) { throw "No key called $First (see the phone app's Security screen)." }
		$plain = Unprotect-PhoneBytes ([System.IO.File]::ReadAllBytes($file))

		try {
			$text = [System.Text.Encoding]::UTF8.GetString($plain)

			if ($Print) {
				Write-Output $text
			}
			else {
				Set-Clipboard -Value $text
				Write-Output "Key '$First' is on the clipboard. Paste it where it is needed, then clear the clipboard (Win+V, Clear all)."
			}
		}
		finally {
			[Array]::Clear($plain, 0, $plain.Length)
		}
	}

	'revoke-key' {
		Test-Label $First
		Send-PhoneRequest "revoke-key $First"
	}

	'push-init' {
		if (-not $First) { throw 'push-init needs the server, e.g. https://ntfy.sh (or your own https:// ntfy server).' }
		$line = if ($Second) { "push-set $First $($Second -join '')" } else { "push-set $First" }

		if ($WithToken) {
			$secure = Read-Host 'ntfy access token (not shown)' -AsSecureString
			$pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)

			try {
				$token = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
				try { Add-Type -AssemblyName System.Security -ErrorAction SilentlyContinue } catch { }
				$sealed = [System.Security.Cryptography.ProtectedData]::Protect([System.Text.Encoding]::UTF8.GetBytes($token), $null, [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
				New-Item -ItemType Directory -Force $phone | Out-Null
				[System.IO.File]::WriteAllBytes((Join-Path $phone 'push-token.bin'), $sealed)
			}
			finally {
				[Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
				$token = $null
			}

			Write-Output 'The token is saved protected for this Windows user.'
		}

		Send-PhoneRequest $line
		Write-Output 'Next: .\Tools\Phone.ps1 push-show (the topic to subscribe to in the ntfy app), then push-test.'
	}

	'push-show' {
		$file = Join-Path $phone 'push.json'
		if (-not (Test-Path $file)) { throw 'No push service yet: .\Tools\Phone.ps1 push-init https://ntfy.sh' }
		$saved = Get-Content $file -Raw | ConvertFrom-Json
		$bytes = Unprotect-PhoneBytes ([Convert]::FromBase64String($saved.topic))
		$plain = [System.Text.Encoding]::UTF8.GetString($bytes)
		Write-Output "server: $($saved.server)"
		Write-Output "topic:  $plain"
		Write-Output 'In the ntfy app: Subscribe to topic, with that name (and the server above if it is not ntfy.sh).'
	}

	default {
		Write-Output 'status | serve | host <name> | enable | disable | port <n> | pair | reset-account | key <name> <scopes> [days] | key-show <name> | revoke-key <name> | revoke-sessions | push-init <server> [topic] [-WithToken] | push-show | push-test'
	}
}
