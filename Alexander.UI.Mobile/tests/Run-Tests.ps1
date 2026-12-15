# The friend page's own logic (friend.js: the link, the paste box, the access request) in a headless Chrome / Edge that is already on this PC,
# against a tiny file server on 127.0.0.1 (a page that uses IndexedDB and WebCrypto needs a real address, not file://).
# Nothing is sent anywhere and no real key is used (the test pages make up their own). Exit code 1 if anything fails.
#
#   .\tests\Run-Tests.ps1                 # the pages in this folder named friend-*.html
#   .\tests\Run-Tests.ps1 -Vector <file>  # also interop-*.html: the PC's sealed link opened by the page. The file is made by the agent harness
#                                          # (ALEXANDER_ACCESS_VECTOR=<file>): a made-up key pair and link, served to the page at /tests/access-vector.json
[CmdletBinding()]
param(
	[string]$Browser = '',
	[string]$Only = 'friend-*.html',
	[string]$Vector = '',
	[int]$Port = 47975
)

$ErrorActionPreference = 'Stop'

if (-not $Browser) {
	$candidates = @(
		"$env:ProgramFiles\Google\Chrome\Application\chrome.exe", "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe", "$env:LOCALAPPDATA\Google\Chrome\Application\chrome.exe",
		"${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe")
	$Browser = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
}

if (-not $Browser) { throw 'No Chrome or Edge found: pass -Browser <path>.' }

# The folder that holds tests\ and web\ (the pages load ..\web\friend.js).
$root = Split-Path -Parent $PSScriptRoot
$listener = New-Object System.Net.HttpListener
$listener.Prefixes.Add("http://127.0.0.1:$Port/")
$listener.Start()

$serve = {
	param($listener, $root, $vector)
	$types = @{ '.html' = 'text/html; charset=utf-8'; '.js' = 'text/javascript; charset=utf-8'; '.css' = 'text/css; charset=utf-8'; '.svg' = 'image/svg+xml'; '.json' = 'application/json' }

	while ($listener.IsListening) {
		try { $context = $listener.GetContext() } catch { break }
		$relative = [Uri]::UnescapeDataString($context.Request.Url.AbsolutePath).TrimStart('/') -replace '/', '\'
		$full = [IO.Path]::GetFullPath((Join-Path $root $relative))
		if ($vector -and $relative -eq 'tests\access-vector.json') { $full = $vector }

		if (($full -eq $vector -or $full.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) -and (Test-Path $full -PathType Leaf)) {
			$bytes = [IO.File]::ReadAllBytes($full)
			$type = $types[[IO.Path]::GetExtension($full).ToLowerInvariant()]
			$context.Response.ContentType = if ($type) { $type } else { 'application/octet-stream' }
			$context.Response.ContentLength64 = $bytes.Length
			$context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
		} else {
			$context.Response.StatusCode = 404
		}

		$context.Response.Close()
	}
}

$shell = [powershell]::Create()
$vectorFull = if ($Vector) { (Resolve-Path $Vector).Path } else { '' }
$shell.AddScript($serve).AddArgument($listener).AddArgument($root).AddArgument($vectorFull) | Out-Null
$handle = $shell.BeginInvoke()
$failed = 0
$debugPort = $Port + 10

# Asks the page what its <pre id="out"> says now, over Chrome's debugging socket (headless Chrome's --dump-dom doesn't wait for a page that
# is still working with IndexedDB and timers).
function Read-PageOut([string]$socketUrl, [int]$seconds) {
	$socket = New-Object System.Net.WebSockets.ClientWebSocket
	$socket.ConnectAsync([Uri]$socketUrl, [Threading.CancellationToken]::None).GetAwaiter().GetResult() | Out-Null
	$buffer = New-Object byte[] 262144
	$id = 0
	$text = ''
	$end = (Get-Date).AddSeconds($seconds)

	try {
		while ((Get-Date) -lt $end) {
			$id++
			$command = '{"id":' + $id + ',"method":"Runtime.evaluate","params":{"expression":"(document.getElementById(\"out\")||{}).textContent||\"\"","returnByValue":true}}'
			$bytes = [Text.Encoding]::UTF8.GetBytes($command)
			$socket.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, [Threading.CancellationToken]::None).GetAwaiter().GetResult() | Out-Null
			$reply = ''

			do {
				$part = $socket.ReceiveAsync([ArraySegment[byte]]::new($buffer), [Threading.CancellationToken]::None).GetAwaiter().GetResult()
				$reply += [Text.Encoding]::UTF8.GetString($buffer, 0, $part.Count)
			} until ($part.EndOfMessage)

			$value = ($reply | ConvertFrom-Json).result.result.value
			if ($value) { $text = [string]$value }
			if ($text -match 'RESULT: \d+ passed, \d+ failed') { break }
			Start-Sleep -Milliseconds 700
		}
	} finally {
		try { $socket.Dispose() } catch { }
	}

	return $text
}

try {
	$pages = @(Get-ChildItem $PSScriptRoot -Filter $Only)
	if ($Vector) { $pages += @(Get-ChildItem $PSScriptRoot -Filter 'interop-*.html') }

	foreach ($page in $pages) {
		$profile = Join-Path $env:TEMP ('alexander-page-tests-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
		$url = "http://127.0.0.1:$Port/tests/$($page.Name)"
		$chrome = Start-Process -FilePath $Browser -PassThru -WindowStyle Hidden -ArgumentList @('--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check', '--disable-extensions', '--disable-background-networking', "--user-data-dir=$profile", "--remote-debugging-port=$debugPort", 'about:blank')
		$text = ''

		try {
			$tab = $null

			for ($i = 0; $i -lt 40 -and -not $tab; $i++) {
				Start-Sleep -Milliseconds 500
				try { $tab = Invoke-RestMethod -Method Put -Uri "http://127.0.0.1:$debugPort/json/new?$url" -TimeoutSec 5 } catch { }
			}

			if (-not $tab) { throw 'The browser did not open its debugging port.' }
			$text = Read-PageOut $tab.webSocketDebuggerUrl 90
		} finally {
			try { & taskkill /PID $chrome.Id /T /F | Out-Null } catch { }
			Start-Sleep -Milliseconds 500
			Remove-Item $profile -Recurse -Force -ErrorAction SilentlyContinue
		}

		Write-Host "== $($page.Name)"
		Write-Host $text

		if ($text -notmatch 'RESULT: (\d+) passed, 0 failed') { $failed++ }
	}
} finally {
	$listener.Stop()
	$listener.Close()
	$shell.Dispose()
}

if ($failed -gt 0) { Write-Host "$failed page(s) failed."; exit 1 }
exit 0
