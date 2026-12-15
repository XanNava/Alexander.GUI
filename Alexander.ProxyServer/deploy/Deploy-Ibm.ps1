# Puts the relay on IBM Cloud Code Engine (scales to zero, one instance). Run from anywhere:
#
#   .\Deploy-Ibm.ps1                    shows every command it WOULD run, runs none (no login, no cloud call, no cost)
#   .\Deploy-Ibm.ps1 -Go                does it
#   .\Deploy-Ibm.ps1 -Go -Remove        takes it down again (the app and its settings; the project stays unless -DeleteProject)
#
# Before -Go (the walkthrough, docs\IBM-Setup.md, has the screens): an IBM Cloud account, the CLI (https://cloud.ibm.com/docs/cli)
# and `ibmcloud login --sso` done by you in this window - this script never sees or types a password. The first time it
# installs the code-engine plugin. Nothing runs on IBM that you didn't ask for with -Go.
#
# The access keys are made here and never leave this PC in the clear: IBM gets their hashes, Alexander's relay folder gets the
# keys (protected for this Windows user). More than one relay: deploy each, giving the others' addresses with -Peer so a phone
# can follow the PC from one to the next (re-run the first one with -Peer <second> once the second exists).
[CmdletBinding()]
param(
	[string]$Name = 'alexander-relay',
	[string]$Project = 'alexander-relay',
	[string]$Region = 'us-south',
	[string]$ResourceGroup = 'Default',
	[string[]]$Peer = @(),
	[long]$Requests = -1,
	[long]$BytesOut = -1,
	[long]$CpuSeconds = -1,
	[long]$AwakeSeconds = -1,
	[switch]$Go,
	[switch]$Remove,
	[switch]$DeleteProject
)

# Native tools write progress to stderr; failures are caught by their exit codes (Invoke-Step), not by PowerShell's error stream.
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\Common.ps1"

if ($Name -notmatch '^[a-z][a-z0-9-]{0,30}$') {
	throw "-Name must be lower case letters, digits and dashes, starting with a letter (it becomes part of the address)."
}

Write-Host ''
Write-Host ("IBM Code Engine - {0}  ({1})" -f $Name, $(if ($Go) { 'doing it' } else { 'DRY RUN: nothing is run; add -Go' })) -ForegroundColor Cyan

if ($Go) {
	Assert-Tool 'ibmcloud' 'Install the IBM Cloud CLI: https://cloud.ibm.com/docs/cli?topic=cli-getting-started'
}

if ($Remove) {
	Invoke-Step 'delete the app' { ibmcloud ce application delete --name $Name --force } "ibmcloud ce application delete --name $Name --force" -Go:$Go
	Invoke-Step 'delete its settings' { ibmcloud ce configmap delete --name "$Name-env" --force } "ibmcloud ce configmap delete --name $Name-env --force" -Go:$Go

	if ($DeleteProject) {
		Invoke-Step 'delete the project' { ibmcloud ce project delete --name $Project --force } "ibmcloud ce project delete --name $Project --force" -Go:$Go
	}

	Write-Host '  Also remove the target from the Relay panel in Alexander (Remove button).'
	return
}

$limits = Resolve-RelayLimits 'ibm' $Requests $BytesOut $CpuSeconds $AwakeSeconds
Write-Host ("  The relay will stop itself at: {0:N0} requests, {1:N0} bytes sent, {2:N0} CPU s, {3:N0} awake s per month (check IBM's free tier; change with -Requests ...)" -f $limits.requests, $limits.bytesOut, $limits.cpuSeconds, $limits.awakeSeconds) -ForegroundColor DarkGray

$keys = New-RelayKeySet $Name
$envText = (Get-RelayEnv $Name $keys $limits $Peer @{ Relay__MaxWaitSeconds = 25; Relay__IdlePollSeconds = 120 }).GetEnumerator() | ForEach-Object { "{0}={1}" -f $_.Key, $_.Value }
$envFile = Join-Path ([IO.Path]::GetTempPath()) "alexander-relay-$Name.env"
$envShown = $envFile
$context = $null

try {
	if ($Go) {
		& ibmcloud target *> $null

		if ($LASTEXITCODE -ne 0) {
			throw 'Not logged in to IBM Cloud. Run "ibmcloud login --sso" yourself in this window, then run this script again.'
		}

		Set-Content -Path $envFile -Value $envText -Encoding ascii
		$context = New-RelayBuildContext
	}
	else {
		$context = '<a temp folder holding the Dockerfile + the relay source>'
		$envShown = "<temp>\alexander-relay-$Name.env"
	}

	Write-Host ''
	Write-Host '  Steps:'
	Invoke-Step 'make sure the code-engine plugin is there' { if (-not ((ibmcloud plugin list) -match 'code-engine')) { ibmcloud plugin install code-engine -f } else { $global:LASTEXITCODE = 0 } } 'ibmcloud plugin install code-engine -f   (only if missing)' -Go:$Go
	Invoke-Step 'pick the region and resource group' { ibmcloud target -r $Region -g $ResourceGroup } "ibmcloud target -r $Region -g $ResourceGroup" -Go:$Go
	Invoke-Step 'select (or create) the project' { ibmcloud ce project select --name $Project 2>$null; if ($LASTEXITCODE -ne 0) { ibmcloud ce project create --name $Project } } "ibmcloud ce project select --name $Project   (else: ibmcloud ce project create --name $Project)" -Go:$Go
	Invoke-Step 'store the relay settings (keys as hashes only)' {
		ibmcloud ce configmap get --name "$Name-env" *> $null

		if ($LASTEXITCODE -eq 0) { ibmcloud ce configmap update --name "$Name-env" --from-env-file $envFile } else { ibmcloud ce configmap create --name "$Name-env" --from-env-file $envFile }
	} "ibmcloud ce configmap create --name $Name-env --from-env-file $envShown" -Go:$Go

	# One instance only: the relay keeps its state in memory, so two instances would each hold half of it.
	$shared = @('--build-source', $context, '--build-strategy', 'dockerfile', '--port', '8080', '--min-scale', '0', '--max-scale', '1', '--cpu', '0.25', '--memory', '0.5G', '--concurrency', '100', '--env-from-configmap', "$Name-env")
	Invoke-Step 'build the image on IBM and run it (the first build takes a few minutes)' {
		ibmcloud ce application get --name $Name *> $null

		if ($LASTEXITCODE -eq 0) { ibmcloud ce application update --name $Name @shared } else { ibmcloud ce application create --name $Name @shared }
	} ("ibmcloud ce application create --name $Name " + ($shared -join ' ')) -Go:$Go

	$url = '<the app address: ibmcloud ce application get --name ' + $Name + ' --output url>'

	if ($Go) {
		$url = ((ibmcloud ce application get --name $Name --output url) | Where-Object { $_ -match '^https://' } | Select-Object -First 1)

		if (-not $url) {
			throw "Couldn't read the app address. Run: ibmcloud ce application get --name $Name"
		}

		$url = $url.Trim()
		Complete-RelayDeploy $Name 'ibm' $url $keys $limits
	}
	else {
		Write-Host ''
		Write-Host "  Then: wait for $url/healthz, protect the keys for this Windows user and give them to Alexander (relay\inbox)."
		Write-Host '  Dry run only: add -Go to do it.'
	}
}
finally {
	if (Test-Path $envFile) { Remove-Item $envFile -Force -ErrorAction SilentlyContinue }
	if ($Go -and $context -and (Test-Path $context)) { Remove-Item $context -Recurse -Force -ErrorAction SilentlyContinue }
}
