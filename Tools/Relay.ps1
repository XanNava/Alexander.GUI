# The PC side of the cloud relay, from a terminal (the Relay panel in Alexander does the same with buttons).
#
#   .\Tools\Relay.ps1 status               how the relay stands (what Alexander's agent last wrote)
#   .\Tools\Relay.ps1 pair                 puts the phone's pairing code on the clipboard (add -Show to print it: it holds keys)
#   .\Tools\Relay.ps1 widget               puts the home-screen widget's code on the clipboard (read-only keys, no signing secret; -Show prints it)
#   .\Tools\Relay.ps1 enable | disable     the whole relay on or off (Alexander notices within seconds)
#   .\Tools\Relay.ps1 enable -Target NAME  one server on or off
#   .\Tools\Relay.ps1 revoke KEYID         a phone key stops working on every server (the id is in targets.json / the panel)
#   .\Tools\Relay.ps1 log [-Lines 60]      what the agent did lately
#   .\Tools\Relay.ps1 newsecret            a new signing secret: every paired phone must be paired again
#
# Everything lives in %AppData%\Alexander\Gui\relay (targets.json, sign.bin, agent.log, status.json, inbox\). The keys in there are
# protected for this Windows user. Nothing here talks to a cloud; the agent inside Alexander does.
[CmdletBinding()]
param(
	[Parameter(Position = 0)][ValidateSet('status', 'pair', 'widget', 'enable', 'disable', 'revoke', 'log', 'newsecret')][string]$Command = 'status',
	[Parameter(Position = 1)][string]$Argument = '',
	[string]$Target = '',
	[int]$Lines = 40,
	[switch]$Show
)

$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'Alexander.ProxyServer\deploy\Common.ps1')

$folder = Get-RelayFolder
$configPath = Join-Path $folder 'targets.json'
$utf8 = New-Object Text.UTF8Encoding($false)

function Read-Config {
	if (Test-Path $configPath) { Get-Content $configPath -Raw | ConvertFrom-Json } else { [pscustomobject]@{ enabled = $false; targets = @(); revoked = @() } }
}

function Save-Config($config) {
	New-Item -ItemType Directory -Force $folder | Out-Null
	[IO.File]::WriteAllText($configPath, (ConvertTo-Json -InputObject $config -Depth 6), $utf8)
}

