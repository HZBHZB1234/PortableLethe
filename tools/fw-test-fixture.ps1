# Build a fake "newer framework" release for update testing.
#
#   pwsh -File tools\fw-test-fixture.ps1 [-Version 0.1.9.1] [-Port 5199] [-WorkDir <dir>]
#
# Takes the unpacked 0.1.9 pack (packaging\out\staging, produced by build-pack.ps1),
# bumps its in-zip manifest version, re-zips it and writes the release manifest the
# launcher downloads (with url/sha256/size/files) next to it. Serve that directory with
# tools\fake-update-server.ps1 and point launcher.json's FrameworkManifestUrl at it.
#
# Prints the two paths the caller needs.

[CmdletBinding()]
param(
    [string]$Version = "0.1.9.1",
    [int]$Port = 5199,
    [string]$WorkDir,
    [string]$Staging,
    # release notes body served in the manifest (the update window renders it)
    [string]$NotesFile = ""
)

$ErrorActionPreference = "Stop"
# JSON manifests must be UTF-8 *without* a BOM: Windows PowerShell 5.1's
# -Encoding UTF8 writes one, and strict consumers (GitHub's JSON viewer, PowerShell 7's
# Invoke-RestMethod) choke on it even though our own parser tolerates it.
function Write-Utf8NoBom([string]$path, [string]$text) {
    [System.IO.File]::WriteAllText($path, $text, (New-Object System.Text.UTF8Encoding($false)))
}
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here

if (-not $Staging) { $Staging = Join-Path $root "packaging\out\staging" }
if (-not (Test-Path $Staging)) { throw "no unpacked pack at $Staging (run packaging\build-pack.ps1)" }
if (-not $WorkDir) { $WorkDir = Join-Path $env:TEMP "lp_fw_fixture" }

$packDir = Join-Path $WorkDir "pack"
$serveDir = Join-Path $WorkDir "serve"
foreach ($dir in @($WorkDir)) {
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
}

Write-Host "staging the pack tree ..."
Copy-Item $Staging $packDir -Recurse -Force

# bump the in-zip manifest (this is what the installed copy reports as its version)
$inZipManifest = Join-Path $packDir "framework-manifest.json"
$doc = Get-Content $inZipManifest -Raw | ConvertFrom-Json
$doc.version = $Version
$doc.builtAt = (Get-Date).ToUniversalTime().ToString("o")
$files = Get-ChildItem $packDir -Recurse -File |
    Where-Object { $_.FullName -ne $inZipManifest } | ForEach-Object {
        [pscustomobject]@{
            path = $_.FullName.Substring($packDir.Length + 1).Replace('\', '/')
            size = $_.Length
            sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
$doc.files = $files
$json = $doc | ConvertTo-Json -Depth 4
Write-Utf8NoBom $inZipManifest $json
$zipName = "PortableLethe-$Version-win-x64.zip"
$zip = Join-Path $WorkDir $zipName
Write-Host "zipping $zipName ..."
Compress-Archive -Path (Join-Path $packDir "*") -DestinationPath $zip -CompressionLevel Optimal

$sha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
$size = (Get-Item $zip).Length

New-Item -ItemType Directory -Force -Path $serveDir | Out-Null
Copy-Item $zip (Join-Path $serveDir $zipName) -Force

$NotesText = ""
if ($NotesFile -and (Test-Path $NotesFile)) {
    $NotesText = (Get-Content $NotesFile -Raw -Encoding UTF8) -replace "`r`n", "`n"
    if ($NotesText.Length -gt 6000) { $NotesText = $NotesText.Substring(0, 6000) + "`n..." }
}

$releaseManifest = [pscustomobject]@{
    name = "PortableLethe"
    version = $Version
    zipName = $zipName
    url = "http://127.0.0.1:$Port/$zipName"
    notesUrl = "http://127.0.0.1:$Port/notes.html"
    sha256 = $sha
    size = $size
    builtAt = (Get-Date).ToUniversalTime().ToString("o")
    notes = $NotesText
    files = $files
}
$manifestPath = Join-Path $serveDir "framework-manifest.json"
$json = $releaseManifest | ConvertTo-Json -Depth 4
Write-Utf8NoBom $manifestPath $json
Write-Host ""
Write-Host "fixture ready"
Write-Host "  serve dir : $serveDir"
Write-Host "  manifest  : http://127.0.0.1:$Port/framework-manifest.json"
Write-Host "  version   : $Version"
Write-Host "  zip sha256: $sha"
Write-Host "  zip size  : $size"
Write-Output $manifestPath
