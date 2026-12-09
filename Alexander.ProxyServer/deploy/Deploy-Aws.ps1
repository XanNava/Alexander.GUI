# Puts the relay on AWS Lambda (a Function URL, no API Gateway). Run from anywhere:
#
#   .\Deploy-Aws.ps1                    shows every command it WOULD run, runs none (no login, no cloud call, no cost)
#   .\Deploy-Aws.ps1 -Go                does it (a new function, new keys)
#   .\Deploy-Aws.ps1 -Go -Update        upgrades the function that is already there: new code, the table, new settings - the keys,
#                                       the limits and the phone's pairing stay as they are. One key is ADDED: a read-only one for the
#                                       phone's home-screen widget (the others are untouched). -NewWidgetKey replaces that one.
#   .\Deploy-Aws.ps1 -Go -Remove        takes it down (function, its URL, its role, its table)
#
# Before -Go (the walkthrough, docs\AWS-Setup.md, has the screens): an AWS account, the AWS CLI (https://aws.amazon.com/cli/) signed in by you with `aws login` (or `aws configure` / SSO) - this script
# never sees or types a key. Needs the .NET SDK here: the relay is published as a Lambda package (-p:CloudHost=lambda adds the
# Amazon.Lambda.AspNetCoreServer.Hosting and AWSSDK.DynamoDBv2 packages, so this build needs the internet once).
#
# -Store chooses where the relay keeps its state, its command queue and its usage counts:
#   dynamodb   (default) a DynamoDB table every Lambda instance shares. Lambda starts a second instance whenever two requests
#              overlap (the phone's and the PC's, say), and instances that each kept their own memory lost the phone's commands
#              and the PC's answers to one another. The table is provisioned at 10 read / 15 write units: inside DynamoDB's always-free
#              allowance (25 + 25 a second, forever), so it costs nothing at this size.
#   memory     the original pipeline: each instance keeps its own memory, and the script tries to pin concurrency to 1 so that there
#              is only one (a new account is usually not allowed to). Only for an account that is.
# The relay is the same program either way (Relay__Store); only the settings, the table and the role's permissions differ.
#
# Lambda is the odd one out, so read this:
#   * no long polling: the relay runs with MaxWaitSeconds=0 and the PC and the phone ask on a timer (a command can take a minute
#     the first time), because a Lambda that holds a request open is billed for every second;
#   * with -Store memory the relay's state is whatever the one warm instance holds: when AWS recycles it, state and usage counts are
#     gone until the PC pushes again (the PC does that by itself, and gives back the usage it last read). With -Store dynamodb
#     nothing is lost when an instance is recycled; the table keeps it.
# -Runtime: the .NET runtime Lambda should use. The relay is net10.0, so it needs "dotnet10" - check the list with
# `aws lambda list-layers`-free way: https://docs.aws.amazon.com/lambda/latest/dg/lambda-runtimes.html . If AWS has no dotnet10 for you
# yet, build the relay as a container image instead (Dockerfile) and use Azure or IBM.
[CmdletBinding()]
param(
	[string]$Name = 'alexander-relay',
	[string]$Region = 'us-east-1',
	[string]$Runtime = 'dotnet10',
	[ValidateSet('dynamodb', 'memory')] [string]$Store = 'dynamodb',
	[string]$Table = '',
	[string[]]$Peer = @(),
	[long]$Requests = -1,
	[long]$BytesOut = -1,
	[long]$CpuSeconds = -1,
	[long]$AwakeSeconds = -1,
	[switch]$Update,
	[switch]$NewWidgetKey,
	[switch]$Go,
	[switch]$Remove
)

# Native tools write progress to stderr; failures are caught by their exit codes (Invoke-Step), not by PowerShell's error stream.
$ErrorActionPreference = 'Continue'
. "$PSScriptRoot\Common.ps1"

if ($Name -notmatch '^[A-Za-z][A-Za-z0-9_-]{0,50}$') {
	throw '-Name must be letters, digits, - and _.'
}

