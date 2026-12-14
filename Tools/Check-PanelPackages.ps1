# Do the panel packages build, and do their tests pass? - without touching anything the running GUI or Shells use.
#
# Panels\<Name>\Commands and \Gui (and the framework in Alexander.Panels.Commands) are copied, with the Contracts and the
# panel interface they refer to (no obj / bin), to a scratch folder laid out like the real one, and built there at idle
# priority with no build server left behind. Nothing in the real tree is written, so the GUI's hot builds and the Shells'
# own builds are never in the way.
#
#   .\Tools\Check-PanelPackages.ps1            # builds, then runs the tests (exit code 1 on any failure)
param(
	[string]$Scratch = (Join-Path $env:TEMP 'alexander-panel-packages-check')
)

$ErrorActionPreference = 'Stop'
$gui = Split-Path -Parent $PSScriptRoot
$main = Join-Path (Split-Path -Parent $gui) 'Alexander'
$mirror = Join-Path $Scratch 'mirror'
$out = Join-Path $Scratch 'out'

(Get-Process -Id $PID).PriorityClass = 'Idle'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MSBUILDDISABLENODEREUSE = '1'

function Copy-Tree($from, $to) {
	robocopy $from $to /MIR /XD obj bin .vs /NFL /NDL /NJH /NJS /NP | Out-Null

	if ($LASTEXITCODE -ge 8) {
		throw "robocopy of $from failed ($LASTEXITCODE)"
	}
}

if (Test-Path $out) {
	Remove-Item $out -Recurse -Force
}

Copy-Tree (Join-Path $main 'Platform\Contracts') (Join-Path $mirror 'Alexander\Platform\Contracts')
Copy-Tree (Join-Path $gui 'Alexander.Panels.Commands') (Join-Path $mirror 'Alexander.GUI\Alexander.Panels.Commands')
Copy-Tree (Join-Path $gui 'Alexander.Gui.Abstractions') (Join-Path $mirror 'Alexander.GUI\Alexander.Gui.Abstractions')
Copy-Tree (Join-Path $gui 'Panels') (Join-Path $mirror 'Alexander.GUI\Panels')

foreach ($file in 'Directory.Build.props', 'global.json') {
	Copy-Item (Join-Path $gui $file) (Join-Path $mirror 'Alexander.GUI') -Force
}

function Build($project, $name) {
	$output = & dotnet build $project -c Debug -m:1 -nodeReuse:false -p:UseSharedCompilation=false -v:q "-p:OutDir=$out/$name/" 2>&1
	$errors = $output | Where-Object { $_ -match ': error ' } | ForEach-Object { $_.ToString().Replace($mirror, (Split-Path -Parent $gui)) } | Select-Object -Unique
	$warnings = $output | Where-Object { $_ -match ': warning ' } | ForEach-Object { $_.ToString().Replace($mirror, (Split-Path -Parent $gui)) } | Select-Object -Unique

	if ($errors) {
		$errors
		Write-Host "${name}: $(@($errors).Count) error(s)."
		exit 1
	}

	Write-Host "${name}: builds ($(@($warnings).Count) warning(s))."
	$warnings
}

$packages = Get-ChildItem (Join-Path $mirror 'Alexander.GUI\Panels') -Directory |
	Where-Object { Test-Path (Join-Path $_.FullName 'Commands') } |
	ForEach-Object { Get-ChildItem (Join-Path $_.FullName 'Commands') -Filter *.csproj }

foreach ($package in $packages) {
	Build $package.FullName $package.BaseName
}

$windows = Get-ChildItem (Join-Path $mirror 'Alexander.GUI\Panels') -Directory |
	Where-Object { Test-Path (Join-Path $_.FullName 'Gui') } |
	ForEach-Object { Get-ChildItem (Join-Path $_.FullName 'Gui') -Filter *.csproj }

foreach ($package in $windows) {
	Build $package.FullName $package.BaseName
}

$tests = Join-Path $mirror 'Alexander.GUI\Panels\Tests\Alexander.Panels.Commands.Tests\Alexander.Panels.Commands.Tests.csproj'
Build $tests 'tests'

& dotnet (Join-Path $out 'tests\Alexander.Panels.Commands.Tests.dll') (Join-Path $out 'Alexander.Panel.Git\Alexander.Panel.Git.dll')
exit $LASTEXITCODE
