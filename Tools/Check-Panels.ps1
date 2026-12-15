# Do the hot projects compile? (the panels, and the tab bar) - without touching the GUI's own build.
#
# The running GUI rebuilds Alexander.Gui.Panels every time a panel file is saved, and Alexander.Gui.Chrome (the
# tab bar) every time one of its files is saved, each into the project's own obj\ folder. A second build of the
# same project there (a plain `dotnet build`, even with another OutDir) fights it for
# obj\Debug\...\<project>.dll: whichever is second fails with CS2012 "Cannot open ... for writing", and the
# panel shows "Panel logic failed to build - the last good version is still running". So: copy the projects
# (no obj / bin) to a scratch folder and build the copies. Nothing shared, nothing to lock. The saved files are
# what the GUI loads - this only checks.
#
#   .\Tools\Check-Panels.ps1                # prints the errors (and how many warnings), exit code 1 on error
param(
	[string]$Scratch = (Join-Path $env:TEMP 'alexander-panels-check')
)

$ErrorActionPreference = 'Stop'
$gui = Split-Path -Parent $PSScriptRoot
$mirror = Join-Path $Scratch 'GUI'
New-Item -ItemType Directory -Force $mirror | Out-Null

foreach ($folder in 'Alexander.Gui.Panels', 'Alexander.Gui.Chrome', 'Alexander.Gui.Abstractions') {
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

$failed = $false

foreach ($name in 'Alexander.Gui.Panels', 'Alexander.Gui.Chrome') {
	$output = & dotnet build (Join-Path $mirror "$name\$name.csproj") -m:1 -nodeReuse:false -v:q 2>&1
	$errors = $output | Where-Object { $_ -match ': error ' } | ForEach-Object { $_.ToString().Replace($mirror, $gui) } | Select-Object -Unique
	$warnings = ($output | Where-Object { $_ -match ': warning ' } | Select-Object -Unique | Measure-Object).Count

	if ($errors) {
		$errors
		Write-Host "${name}: $(@($errors).Count) error(s)."
		$failed = $true
	} else {
		Write-Host "${name}: builds ($warnings warning(s))."
	}
}

if ($failed) {
	exit 1
}