if (-not $Table) {
	$Table = $Name
}

if ($Table -notmatch '^[A-Za-z0-9_.-]{3,255}$') {
	throw '-Table must be 3 to 255 letters, digits, - _ and . (a DynamoDB table name).'
}

if ($Update -and $Remove) {
	throw '-Update and -Remove do not go together.'
}

if ($NewWidgetKey -and -not $Update) {
	throw '-NewWidgetKey goes with -Update (a new function gets a widget key anyway).'
}

$role = "$Name-role"
$tablePolicy = "$Name-table"
$dynamo = $Store -eq 'dynamodb'

# The read and write units the table is made with: kept inside the always-free 25 + 25 (DynamoDB's own free tier, not the 12-month one).
$readUnits = 10
$writeUnits = 15

Write-Host ''
Write-Host ("AWS Lambda - {0} in {1}, state in {2}{3}  ({4})" -f $Name, $Region, $(if ($dynamo) { "DynamoDB table $Table" } else { 'memory' }), $(if ($Update) { ', update' } else { '' }), $(if ($Go) { 'doing it' } else { 'DRY RUN: nothing is run; add -Go' })) -ForegroundColor Cyan

if ($Go) {
	Assert-Tool 'aws' 'Install the AWS CLI: https://aws.amazon.com/cli/'

	if (-not $Remove) {
		Assert-Tool 'dotnet' 'Install the .NET SDK: https://dotnet.microsoft.com/download'
	}

	# The publish step compiles. Run this script, and everything it starts, below normal priority so a game or a call keeps its CPU.
	try { (Get-Process -Id $PID).PriorityClass = 'BelowNormal' } catch { }
}

# Makes the table (if it isn't there) and turns on the time to live that lets DynamoDB drop old commands by itself.
function New-RelayTable {
	Write-Host "  - make the DynamoDB table $Table ($readUnits read / $writeUnits write units: inside the always-free allowance), and let it drop expired rows"
	Write-Host "      aws dynamodb create-table --table-name $Table --region $Region --attribute-definitions 'AttributeName=pk,AttributeType=S' 'AttributeName=sk,AttributeType=S' --key-schema 'AttributeName=pk,KeyType=HASH' 'AttributeName=sk,KeyType=RANGE' --billing-mode PROVISIONED --provisioned-throughput 'ReadCapacityUnits=$readUnits,WriteCapacityUnits=$writeUnits'" -ForegroundColor DarkGray
	Write-Host "      aws dynamodb wait table-exists --table-name $Table --region $Region" -ForegroundColor DarkGray
	Write-Host "      aws dynamodb update-time-to-live --table-name $Table --region $Region --time-to-live-specification 'Enabled=true,AttributeName=ttl'" -ForegroundColor DarkGray

	if (-not $Go) {
		return
	}

	aws dynamodb describe-table --table-name $Table --region $Region --query Table.TableStatus --output text *> $null

	if ($LASTEXITCODE -eq 0) {
		Write-Host '      (the table is already there; kept as it is)'
		return
	}

	aws dynamodb create-table --table-name $Table --region $Region --attribute-definitions 'AttributeName=pk,AttributeType=S' 'AttributeName=sk,AttributeType=S' --key-schema 'AttributeName=pk,KeyType=HASH' 'AttributeName=sk,KeyType=RANGE' --billing-mode PROVISIONED --provisioned-throughput "ReadCapacityUnits=$readUnits,WriteCapacityUnits=$writeUnits" --output off

	if ($LASTEXITCODE -ne 0) {
		throw "Could not make the table $Table. If it says the table exists or is being created, wait a minute and run this again."
	}

	aws dynamodb wait table-exists --table-name $Table --region $Region

	if ($LASTEXITCODE -ne 0) {
		throw "The table $Table did not become ready."
	}

	aws dynamodb update-time-to-live --table-name $Table --region $Region --time-to-live-specification 'Enabled=true,AttributeName=ttl' --output off

	if ($LASTEXITCODE -ne 0) {
		Write-Warning 'The time to live could not be turned on: expired commands stay in the table (the relay ignores them; a few kilobytes at most) until you turn it on for the attribute "ttl".'
	}
}

