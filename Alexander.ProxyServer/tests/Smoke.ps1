# Smoke test for Alexander.ProxyServer - runs the built relay on 127.0.0.1 with made-up keys and checks it end to end.
# Nothing leaves this machine: no cloud, no real key, no AI. Build the server to a scratch folder first:
#   dotnet build Alexander.ProxyServer -c Release -p:OutDir=<scratch>\relay-out\
#   .\Alexander.ProxyServer\tests\Smoke.ps1 -Out <scratch>\relay-out
param(
	[Parameter(Mandatory)] [string]$Out,
	[int]$Port = 47931
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\deploy\Common.ps1')
Add-Type -AssemblyName System.Net.Http

$script:pass = 0
$script:fail = 0
$base = "http://127.0.0.1:$Port"
$http = New-Object System.Net.Http.HttpClient
$http.Timeout = [TimeSpan]::FromSeconds(40)

function Check([string]$Name, [bool]$Ok, [string]$Detail = '') {
	if ($Ok) { $script:pass++; Write-Host "  ok   $Name" }
	else { $script:fail++; Write-Host "  FAIL $Name  $Detail" -ForegroundColor Red }
}

# One request: returns Status, Body (text), Headers (name -> value).
function Call([string]$Method, [string]$Path, [string]$Key = '', $Body = $null, [hashtable]$Headers = @{}) {
	$request = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::new($Method), "$base$Path")

	if ($Key) { $request.Headers.TryAddWithoutValidation('Authorization', "Bearer $Key") | Out-Null }
	foreach ($name in $Headers.Keys) { $request.Headers.TryAddWithoutValidation($name, $Headers[$name]) | Out-Null }

	if ($null -ne $Body) {
		$text = if ($Body -is [string]) { $Body } else { ConvertTo-Json -InputObject $Body -Depth 6 -Compress }
		$request.Content = New-Object System.Net.Http.StringContent ($text, [Text.Encoding]::UTF8, 'application/json')
	}

	$response = $http.SendAsync($request).GetAwaiter().GetResult()
	$text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
	$map = @{}
	foreach ($pair in $response.Headers) { $map[$pair.Key] = ($pair.Value -join ',') }
	foreach ($pair in $response.Content.Headers) { $map[$pair.Key] = ($pair.Value -join ',') }
	$json = $null
	try { if ($text) { $json = ConvertFrom-Json $text } } catch { }
	[pscustomobject]@{ Status = [int]$response.StatusCode; Body = $text; Headers = $map; Json = $json }
}

# A copy of a hashtable with some entries replaced.
function With([hashtable]$Base, [hashtable]$Over) {
	$copy = $Base.Clone()
	foreach ($name in $Over.Keys) { $copy[$name] = $Over[$name] }
	$copy
}

