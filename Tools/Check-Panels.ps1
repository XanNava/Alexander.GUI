# Does the hot panels project compile? - without touching the GUI's own build.
#
# The running GUI rebuilds Alexander.Gui.Panels every time a panel file is saved, into the project's
# own obj\ folder. A second build of the same project there (a plain `dotnet build`, even with another
# OutDir) fights it for obj\Debug\...\Alexander.Gui.Panels.dll: whichever is second fails with CS2012
# "Cannot open ... for writing", and the panel shows "Panel logic failed to build - the last good
# version is still running". So: copy the two projects (no obj / bin) to a scratch folder and build
# the copy. Nothing shared, nothing to lock. The saved files are what the GUI loads - this only checks.
#
#   .\Tools\Check-Panels.ps1                # prints the errors (and how many warnings), exit code 1 on error
param(
	[string]$Scratch = (Join-Path $env:TEMP 'alexander-panels-check')
)

$ErrorActionPreference = 'Stop'
$gui = Split-Path -Parent $PSScriptRoot
$mirror = Join-Path $Scratch 'GUI'
New-Item -ItemType Directory -Force $mirror | Out-Null

foreach ($folder in 'Alexander.Gui.Panels', 'Alexander.Gui.Abstractions') {
	# /MIR keeps the copy equal to the source (deleted files go too); obj and bin are never copied.
	robocopy (Join-Path $gui $folder) (Join-Path $mirror $folder) /MIR /XD obj bin /NFL /NDL /NJH /NJS /NP | Out-Null

	if ($LASTEXITCODE -ge 8) {
		throw "robocopy of $folder failed ($LASTEXITCODE)"
	}
}

foreach ($file in 'Directory.Build.props', 'global.json') {
	if (Test-Path (Join-Path $gui $file)) {
		Copy-Item (Join-Path $gui $file) $mirror -Force
	}
}

$output = & dotnet build (Join-Path $mirror 'Alexander.Gui.Panels\Alexander.Gui.Panels.csproj') -m:1 -nodeReuse:false -v:q 2>&1
$errors = $output | Where-Object { $_ -match ': error ' } | ForEach-Object { $_.ToString().Replace($mirror, $gui) } | Select-Object -Unique
$warnings = ($output | Where-Object { $_ -match ': warning ' } | Select-Object -Unique | Measure-Object).Count

if ($errors) {
	$errors
	Write-Host "Panels: $(@($errors).Count) error(s)."
	exit 1
}

Write-Host "Panels: builds ($warnings warning(s))."