# Lets the function's role read and write that one table, and nothing else in DynamoDB.
function Set-RelayTablePolicy([string]$Account) {
	$arn = "arn:aws:dynamodb:${Region}:${Account}:table/$Table"
	$policy = '{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":["dynamodb:GetItem","dynamodb:PutItem","dynamodb:UpdateItem","dynamodb:DeleteItem","dynamodb:Query"],"Resource":"' + $arn + '"}]}'
	Write-Host "  - let the function's role use that table (read, write, query - this table only)"
	Write-Host "      aws iam put-role-policy --role-name $role --policy-name $tablePolicy --policy-document file://table-policy.json   (Resource = $arn)" -ForegroundColor DarkGray

	if (-not $Go) {
		return
	}

	$file = Join-Path $work 'table-policy.json'
	Set-Content -Path $file -Value $policy -Encoding ascii
	aws iam put-role-policy --role-name $role --policy-name $tablePolicy --policy-document "file://$file"

	if ($LASTEXITCODE -ne 0) {
		throw 'Could not give the role access to the table (iam:PutRolePolicy).'
	}

	Write-Host '  (waiting 12 s for the permission to spread)'
	Start-Sleep -Seconds 12
}

if ($Remove) {
	Invoke-Step 'delete the function URL' { aws lambda delete-function-url-config --function-name $Name --region $Region } "aws lambda delete-function-url-config --function-name $Name --region $Region" -Go:$Go
	Invoke-Step 'delete the function' { aws lambda delete-function --function-name $Name --region $Region } "aws lambda delete-function --function-name $Name --region $Region" -Go:$Go
	Invoke-Step 'detach the role policy' { aws iam detach-role-policy --role-name $role --policy-arn arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole } "aws iam detach-role-policy --role-name $role --policy-arn arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole" -Go:$Go

	# A function that was made with -Store memory has no table policy, and a table that is already gone is fine: these two may fail quietly.
	Write-Host '  - remove the role''s table permission and the table (skipped quietly when there is none)'
	Write-Host "      aws iam delete-role-policy --role-name $role --policy-name $tablePolicy" -ForegroundColor DarkGray
	Write-Host "      aws dynamodb delete-table --table-name $Table --region $Region" -ForegroundColor DarkGray

	if ($Go) {
		aws iam delete-role-policy --role-name $role --policy-name $tablePolicy *> $null
		aws dynamodb delete-table --table-name $Table --region $Region --output off *> $null
	}

	Invoke-Step 'delete the role' { aws iam delete-role --role-name $role } "aws iam delete-role --role-name $role" -Go:$Go
	Write-Host '  Also remove the target from the Relay panel in Alexander (Remove button).'
	return
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('alexander-relay-aws-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$project = Join-Path (Get-RelaySourceRoot) 'Alexander.ProxyServer\Alexander.ProxyServer.csproj'
$zip = Join-Path $work 'relay.zip'
$envJson = Join-Path $work 'env.json'
$trust = Join-Path $work 'trust.json'

# The Lambda package: one compiler process and none left running afterwards (this script runs below normal priority, see above).
$publish = {
	dotnet publish $project -c Release -r linux-x64 --self-contained false -p:CloudHost=lambda -o (Join-Path $work 'out') --nologo -m:1 -nodeReuse:false -p:UseSharedCompilation=false
	$publishExit = $LASTEXITCODE
	dotnet build-server shutdown *> $null

	# A failed publish must stop the script here, not be hidden by the zip step's success.
	if ($publishExit -ne 0) {
		$global:LASTEXITCODE = $publishExit
		return
	}

	New-LambdaZip (Join-Path $work 'out') $zip
	$global:LASTEXITCODE = $(if (Test-Path $zip) { 0 } else { 1 })
}
$publishShown = 'dotnet publish Alexander.ProxyServer.csproj -c Release -r linux-x64 --self-contained false -p:CloudHost=lambda   (then zip the folder)'

# What the relay is told about its store (and, for a table, how much room the function has: the AWS SDK and the table lookups want more than 256 MB's share of CPU).
$storeSettings = @{ Relay__Store = $Store; Relay__Table = $Table }
$memory = if ($dynamo) { 512 } else { 256 }

try {
	if ($Go) {
		& aws sts get-caller-identity *> $null

		if ($LASTEXITCODE -ne 0) {
			throw 'The AWS CLI has no working login. Run "aws login" (or "aws configure" / "aws sso login") yourself, then run this script again.'
		}

		New-Item -ItemType Directory -Force $work | Out-Null
		$account = (aws sts get-caller-identity --query Account --output text | Select-Object -First 1).Trim()

		aws lambda get-function --function-name $Name --region $Region --query Configuration.FunctionName --output text *> $null
		$exists = $LASTEXITCODE -eq 0

		if ($exists -and -not $Update) {
			throw "The function $Name is already in $Region. To upgrade it (keeping its keys and the phone's pairing) run this again with -Update; to start over run it with -Remove first."
		}

		if (-not $exists -and $Update) {
			throw "There is no function $Name in $Region to update. Run without -Update to make it."
		}
	}
	else {
		$account = '<your account>'
	}

	# --- update: the function is there; new code, the table, new settings ---------------------------------------------------------
	if ($Update) {
		Write-Host '  The keys, the limits and the peers stay as they are (they are in the function''s settings); the code and the store change, and one read-only key is added for the home-screen widget.' -ForegroundColor DarkGray
		Write-Host ''
		Write-Host '  Steps:'
		Invoke-Step 'publish the relay as a Lambda package' $publish $publishShown -Go:$Go

		if ($dynamo) {
			New-RelayTable
			Set-RelayTablePolicy $account
		}

		Invoke-Step 'upload the new code' { aws lambda update-function-code --function-name $Name --region $Region --zip-file "fileb://$zip" --output off } "aws lambda update-function-code --function-name $Name --region $Region --zip-file fileb://relay.zip" -Go:$Go
		Invoke-Step 'wait until the new code is in place' { aws lambda wait function-updated --function-name $Name --region $Region } "aws lambda wait function-updated --function-name $Name --region $Region" -Go:$Go

		Write-Host '  - change the settings: add the store, and a read-only widget key (every existing setting, the other keys among them, is kept as it is)'
		Write-Host "      aws lambda get-function-configuration --function-name $Name --region $Region --query Environment.Variables" -ForegroundColor DarkGray
		Write-Host "      aws lambda update-function-configuration --function-name $Name --region $Region --memory-size $memory --environment file://env.json   (Relay__Store=$Store, Relay__Table=$Table added; Relay__KeysJson gains one read-only key, as a hash)" -ForegroundColor DarkGray

		$widgetAdded = $null

		if ($Go) {
			$current = aws lambda get-function-configuration --function-name $Name --region $Region --query Environment.Variables --output json | Out-String
			$merged = [ordered]@{}

			$existing = ConvertFrom-Json $current

			if ($null -ne $existing) {
				foreach ($property in $existing.PSObject.Properties) {
					$merged[$property.Name] = [string]$property.Value
				}
			}

			foreach ($key in $storeSettings.Keys) {
				$merged[$key] = [string]$storeSettings[$key]
			}

			# The widget's key: made here, only its hash goes to the function, the key itself goes to Alexander's inbox once the relay is up.
			if ($merged.Contains('Relay__KeysJson') -and $merged['Relay__KeysJson']) {
				$widgetAdded = Add-RelayWidgetKey $merged['Relay__KeysJson'] $Name -Rotate:$NewWidgetKey

				if ($widgetAdded) {
					$merged['Relay__KeysJson'] = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes($widgetAdded.KeysJson))
				}
				else {
					Write-Host '  The relay already has a widget key; left as it is (-NewWidgetKey makes a new one).' -ForegroundColor DarkGray
				}
			}
			else {
				Write-Warning 'The function has no Relay__KeysJson setting, so no widget key was added.'
			}

			Set-Content -Path $envJson -Value (ConvertTo-Json -InputObject @{ Variables = $merged } -Compress) -Encoding ascii
			aws lambda update-function-configuration --function-name $Name --region $Region --memory-size $memory --environment "file://$envJson" --output off

			if ($LASTEXITCODE -ne 0) {
				throw 'Step failed: change the settings'
			}

			aws lambda wait function-updated --function-name $Name --region $Region

			$url = @(aws lambda get-function-url-config --function-name $Name --region $Region --query FunctionUrl --output text)[0]   # not piped to Select-Object -First 1: that cut the pipe and left exit code 255 on a successful run

			if (-not $url -or $url -notmatch '^https://') {
				throw "Couldn't read the function URL. Run: aws lambda get-function-url-config --function-name $Name --region $Region"
			}

			Write-Host ''
			Write-Host "  Waiting for $url to answer ..."

			if (-not (Wait-RelayHealthy $url.Trim() 240)) {
				throw "The relay at $url did not answer /healthz in four minutes. Look at its log: aws logs tail /aws/lambda/$Name --region $Region"
			}

			Write-Host '  Up, with the new code. Nothing changes in Alexander or on the phone: the keys and the address are the same.' -ForegroundColor Green

			if ($widgetAdded) {
				$file = Write-RelayInboxWidget $Name $widgetAdded.Widget
				Write-Host "  A read-only widget key was added and handed to Alexander (protected for this Windows user): $file" -ForegroundColor Green
				Write-Host '  Then: Relay panel > "Copy widget code" (or Tools\Relay.ps1 widget), and paste it into the widget app on the phone.'
			}

			Write-Host '  Check it:  Tools\Relay.ps1 status   (the relay now says store = dynamodb)'

			# Every step above threw on failure, so reaching here is success: don't let a stray code from the last native call (the
			# 2026-12-09 run ended with 255 after "Up, with the new code") become the script's exit code.
			$global:LASTEXITCODE = 0
		}
		else {
			Write-Host ''
			Write-Host '  Dry run only: add -Go to do it.'
		}

		return
	}

	# --- a new function ---------------------------------------------------------------------------------------------------------
	$limits = Resolve-RelayLimits 'aws' $Requests $BytesOut $CpuSeconds $AwakeSeconds
	Write-Host ("  The relay will stop itself at: {0:N0} requests, {1:N0} bytes sent, {2:N0} CPU s, {3:N0} awake s per month (check AWS's free tier; change with -Requests ...)" -f $limits.requests, $limits.bytesOut, $limits.cpuSeconds, $limits.awakeSeconds) -ForegroundColor DarkGray

	$keys = New-RelayKeySet $Name
	$settings = Get-RelayEnv $Name $keys $limits $Peer (@{ Relay__MaxWaitSeconds = 0; Relay__IdlePollSeconds = 60 } + $storeSettings)

	if ($Go) {
		Set-Content -Path $envJson -Value (ConvertTo-Json -InputObject @{ Variables = $settings } -Compress) -Encoding ascii
		Set-Content -Path $trust -Value '{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":{"Service":"lambda.amazonaws.com"},"Action":"sts:AssumeRole"}]}' -Encoding ascii
	}

	Write-Host ''
	Write-Host '  Steps:'
	Invoke-Step 'publish the relay as a Lambda package' $publish $publishShown -Go:$Go
	Invoke-Step 'make the function''s role' { aws iam create-role --role-name $role --assume-role-policy-document "file://$trust" --output off } "aws iam create-role --role-name $role --assume-role-policy-document file://trust.json" -Go:$Go
	Invoke-Step 'let it write logs (CloudWatch)' { aws iam attach-role-policy --role-name $role --policy-arn arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole } "aws iam attach-role-policy --role-name $role --policy-arn arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole" -Go:$Go

	if ($dynamo) {
		New-RelayTable
		Set-RelayTablePolicy $account
	}

	if ($Go) {
		$roleArn = "arn:aws:iam::${account}:role/$role"

		if (-not $dynamo) {
			Write-Host '  (waiting 12 s for the new role to be usable)'
			Start-Sleep -Seconds 12
		}
	}
	else {
		$roleArn = "arn:aws:iam::<your account>:role/$role"
	}

	Invoke-Step "create the function ($memory MB, 30 s, settings = hashes only)" {
		aws lambda create-function --function-name $Name --region $Region --runtime $Runtime --handler Alexander.ProxyServer --role $roleArn --zip-file "fileb://$zip" --memory-size $memory --timeout 30 --architectures x86_64 --environment "file://$envJson" --output off
	} "aws lambda create-function --function-name $Name --region $Region --runtime $Runtime --handler Alexander.ProxyServer --role $roleArn --zip-file fileb://relay.zip --memory-size $memory --timeout 30 --environment file://env.json" -Go:$Go

	if (-not $dynamo) {
		# One instance: with -Store memory the relay keeps its state in memory. Some accounts can't reserve concurrency yet; that is a warning, not a stop.
		Write-Host '  - one instance only (reserved concurrency 1)'
		Write-Host "      aws lambda put-function-concurrency --function-name $Name --region $Region --reserved-concurrent-executions 1" -ForegroundColor DarkGray

		if ($Go) {
			aws lambda put-function-concurrency --function-name $Name --region $Region --reserved-concurrent-executions 1 --output off

			if ($LASTEXITCODE -ne 0) {
				Write-Warning 'AWS would not reserve concurrency for this account. The relay works, but two instances could each hold half of its state - a phone command can vanish when that happens. Deploy with -Store dynamodb (the default) instead, or ask AWS to raise the account concurrency quota.'
			}
		}
	}

	Invoke-Step 'give the function a public https address (the relay checks its own keys)' { aws lambda create-function-url-config --function-name $Name --region $Region --auth-type NONE --output off } "aws lambda create-function-url-config --function-name $Name --region $Region --auth-type NONE" -Go:$Go
	Invoke-Step 'allow calls to that address' { aws lambda add-permission --function-name $Name --region $Region --statement-id public-url --action lambda:InvokeFunctionUrl --principal '*' --function-url-auth-type NONE --output off } "aws lambda add-permission --function-name $Name --region $Region --statement-id public-url --action lambda:InvokeFunctionUrl --principal * --function-url-auth-type NONE" -Go:$Go

	# Since October 2025 a new function URL needs this second permission as well (AWS docs, "Control access to Lambda function URLs"):
	# without it the address answers 403. Only calls that come in through the function URL are allowed.
	Invoke-Step 'also allow the function to run for calls through that address (AWS now requires both permissions)' { aws lambda add-permission --function-name $Name --region $Region --statement-id public-url-invoke --action lambda:InvokeFunction --principal '*' --invoked-via-function-url --output off } "aws lambda add-permission --function-name $Name --region $Region --statement-id public-url-invoke --action lambda:InvokeFunction --principal * --invoked-via-function-url" -Go:$Go

	if ($Go) {
		$url = @(aws lambda get-function-url-config --function-name $Name --region $Region --query FunctionUrl --output text)[0]   # not piped to Select-Object -First 1: that cut the pipe and left exit code 255 on a successful run

		if (-not $url -or $url -notmatch '^https://') {
			throw "Couldn't read the function URL. Run: aws lambda get-function-url-config --function-name $Name --region $Region"
		}

		Complete-RelayDeploy $Name 'aws' $url.Trim() $keys $limits
		$global:LASTEXITCODE = 0   # every step threw on failure: reaching here is success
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
