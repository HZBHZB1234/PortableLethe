# Assemble the community artifact: the two-file build for the Lethe community.
#
#   powershell -File packaging\build-community.ps1 -Version 0.1.13
#
# Output (packaging\out\):
#   PortableLethe-community-<ver>-win-x64.zip   BepInEx\patchers\PortableLethe.Patcher.dll
#                                               BepInEx\plugins\PortableLethe.Redirect.dll
#   community-manifest.json                     sizes + sha256 of both files, artifact=community
#   community-README.txt                        install/uninstall/verify, OUTSIDE the zip
#
# Deliberately not in the zip: winhttp.dll, dotnet\, BepInEx\, the server package, mods, settings.
# The artifact is installed INTO a client that already runs BepInEx (the Lethe client), and it
# reaches nothing but this machine, the private mirror, and the framework's own release hosts.
# tools\audit-egress.ps1 gates the build: a new endpoint has to be added to
# packaging\egress-allowlist.txt on purpose, or this script fails.
#
# This file is ASCII on purpose: Windows PowerShell 5.1 reads a BOM-less .ps1 as ANSI, so the
# Chinese README lives in packaging\community-README.txt and is read with -Encoding UTF8.

[CmdletBinding()]
param(
    [string]$Version = "0.1.13",
    [string]$OutDir,
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Limbus Company",
    [switch]$SkipAudit
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
if (-not $OutDir) { $OutDir = Join-Path $here "out" }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$env:LIMBUS_GAME_DIR = $GameDir

function Write-Utf8NoBom([string]$path, [string]$text) {
    [System.IO.File]::WriteAllText($path, $text, (New-Object System.Text.UTF8Encoding($false)))
}

Write-Host "community artifact $Version"
Write-Host "  game dir: $GameDir"

$targets = @(
    @{ Name = "patcher"; Project = (Join-Path $root "core\PortableLethe.Patcher\PortableLethe.Patcher.csproj") },
    @{ Name = "redirect"; Project = (Join-Path $root "plugins\redirect\PortableLethe.Redirect.csproj") }
)

foreach ($t in $targets) {
    Write-Host ("  building {0}" -f $t.Name)
    & dotnet build $t.Project -c Release -p:Artifact=community --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "build failed: $($t.Project)" }
}

$patcherDll = Join-Path $root "core\PortableLethe.Patcher\bin\community\net6.0\PortableLethe.Patcher.dll"
$redirectDll = Join-Path $root "plugins\redirect\bin\community\net6.0\PortableLethe.Redirect.dll"
foreach ($f in @($patcherDll, $redirectDll)) {
    if (-not (Test-Path $f)) { throw "missing build output: $f" }
}

# The egress audit is a gate, not a report: what ships is what was checked.
if (-not $SkipAudit) {
    Write-Host "  auditing egress"
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root "tools\audit-egress.ps1")
    if ($LASTEXITCODE -ne 0) { throw "egress audit failed - refusing to package" }
}

$staging = Join-Path $OutDir "community-staging"
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $staging "BepInEx\patchers") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $staging "BepInEx\plugins") | Out-Null

Copy-Item $patcherDll  (Join-Path $staging "BepInEx\patchers\PortableLethe.Patcher.dll") -Force
Copy-Item $redirectDll (Join-Path $staging "BepInEx\plugins\PortableLethe.Redirect.dll") -Force

# Exactly two files inside the zip. Anything else (a readme, a config, a runtime) would make the
# install procedure "copy these two files" untrue, which is the whole point of the artifact.
$files = Get-ChildItem $staging -Recurse -File | ForEach-Object {
    [pscustomobject]@{
        path = $_.FullName.Substring($staging.Length + 1).Replace('\', '/')
        size = $_.Length
        sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}
if ($files.Count -ne 2) { throw "the artifact must contain exactly two files, found $($files.Count)" }

$zipName = "PortableLethe-community-{0}-win-x64.zip" -f $Version
$zip = Join-Path $OutDir $zipName
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $staging "*") -DestinationPath $zip -CompressionLevel Optimal

$manifest = [pscustomobject]@{
    name = "PortableLethe-Community"
    artifact = "community"
    version = $Version
    entry = "BepInEx\patchers\PortableLethe.Patcher.dll"
    plugin = "BepInEx\plugins\PortableLethe.Redirect.dll"
    requires = @("BepInEx 6 (IL2CPP) - the Lethe private client already ships it")
    upstream = "private: AssetFetchMode=private, no official CDN fallback"
    zipName = $zipName
    sha256 = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    size = (Get-Item $zip).Length
    builtAt = (Get-Date).ToUniversalTime().ToString("o")
    files = $files
}
Write-Utf8NoBom (Join-Path $OutDir "community-manifest.json") ($manifest | ConvertTo-Json -Depth 5)

$template = Join-Path $here "community-README.txt"
if (-not (Test-Path $template)) { throw "missing README template: $template" }
$readme = (Get-Content $template -Raw -Encoding UTF8).Replace("{version}", $Version)
Write-Utf8NoBom (Join-Path $OutDir "community-README.txt") $readme

$mb = (Get-Item $zip).Length / 1MB
Write-Host ("community pack ok: {0} ({1:N2} MB, 2 files, sha256 {2})" -f $zip, $mb, $manifest.sha256)
Write-Host ("manifest: {0}" -f (Join-Path $OutDir "community-manifest.json"))
Write-Host ("readme:   {0}" -f (Join-Path $OutDir "community-README.txt"))
