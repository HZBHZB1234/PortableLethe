# Assemble the OpenLethe server release package + manifest.
#
#   powershell -File packaging\build-server.ps1 -Version 0.1.0
#
# Output (packaging/out/):
#   openlethe-server-<ver>-win-x64.zip    framework-dependent ASP.NET Core 9 build
#   server-manifest.json                  { version, url, sha256, entry }
#
# The zip is uploaded to the GitHub release of HZBHZB1234/OpenLethe; the manifest
# is uploaded next to it and is what the framework polls.

[CmdletBinding()]
param(
    [string]$Version = "0.1.0",
    [string]$OutDir,
    [string]$ServerRepo,
    [string]$Dotnet = "dotnet",
    [string]$ReleaseBaseUrl = ""
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $OutDir) { $OutDir = Join-Path $here "out" }
if (-not $ServerRepo) { $ServerRepo = Join-Path $here "..\server" }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$publish = Join-Path $OutDir "server-staging"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

Write-Host "publish server $Version from $ServerRepo"
& $Dotnet publish (Join-Path $ServerRepo "src\OpenLethe.Server\OpenLethe.Server.csproj") `
    -c Release -f net9.0 --self-contained false -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# Static data must never be shipped: it is resolved from the local game cache.
$leaks = Get-ChildItem $publish -Recurse -File -Include *.json |
    Where-Object { $_.FullName -match "\\(StaticData|Localize)\\" }
if ($leaks) {
    Write-Warning ("removing {0} static-data files from the package" -f $leaks.Count)
    $leaks | Remove-Item -Force
}

# The server now carries a managed third-party assembly (K4os.Compression.LZ4, pulled in through
# UnityData), so the package carries the notices next to it, exactly like the framework pack does.
Copy-Item (Join-Path $here "..\THIRD-PARTY-NOTICES.md") (Join-Path $publish "THIRD-PARTY-NOTICES.md") -Force

$zip = Join-Path $OutDir ("openlethe-server-{0}-win-x64.zip" -f $Version)
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $publish "*") -DestinationPath $zip -CompressionLevel Optimal

$sha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if (-not $ReleaseBaseUrl) {
    $ReleaseBaseUrl = "https://github.com/HZBHZB1234/OpenLethe/releases/download/v$Version"
}
$manifest = [ordered]@{
    version = $Version
    url = "$ReleaseBaseUrl/openlethe-server-$Version-win-x64.zip"
    sha256 = $sha
    entry = "OpenLethe.Server.exe"
}
$manifestPath = Join-Path $OutDir "server-manifest.json"
# no BOM: the C# client parses this as UTF-8 JSON
[System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json), (New-Object System.Text.UTF8Encoding($false)))

$mb = (Get-Item $zip).Length / 1MB
Write-Host ("server pack ok: {0} ({1:N1} MB)" -f $zip, $mb)
Write-Host ("manifest: {0}" -f $manifestPath)
Write-Host ("sha256: {0}" -f $sha)
