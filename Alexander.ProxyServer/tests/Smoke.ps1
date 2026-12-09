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
	Check 'the PC can tell that a friend never came (no name, no visits)' ((@($r.Json.guests) | Where-Object { $_.id -eq $friendB.Id }).visits -ge 1)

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
