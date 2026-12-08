# Puts the relay on AWS Lambda (a Function URL, no API Gateway). Run from anywhere:
#
#   .\Deploy-Aws.ps1                    shows every command it WOULD run, runs none (no login, no cloud call, no cost)
#   .\Deploy-Aws.ps1 -Go                does it
#   .\Deploy-Aws.ps1 -Go -Remove        takes it down (function, its URL, its role)
#
# Before -Go (the walkthrough, docs\AWS-Setup.md, has the screens): an AWS account, the AWS CLI (https://aws.amazon.com/cli/) signed in by you with `aws login` (or `aws configure` / SSO) - this script
# never sees or types a key. Needs the .NET SDK here: the relay is published as a Lambda package (-p:CloudHost=lambda adds the
# Amazon.Lambda.AspNetCoreServer.Hosting package, so this build needs the internet once).
#
# Lambda is the odd one out, so read this:
#   * no long polling: the relay runs with MaxWaitSeconds=0 and the PC and the phone ask on a timer (a command can take a minute
#     the first time), because a Lambda that holds a request open is billed for every second;
#   * its memory is whatever the one warm instance holds: when AWS recycles it, state and usage counts are gone until the PC pushes
#     again (the PC does that by itself, and gives back the usage it last read);
#   * concurrency is pinned to 1 so there is one instance; an account that is new may not be allowed to reserve it (the step says so).
# -Runtime: the .NET runtime Lambda should use. The relay is net10.0, so it needs "dotnet10" - check the list with
# `aws lambda list-layers`-free way: https://docs.aws.amazon.com/lambda/latest/dg/lambda-runtimes.html . If AWS has no dotnet10 for you
# yet, build the relay as a container image instead (Dockerfile) and use Azure or IBM.
[CmdletBinding()]
param(
	[string]$Name = 'alexander-relay',
	[string]$Region = 'us-east-1',
	[string]$Runtime = 'dotnet10',
	[string[]]$Peer = @(),
	[long]$Requests = -1,
	[long]$BytesOut = -1,
	[long]$CpuSeconds = -1,
	[long]$AwakeSeconds = -1,
	[switch]$Go,
	[switch]$Remove
)

# Native tools write progress to stderr; failures are caught by their exit codes (Invoke-Step), not by PowerShell's error stream.
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\Common.ps1"

if ($Name -notmatch '^[A-Za-z][A-Za-z0-9_-]{0,50}$') {
	throw '-Name must be letters, digits, - and _.'
}

$role = "$Name-role"

Write-Host ''
Write-Host ("AWS Lambda - {0} in {1}  ({2})" -f $Name, $Region, $(if ($Go) { 'doing it' } else { 'DRY RUN: nothing is run; add -Go' })) -ForegroundColor Cyan

if ($Go) {
	Assert-Tool 'aws' 'Install the AWS CLI: https://aws.amazon.com/cli/'
	Assert-Tool 'dotnet' 'Install the .NET SDK: https://dotnet.microsoft.com/download'

	# The publish step compiles. Run this script, and everything it starts, below normal priority so a game or a call keeps its CPU.
	try { (Get-Process -Id $PID).PriorityClass = 'BelowNormal' } catch { }
}

if ($Remove) {
	Invoke-Step 'delete the function URL' { aws lambda delete-function-url-config --function-name $Name --region $Region } "aws lambda delete-function-url-config --function-name $Name --region $Region" -Go:$Go
	Invoke-Step 'delete the function' { aws lambda delete-function --function-name $Name --region $Region } "aws lambda delete-function --function-name $Name --region $Region" -Go:$Go
	Invoke-Step 'detach the role policy' { aws iam detach-role-policy --role-name $role --policy-arn arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole } "aws iam detach-role-policy --role-name $role --policy-arn arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole" -Go:$Go
	Invoke-Step 'delete the role' { aws iam delete-role --role-name $role } "aws iam delete-role --role-name $role" -Go:$Go
	Write-Host '  Also remove the target from the Relay panel in Alexander (Remove button).'
	return
}

$limits = Resolve-RelayLimits 'aws' $Requests $BytesOut $CpuSeconds $AwakeSeconds
Write-Host ("  The relay will stop itself at: {0:N0} requests, {1:N0} bytes sent, {2:N0} CPU s, {3:N0} awake s per month (check AWS's free tier; change with -Requests ...)" -f $limits.requests, $limits.bytesOut, $limits.cpuSeconds, $limits.awakeSeconds) -ForegroundColor DarkGray

