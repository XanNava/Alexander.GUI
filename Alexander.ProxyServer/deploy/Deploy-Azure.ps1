# Puts the relay on Azure Container Apps (consumption plan: scales to zero, one replica). Run from anywhere:
#
#   .\Deploy-Azure.ps1                  shows every command it WOULD run, runs none (no login, no cloud call, no cost)
#   .\Deploy-Azure.ps1 -Go              does it
#   .\Deploy-Azure.ps1 -Go -Remove      takes the app down (the resource group stays unless -DeleteGroup)
#
# Before -Go: an Azure account with a subscription, the Azure CLI (https://aka.ms/installazurecliwindows) and `az login` done by you in
# this window - this script never sees or types a password. `az containerapp up` builds the image in an Azure Container Registry it
# makes for you, plus a Container Apps environment and a Log Analytics workspace: those can cost money outside the free grant,
# so look at the dry run and at the resource group afterwards (-DeleteGroup removes all of it).
#
# Keys are made here: Azure gets their hashes, Alexander's relay folder gets the keys (protected for this Windows user).
# More than one relay: give the others' addresses with -Peer (re-run the first with -Peer <second> once the second exists).
[CmdletBinding()]
param(
	[string]$Name = 'alexander-relay',
	[string]$ResourceGroup = 'alexander-relay-rg',
	[string]$Location = 'westus2',
	[string[]]$Peer = @(),
	[long]$Requests = -1,
	[long]$BytesOut = -1,
	[long]$CpuSeconds = -1,
	[long]$AwakeSeconds = -1,
	[switch]$Go,
	[switch]$Remove,
	[switch]$DeleteGroup
)

# Native tools write progress to stderr; failures are caught by their exit codes (Invoke-Step), not by PowerShell's error stream.
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\Common.ps1"

if ($Name -notmatch '^[a-z][a-z0-9-]{0,30}[a-z0-9]$') {
	throw '-Name must be lower case letters, digits and dashes, starting with a letter and not ending in a dash.'
}

Write-Host ''
Write-Host ("Azure Container Apps - {0}  ({1})" -f $Name, $(if ($Go) { 'doing it' } else { 'DRY RUN: nothing is run; add -Go' })) -ForegroundColor Cyan

if ($Go) {
	Assert-Tool 'az' 'Install the Azure CLI: https://aka.ms/installazurecliwindows'
}

if ($Remove) {
	Invoke-Step 'delete the app' { az containerapp delete --name $Name --resource-group $ResourceGroup --yes } "az containerapp delete --name $Name --resource-group $ResourceGroup --yes" -Go:$Go

	if ($DeleteGroup) {
		Invoke-Step 'delete the whole resource group (environment, registry, logs)' { az group delete --name $ResourceGroup --yes } "az group delete --name $ResourceGroup --yes" -Go:$Go
	}

	Write-Host '  Also remove the target from the Relay panel in Alexander (Remove button).'
	return
}

$limits = Resolve-RelayLimits 'azure' $Requests $BytesOut $CpuSeconds $AwakeSeconds
Write-Host ("  The relay will stop itself at: {0:N0} requests, {1:N0} bytes sent, {2:N0} CPU s, {3:N0} awake s per month (check Azure's free grant; change with -Requests ...)" -f $limits.requests, $limits.bytesOut, $limits.cpuSeconds, $limits.awakeSeconds) -ForegroundColor DarkGray

$keys = New-RelayKeySet $Name
$settings = Get-RelayEnv $Name $keys $limits $Peer @{ Relay__MaxWaitSeconds = 25; Relay__IdlePollSeconds = 120 }
$envArgs = @($settings.GetEnumerator() | ForEach-Object { "{0}={1}" -f $_.Key, $_.Value })
$context = $null

try {
	if ($Go) {
		& az account show *> $null

		if ($LASTEXITCODE -ne 0) {
			throw 'Not logged in to Azure. Run "az login" yourself in this window, then run this script again.'
		}

		$context = New-RelayBuildContext
	}
	else {
		$context = '<a temp folder holding the Dockerfile + the relay source>'
	}

	Write-Host ''
	Write-Host '  Steps:'
	Invoke-Step 'add the containerapp extension' { az extension add --name containerapp --upgrade --yes } 'az extension add --name containerapp --upgrade --yes' -Go:$Go
	Invoke-Step 'register the providers (first time only)' { az provider register --namespace Microsoft.App --wait; az provider register --namespace Microsoft.OperationalInsights --wait } 'az provider register --namespace Microsoft.App --wait   (and Microsoft.OperationalInsights)' -Go:$Go
	Invoke-Step 'make the resource group' { az group create --name $ResourceGroup --location $Location --output none } "az group create --name $ResourceGroup --location $Location" -Go:$Go

	# `up` builds the Dockerfile in the folder, makes the registry and environment, and starts the app with the settings (hashes only).
	Invoke-Step 'build the image in Azure and run it (the first time takes a few minutes)' {
		az containerapp up --name $Name --resource-group $ResourceGroup --location $Location --source $context --ingress external --target-port 8080 --env-vars @envArgs
	} "az containerapp up --name $Name --resource-group $ResourceGroup --location $Location --source <folder> --ingress external --target-port 8080 --env-vars Relay__Name=... Relay__KeysJson=<hashes, base64> ..." -Go:$Go

	# One replica only: the relay keeps its state in memory, so two replicas would each hold half of it.
	Invoke-Step 'one replica at most, none when idle, small' { az containerapp update --name $Name --resource-group $ResourceGroup --min-replicas 0 --max-replicas 1 --cpu 0.25 --memory 0.5Gi --output none } "az containerapp update --name $Name --resource-group $ResourceGroup --min-replicas 0 --max-replicas 1 --cpu 0.25 --memory 0.5Gi" -Go:$Go

	if ($Go) {
		$host_ = (az containerapp show --name $Name --resource-group $ResourceGroup --query properties.configuration.ingress.fqdn --output tsv) | Select-Object -First 1

		if (-not $host_) {
			throw "Couldn't read the app's address. Run: az containerapp show --name $Name --resource-group $ResourceGroup"
		}

		Complete-RelayDeploy $Name 'azure' ("https://" + $host_.Trim()) $keys $limits
	}
	else {
		Write-Host ''
		Write-Host '  Then: read the address (az containerapp show ... --query properties.configuration.ingress.fqdn), wait for /healthz,'
		Write-Host '  protect the keys for this Windows user and give them to Alexander (relay\inbox).'
		Write-Host '  Dry run only: add -Go to do it.'
	}
}
finally {
	if ($Go -and $context -and (Test-Path $context)) { Remove-Item $context -Recurse -Force -ErrorAction SilentlyContinue }
}
