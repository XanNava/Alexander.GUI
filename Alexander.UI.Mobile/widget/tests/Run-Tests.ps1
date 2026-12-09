# The widget's logic on a plain JVM: the same Json / Pairing / Summary / Text / Fetcher / Transport files the app is built from, a fake relay, and
# a loopback HTTP server for the real transport. No phone, no emulator, no network, nothing leaves this PC.
#
#   .\tests\Run-Tests.ps1            (needs a JDK only; scratch files go to %TEMP%)
[CmdletBinding()]
param([string]$Work = (Join-Path $env:TEMP 'alexander-widget-tests'))

$ErrorActionPreference = 'Stop'
$widget = Split-Path -Parent $PSScriptRoot

$jdk = $null
foreach ($root in $env:JAVA_HOME, 'C:\Program Files (x86)\Android\openjdk\jdk-21.0.8', 'C:\Program Files (x86)\Android\openjdk\jdk-17.0.14') {
	if ($root -and (Test-Path (Join-Path $root 'bin\javac.exe'))) { $jdk = $root; break }
}

if (-not $jdk) { throw 'No JDK found: set JAVA_HOME.' }

if (Test-Path $Work) { Remove-Item $Work -Recurse -Force }
New-Item -ItemType Directory -Force $Work | Out-Null

# Only the files with no Android classes in them (the others are checked by the real build).
$pure = 'Json', 'Pairing', 'Summary', 'Text', 'Transport', 'Fetcher'
$files = @($pure | ForEach-Object { Join-Path $widget "src\com\alexander\widget\$_.java" }) + (Join-Path $PSScriptRoot 'src\com\alexander\widget\WidgetTests.java')
$list = Join-Path $Work 'sources.txt'
Set-Content -Path $list -Value ($files | ForEach-Object { '"' + ($_ -replace '\\', '/') + '"' }) -Encoding ascii

& (Join-Path $jdk 'bin\javac.exe') -nowarn -d (Join-Path $Work 'classes') "@$list"
if ($LASTEXITCODE -ne 0) { throw 'The widget logic does not compile.' }

& (Join-Path $jdk 'bin\java.exe') -cp (Join-Path $Work 'classes') com.alexander.widget.WidgetTests
exit $LASTEXITCODE