function Start-Relay([hashtable]$Settings, [string]$LogFile) {
	$start = New-Object System.Diagnostics.ProcessStartInfo
	$start.FileName = 'dotnet'
	$start.Arguments = "`"$(Join-Path $Out 'Alexander.ProxyServer.dll')`""
	$start.UseShellExecute = $false
	$start.RedirectStandardOutput = $true
	$start.RedirectStandardError = $true
	$start.CreateNoWindow = $true
	$start.EnvironmentVariables['ASPNETCORE_URLS'] = $base
	$start.EnvironmentVariables['DOTNET_NOLOGO'] = '1'
	foreach ($name in $Settings.Keys) { $start.EnvironmentVariables[$name] = [string]$Settings[$name] }
	$process = [System.Diagnostics.Process]::Start($start)
	$script:logText = New-Object System.Text.StringBuilder
	$null = Register-ObjectEvent -InputObject $process -EventName OutputDataReceived -Action { if ($EventArgs.Data) { [void]$Event.MessageData.AppendLine($EventArgs.Data) } } -MessageData $script:logText
	$process.BeginOutputReadLine()

	for ($i = 0; $i -lt 40; $i++) {
		try { if ((Call 'GET' '/healthz').Status -eq 200) { return $process } } catch { Start-Sleep -Milliseconds 250 }
	}

	throw 'the relay did not start'
}

function Stop-Relay($Process) {
	if ($Process -and -not $Process.HasExited) { $Process.Kill(); $Process.WaitForExit() }
	Get-EventSubscriber | Unregister-Event -ErrorAction SilentlyContinue
}

# --- keys: made-up, hashes only go to the relay ----------------------------------------------------------------------
$set = New-RelayKeySet 'smoke'
$readOnly = New-RelayKey 'guest' @('read')
$revoked = New-RelayKey 'revoked' @('read', 'command')
$expired = New-RelayKey 'expired' @('read')
$expired.Expires = '2020-01-01T00:00:00Z'
$records = @($set.Agent, $set.Admin, $set.Phone, $readOnly, $revoked, $expired) | ForEach-Object {
	$r = [ordered]@{ id = $_.Id; label = $_.Label; scopes = @($_.Scopes); hash = $_.Hash }
	if ($_.Expires) { $r.expires = $_.Expires }
	[pscustomobject]$r
}
$keysJson = ConvertTo-Json -InputObject @($records) -Compress
$agent = $set.Agent.Key; $admin = $set.Admin.Key; $phone = $set.Phone.Key

# =====================================================================================================================
Write-Host "`n== keys, scopes, state, commands =="
$relay = Start-Relay @{
	'Relay__KeysJson' = $keysJson; 'Relay__Name' = 'smoke'; 'Relay__MaxWaitSeconds' = '6'
	'Relay__AllowedOrigins' = 'https://other.example'; 'Relay__Peers' = 'https://next.example'
	'Relay__Limits__RequestsPerPeriod' = '100000'
}

try {
	$r = Call 'GET' '/healthz'
	Check 'healthz open, says ok' ($r.Status -eq 200 -and $r.Body -eq 'ok')

	$r = Call 'GET' '/v1/status'
	Check 'no key: 401' ($r.Status -eq 401)
	Check '401 says nothing about why' ($r.Body -eq '{"error":"unauthorized"}')

	$r = Call 'GET' '/v1/status' 'alxr_zzzzzzzz_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
	Check 'unknown key: 401' ($r.Status -eq 401)

	$wrong = $phone.Substring(0, $phone.Length - 3) + 'AAA'
	$r = Call 'GET' '/v1/status' $wrong
	Check 'right id, wrong secret: 401' ($r.Status -eq 401)

	$r = Call 'GET' '/v1/status' $expired.Key
	Check 'expired key: 401' ($r.Status -eq 401)

	$r = Call 'GET' '/v1/status' $phone
	Check 'phone key: status 200' ($r.Status -eq 200 -and $r.Json.name -eq 'smoke')
	Check 'status: agent not seen yet' ($r.Json.agent.online -eq $false)
	Check 'status: limit ok, peers listed' ($r.Json.limit.level -eq 'ok' -and $r.Json.next[0] -eq 'https://next.example')
	Check 'limit headers on every answer' ($r.Headers['X-Alexander-Limit'] -eq 'ok' -and $r.Headers['X-Alexander-Reset'])

	# state
	$r = Call 'PUT' '/v1/state/projects' $phone '{"a":1}'
	Check 'phone key may not push state (403)' ($r.Status -eq 403)
	$r = Call 'PUT' '/v1/state/projects' $agent '{"projects":[{"id":"p1","name":"One"}]}'
	Check 'agent pushes state (200, changed)' ($r.Status -eq 200 -and $r.Json.changed -eq $true -and $r.Json.version -eq 1)
	$r = Call 'PUT' '/v1/state/projects' $agent '{"projects":[{"id":"p1","name":"One"}]}'
	Check 'same state again: version stays, changed false' ($r.Status -eq 200 -and $r.Json.changed -eq $false -and $r.Json.version -eq 1)
	$r = Call 'PUT' '/v1/state/Bad_Name' $agent '{"a":1}'
	Check 'bad channel name: 400' ($r.Status -eq 400)
	$r = Call 'PUT' '/v1/state/runs' $agent 'not json'
	Check 'state that is not JSON: 400' ($r.Status -eq 400)
	$r = Call 'PUT' '/v1/state/runs' $agent ('{"x":"' + ('a' * 250000) + '"}')
	Check 'state over 200 KB refused' ($r.Status -in 400, 413)

	$r = Call 'GET' '/v1/state/projects' $phone
	Check 'phone reads state' ($r.Status -eq 200 -and $r.Json.version -eq 1 -and $r.Json.data.projects[0].name -eq 'One')
	$r = Call 'GET' '/v1/state/projects?since=1' $phone
	Check 'since=current: 204 nothing new' ($r.Status -eq 204)
	$r = Call 'GET' '/v1/state/nothing-yet' $phone
	Check 'a channel the PC has not sent: 404' ($r.Status -eq 404)
	$r = Call 'GET' '/v1/state/projects' $agent
	Check 'agent key may read too' ($r.Status -eq 200)
	$r = Call 'GET' '/v1/status' $phone
	Check 'status.channels lists the version' ($r.Json.channels.projects -eq 1)

	# long poll wakes on a push
	$job = Start-Job { param($u, $k) Add-Type -AssemblyName System.Net.Http; $c = New-Object System.Net.Http.HttpClient; $q = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::Get, $u); $q.Headers.TryAddWithoutValidation('Authorization', "Bearer $k") | Out-Null; $s = [Diagnostics.Stopwatch]::StartNew(); $a = $c.SendAsync($q).GetAwaiter().GetResult(); [pscustomobject]@{ Status = [int]$a.StatusCode; Ms = $s.ElapsedMilliseconds; Body = $a.Content.ReadAsStringAsync().GetAwaiter().GetResult() } } -ArgumentList "$base/v1/state/projects?since=1&wait=5", $phone
	Start-Sleep -Milliseconds 800
	$null = Call 'PUT' '/v1/state/projects' $agent '{"projects":[{"id":"p1","name":"Two"}]}'
	$waited = Receive-Job $job -Wait; Remove-Job $job
	Check 'long poll returns when state changes' ($waited.Status -eq 200 -and $waited.Ms -lt 4000 -and $waited.Body -match 'Two') "($($waited.Status), $($waited.Ms) ms)"
	$s = [Diagnostics.Stopwatch]::StartNew()
	$r = Call 'GET' '/v1/state/projects?since=2&wait=2' $phone
	Check 'long poll with nothing new: 204 after the wait' ($r.Status -eq 204 -and $s.ElapsedMilliseconds -ge 1800) "($($r.Status), $($s.ElapsedMilliseconds) ms)"

	# commands
	$cmd = @{ method = 'POST'; path = '/v1/runs'; query = ''; body = '{"worker":"w1"}'; nonce = 'nonce-0001-aaaa'; ts = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds(); sig = 'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA' }
	$r = Call 'POST' '/v1/commands' $readOnly.Key $cmd
	Check 'read-only key may not queue commands (403)' ($r.Status -eq 403)
	$r = Call 'POST' '/v1/commands' $agent $cmd
	Check 'agent key may not queue commands (403)' ($r.Status -eq 403)
	$r = Call 'POST' '/v1/commands' $phone $cmd
	Check 'phone queues a command (202)' ($r.Status -eq 202 -and $r.Json.id.Length -eq 16)
	$id = $r.Json.id
	$r = Call 'POST' '/v1/commands' $phone $cmd
	Check 'same nonce again: same command, not queued twice' ($r.Status -eq 200 -and $r.Json.duplicate -eq $true -and $r.Json.id -eq $id)

	foreach ($bad in @(
		@{ n = 'bad method'; v = (With $cmd @{ method = 'TRACE'; nonce = 'nonce-bad-0001' }) },
		@{ n = 'path with ..'; v = (With $cmd @{ path = '/v1/../admin'; nonce = 'nonce-bad-0002' }) },
		@{ n = 'path outside /v1'; v = (With $cmd @{ path = '/etc/passwd'; nonce = 'nonce-bad-0003' }) },
		@{ n = 'short nonce'; v = (With $cmd @{ nonce = 'x' }) },
		@{ n = 'time a week off'; v = (With $cmd @{ ts = ([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() - 700000); nonce = 'nonce-bad-0004' }) },
		@{ n = 'body too big'; v = (With $cmd @{ body = ('x' * 70000); nonce = 'nonce-bad-0005' }) })) {
		$r = Call 'POST' '/v1/commands' $phone $bad.v
		Check "command refused: $($bad.n)" ($r.Status -eq 400) "($($r.Status))"
	}

	$r = Call 'GET' "/v1/commands/$id" $phone
	Check 'phone sees the command pending' ($r.Status -eq 200 -and $r.Json.state -eq 'pending')
	$r = Call 'GET' "/v1/commands/$id" $readOnly.Key
	Check 'another key can not see it' ($r.Status -eq 404)

	$r = Call 'GET' '/v1/agent/next?wait=0' $phone
	Check 'phone key may not take commands (403)' ($r.Status -eq 403)
	$r = Call 'GET' '/v1/agent/next?wait=0&max=3' $agent
	Check 'agent takes the command' ($r.Status -eq 200 -and @($r.Json.commands).Count -eq 1 -and $r.Json.commands[0].id -eq $id -and $r.Json.commands[0].path -eq '/v1/runs')
	Check 'agent is told how often to come by' ($r.Json.pollHintMs -eq 0) "(phone just looked: $($r.Json.pollHintMs))"
	$r = Call 'GET' '/v1/agent/next?wait=0' $agent
	Check 'a command is handed over once' (@($r.Json.commands).Count -eq 0)
	$r = Call 'GET' "/v1/commands/$id" $phone
	Check 'phone sees it taken' ($r.Json.state -eq 'taken')

	$r = Call 'POST' '/v1/agent/result/ffffffffffffffff' $agent '{"status":200,"result":{}}'
	Check 'result for an unknown command: 404' ($r.Status -eq 404)
	$job = Start-Job { param($u, $k) Add-Type -AssemblyName System.Net.Http; $c = New-Object System.Net.Http.HttpClient; $q = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::Get, $u); $q.Headers.TryAddWithoutValidation('Authorization', "Bearer $k") | Out-Null; $a = $c.SendAsync($q).GetAwaiter().GetResult(); $a.Content.ReadAsStringAsync().GetAwaiter().GetResult() } -ArgumentList "$base/v1/commands/${id}?wait=5", $phone
	Start-Sleep -Milliseconds 700
	$r = Call 'POST' "/v1/agent/result/$id" $agent '{"status":202,"result":{"started":true,"run":"r9"}}'
	Check 'agent gives the result (204)' ($r.Status -eq 204)
	$answer = Receive-Job $job -Wait; Remove-Job $job
	Check 'phone waiting on the command gets the result' ($answer -match '"state":"done"' -and $answer -match '"started":true' -and $answer -match '"status":202') $answer
	$r = Call 'POST' "/v1/agent/result/$id" $agent '{"status":200,"result":{}}'
	Check 'a second result for the same command: 404' ($r.Status -eq 404)

	# status after the agent came by
	$r = Call 'GET' '/v1/status' $phone
	Check 'status: agent online now' ($r.Json.agent.online -eq $true)

	# handoff, revoked, seed
	$r = Call 'PUT' '/v1/agent/handoff' $agent '{"to":["https://new.example/","javascript:alert(1)"],"reason":"near limit"}'
	Check 'handoff set (only real https addresses kept)' ($r.Status -eq 200 -and @($r.Json.to).Count -eq 1 -and $r.Json.to[0] -eq 'https://new.example')
	$r = Call 'GET' '/v1/status' $phone
	Check 'status shows the handoff' ($r.Json.handoff.to[0] -eq 'https://new.example')
	$r = Call 'GET' '/v1/status' $revoked.Key
	Check 'before revoking, the key works' ($r.Status -eq 200)
	$r = Call 'PUT' '/v1/agent/revoked' $agent (ConvertTo-Json @{ ids = @($revoked.Id) } -Compress)
	Check 'agent sends the revoked list' ($r.Status -eq 200 -and $r.Json.count -eq 1)
	$r = Call 'GET' '/v1/status' $revoked.Key
	Check 'a revoked key stops working at once' ($r.Status -eq 401)
	$r = Call 'PUT' '/v1/agent/revoked' $phone '{"ids":[]}'
	Check 'phone key may not change the revoked list' ($r.Status -eq 403)

	# admin
	$r = Call 'GET' '/v1/logs?n=500' $phone
	Check 'phone key may not read the log (403)' ($r.Status -eq 403)
	$r = Call 'GET' '/v1/logs?n=500' $admin
	Check 'admin reads the log' ($r.Status -eq 200 -and @($r.Json.entries).Count -gt 10)
	Check 'log has routes, no paths with ids' (-not ($r.Body -match $id) -and $r.Body -match '/v1/commands/:id')
	Check 'log has masked addresses' ($r.Body -match '"ip":"127\.0\.x\.x"')
	foreach ($secret in $agent, $admin, $phone, $readOnly.Key) { Check 'log has no key text' (-not $r.Body.Contains($secret)) }
	$r = Call 'GET' '/v1/keys' $admin
	Check 'admin lists keys: ids, labels, scopes, no hashes' ($r.Status -eq 200 -and @($r.Json.keys).Count -eq 6 -and -not ($r.Body -match 'hash') -and ($r.Json.keys | Where-Object { $_.id -eq $revoked.Id }).revoked -eq $true)

	# CORS and static
	$r = Call 'GET' '/v1/status' $phone -Headers @{ Origin = 'https://other.example' }
	Check 'CORS: listed origin allowed' ($r.Headers['Access-Control-Allow-Origin'] -eq 'https://other.example' -and $r.Headers['Access-Control-Expose-Headers'] -match 'X-Alexander-Next')
	$r = Call 'GET' '/v1/status' $phone -Headers @{ Origin = 'https://evil.example' }
	Check 'CORS: other origin gets no allow header' (-not $r.Headers.ContainsKey('Access-Control-Allow-Origin'))
	$r = Call 'OPTIONS' '/v1/commands' '' $null @{ Origin = 'https://other.example'; 'Access-Control-Request-Method' = 'POST' }
	Check 'CORS: preflight from a listed origin: 204 + methods' ($r.Status -eq 204 -and $r.Headers['Access-Control-Allow-Headers'] -match 'authorization')
	$r = Call 'OPTIONS' '/v1/commands' '' $null @{ Origin = 'https://evil.example'; 'Access-Control-Request-Method' = 'POST' }
	Check 'CORS: preflight from another origin: 403' ($r.Status -eq 403)

	$r = Call 'GET' '/relay.json'
	Check 'relay.json open' ($r.Status -eq 200 -and $r.Json.relay -eq $true -and $r.Json.name -eq 'smoke')
	Check 'relay.json says the friend page reads ?k= links' ($r.Json.link -eq 'k')
	Check 'relay.json lists the friend links the page reads: /f/<token> and ?k=' (@($r.Json.links) -contains 'p' -and @($r.Json.links) -contains 'k') "($($r.Body))"
	$r = Call 'GET' '/'
	Check 'the phone app is served (index.html)' ($r.Status -eq 200 -and $r.Body -match '<title>Alexander</title>')
	Check 'with a strict CSP naming the allowed origin' ($r.Headers['Content-Security-Policy'] -match "default-src 'none'" -and $r.Headers['Content-Security-Policy'] -match 'connect-src ''self'' https://other.example')
	Check 'and nosniff / no-referrer' ($r.Headers['X-Content-Type-Options'] -eq 'nosniff' -and $r.Headers['Referrer-Policy'] -eq 'no-referrer')
	$r = Call 'GET' '/appsettings.json'
	Check 'program files are not served' ($r.Status -eq 404)
	$r = Call 'GET' '/v1/nothing' $phone
	Check 'unknown API route: JSON 404' ($r.Status -eq 404)

	# lock-out after wrong keys
	for ($i = 0; $i -lt 14; $i++) { $null = Call 'GET' '/v1/status' ('alxr_wrongkey_' + ('B' * 43)) }
	$r = Call 'GET' '/v1/status' $phone
	Check 'after many wrong keys the address is locked out (429, even for a good key)' ($r.Status -eq 429 -and $r.Headers['Retry-After']) "($($r.Status))"
	$r = Call 'GET' '/healthz'
	Check 'healthz still answers' ($r.Status -eq 200)
	Check 'the console log has JSON lines and no key text' ($script:logText.ToString() -match '"route":"/v1/status"' -and -not $script:logText.ToString().Contains($phone) -and -not $script:logText.ToString().Contains($agent))
}
finally {
	Stop-Relay $relay
}

