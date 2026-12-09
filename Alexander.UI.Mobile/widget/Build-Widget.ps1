# Builds the Alexander home-screen widget (an Android app, Samsung and any other) straight with the Android SDK's own tools:
# aapt2, javac, d8, zipalign, apksigner. No Gradle, no Android Studio, no download - only what is already on this PC.
#
#   .\Build-Widget.ps1                       builds and signs %AppData%\Alexander\Widget\Alexander-Widget.apk
#   .\Build-Widget.ps1 -Install              ... and installs it on a phone connected by USB (adb, USB debugging on)
#   .\Build-Widget.ps1 -Work <scratch>       where the intermediate files go (default: %TEMP%\alexander-widget-build, deleted first)
#
# The signing key (widget.keystore, its password protected for this Windows user) is made once and kept next to the APK in
# %AppData%\Alexander\Widget - OUTSIDE the repositories, which are public. Lose it and the phone needs the old app removed before a new one installs.
[CmdletBinding()]
param(
	[string]$OutDir = (Join-Path $env:APPDATA 'Alexander\Widget'),
	[string]$Work = (Join-Path $env:TEMP 'alexander-widget-build'),
	[switch]$Install
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$minApi = 26
$targetApi = 34

function Find-AndroidSdk {
	foreach ($candidate in $env:ANDROID_HOME, $env:ANDROID_SDK_ROOT, (Join-Path $env:LOCALAPPDATA 'Android\Sdk')) {
		if ($candidate -and (Test-Path (Join-Path $candidate 'build-tools'))) { return $candidate }
	}

	throw 'No Android SDK found (looked at ANDROID_HOME, ANDROID_SDK_ROOT and %LOCALAPPDATA%\Android\Sdk). Android Studio installs one.'
}

function Find-Jdk {
	$roots = @($env:JAVA_HOME)
	# A JDK folder is named jdk-... and sits directly under one of these.
	foreach ($parent in 'C:\Program Files (x86)\Android\openjdk', 'C:\Program Files\Android\openjdk', 'C:\Program Files\Eclipse Adoptium', 'C:\Program Files\Java', 'C:\Program Files\Microsoft') {
		if (Test-Path $parent) {
			$roots += (Get-ChildItem $parent -Directory -Filter 'jdk*' | Sort-Object Name -Descending | ForEach-Object { $_.FullName })
		}
	}

	foreach ($root in $roots) {
		if ($root -and (Test-Path (Join-Path $root 'bin\javac.exe')) -and (Test-Path (Join-Path $root 'bin\keytool.exe'))) { return $root }
	}

	throw 'No JDK (javac.exe and keytool.exe) found. Set JAVA_HOME to one (17 or newer is fine).'
}

function Invoke-Tool([string]$What, [scriptblock]$Run) {
	& $Run

	if ($LASTEXITCODE -ne 0) { throw "$What failed (exit $LASTEXITCODE)." }
}

$sdk = Find-AndroidSdk
$jdk = Find-Jdk

$buildTools = Get-ChildItem (Join-Path $sdk 'build-tools') -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'aapt2.exe') } | Sort-Object { [version]($_.Name -replace '[^\d.].*$', '') } -Descending | Select-Object -First 1
if (-not $buildTools) { throw "No build-tools with aapt2 in $sdk\build-tools." }

$platform = Get-ChildItem (Join-Path $sdk 'platforms') -Directory | Where-Object { $_.Name -match '^android-(\d+)$' -and [int]$Matches[1] -ge $targetApi -and (Test-Path (Join-Path $_.FullName 'android.jar')) } | Sort-Object { [int]($_.Name -replace '\D', '') } -Descending | Select-Object -First 1
if (-not $platform) { throw "No Android platform $targetApi or newer in $sdk\platforms." }

$bt = $buildTools.FullName
$androidJar = Join-Path $platform.FullName 'android.jar'
$aapt2 = Join-Path $bt 'aapt2.exe'
$d8 = Join-Path $bt 'd8.bat'
$zipalign = Join-Path $bt 'zipalign.exe'
$apksigner = Join-Path $bt 'apksigner.bat'
$javac = Join-Path $jdk 'bin\javac.exe'
$keytool = Join-Path $jdk 'bin\keytool.exe'
$env:JAVA_HOME = $jdk

Write-Host ("SDK {0}; build-tools {1}; {2}; JDK {3}" -f $sdk, $buildTools.Name, $platform.Name, $jdk) -ForegroundColor DarkGray

if (Test-Path $Work) { Remove-Item $Work -Recurse -Force }
New-Item -ItemType Directory -Force $Work, $OutDir | Out-Null

# --- resources: the folder plus the phone app's icon (so it is not copied into the repository twice) ---------------------------------
$res = Join-Path $Work 'res'
Copy-Item (Join-Path $here 'res') $res -Recurse
$icon = Join-Path $here '..\web\icon-192.png'
if (-not (Test-Path $icon)) { throw "The phone app's icon is missing: $icon" }
# 192 px is 48 dp at xxxhdpi.
New-Item -ItemType Directory -Force (Join-Path $res 'drawable-xxxhdpi') | Out-Null
Copy-Item $icon (Join-Path $res 'drawable-xxxhdpi\ic_launcher.png')

