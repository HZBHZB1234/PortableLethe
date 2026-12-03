# Clean-install acceptance test helper.
#
#   powershell -File tools\clean-install-test.ps1            # stash current framework, install the pack
#   powershell -File tools\clean-install-test.ps1 -Restore   # put the stashed state back
#
# The stash lives OUTSIDE the game directory so the game sees a clean tree.
# Nothing in the game's own files (exe/dlls/Data) is touched.

[CmdletBinding()]
param(
    [switch]$Restore,
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Limbus Company",
    [string]$PackZip,
    [string]$StashDir
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $StashDir) { $StashDir = Join-Path $here "..\_gamestate" }
if (-not $PackZip) {
    $PackZip = Get-ChildItem (Join-Path $here "..\packaging\out") -Filter "LimbusPrivate-*-win-x64.zip" |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
}

$frameworkItems = @("winhttp.dll", "doorstop_config.ini", "dotnet", "BepInEx", "LimbusPrivate")

if ($Restore) {
    if (-not (Test-Path $StashDir)) { throw "no stash at $StashDir" }
    foreach ($item in $frameworkItems) {
        $src = Join-Path $StashDir $item
        $dst = Join-Path $GameDir $item
        if (-not (Test-Path $src)) { continue }
        if (Test-Path $dst) { Remove-Item $dst -Recurse -Force }
        Move-Item $src $dst
    }
    Write-Host "restored previous framework state"
    exit 0
}

if (-not $PackZip) { throw "no pack zip found; run packaging\build-pack.ps1 first" }
if (Test-Path $StashDir) { throw "stash already exists at $StashDir (use -Restore first)" }
New-Item -ItemType Directory -Force -Path $StashDir | Out-Null

foreach ($item in $frameworkItems) {
    $src = Join-Path $GameDir $item
    if (Test-Path $src) { Move-Item $src (Join-Path $StashDir $item) }
}

Expand-Archive -Path $PackZip -DestinationPath $GameDir -Force
Write-Host "installed $(Split-Path -Leaf $PackZip) into $GameDir"
Get-ChildItem $GameDir -Force | Where-Object { $frameworkItems -contains $_.Name } |
    ForEach-Object { "  {0}" -f $_.Name }