# =====================================================================================================================
Write-Host "`n== limits: near, over, what is still answered =="
$relay = Start-Relay @{
	'Relay__KeysJson' = $keysJson; 'Relay__Name' = 'limited'; 'Relay__Peers' = 'https://next.example,https://third.example'
	'Relay__Limits__RequestsPerPeriod' = '40'; 'Relay__Period' = 'day'; 'Relay__MaxWaitSeconds' = '0'
}

try {
	$levels = @()
	$last = $null

	for ($i = 1; $i -le 40; $i++) {
		$r = Call 'GET' '/v1/status' $phone
		$levels += $r.Headers['X-Alexander-Limit']
		$last = $r
		if ($r.Status -eq 429 -and $i -gt 30) { break }
	}

	$firstNear = [Array]::IndexOf($levels, 'near') + 1
	$firstOver = [Array]::IndexOf($levels, 'over') + 1
	Check 'level goes ok -> near at 80% (request 33)' ($levels[0] -eq 'ok' -and $firstNear -ge 31 -and $firstNear -le 35) "(first near at request $firstNear)"
	Check 'level goes over at 95% (request ~38)' ($firstOver -ge 36 -and $firstOver -le 40) "(first over at request $firstOver)"
	Check 'status still answers when over (it says so)' ($last.Status -eq 200 -and $last.Json.limit.level -eq 'over' -and $last.Json.limit.worst -eq 'requests')

	$r = Call 'GET' '/v1/state/projects' $phone
	Check 'over: data is refused with 429' ($r.Status -eq 429)
	Check '429 names the next targets and when to come back' ($r.Json.next.Count -eq 2 -and $r.Json.next[0] -eq 'https://next.example' -and $r.Json.resetAt -and $r.Headers['Retry-After'])
	Check 'headers name the next targets' ($r.Headers['X-Alexander-Next'] -eq 'https://next.example,https://third.example' -and $r.Headers['X-Alexander-Limit'] -eq 'over')
	$r = Call 'GET' '/'
	Check 'over: the app files are refused too' ($r.Status -eq 429)
	$r = Call 'PUT' '/v1/agent/handoff' $agent '{"to":["https://next.example"]}'
	Check 'over: the agent can still say where to go' ($r.Status -eq 200)
	$r = Call 'GET' '/healthz'
	Check 'over: healthz still answers' ($r.Status -eq 200)

	# the PC reseeds a period it remembers
	$period = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
	$r = Call 'POST' '/v1/agent/seed' $agent (ConvertTo-Json @{ period = '2001-01-01'; requests = 1 } -Compress)
	Check 'a seed for another period is ignored' ($r.Status -eq 200 -and $r.Json.applied -eq $false)
	$r = Call 'POST' '/v1/agent/seed' $agent (ConvertTo-Json @{ period = $period; requests = 3 } -Compress)
	Check 'a seed for this period is taken (never lowers a count)' ($r.Status -eq 200 -and $r.Json.applied -eq $true)
	$r = Call 'GET' '/v1/status' $admin
	Check 'usage was not lowered by the seed' ($r.Json.limit.meters[0].used -ge 38) "(used $($r.Json.limit.meters[0].used))"
}
finally {
	Stop-Relay $relay
}

# =====================================================================================================================
Write-Host "`n== the widget key: it can look, never send, and is not 'a phone looking' =="
$widget = $set.Widget.Key
$relay = Start-Relay @{
	'Relay__KeysJson' = $set.KeysJson; 'Relay__Name' = 'widgets'; 'Relay__MaxWaitSeconds' = '0'; 'Relay__IdlePollSeconds' = '30'
	'Relay__Limits__RequestsPerPeriod' = '100000'
}

try {
	Check 'the key set has a read-only widget key' ($set.Widget.Scopes.Count -eq 1 -and $set.Widget.Scopes[0] -eq 'read')

	$r = Call 'GET' '/v1/status' $widget
	Check 'widget key: status 200' ($r.Status -eq 200 -and $r.Json.name -eq 'widgets')
	Check 'status says the PC is not there yet' ($r.Json.agent.online -eq $false)

	$r = Call 'GET' '/v1/state/widget' $widget
	Check 'widget channel before the PC pushed it: 404' ($r.Status -eq 404)

	$r = Call 'PUT' '/v1/state/widget' $agent '{"projects":2,"workers":5,"running":1,"waiting":2,"failed":0,"runningNames":["Backup"],"waitingNames":["A","B"]}'
	Check 'the agent pushes the widget channel' ($r.Status -eq 200)
	$r = Call 'GET' '/v1/state/widget' $widget
	Check 'widget key reads it' ($r.Status -eq 200 -and $r.Json.data.running -eq 1 -and $r.Json.data.waitingNames.Count -eq 2 -and $r.Json.version -ge 1)

	# What it can't do: everything that sends or administers.
	$denied = @(
		@('PUT', '/v1/state/widget', '{"running":99}'),
		@('POST', '/v1/commands', '{"method":"GET","path":"/v1/projects","nonce":"n1","ts":1,"sig":"x"}'),
		@('GET', '/v1/agent/next?wait=0', $null),
		@('POST', '/v1/agent/result/ffffffffffffffff', '{"status":200,"result":{}}'),
		@('PUT', '/v1/agent/handoff', '{"to":["https://x.example"]}'),
		@('PUT', '/v1/agent/revoked', '{"ids":[]}'),
		@('POST', '/v1/agent/seed', '{"period":"2001-01-01"}'),
		@('GET', '/v1/logs?n=5', $null),
		@('GET', '/v1/keys', $null)
	)

	foreach ($call in $denied) {
		$r = Call $call[0] $call[1] $widget $call[2]
		Check "widget key refused: $($call[0]) $($call[1].Split('?')[0])" ($r.Status -eq 403) "(got $($r.Status))"
	}

	$r = Call 'GET' '/v1/state/widget' $agent
	Check 'a refused push changed nothing' ($r.Json.data.running -eq 1)

	# Not 'a phone looking': the relay keeps telling the PC to check only now and then.
	$r = Call 'GET' '/v1/status' $admin
	Check 'reads with the widget key do not make the PC wait for commands (poll hint = idle poll)' ($r.Json.pollHintMs -eq 30000) "(pollHintMs $($r.Json.pollHintMs))"
	$null = Call 'GET' '/v1/state/widget' $phone
	$r = Call 'GET' '/v1/status' $admin
	Check 'while a phone key reading does (poll hint 0)' ($r.Json.pollHintMs -eq 0) "(pollHintMs $($r.Json.pollHintMs))"

	# Revoking it: the widget stops, the phone stays.
	$r = Call 'PUT' '/v1/agent/revoked' $agent (ConvertTo-Json @{ ids = @($set.Widget.Id) } -Compress)
	Check 'the PC revokes the widget key' ($r.Status -eq 200)
	Check 'the revoked widget key is refused (401)' ((Call 'GET' '/v1/status' $widget).Status -eq 401)
	Check 'the phone key still works' ((Call 'GET' '/v1/status' $phone).Status -eq 200)

	$r = Call 'GET' '/v1/logs?n=500' $admin
	Check 'the log holds no widget key text' (-not $r.Body.Contains($widget) -and -not $script:logText.ToString().Contains($widget))
}
finally {
	Stop-Relay $relay
}

# =====================================================================================================================
Write-Host "`n== friends: a guest key sees its own channel and nothing else =="
$friendA = New-RelayKey 'Dave' @('guest')
$friendB = New-RelayKey 'Erin' @('guest')
$friendX = New-RelayKey 'Zed' @('guest')
$relay = Start-Relay @{
	'Relay__KeysJson' = $set.KeysJson; 'Relay__Name' = 'friends'; 'Relay__MaxWaitSeconds' = '0'; 'Relay__IdlePollSeconds' = '30'
	'Relay__Limits__RequestsPerPeriod' = '100000'
}

function GuestList($Keys) { ConvertTo-Json -InputObject @{ keys = @($Keys | ForEach-Object { @{ id = $_.Id; label = $_.Label; hash = $_.Hash } }) } -Depth 4 -Compress }