$versionCode = [int](([DateTime]::UtcNow - [DateTime]'2026-01-01').TotalMinutes)
$versionName = '1.0'

Invoke-Tool 'aapt2 compile' { & $aapt2 compile --dir $res -o (Join-Path $Work 'res.zip') }
Invoke-Tool 'aapt2 link' {
	& $aapt2 link -o (Join-Path $Work 'base.apk') -I $androidJar --manifest (Join-Path $here 'AndroidManifest.xml') --min-sdk-version $minApi --target-sdk-version $targetApi --version-code $versionCode --version-name $versionName --java (Join-Path $Work 'gen') (Join-Path $Work 'res.zip')
}

# --- code ----------------------------------------------------------------------------------------------------------------------------
$sources = @(Get-ChildItem (Join-Path $here 'src') -Recurse -Filter '*.java') + @(Get-ChildItem (Join-Path $Work 'gen') -Recurse -Filter '*.java')
$list = Join-Path $Work 'sources.txt'
# An @argfile reads backslashes as escapes: forward slashes, and quotes for the parentheses in this folder's name.
Set-Content -Path $list -Value ($sources | ForEach-Object { '"' + ($_.FullName -replace '\\', '/') + '"' }) -Encoding ascii
$classes = Join-Path $Work 'classes'
New-Item -ItemType Directory -Force $classes | Out-Null

# -source 8 with the Android jar as the boot class path: only classes a phone has can be used.
Invoke-Tool 'javac' { & $javac -nowarn -Xlint:-options -source 8 -target 8 -bootclasspath $androidJar -d $classes "@$list" }

$classFiles = @(Get-ChildItem $classes -Recurse -Filter '*.class' | ForEach-Object { $_.FullName })
$dex = Join-Path $Work 'dex'
New-Item -ItemType Directory -Force $dex | Out-Null
Invoke-Tool 'd8' { & $d8 --release --min-api $minApi --lib $androidJar --output $dex @classFiles }

# --- the apk: resources + code, aligned, signed -----------------------------------------------------------------------------------
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$base = Join-Path $Work 'base.apk'
$archive = [IO.Compression.ZipFile]::Open($base, 'Update')

try {
	[void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $dex 'classes.dex'), 'classes.dex')
}
finally {
	$archive.Dispose()
}

$aligned = Join-Path $Work 'aligned.apk'
Invoke-Tool 'zipalign' { & $zipalign -f -p 4 $base $aligned }

$keystore = Join-Path $OutDir 'widget.keystore'
$passFile = Join-Path $OutDir 'widget.pass'
Add-Type -AssemblyName System.Security

if (-not (Test-Path $keystore)) {
	$bytes = New-Object byte[] 24
	$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
	$rng.GetBytes($bytes)
	$rng.Dispose()
	$password = [Convert]::ToBase64String($bytes) -replace '[+/=]', 'x'
	$env:ALX_KS_PASS = $password
	Invoke-Tool 'keytool' { & $keytool -genkeypair -keystore $keystore -storepass:env ALX_KS_PASS -keypass:env ALX_KS_PASS -alias alexander-widget -keyalg RSA -keysize 2048 -validity 10000 -dname 'CN=Alexander widget' }
	[IO.File]::WriteAllText($passFile, [Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($password), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)))
	Write-Host "Made the signing key: $keystore (keep it; it is what lets a new build install over an old one)." -ForegroundColor Yellow
}

$env:ALX_KS_PASS = [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect([Convert]::FromBase64String((Get-Content $passFile -Raw).Trim()), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser))
$apk = Join-Path $OutDir 'Alexander-Widget.apk'
Invoke-Tool 'apksigner sign' { & $apksigner sign --ks $keystore --ks-key-alias alexander-widget --ks-pass env:ALX_KS_PASS --key-pass env:ALX_KS_PASS --out $apk $aligned }
Invoke-Tool 'apksigner verify' { & $apksigner verify $apk }
Remove-Item Env:\ALX_KS_PASS -ErrorAction SilentlyContinue

$badging = & $aapt2 dump badging $apk | Select-String -Pattern '^package:|^sdkVersion|^targetSdkVersion|^uses-permission' | ForEach-Object { $_.Line }
$hash = (Get-FileHash $apk -Algorithm SHA256).Hash

Write-Host ''
$badging | ForEach-Object { Write-Host "  $_" -ForegroundColor DarkGray }
Write-Host ''
Write-Host ("Built {0}  ({1:N0} KB)" -f $apk, ((Get-Item $apk).Length / 1KB)) -ForegroundColor Green
Write-Host ("SHA-256 {0}" -f $hash)

if ($Install) {
	$adb = Join-Path $sdk 'platform-tools\adb.exe'
	$devices = @(& $adb devices | Select-Object -Skip 1 | Where-Object { $_ -match '\tdevice$' })

	if ($devices.Count -ne 1) { throw "Connect exactly one phone with USB debugging on (adb sees $($devices.Count))." }

	Invoke-Tool 'adb install' { & $adb install -r $apk }
	Write-Host 'Installed. Open "Alexander widget" once, paste the widget code, then add the widget from the home screen.' -ForegroundColor Green
}
else {
	Write-Host 'To put it on the phone: copy the .apk over (USB, Quick Share, a cloud drive), open it there and allow installs from that app - or run this again with -Install, with the phone on USB.'
}