switch ($Command) {
	'status' {
		$file = Join-Path $folder 'status.json'

		if (-not (Test-Path $file)) {
			Write-Host 'No status yet: Alexander has not run the relay agent (is the GUI open, and the panels loaded?).'
			return
		}

		$age = ((Get-Date) - (Get-Item $file).LastWriteTime).TotalSeconds
		$status = Get-Content $file -Raw | ConvertFrom-Json

		if ($age -gt 60) {
			Write-Host ("The status is {0:N0} s old: Alexander (the GUI) is probably not running." -f $age) -ForegroundColor Yellow
		}

		Write-Host ("Relay: {0}{1}" -f $(if ($status.enabled) { 'ON' } else { 'off' }), $(if ($status.active) { ", working through $($status.active)" } else { '' }))

		if ($status.problem) { Write-Host "  Problem: $($status.problem)" -ForegroundColor Yellow }

		Write-Host ("  Commands done {0}, refused {1}; state last sent {2}" -f $status.commandsDone, $status.commandsRefused, $(if ($status.lastPush) { $status.lastPush } else { 'never' }))

		foreach ($t in $status.targets) {
			Write-Host ("  {0,-18} {1,-9} level {2,-7} {3}{4}" -f $t.name, $t.state, $t.level, $(if ($t.agentOnline) { 'PC connected ' } else { '' }), $(if ($t.error) { "($($t.error))" } else { '' }))

			foreach ($m in $t.meters) {
				if ($m.limit -gt 0) { Write-Host ("      {0,-14} {1:N0} of {2:N0}  ({3:N0}%)" -f $m.name, $m.used, $m.limit, $m.percent) }
			}
		}
	}

	'pair' {
		$config = Read-Config
		$signFile = Join-Path $folder 'sign.bin'

		if (-not (Test-Path $signFile)) {
			throw 'No signing secret yet: it is made when the first server is added (run a Deploy script, or open Alexander with a server in the Relay panel).'
		}

		$targets = foreach ($t in @($config.targets) | Where-Object { $_.enabled -and $_.phoneKey }) {
			[ordered]@{ name = $t.name; url = $t.url; key = Unprotect-ForCurrentUser $t.phoneKey }
		}

		if (-not $targets) { throw 'No enabled server has a phone key.' }

		$bundle = [ordered]@{ v = 1; targets = @($targets); sign = Unprotect-ForCurrentUser (Get-Content $signFile -Raw).Trim() }
		$code = 'alxp1.' + (ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $bundle -Depth 5 -Compress))))

		Set-Clipboard -Value $code
		Write-Host ("The pairing code ({0} characters) is on the clipboard. Paste it into the phone app at the relay address, then clear the clipboard." -f $code.Length)
		Write-Host 'It holds the phone keys and the signing secret: paste it nowhere else.'

		if ($Show) { Write-Host $code }
	}

	'widget' {
		$config = Read-Config

		# Only the READ-ONLY widget key of each enabled server: never a phone key, never the signing secret. So a widget (or a code that leaks)
		# can look at the state but can't send the PC anything.
		$targets = @(foreach ($t in @($config.targets) | Where-Object { $_.enabled -and $_.PSObject.Properties['widgetKey'] -and $_.widgetKey }) {
			[ordered]@{ name = $t.name; url = $t.url; key = Unprotect-ForCurrentUser $t.widgetKey }
		})

		if ($targets.Count -eq 0) {
			throw 'No enabled server has a widget key yet. Deploy it again (Deploy-Aws.ps1 -Go -Update) and let Alexander pick the key up; a server deployed fresh already has one.'
		}

		$code = 'alxw1.' + (ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject ([ordered]@{ v = 1; targets = $targets }) -Depth 5 -Compress))))

		Set-Clipboard -Value $code
		Write-Host ("The widget code ({0} characters, {1} server{2}) is on the clipboard. Paste it into the widget app on the phone, then clear the clipboard." -f $code.Length, $targets.Count, $(if ($targets.Count -eq 1) { '' } else { 's' }))
		Write-Host 'It holds a read-only key: it can show the state, it cannot send anything. Paste it nowhere else.'

		if ($Show) { Write-Host $code }
	}

	{ $_ -in 'enable', 'disable' } {
		$config = Read-Config
		$on = $Command -eq 'enable'

		if ($Target) {
			$found = @($config.targets) | Where-Object { $_.name -eq $Target }

			if (-not $found) { throw "No server named '$Target'. Known: $((@($config.targets) | ForEach-Object { $_.name }) -join ', ')" }

			$found.enabled = $on
		}
		else {
			$config.enabled = $on
		}

		Save-Config $config
		Write-Host ("{0} {1}. Alexander notices within a few seconds." -f $(if ($Target) { $Target } else { 'The relay' }), $(if ($on) { 'is on' } else { 'is off' }))
	}

	'revoke' {
		if ($Argument -notmatch '^[a-z0-9]{4,12}$') { throw 'Give the key id (4-12 letters and digits): .\Tools\Relay.ps1 revoke KEYID' }

		$config = Read-Config
		$list = @($config.revoked) + $Argument | Where-Object { $_ } | Select-Object -Unique
		$config | Add-Member -NotePropertyName revoked -NotePropertyValue @($list) -Force
		Save-Config $config
		Write-Host "Key $Argument will stop working on every server the next time the agent connects (and now, on the one it is using)."
	}

	'log' {
		$file = Join-Path $folder 'agent.log'

		if (Test-Path $file) { Get-Content $file -Tail $Lines } else { Write-Host 'No agent log yet.' }
	}

	'newsecret' {
		$secret = ConvertTo-Base64Url (New-RandomBytes 32)
		New-Item -ItemType Directory -Force $folder | Out-Null
		Set-Content -Path (Join-Path $folder 'sign.bin') -Value (Protect-ForCurrentUser $secret) -Encoding ascii
		Write-Host 'A new signing secret was made. Restart Alexander (or use "New signing secret" in the Relay panel, which does it live) so the agent uses it, then pair the phone again.' -ForegroundColor Yellow
	}
}