try {
	Check 'a friend key the PC has not registered is refused (401)' ((Call 'GET' '/v1/status' $friendA.Key).Status -eq 401)

	# Only the PC registers friends.
	foreach ($who in @(@('phone', $phone), @('admin', $admin), @('friend', $friendA.Key), @('widget', $set.Widget.Key))) {
		$r = Call 'PUT' '/v1/agent/guests' $who[1] (GuestList @($friendA))
		Check "the $($who[0]) key can't register friends (403 or 401)" ($r.Status -in 401, 403) "(got $($r.Status))"
	}

	$r = Call 'PUT' '/v1/agent/guests' $agent (GuestList @($friendA, $friendB))
	Check 'the PC registers two friends (hashes only)' ($r.Status -eq 200 -and $r.Json.count -eq 2) "(got $($r.Status) $($r.Body))"
	Check 'the key of a friend works now' ((Call 'GET' '/v1/status' $friendA.Key).Status -eq 200)

	$r = Call 'PUT' '/v1/agent/guests' $agent '{"keys":[{"id":"x","label":"bad","hash":"short"}]}'
	Check 'a bad entry is dropped, not trusted' ($r.Status -eq 200 -and $r.Json.count -eq 0)
	$null = Call 'PUT' '/v1/agent/guests' $agent (GuestList @($friendA, $friendB))

	# Where a friend's key is used from (the owner's list under the link), and turning an address away.
	function GuestListBlocked($Keys, [hashtable]$Blocked) {
		ConvertTo-Json -InputObject @{ keys = @($Keys | ForEach-Object { $item = @{ id = $_.Id; label = $_.Label; hash = $_.Hash }; if ($Blocked.ContainsKey($_.Id)) { $item.blocked = @($Blocked[$_.Id]) }; $item }) } -Depth 4 -Compress
	}
	$dot = [string][char]0x00B7
	$onPhone = @{ 'X-Forwarded-For' = '203.0.113.50'; 'User-Agent' = 'Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1' }
	$onLaptop = @{ 'X-Forwarded-For' = '198.51.100.7, 203.0.113.60'; 'User-Agent' = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36' }
	$null = Call 'GET' '/v1/status' $friendA.Key $null $onPhone
	$null = Call 'GET' '/v1/status' $friendA.Key $null $onLaptop
	$r = Call 'GET' '/v1/agent/guests' $agent
	$mine = @($r.Json.guests | Where-Object { $_.id -eq $friendA.Id })[0]
	$s = @($mine.sessions)
	Check "the PC is told the addresses a friend's key was used from, and the kind of device" (($s | Where-Object { $_.ip -eq '203.0.113.50' -and $_.device -eq "iPhone $dot Safari" }) -and ($s | Where-Object { $_.ip -eq '203.0.113.60' -and $_.device -eq "Windows $dot Chrome" })) "($($r.Body))"
	Check 'the address is the one the cloud proxy added (the last in X-Forwarded-For), not one the visitor wrote' (-not ($s | Where-Object { $_.ip -eq '198.51.100.7' }))
	Check 'an address has when it first and last came' (($s | Where-Object { $_.ip -eq '203.0.113.50' }) | ForEach-Object { $_.firstSeen -and $_.lastSeen -and $_.hits -ge 1 })

	$null = Call 'PUT' '/v1/agent/guests' $agent (GuestListBlocked @($friendA, $friendB) @{ $friendA.Id = @('203.0.113.50', 'junk') })
	$visitsBefore = @((Call 'GET' '/v1/agent/guests' $agent).Json.guests | Where-Object { $_.id -eq $friendA.Id })[0].visits
	$r = Call 'GET' '/v1/status' $friendA.Key $null $onPhone
	Check 'a blocked address is turned away (403, "blocked")' ($r.Status -eq 403 -and $r.Json.error -eq 'blocked') "(got $($r.Status) $($r.Body))"
	Check 'a blocked address is turned away on every door, not only the status' ((Call 'POST' '/v1/commands' $friendA.Key '{}' $onPhone).Status -eq 403 -and (Call 'GET' "/v1/state/share-$($friendA.Id)" $friendA.Key $null $onPhone).Status -eq 403)
	$after = @((Call 'GET' '/v1/agent/guests' $agent).Json.guests | Where-Object { $_.id -eq $friendA.Id })[0]
	Check 'a turned-away try is no visit of the friend, but the address still counts it' ($after.visits -eq $visitsBefore -and (@($after.sessions) | Where-Object { $_.ip -eq '203.0.113.50' }).hits -ge 2) "(visits $visitsBefore -> $($after.visits))"
	Check 'the same key from another address still works' ((Call 'GET' '/v1/status' $friendA.Key $null $onLaptop).Status -eq 200)
	Check "another friend's key from the blocked address still works" ((Call 'GET' '/v1/status' $friendB.Key $null $onPhone).Status -eq 200)
	Check 'the owner (the PC and the phone) is not affected by a friend being blocked' ((Call 'GET' '/v1/status' $agent $null $onPhone).Status -eq 200)

	$onV6 = @{ 'X-Forwarded-For' = '2600:1700:abcd:1234:1:2:3:4'; 'User-Agent' = 'x' }
	$null = Call 'PUT' '/v1/agent/guests' $agent (GuestListBlocked @($friendA, $friendB) @{ $friendA.Id = @('2600:1700:abcd:1234:9:9:9:9') })
	Check 'an IPv6 address is blocked by its /64, whatever the end of it is' ((Call 'GET' '/v1/status' $friendA.Key $null $onV6).Status -eq 403)

	$null = Call 'PUT' '/v1/agent/guests' $agent (GuestList @($friendA, $friendB))
	Check 'an address taken off the list works again' ((Call 'GET' '/v1/status' $friendA.Key $null $onPhone).Status -eq 200 -and (Call 'GET' '/v1/status' $friendA.Key $null $onV6).Status -eq 200)

	# What the PC puts out for each friend: their own channel.
	$null = Call 'PUT' "/v1/state/share-$($friendA.Id)" $agent '{"workers":[{"id":"w-a","name":"Backup","state":"idle"}]}'
	$null = Call 'PUT' "/v1/state/share-$($friendB.Id)" $agent '{"workers":[{"id":"w-b","name":"Secret of Erin","state":"idle"}]}'
	$null = Call 'PUT' '/v1/state/projects' $agent '{"projects":[{"id":"p1","name":"Private project"}]}'
	$null = Call 'PUT' '/v1/state/widget' $agent '{"running":1}'

	$r = Call 'GET' "/v1/state/share-$($friendA.Id)" $friendA.Key
	Check 'a friend reads their own share channel' ($r.Status -eq 200 -and $r.Json.data.workers[0].name -eq 'Backup')

	foreach ($name in @("share-$($friendB.Id)", 'projects', 'widget', 'share-zzzzzz', 'agent', "share-$($friendA.Id)x")) {
		$r = Call 'GET' "/v1/state/$name" $friendA.Key
		Check "a friend can't read /v1/state/$name (403, whether or not it exists)" ($r.Status -eq 403 -and -not $r.Body.Contains('Secret of Erin') -and -not $r.Body.Contains('Private project')) "(got $($r.Status))"
	}

	$r = Call 'GET' '/v1/status' $friendA.Key
	$seen = @($r.Json.channels.PSObject.Properties | ForEach-Object { $_.Name })
	Check "status lists only the friend's own channel" ($seen.Count -eq 1 -and $seen[0] -eq "share-$($friendA.Id)") "($($r.Body))"
	Check 'status shows a friend no queue' ($null -eq $r.Json.PSObject.Properties['queue'])
	Check "status doesn't name the other friends or the PC's channels" (-not $r.Body.Contains($friendB.Id) -and -not $r.Body.Contains('projects'))

	# Everything that sends or administers.
	$denied = @(
		@('PUT', "/v1/state/share-$($friendA.Id)", '{"workers":[]}'),
		@('PUT', '/v1/state/projects', '{"projects":[]}'),
		@('GET', '/v1/agent/next?wait=0', $null),
		@('POST', '/v1/agent/result/ffffffffffffffff', '{"status":200,"result":{}}'),
		@('PUT', '/v1/agent/handoff', '{"to":["https://x.example"]}'),
		@('PUT', '/v1/agent/revoked', '{"ids":[]}'),
		@('PUT', '/v1/agent/guests', '{"keys":[]}'),
		@('GET', '/v1/agent/guests', $null),
		@('POST', '/v1/agent/seed', '{"period":"2001-01-01"}'),
		@('GET', '/v1/logs?n=5', $null),
		@('GET', '/v1/keys', $null)
	)

	foreach ($call in $denied) {
		$r = Call $call[0] $call[1] $friendA.Key $call[2]
		Check "a friend is refused: $($call[0]) $($call[1].Split('?')[0])" ($r.Status -eq 403) "(got $($r.Status))"
	}

	$r = Call 'GET' "/v1/state/share-$($friendA.Id)" $agent
	Check 'the refused pushes changed nothing' ($r.Json.data.workers.Count -eq 1)

	# Commands: only /v1/guest/..., POST, and only a friend's own answers.
	$stamp = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
	$sig = 'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA'
	$cmd = @{ method = 'POST'; path = '/v1/guest/answers'; query = ''; body = '{"worker":"w-a","reply":"hello"}'; nonce = 'nonce-friend-0001'; ts = $stamp; sig = $sig }

	foreach ($bad in @(
		@{ n = 'GET /v1/projects'; v = (With $cmd @{ method = 'GET'; path = '/v1/projects'; nonce = 'nonce-friend-b1' }) },
		@{ n = 'POST /v1/runs'; v = (With $cmd @{ path = '/v1/runs'; nonce = 'nonce-friend-b2' }) },
		@{ n = 'POST /v1/workers/x/continue'; v = (With $cmd @{ path = '/v1/workers/x/continue'; nonce = 'nonce-friend-b3' }) },
		@{ n = 'PATCH /v1/workers/x'; v = (With $cmd @{ method = 'PATCH'; path = '/v1/workers/x'; nonce = 'nonce-friend-b4' }) },
		@{ n = 'GET /v1/guest/me as a command'; v = (With $cmd @{ method = 'GET'; path = '/v1/guest/me'; nonce = 'nonce-friend-b5' }) },
		@{ n = 'a path that only starts like it'; v = (With $cmd @{ path = '/v1/guestx/answers'; nonce = 'nonce-friend-b6' }) })) {
		$r = Call 'POST' '/v1/commands' $friendA.Key $bad.v
		Check "a friend's command is refused: $($bad.n)" ($r.Status -eq 403) "(got $($r.Status))"
	}

	$r = Call 'GET' '/v1/agent/next?wait=0' $agent
	Check 'none of those reached the PC' (@($r.Json.commands).Count -eq 0)

	$r = Call 'POST' '/v1/commands' $friendA.Key $cmd
	Check 'a friend queues a command for the friends door (202)' ($r.Status -eq 202 -and $r.Json.id.Length -eq 16) "(got $($r.Status) $($r.Body))"
	$cid = $r.Json.id
	$r = Call 'GET' "/v1/commands/$cid" $friendB.Key
	Check "another friend can't see it (404)" ($r.Status -eq 404)
	$r = Call 'GET' "/v1/commands/$cid" $phone
	Check "the owner's phone key can't either (only the key that queued it, or admin)" ($r.Status -eq 404)
	$r = Call 'GET' "/v1/commands/$cid" $friendA.Key
	Check 'the friend sees it pending' ($r.Status -eq 200 -and $r.Json.state -eq 'pending')

	$r = Call 'GET' '/v1/agent/next?wait=0' $agent
	Check "the PC takes it, and it says which key queued it" (@($r.Json.commands).Count -eq 1 -and $r.Json.commands[0].by -eq $friendA.Id -and $r.Json.commands[0].path -eq '/v1/guest/answers') "($($r.Body))"
	$r = Call 'POST' "/v1/agent/result/$cid" $agent '{"status":200,"result":{"saved":true}}'
	Check 'the PC answers (204)' ($r.Status -eq 204)
	$r = Call 'GET' "/v1/commands/$cid" $friendA.Key
	Check 'the friend gets the answer' ($r.Status -eq 200 -and $r.Json.state -eq 'done')
	$r = Call 'GET' "/v1/commands/$cid" $friendB.Key
	Check "and still nobody else does" ($r.Status -eq 404)

	# The name: free text from a stranger.
	$r = Call 'GET' '/v1/guest/me' $friendA.Key
	Check 'a friend has no name yet' ($r.Status -eq 200 -and $r.Json.name -eq '' -and $r.Json.channel -eq "share-$($friendA.Id)")
	$r = Call 'PUT' '/v1/guest/me' $friendA.Key '{"name":"  Dave   Jones "}'
	Check 'a friend gives their name (spaces tidied)' ($r.Status -eq 200 -and $r.Json.name -eq 'Dave Jones') "(got $($r.Body))"
	$r = Call 'PUT' '/v1/guest/me' $friendB.Key '{"name":"Erin\u202E\u200B\u0007\r\n<b>x</b> and a far too long rest of the name"}'
	Check 'control and bidi characters are dropped and the length is cut at 24 (and the line break became a space)' ($r.Status -eq 200 -and $r.Json.name.Length -ge 20 -and $r.Json.name.Length -le 24 -and $r.Json.name -notmatch '[\u0000-\u001f\u202E\u200B]') "(got $($r.Body))"
	Check 'markup is kept as text (every page escapes it), never run by the relay' ($r.Json.name.Contains('<b>'))
	foreach ($bad in @('{"name":""}', '{"name":"\u200B"}', '{"name":5}', '{}', 'not json')) {
		$r = Call 'PUT' '/v1/guest/me' $friendB.Key $bad
		Check "a bad name is refused: $bad" ($r.Status -eq 400) "(got $($r.Status))"
	}

	$r = Call 'PUT' '/v1/guest/me' $phone '{"name":"X"}'
	Check "the owner's phone key has no name to set here (403)" ($r.Status -eq 403)
	$r = Call 'PUT' '/v1/guest/me' $agent '{"name":"X"}'
	Check 'and neither has the PC (403)' ($r.Status -eq 403)

	$limited = $null
	for ($i = 1; $i -le 9; $i++) {
		$r = Call 'PUT' '/v1/guest/me' $friendA.Key "{`"name`":`"Dave $i`"}"
		if ($r.Status -eq 429 -and -not $limited) { $limited = $i; $retry = $r.Headers['Retry-After'] }
	}
	Check 'name changes are rate-limited (429 with Retry-After)' ($limited -ge 4 -and $limited -le 6 -and $retry) "(first refusal at change $limited, retry-after '$retry')"
	Check "one friend's limit is not another's" ((Call 'PUT' '/v1/guest/me' $friendB.Key '{"name":"Erin"}').Status -eq 200)

	# What the owner's PC reads back for its list.
	$r = Call 'GET' '/v1/agent/guests' $agent
	$dave = @($r.Json.guests) | Where-Object { $_.id -eq $friendA.Id }
	Check 'the PC reads the friends back: name, visits, last seen' ($dave -and $dave.name -like 'Dave*' -and $dave.visits -ge 5 -and $dave.lastSeen -and $dave.firstSeen) "($($r.Body))"
	Check 'the PC sees the other friend''s visits too' ((@($r.Json.guests) | Where-Object { $_.id -eq $friendB.Id }).visits -ge 1)

	# A friend key never takes the place of a relay key.
	$secret = $friendX.Key.Substring($friendX.Key.LastIndexOf('_') + 1)
	$fake = "alxr_$($set.Admin.Id)_$secret"
	$null = Call 'PUT' '/v1/agent/guests' $agent (ConvertTo-Json -InputObject @{ keys = @(@{ id = $set.Admin.Id; label = 'impostor'; hash = (Get-RelayKeyHash $fake) }, @{ id = $friendA.Id; label = $friendA.Label; hash = $friendA.Hash }, @{ id = $friendB.Id; label = $friendB.Label; hash = $friendB.Hash }) } -Depth 4 -Compress)
	Check "a friend entry with the admin key's id doesn't open the admin door" ((Call 'GET' '/v1/logs?n=1' $fake).Status -eq 401)
	Check 'and the real admin key is unharmed' ((Call 'GET' '/v1/logs?n=1' $admin).Status -eq 200)

	# Revoking: one friend off, the other stays, at once.
	$r = Call 'PUT' '/v1/agent/guests' $agent (GuestList @($friendB))
	Check 'the PC takes a friend off the list' ($r.Status -eq 200 -and $r.Json.count -eq 1)
	Check 'that key stops at once (401)' ((Call 'GET' '/v1/status' $friendA.Key).Status -eq 401)
	Check 'it can no longer read its channel (401)' ((Call 'GET' "/v1/state/share-$($friendA.Id)" $friendA.Key).Status -eq 401)
	Check 'the other friend carries on' ((Call 'GET' "/v1/state/share-$($friendB.Id)" $friendB.Key).Status -eq 200)
	$r = Call 'GET' '/v1/agent/guests' $agent
	Check "the revoked friend's profile is gone from the PC's list" (@($r.Json.guests).Count -eq 1)

	# Expiry.
	$old = @{ id = $friendX.Id; label = 'Zed'; hash = $friendX.Hash; expires = '2020-01-01T00:00:00Z' }
	$null = Call 'PUT' '/v1/agent/guests' $agent (ConvertTo-Json -InputObject @{ keys = @($old, @{ id = $friendB.Id; label = 'Erin'; hash = $friendB.Hash }) } -Depth 4 -Compress)
	Check 'a friend key whose time has passed is refused (401)' ((Call 'GET' '/v1/status' $friendX.Key).Status -eq 401)

	# The owner's admin view of keys shows no hash or key.
	$r = Call 'GET' '/v1/keys' $admin
	Check 'the key list shows friends without hashes or keys' ($r.Status -eq 200 -and $r.Body -notmatch $friendB.Hash -and -not $r.Body.Contains($friendB.Key))

	# The friend page.
	$r = Call 'GET' '/friend'
	Check 'the friend page is served without a key (it holds none)' ($r.Status -in 200, 404)

	$r = Call 'GET' '/v1/logs?n=500' $admin
	$all = $r.Body + $script:logText.ToString()
	Check 'the log holds no friend key, no hash and no name text' (-not $all.Contains($friendA.Key) -and -not $all.Contains($friendB.Key) -and -not $all.Contains($friendA.Hash) -and -not $all.Contains('Dave Jones') -and -not $all.Contains('Secret of Erin'))
}
finally {
	Stop-Relay $relay
}