$keys = New-RelayKeySet $Name
$settings = Get-RelayEnv $Name $keys $limits $Peer @{ Relay__MaxWaitSeconds = 0; Relay__IdlePollSeconds = 60 }
$work = Join-Path ([IO.Path]::GetTempPath()) ('alexander-relay-aws-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$project = Join-Path (Get-RelaySourceRoot) 'Alexander.ProxyServer\Alexander.ProxyServer.csproj'
$zip = Join-Path $work 'relay.zip'
$envJson = Join-Path $work 'env.json'
$trust = Join-Path $work 'trust.json'

try {
	if ($Go) {
		& aws sts get-caller-identity *> $null

		if ($LASTEXITCODE -ne 0) {
			throw 'The AWS CLI has no working login. Run "aws login" (or "aws configure" / "aws sso login") yourself, then run this script again.'
		}

		New-Item -ItemType Directory -Force $work | Out-Null
		Set-Content -Path $envJson -Value (ConvertTo-Json -InputObject @{ Variables = $settings } -Compress) -Encoding ascii
		Set-Content -Path $trust -Value '{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":{"Service":"lambda.amazonaws.com"},"Action":"sts:AssumeRole"}]}' -Encoding ascii
	}

	Write-Host ''
	Write-Host '  Steps:'
	Invoke-Step 'publish the relay as a Lambda package' {
		# One compiler process and none left running afterwards (this script runs below normal priority, see above): gentle on a busy PC.
		dotnet publish $project -c Release -r linux-x64 --self-contained false -p:CloudHost=lambda -o (Join-Path $work 'out') --nologo -m:1 -nodeReuse:false -p:UseSharedCompilation=false
		$publishExit = $LASTEXITCODE
		dotnet build-server shutdown *> $null

		# A failed publish must stop the script here, not be hidden by the zip step's success.
		if ($publishExit -ne 0) {
			$global:LASTEXITCODE = $publishExit
			return
		}

		Add-Type -AssemblyName System.IO.Compression.FileSystem
		[IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $work 'out'), $zip)
		$global:LASTEXITCODE = $(if (Test-Path $zip) { 0 } else { 1 })
	} 'dotnet publish Alexander.ProxyServer.csproj -c Release -r linux-x64 --self-contained false -p:CloudHost=lambda   (then zip the folder)' -Go:$Go
	Invoke-Step 'make the function''s role' { aws iam create-role --role-name $role --assume-role-policy-document "file://$trust" --output none } "aws iam create-role --role-name $role --assume-role-policy-document file://trust.json" -Go:$Go
	Invoke-Step 'let it write logs (CloudWatch), nothing else' { aws iam attach-role-policy --role-name $role --policy-arn arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole } "aws iam attach-role-policy --role-name $role --policy-arn arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole" -Go:$Go

	if ($Go) {
		$account = (aws sts get-caller-identity --query Account --output text | Select-Object -First 1).Trim()
		$roleArn = "arn:aws:iam::${account}:role/$role"
		Write-Host '  (waiting 12 s for the new role to be usable)'
		Start-Sleep -Seconds 12
	}
	else {
		$roleArn = "arn:aws:iam::<your account>:role/$role"
	}

	Invoke-Step 'create the function (256 MB, 30 s, settings = hashes only)' {
		aws lambda create-function --function-name $Name --region $Region --runtime $Runtime --handler Alexander.ProxyServer --role $roleArn --zip-file "fileb://$zip" --memory-size 256 --timeout 30 --architectures x86_64 --environment "file://$envJson" --output none
	} "aws lambda create-function --function-name $Name --region $Region --runtime $Runtime --handler Alexander.ProxyServer --role $roleArn --zip-file fileb://relay.zip --memory-size 256 --timeout 30 --environment file://env.json" -Go:$Go

	# One instance: the relay keeps its state in memory. Some accounts can't reserve concurrency yet; that is a warning, not a stop.
	Write-Host '  - one instance only (reserved concurrency 1)'
	Write-Host "      aws lambda put-function-concurrency --function-name $Name --region $Region --reserved-concurrent-executions 1" -ForegroundColor DarkGray

	if ($Go) {
		aws lambda put-function-concurrency --function-name $Name --region $Region --reserved-concurrent-executions 1 --output none

		if ($LASTEXITCODE -ne 0) {
			Write-Warning 'AWS would not reserve concurrency for this account. The relay works, but two instances could each hold half of its state; ask AWS to raise the account concurrency quota.'
		}
	}

	Invoke-Step 'give the function a public https address (the relay checks its own keys)' { aws lambda create-function-url-config --function-name $Name --region $Region --auth-type NONE --output none } "aws lambda create-function-url-config --function-name $Name --region $Region --auth-type NONE" -Go:$Go
	Invoke-Step 'allow calls to that address' { aws lambda add-permission --function-name $Name --region $Region --statement-id public-url --action lambda:InvokeFunctionUrl --principal '*' --function-url-auth-type NONE --output none } "aws lambda add-permission --function-name $Name --region $Region --statement-id public-url --action lambda:InvokeFunctionUrl --principal * --function-url-auth-type NONE" -Go:$Go

	# Since October 2025 a new function URL needs this second permission as well (AWS docs, "Control access to Lambda function URLs"):
	# without it the address answers 403. Only calls that come in through the function URL are allowed.
	Invoke-Step 'also allow the function to run for calls through that address (AWS now requires both permissions)' { aws lambda add-permission --function-name $Name --region $Region --statement-id public-url-invoke --action lambda:InvokeFunction --principal '*' --invoked-via-function-url --output none } "aws lambda add-permission --function-name $Name --region $Region --statement-id public-url-invoke --action lambda:InvokeFunction --principal * --invoked-via-function-url" -Go:$Go

	if ($Go) {
		$url = (aws lambda get-function-url-config --function-name $Name --region $Region --query FunctionUrl --output text | Select-Object -First 1)

		if (-not $url -or $url -notmatch '^https://') {
			throw "Couldn't read the function URL. Run: aws lambda get-function-url-config --function-name $Name --region $Region"
		}

		Complete-RelayDeploy $Name 'aws' $url.Trim() $keys $limits
	}
	else {
		Write-Host ''
		Write-Host '  Then: read the function URL, wait for /healthz, protect the keys for this Windows user and give them to Alexander (relay\inbox).'
		Write-Host '  Dry run only: add -Go to do it.'
	}
}
finally {
	if ($Go -and (Test-Path $work)) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
}