# =====================================================================================================================
Write-Host "`n== friends: themes, and requests to the owner =="
$webRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\Alexander.UI.Mobile\web')).Path
$friendA = New-RelayKey 'Dave' @('guest')
$friendB = New-RelayKey 'Erin' @('guest')
$relay = Start-Relay @{
	'Relay__KeysJson' = $set.KeysJson; 'Relay__Name' = 'themes'; 'Relay__MaxWaitSeconds' = '0'; 'Relay__IdlePollSeconds' = '30'
	'Relay__Limits__RequestsPerPeriod' = '100000'; 'Relay__WebRoot' = $webRoot
}

function GuestListWith($Keys, [hashtable]$Themes) {
	ConvertTo-Json -InputObject @{ keys = @($Keys | ForEach-Object {
		$entry = @{ id = $_.Id; label = $_.Label; hash = $_.Hash }
		if ($Themes.ContainsKey($_.Id)) { $entry.theme = $Themes[$_.Id].Theme; $entry.themeAt = $Themes[$_.Id].At }
		$entry }) } -Depth 5 -Compress
}

try {
	$r = Call 'PUT' '/v1/agent/guests' $agent (GuestListWith @($friendA, $friendB) @{})
	Check 'two friends are registered' ($r.Status -eq 200 -and $r.Json.count -eq 2)

	# The installed themes: static folders of ours.
	Check 'the theme list needs a key (401)' ((Call 'GET' '/v1/themes').Status -eq 401)
	$r = Call 'GET' '/v1/themes' $friendA.Key
	$ids = @($r.Json.themes | ForEach-Object { $_.id })
	Check 'a friend sees the installed themes: default first, then candy' ($r.Status -eq 200 -and $ids[0] -eq 'default' -and $ids -contains 'candy') "(got $($r.Body))"
	$candy = @($r.Json.themes) | Where-Object { $_.id -eq 'candy' }
	Check 'a theme lists its own files and where they are' ($candy.css -eq 'theme.css' -and $candy.js -eq 'theme.js' -and $candy.icon -eq 'icon.html' -and $candy.path -eq '/themes/candy/')
	Check 'the PC can read the list too' ((Call 'GET' '/v1/themes' $agent).Status -eq 200)

	foreach ($asset in @('theme.json', 'theme.css', 'theme.js', 'candy.js', 'icon.html')) {
		$r = Call 'GET' "/themes/candy/$asset"
		Check "the theme file $asset is served without a key" ($r.Status -eq 200 -and $r.Body.Length -gt 20) "(got $($r.Status))"
	}
	$r = Call 'GET' '/themes/candy/theme.js'
	Check 'a theme script is a script and carries the strict policy' ($r.Headers['Content-Type'] -match 'javascript' -and $r.Headers['Content-Security-Policy'] -match "script-src 'self'" -and $r.Headers['Content-Security-Policy'] -match "style-src 'self'")
	Check 'the theme page carries no inline script and no style tag or attribute' (((Call 'GET' '/themes/candy/icon.html').Body -notmatch '<style|style=|onclick=|<script>[^<]') -and ((Call 'GET' '/friend').Body -notmatch '<style|style=|onclick=|<script>[^<]'))
	foreach ($path in @('/themes/../appsettings.json', '/themes/candy/../../appsettings.json', '/themes/%2e%2e/appsettings.json', '/themes/nope/theme.css')) {
		$r = Call 'GET' $path
		Check "a path out of the themes folder gives nothing: $path" ($r.Status -ne 200 -or $r.Body -notmatch 'KeysJson|Relay') "(got $($r.Status))"
	}
	Check 'the friend page itself is served' ((Call 'GET' '/friend').Status -eq 200)

	# A link with its code in the address (/friend?k=alxg1.<code>): the same page, never cached, never in the log. A made-up code with a marker in it.
	$marked = 'alxg1.' + ('Q' * 40) + 'SMOKEMARKER' + ('Z' * 20)
	$r = Call 'GET' "/friend?k=$marked"
	Check 'a link with its code in the address opens the same page' ($r.Status -eq 200 -and $r.Body -match 'friend\.js')
	Check 'that page is never stored under that address, and passes nothing on in a Referer' ($r.Headers['Cache-Control'] -match 'no-store' -and $r.Headers['Referrer-Policy'] -eq 'no-referrer') "(got $($r.Headers['Cache-Control']) / $($r.Headers['Referrer-Policy']))"
	Check 'the plain page keeps revalidating' ((Call 'GET' '/friend').Headers['Cache-Control'] -match 'no-cache')

	# A link with its token in the path (/f/<id>.<key>.<signing secret>): the same page, never cached, never indexed, never in the log.
	$token = 'dave1a.' + ('Q' * 20) + 'SMOKEMARKER' + ('Z' * 12) + '.' + ('R' * 43)
	$r = Call 'GET' "/f/$token"
	Check 'a link with its token in the path opens the same page' ($r.Status -eq 200 -and $r.Body -match 'friend\.js')
	Check 'that page is never stored, never indexed, and passes nothing on in a Referer' ($r.Headers['Cache-Control'] -match 'no-store' -and $r.Headers['X-Robots-Tag'] -match 'noindex' -and $r.Headers['Referrer-Policy'] -eq 'no-referrer') "(got $($r.Headers['Cache-Control']) / $($r.Headers['X-Robots-Tag']) / $($r.Headers['Referrer-Policy']))"
	Check 'its files are found from the root, whatever the path is (absolute addresses; the page policy allows no <base>)' (($r.Body -notmatch '<base') -and ($r.Body -match 'src="/friend\.js"') -and ($r.Body -match 'href="/style\.css"') -and ($r.Body -match 'src="/access\.js"'))
	Check 'a chat app that asks with HEAD first gets the same answer' ((Call 'HEAD' "/f/$token").Status -eq 200)
	Check 'the page says nothing of the token' ($r.Body -notmatch 'SMOKEMARKER')
	$null = Call 'GET' "/f/$token"
	$null = Call 'GET' "/access?k=$marked"
	$null = Call 'GET' "/v1/status?k=$marked" $friendA.Key
	$logLines = Call 'GET' '/v1/logs?n=500' $admin
	Check 'the request log names the page only as /static and never holds the code in the address' ($logLines.Status -eq 200 -and $logLines.Body -match '/static' -and $logLines.Body -notmatch 'SMOKEMARKER' -and $logLines.Body -notmatch 'QQQQQQQQ') "(marker in log: $($logLines.Body -match 'SMOKEMARKER'); /static in log: $($logLines.Body -match '/static'))"

	# A friend picks a look.
	$r = Call 'GET' '/v1/guest/me' $friendA.Key
	Check 'a friend starts on the default look and is told the list' ($r.Status -eq 200 -and $r.Json.theme -eq 'default' -and @($r.Json.themes).Count -ge 2)
	$r = Call 'PUT' '/v1/guest/me' $friendA.Key '{"theme":"candy"}'
	Check 'a friend picks candy' ($r.Status -eq 200 -and $r.Json.theme -eq 'candy') "(got $($r.Body))"
	Check 'it is kept' ((Call 'GET' '/v1/guest/me' $friendA.Key).Json.theme -eq 'candy')
	Check "another friend's look is their own" ((Call 'GET' '/v1/guest/me' $friendB.Key).Json.theme -eq 'default')
	foreach ($bad in @('{"theme":"nope"}', '{"theme":"../candy"}', '{"theme":"Candy"}', '{"theme":""}', '{"theme":"candy/../x"}', '{"theme":5}', '{"theme":null}')) {
		$r = Call 'PUT' '/v1/guest/me' $friendA.Key $bad
		Check "a theme that isn't installed is refused: $bad" ($r.Status -eq 400) "(got $($r.Status))"
	}
	Check 'and the look is unchanged by those' ((Call 'GET' '/v1/guest/me' $friendA.Key).Json.theme -eq 'candy')
	$r = Call 'PUT' '/v1/guest/me' $friendA.Key '{"name":"Dave Jones","theme":"default"}'
	Check 'name and theme can be sent together' ($r.Status -eq 200 -and $r.Json.name -eq 'Dave Jones' -and $r.Json.theme -eq 'default')
	Check "the owner's phone key and the PC have no look to set (403)" ((Call 'PUT' '/v1/guest/me' $phone '{"theme":"candy"}').Status -eq 403 -and (Call 'PUT' '/v1/guest/me' $agent '{"theme":"candy"}').Status -eq 403)

	# The owner's pick and the friend's own: the newer one wins.
	$pause = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() + 2000
	$null = Call 'PUT' '/v1/agent/guests' $agent (GuestListWith @($friendA, $friendB) @{ $friendA.Id = @{ Theme = 'candy'; At = $pause } })
	Check "the owner's newer pick wins over the friend's older one" ((Call 'GET' '/v1/guest/me' $friendA.Key).Json.theme -eq 'candy')
	Start-Sleep -Milliseconds 2300
	$null = Call 'PUT' '/v1/guest/me' $friendA.Key '{"theme":"default"}'
	Check "the friend's newer pick wins over the owner's older one" ((Call 'GET' '/v1/guest/me' $friendA.Key).Json.theme -eq 'default')
	$null = Call 'PUT' '/v1/agent/guests' $agent (GuestListWith @($friendA, $friendB) @{ $friendA.Id = @{ Theme = 'gone-theme'; At = ([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() + 60000) } })
	Check 'an owner pick of a theme that is not installed shows the default, not an error' ((Call 'GET' '/v1/guest/me' $friendA.Key).Json.theme -eq 'default')
	$r = Call 'GET' '/v1/agent/guests' $agent
	$dave = @($r.Json.guests) | Where-Object { $_.id -eq $friendA.Id }
	Check "the PC reads each friend's own pick back, with its time" ($dave.theme -eq 'default' -and $dave.themeAt -gt 0) "($($r.Body))"
	$null = Call 'PUT' '/v1/agent/guests' $agent (GuestListWith @($friendA, $friendB) @{})

	# Requests.
	$marker = 'ZQXREQ' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
	$r = Call 'POST' '/v1/guest/requests' $friendA.Key (ConvertTo-Json -Compress @{ type = 'theme'; text = "  A $marker theme`r`n`r`n`r`nwith <b>bold</b> <img src=x onerror=alert(1)>" + [string][char]0x202E })
	Check 'a friend posts a request (201)' ($r.Status -eq 201 -and $r.Json.id.Length -eq 12) "(got $($r.Status) $($r.Body))"
	foreach ($bad in @(@{ type = 'sudo'; text = 'x' }, @{ type = 'other'; text = '' }, @{ type = 'other'; text = " `n`t " }, @{ type = 'other' }, @{ text = 'no type' })) {
		$r = Call 'POST' '/v1/guest/requests' $friendA.Key (ConvertTo-Json -Compress $bad)
		Check "a bad request is refused (400): $(ConvertTo-Json -Compress $bad)" ($r.Status -eq 400) "(got $($r.Status))"
	}
	$r = Call 'POST' '/v1/guest/requests' $friendA.Key (ConvertTo-Json -Compress @{ type = 'other'; text = ('x' * 2001) })
	Check 'a request over 2000 characters is refused (413)' ($r.Status -eq 413) "(got $($r.Status))"
	$r = Call 'POST' '/v1/guest/requests' $friendA.Key ('{"type":"other","text":"' + ('x' * 20000) + '"}')
	Check 'a huge body is refused before it is read (413)' ($r.Status -eq 413 -or $r.Status -eq 400) "(got $($r.Status))"
	Check 'not JSON is refused (400)' ((Call 'POST' '/v1/guest/requests' $friendA.Key 'not json').Status -eq 400)
	$null = Call 'POST' '/v1/guest/requests' $friendA.Key '{"type":"feature","text":"second"}'
	$null = Call 'POST' '/v1/guest/requests' $friendA.Key '{"type":"problem","text":"third"}'
	$r = Call 'POST' '/v1/guest/requests' $friendA.Key '{"type":"other","text":"fourth"}'
	Check 'requests are rate-limited (3 an hour: the fourth gets 429 with Retry-After)' ($r.Status -eq 429 -and $r.Headers['Retry-After']) "(got $($r.Status))"
	Check "another friend's allowance is their own" ((Call 'POST' '/v1/guest/requests' $friendB.Key '{"type":"other","text":"from Erin"}').Status -eq 201)

	# Only a friend writes; only the PC reads.
	foreach ($who in @(@('phone', $phone), @('admin', $admin), @('widget', $set.Widget.Key))) {
		$r = Call 'POST' '/v1/guest/requests' $who[1] '{"type":"other","text":"x"}'
		Check "the $($who[0]) key can't post a friend's request (403)" ($r.Status -eq 403) "(got $($r.Status))"
	}
	foreach ($call in @(@('GET', '/v1/agent/guest-requests', $null), @('POST', '/v1/agent/guest-requests/ack', '{"ids":["aaaaaaaaaaaa"]}'))) {
		foreach ($who in @(@('friend', $friendA.Key), @('phone', $phone), @('admin', $admin), @('widget', $set.Widget.Key))) {
			$r = Call $call[0] $call[1] $who[1] $call[2]
			Check "the $($who[0]) key can't $($call[0]) $($call[1]) (403)" ($r.Status -eq 403) "(got $($r.Status))"
		}
	}

	$r = Call 'GET' '/v1/agent/guest-requests' $agent
	$mine = @($r.Json.requests) | Where-Object { $_.guest -eq $friendA.Id }
	Check 'the PC fetches what was written: three from one friend, one from the other' ($r.Status -eq 200 -and @($mine).Count -eq 3 -and @(@($r.Json.requests) | Where-Object { $_.guest -eq $friendB.Id }).Count -eq 1) "($($r.Body))"
	$first = @($mine)[0]
	Check 'a request has an id, its type, tidied text with the markup kept as text, and a time' ($first.id -match '^[a-f0-9]{12}$' -and $first.type -eq 'theme' -and $first.text.Contains($marker) -and $first.text.Contains('<b>bold</b>') -and $first.text -notmatch '[\u202E\r]' -and $first.text -match "`n`n" -and $first.text -notmatch "`n`n`n" -and $first.at) "($($first | ConvertTo-Json -Compress))"

	$r = Call 'POST' '/v1/agent/guest-requests/ack' $agent (ConvertTo-Json -Compress @{ ids = @($first.id, 'ffffffffffff', 'not-an-id', '../x') })
	Check 'the PC saying it has one deletes just that one' ($r.Status -eq 200 -and $r.Json.removed -eq 1) "(got $($r.Body))"
	Check 'and it is gone from the list' (@(@((Call 'GET' '/v1/agent/guest-requests' $agent).Json.requests) | Where-Object { $_.id -eq $first.id }).Count -eq 0)
	Check 'ack with nothing or not JSON is harmless' ((Call 'POST' '/v1/agent/guest-requests/ack' $agent '{}').Json.removed -eq 0 -and (Call 'POST' '/v1/agent/guest-requests/ack' $agent 'nope').Status -eq 400)

	# What the relay logs: never what was written.
	$r = Call 'GET' '/v1/logs?n=500' $admin
	$all = $r.Body + $script:logText.ToString()
	Check 'the log holds no request text and no friend key' (-not $all.Contains($marker) -and -not $all.Contains('onerror') -and -not $all.Contains($friendA.Key))

	# Revoking a friend takes what they wrote with them.
	$null = Call 'PUT' '/v1/agent/guests' $agent (GuestListWith @($friendB) @{})
	Check 'a revoked friend has no requests left on the relay' (@(@((Call 'GET' '/v1/agent/guest-requests' $agent).Json.requests) | Where-Object { $_.guest -eq $friendA.Id }).Count -eq 0)
	Check 'and cannot post (401)' ((Call 'POST' '/v1/guest/requests' $friendA.Key '{"type":"other","text":"x"}').Status -eq 401)
}
finally {
	Stop-Relay $relay
}

# =====================================================================================================================
Write-Host "`n== access requests: a form for people with no link =="
$relay = Start-Relay @{
	'Relay__KeysJson' = $set.KeysJson; 'Relay__Name' = 'access'; 'Relay__MaxWaitSeconds' = '0'; 'Relay__IdlePollSeconds' = '30'
	'Relay__Limits__RequestsPerPeriod' = '100000'; 'Relay__WebRoot' = $webRoot
}

function B64Url([byte[]]$Bytes) { [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') }
function Random-Bytes([int]$Count) { $b = New-Object byte[] $Count; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); $b }
function New-Pub { $b = Random-Bytes 65; $b[0] = 4; B64Url $b }
function New-Device { -join ((Random-Bytes 10) | ForEach-Object { $_.ToString('x2') }) }
function New-Poll { B64Url (Random-Bytes 32) }
function Ask-Body([string]$Name, [string]$Note, [string]$Key, [string]$Device, [string]$Poll) { ConvertTo-Json -Compress @{ name = $Name; note = $Note; key = $Key; device = $Device; poll = $Poll } }
function New-Bundle { ConvertTo-Json -Compress @{ epk = (New-Pub); n = (B64Url (Random-Bytes 12)); ct = (B64Url (Random-Bytes 300)) } }
function Asked([string]$Name, [string]$Note = '') {
	$who = [pscustomobject]@{ Pub = (New-Pub); Device = (New-Device); Poll = (New-Poll); Id = ''; Status = 0 }
	$r = Call 'POST' '/v1/access/request' '' (Ask-Body $Name $Note $who.Pub $who.Device $who.Poll)
	$who.Status = $r.Status
	if ($r.Status -eq 201) { $who.Id = $r.Json.id }
	$who
}
function Poll-Of($Who, [string]$Secret = '') { Call 'GET' "/v1/access/$($Who.Id)" '' $null @{ 'X-Access-Poll' = $(if ($Secret) { $Secret } else { $Who.Poll }) } }

try {
	$mark = 'ZQXACC' + [Guid]::NewGuid().ToString('N').Substring(0, 8)

	# closed until the owner's PC says so
	Check 'the status of the form needs no key, and it starts closed' ((Call 'GET' '/v1/access/status').Json.open -eq $false)
	$r = Call 'POST' '/v1/access/request' '' (Ask-Body 'Dave' 'hi' (New-Pub) (New-Device) (New-Poll))
	Check 'while it is off a request is refused (403, closed)' ($r.Status -eq 403 -and $r.Body -match 'closed') "(got $($r.Status))"
	$others = @($phone, $admin, $set.Widget.Key)
	Check 'the PC-only routes refuse the phone, admin and widget keys (403) and no key (401)' (@($others | Where-Object { (Call 'GET' '/v1/agent/access' $_).Status -ne 403 }).Count -eq 0 -and (Call 'GET' '/v1/agent/access').Status -eq 401)

	$accessSilent = GuestListWith @($friendB) @{}
	$accessOn = $accessSilent.TrimEnd('}') + ',"access":true}'
	$accessOff = $accessSilent.TrimEnd('}') + ',"access":false}'
	$r = Call 'PUT' '/v1/agent/guests' $agent $accessOn
	Check 'the PC switches the form on with its list of keys' ($r.Status -eq 200 -and (Call 'GET' '/v1/access/status').Json.open -eq $true)
	$null = Call 'PUT' '/v1/agent/guests' $agent $accessSilent
	Check 'a list that says nothing about it (an older PC) leaves the switch as it was' ((Call 'GET' '/v1/access/status').Json.open -eq $true)

	$page = Call 'GET' '/access'
	Check 'the same page is served at /access and /friend, with the strict policy' ($page.Status -eq 200 -and (Call 'GET' '/friend').Status -eq 200 -and $page.Headers['Content-Security-Policy'] -match "script-src 'self'" -and $page.Body -notmatch '<style|style=|onclick=|<script>[^<]')
	Check 'the page loads access.js, a file of ours' ($page.Body -match 'src="/access.js"' -and (Call 'GET' '/access.js').Status -eq 200 -and (Call 'GET' '/access.js').Headers['Content-Type'] -match 'javascript')

	# what is refused (none of these count against the address)
	$pub = New-Pub; $device = New-Device; $poll = New-Poll
	foreach ($bad in @(
		(Ask-Body '' 'x' $pub $device $poll), (Ask-Body '   ' 'x' $pub $device $poll), (Ask-Body 'Dave' 'x' 'short' $device $poll), (Ask-Body 'Dave' 'x' (B64Url (Random-Bytes 65)) $device $poll),
		(Ask-Body 'Dave' 'x' $pub 'zz' $device), (Ask-Body 'Dave' 'x' $pub $device 'tiny'), 'not json', '[]', '{}')) {
		$r = Call 'POST' '/v1/access/request' '' $bad
		Check "junk is refused (400): $($bad.Substring(0, [Math]::Min(44, $bad.Length)))" ($r.Status -eq 400) "(got $($r.Status))"
	}
	$r = Call 'POST' '/v1/access/request' '' (Ask-Body 'Dave' ('n' * 2000) $pub $device $poll)
	Check 'more than 1 KB is refused (413)' ($r.Status -eq 413) "(got $($r.Status))"

	# the first request
	$a = Asked "Dave <b>$mark</b>$([char]7) " "please`r`n`r`n`r`nlet me in <script>alert(1)</script>$([char]0x202E)"
	Check 'a good request is taken (201) with a 16-hex id' ($a.Status -eq 201 -and $a.Id -match '^[a-f0-9]{16}$') "(got $($a.Status))"
	$r = Call 'POST' '/v1/access/request' '' (Ask-Body 'Dave' 'again' (New-Pub) $a.Device (New-Poll))
	Check 'a second one from the same device while it waits is refused (409)' ($r.Status -eq 409) "(got $($r.Status))"

	$r = Call 'GET' '/v1/agent/access' $agent
	$mine = @($r.Json.requests) | Where-Object { $_.id -eq $a.Id }
	Check 'the PC sees it: id, tidied name and note (markup left as text), the public key, a time' ($r.Status -eq 200 -and $r.Json.open -eq $true -and $mine.name -eq "Dave <b>$mark</b>" -and $mine.note -match "`n`n" -and $mine.note -notmatch "`n`n`n" -and $mine.note -notmatch '[‮\r]' -and $mine.note.Contains('<script>alert(1)</script>') -and $mine.key -eq $a.Pub -and $mine.at) "($($r.Body))"
	Check 'what the relay hands the PC has no poll secret, no hash of one, no address' (-not $r.Body.Contains($a.Poll) -and $r.Body -notmatch '127\.0\.0\.1' -and $r.Body -notmatch '"ph"|"poll"|"hash"')

	# the person polls
	Check 'a wrong poll secret, a wrong id, no secret and junk are all just "unknown" (404)' ((Poll-Of $a (New-Poll)).Status -eq 404 -and (Call 'GET' '/v1/access/ffffffffffffffff' '' $null @{ 'X-Access-Poll' = $a.Poll }).Status -eq 404 -and (Call 'GET' "/v1/access/$($a.Id)").Status -eq 404 -and (Call 'GET' '/v1/access/..%2f' '' $null @{ 'X-Access-Poll' = $a.Poll }).Status -eq 404)
	Check 'the right secret sees it pending' ((Poll-Of $a).Json.state -eq 'pending')

	# the PC approves: only ciphertext, only three fields
	Check 'a friend, the phone and the widget key can not hand out a link (403)' (@(@($friendB.Key) + $others | Where-Object { (Call 'PUT' "/v1/agent/access/$($a.Id)" $_ (New-Bundle)).Status -ne 403 }).Count -eq 0)
	Check 'a bundle that is not {epk, n, ct} is refused and nothing changes' ((Call 'PUT' "/v1/agent/access/$($a.Id)" $agent '{"link":"alxg1.AAAA"}').Status -eq 404 -and (Call 'PUT' "/v1/agent/access/$($a.Id)" $agent 'nope').Status -eq 404 -and (Poll-Of $a).Json.state -eq 'pending')
	$bundle = ConvertFrom-Json (New-Bundle)
	$sent = ConvertTo-Json -Compress @{ epk = $bundle.epk; n = $bundle.n; ct = $bundle.ct; link = 'alxg1.should-not-be-kept'; key = 'alxr_should_not_be_kept' }
	$r = Call 'PUT' "/v1/agent/access/$($a.Id)" $agent $sent
	Check 'the PC hands over the ciphertext (200)' ($r.Status -eq 200) "(got $($r.Status) $($r.Body))"
	$r = Poll-Of $a
	Check 'the next poll says approved and returns exactly epk, n and ct, as sent' ($r.Json.state -eq 'approved' -and (@($r.Json.bundle.PSObject.Properties.Name) | Sort-Object) -join ',' -eq 'ct,epk,n' -and $r.Json.bundle.ct -eq $bundle.ct -and $r.Body -notmatch 'should-not-be-kept') "($($r.Body))"
	Check 'it can not be approved again or denied after' ((Call 'PUT' "/v1/agent/access/$($a.Id)" $agent (New-Bundle)).Status -eq 404 -and (Call 'POST' "/v1/agent/access/$($a.Id)/deny" $agent '{}').Status -eq 404)
	Check 'an approved request is no longer in the PC''s list of waiting ones' (@(@((Call 'GET' '/v1/agent/access' $agent).Json.requests) | Where-Object { $_.id -eq $a.Id }).Count -eq 0)
	Check 'somebody else can not delete it; the person can' ((Call 'DELETE' "/v1/access/$($a.Id)" '' $null @{ 'X-Access-Poll' = (New-Poll) }).Status -eq 404 -and (Call 'DELETE' "/v1/access/$($a.Id)" '' $null @{ 'X-Access-Poll' = $a.Poll }).Status -eq 200 -and (Poll-Of $a).Status -eq 404)

	# denied, and blocked
	$b = Asked 'Sam'
	$r = Call 'POST' "/v1/agent/access/$($b.Id)/deny" $agent '{"block":false}'
	Check 'a denied request says declined once, then is gone' ($r.Status -eq 200 -and (Poll-Of $b).Json.state -eq 'declined' -and (Poll-Of $b).Status -eq 404)
	$c = Asked 'Troll'
	$r = Call 'POST' "/v1/agent/access/$($c.Id)/deny" $agent '{"block":true}'
	Check 'blocked: declined, and that device is turned away (429) when it asks again' ($r.Status -eq 200 -and (Poll-Of $c).Json.state -eq 'declined' -and (Call 'POST' '/v1/access/request' '' (Ask-Body 'Troll' 'again' (New-Pub) $c.Device (New-Poll))).Status -eq 429)
	$d = Asked 'Kind'
	Check 'another device is not held back' ($d.Status -eq 201)

	# the limit: 5 an hour for one address (the fourth, fifth... above all came from this one)
	$e = Asked 'Fifth'
	Check 'the fifth from one address in an hour is taken' ($e.Status -eq 201) "(got $($e.Status))"
	$f = Asked 'Sixth'
	$g = Call 'POST' '/v1/access/request' '' (Ask-Body 'Sixth' 'x' (New-Pub) (New-Device) (New-Poll))
	Check 'the sixth is refused (429) with a wait' ($f.Status -eq 429 -and $g.Status -eq 429 -and $g.Headers['Retry-After']) "(got $($f.Status), $($g.Status))"

	# the waiting ones are bounded and run out: the store tests cover 50 waiting and 7 days; here, closing the form
	$null = Call 'PUT' '/v1/agent/guests' $agent $accessOff
	# 403 "closed", or 429 when this address has already used up the relay's quick allowance (20 calls in 10 minutes, counted before anything else): either way nothing is taken.
	$late = Call 'POST' '/v1/access/request' '' (Ask-Body 'Late' 'x' (New-Pub) (New-Device) (New-Poll))
	Check 'the PC switches it off: closed again, and a request is refused (403 closed, or 429 for an address that has asked a lot)' ((Call 'GET' '/v1/access/status').Json.open -eq $false -and ($late.Status -eq 403 -or $late.Status -eq 429))
	Check 'what was waiting stays for the owner to decide' (@(@((Call 'GET' '/v1/agent/access' $agent).Json.requests) | Where-Object { $_.id -eq $e.Id }).Count -eq 1)

	# nothing secret in the log
	$r = Call 'GET' '/v1/logs?n=500' $admin
	$all = $r.Body + $script:logText.ToString()
	Check 'the log holds no poll secret, no name or note text and no ciphertext' (-not $all.Contains($a.Poll) -and -not $all.Contains($mark) -and -not $all.Contains('alert(1)') -and -not $all.Contains($bundle.ct))
}
finally {
	Stop-Relay $relay
}

# =====================================================================================================================
Write-Host "`n== a relay run at home: its table is a file, and a restart keeps the people it knows =="
$dataDir = Join-Path ([IO.Path]::GetTempPath()) ('alx-smoke-data-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $dataDir | Out-Null
$tableFile = Join-Path $dataDir 'relay-table.json'
$fileFriend = New-RelayKey 'Fiona' @('guest')
$fileSettings = @{
	'Relay__KeysJson' = $set.KeysJson; 'Relay__Name' = 'athome'; 'Relay__MaxWaitSeconds' = '0'; 'Relay__IdlePollSeconds' = '30'
	'Relay__Limits__RequestsPerPeriod' = '100000'; 'Relay__WebRoot' = $webRoot; 'Relay__Store' = 'file'; 'Relay__DataDir' = $dataDir
}
$fileList = GuestListWith @($fileFriend) @{}
$fileListOn = $fileList.TrimEnd('}') + ',"access":true}'

try {
	$relay = Start-Relay $fileSettings

	try {
		Check 'the relay says where it keeps its state: file' ((Call 'GET' '/v1/status' $agent).Json.store -eq 'file')
		Check 'the PC gives its list of friends and switches the access form on' ((Call 'PUT' '/v1/agent/guests' $agent $fileListOn).Status -eq 200 -and (Call 'GET' '/v1/access/status').Json.open -eq $true)
		$null = Call 'PUT' '/v1/guest/me' $fileFriend.Key '{"name":"Fiona Fox"}'
		$null = Call 'POST' '/v1/guest/requests' $fileFriend.Key '{"type":"other","text":"written before the restart"}'
		$neighbour = Asked 'Neighbour' 'asked before the restart'
		Check 'before the restart: a friend with a name, a request, and a stranger asking for access are all taken' ($neighbour.Status -eq 201 -and (Call 'GET' '/v1/guest/me' $fileFriend.Key).Json.name -eq 'Fiona Fox')
		Start-Sleep -Milliseconds 3500
		Check 'the table file is written by itself a moment later (the relay was not closed)' ((Test-Path $tableFile) -and (Get-Item $tableFile).Length -gt 100)
		$tableText = [IO.File]::ReadAllText($tableFile)
		Check 'the file holds no friend key, no poll secret and no signing secret' (-not $tableText.Contains($fileFriend.Key) -and -not $tableText.Contains($neighbour.Poll) -and $tableText -notmatch 'alxr_|alxg1\.')
	}
	finally {
		Stop-Relay $relay
	}

	# The relay is killed (no tidy goodbye) and started again over the same folder.
	$relay = Start-Relay $fileSettings

	try {
		$r = Call 'GET' '/v1/guest/me' $fileFriend.Key
		Check 'after a restart the friend still gets in, without the PC giving the list again, under the same name' ($r.Status -eq 200 -and $r.Json.name -eq 'Fiona Fox') "(got $($r.Status) $($r.Body))"
		$r = Call 'GET' '/v1/agent/guests' $agent
		Check "the PC reads the friend's profile back (name, first visit)" (@($r.Json.guests | Where-Object { $_.id -eq $fileFriend.Id -and $_.name -eq 'Fiona Fox' -and $_.firstSeen }).Count -eq 1) "($($r.Body))"
		Check 'what the friend wrote is still waiting for the PC' ((Call 'GET' '/v1/agent/guest-requests' $agent).Body.Contains('written before the restart'))
		Check 'the access form is still switched on, and the stranger''s request still waits' ((Call 'GET' '/v1/access/status').Json.open -eq $true -and ((Call 'GET' '/v1/agent/access' $agent).Json.requests | Where-Object { $_.id -eq $neighbour.Id }).name -eq 'Neighbour')
		Check 'the stranger''s own secret still opens their request, a wrong one does not' ((Poll-Of $neighbour).Json.state -eq 'pending' -and (Poll-Of $neighbour (New-Poll)).Status -eq 404)
		Check 'a friend that was never registered still gets nothing (401)' ((Call 'GET' '/v1/guest/me' (New-RelayKey 'Nobody' @('guest')).Key).Status -eq 401)
		Start-Sleep -Milliseconds 3500
	}
	finally {
		Stop-Relay $relay
	}

	# A damaged table file must not stop the relay: both files are set aside, it starts empty, and the PC's next connection brings the list back.
	[IO.File]::WriteAllText($tableFile, '{ not a table')
	[IO.File]::WriteAllText($tableFile + '.bak', '[1, 2')
	$relay = Start-Relay $fileSettings

	try {
		Check 'a damaged table file: the relay still starts, and the damaged files are kept for a look' ((Call 'GET' '/healthz').Status -eq 200 -and @(Get-ChildItem $dataDir -Filter 'relay-table.json*.damaged-*').Count -ge 1)
		Check 'it starts empty: the friend is not known until the PC says so (401)' ((Call 'GET' '/v1/guest/me' $fileFriend.Key).Status -eq 401)
		$null = Call 'PUT' '/v1/agent/guests' $agent $fileList
		Check 'and when the PC connects again the friend is back' ((Call 'GET' '/v1/guest/me' $fileFriend.Key).Status -eq 200)
		$r = Call 'GET' '/v1/logs?n=500' $admin
		Check 'the log says the file was set aside and holds no key' (($r.Body + $script:logText.ToString()) -match 'could not be read' -and -not ($r.Body + $script:logText.ToString()).Contains($fileFriend.Key))
	}
	finally {
		Stop-Relay $relay
	}
}
finally {
	Remove-Item $dataDir -Recurse -Force -ErrorAction SilentlyContinue
}

# =====================================================================================================================
Write-Host "`n== no keys configured =="
$relay = Start-Relay @{ 'Relay__Name' = 'nokeys' }

try {
	$r = Call 'GET' '/v1/status' $phone
	Check 'with no keys every request is refused' ($r.Status -eq 401)
	Check 'and the log says why' ($script:logText.ToString() -match 'no keys are configured')
}
finally {
	Stop-Relay $relay
}

Write-Host ("`n{0} passed, {1} failed." -f $script:pass, $script:fail)

if ($script:fail -gt 0) { exit 1 }
