# End-to-end test of the framework self-update, on the real machine but fully offline.
#
#   pwsh -File tools\fw-update-e2e.ps1 [-GameDir <path>] [-Version 0.1.9.1] [-Port 5199]
#                                      [-PackZip <zip>] [-InstallPack] [-TimeoutSeconds 600]
#
# What it proves (all through the real start page, the real game process):
#   1. the page reads <game>\framework-manifest.json and offers the newer version
#   2. the update window pops up on its own and downloads + verifies + extracts it
#      (wininet + miniz + sha256, served by a local TcpListener)
#   3. "restart and finish" exits the game and the cmd helper applies the staged tree
#      after the process is gone (the DLL cannot replace itself while mapped)
#   4. the installed version changed, the staging area is cleaned up, and the user's
#      launcher.json / state / static data survived
#
# Requires: the pack installed in the game dir (or -InstallPack to do it here), Steam
# running, and no manual interaction during the run (it drives the windows itself).

[CmdletBinding()]
param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Limbus Company",
    [string]$Version = "0.1.9.1",
    [int]$Port = 5199,
    [string]$PackZip,
    [switch]$InstallPack,
    [int]$TimeoutSeconds = 600
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
$click = Join-Path $here "click-page.ps1"

$results = [ordered]@{}
function Check([string]$name, [scriptblock]$test) {
    try {
        $value = & $test
        $results[$name] = if ($value) { "PASS" } else { "FAIL" }
    }
    catch { $results[$name] = "FAIL ($($_.Exception.Message))" }
}
function Step([string]$text) { Write-Host "== $text" }

# Clicks a button only when its caption matches, so the retry loop can never press
# "cancel" (which is what the same id means while a transfer is running).
function Get-ButtonText([string]$class, [int]$id) {
    $listing = & pwsh -NoProfile -File $click -List 2>&1 | Out-String
    $m = [regex]::Match($listing, "id=$id text='([^']*)'")
    if ($m.Success) { return $m.Groups[1].Value }
    return $null
}

function Click-When([string]$class, [int]$id, [string]$expect, [int]$timeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($timeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $text = Get-ButtonText $class $id
        if ($text -eq $expect) {
            & pwsh -NoProfile -File $click -Class $class -Id $id -TimeoutSeconds 5 | Out-Null
            return $true
        }
        Start-Sleep -Milliseconds 700
    }
    return $false
}

# ---- 0. prerequisites ------------------------------------------------------------
if (-not (Test-Path (Join-Path $GameDir "PortableLethe"))) { throw "no framework in $GameDir" }
if (-not $PackZip) {
    $PackZip = Get-ChildItem (Join-Path $root "packaging\out") -Filter "PortableLethe-*-win-x64.zip" |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
}

$installedManifest = Join-Path $GameDir "framework-manifest.json"
$startVersion = (Get-Content $installedManifest -Raw | ConvertFrom-Json).version
$launcherJson = Join-Path $GameDir "PortableLethe\launcher.json"
$launcherBackup = "$launcherJson.e2e-backup"
$stateDir = Join-Path $GameDir "PortableLethe\state"
$updatesDir = Join-Path $GameDir "PortableLethe\updates"
$appliedLog = Join-Path $GameDir "PortableLethe\logs\update.log"

Step "installed version: $startVersion ; target: $Version"

Get-Process LimbusCompany -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 3

if ($InstallPack) {
    Step "installing $([System.IO.Path]::GetFileName($PackZip))"
    Expand-Archive -Path $PackZip -DestinationPath $GameDir -Force
}

# ---- 1. fixture + local release server -------------------------------------------
Step "building the fake newer release"
$fixtureLog = & pwsh -NoProfile -File (Join-Path $here "fw-test-fixture.ps1") -Version $Version -Port $Port
$serveDir = Join-Path $env:TEMP "lp_fw_fixture\serve"
if (-not (Test-Path $serveDir)) { throw "fixture directory missing: $serveDir" }

$serverLog = Join-Path $env:TEMP "lp_fake_server.log"
Remove-Item $serverLog -Force -ErrorAction SilentlyContinue
$server = Start-Process pwsh -ArgumentList '-NoProfile', '-File',
    (Join-Path $here "fake-update-server.ps1"), '-Port', $Port, '-Root', $serveDir, '-Log', $serverLog `
    -WindowStyle Hidden -PassThru
Start-Sleep -Seconds 2
Check "local release server answers" {
    (Invoke-WebRequest -UseBasicParsing "http://127.0.0.1:$Port/framework-manifest.json" -TimeoutSec 5).StatusCode -eq 200
}

# ---- 2. point the launcher at the local server -----------------------------------
Step "pointing launcher.json at the local fixture"
Copy-Item $launcherJson $launcherBackup -Force
$doc = Get-Content $launcherJson -Raw | ConvertFrom-Json
$doc | Add-Member -NotePropertyName FrameworkManifestUrl -NotePropertyValue "http://127.0.0.1:$Port/framework-manifest.json" -Force
$doc | Add-Member -NotePropertyName FrameworkUpdateMode -NotePropertyValue 'on' -Force
$doc | Add-Member -NotePropertyName AccelMode -NotePropertyValue 'direct' -Force
$doc | ConvertTo-Json -Depth 6 | Set-Content $launcherJson -Encoding UTF8
$userStateBefore = @{
    port = (Get-Content $launcherJson -Raw | ConvertFrom-Json).ServerPort
    staticFiles = (Get-ChildItem (Join-Path $GameDir "PortableLethe\static") -Recurse -File -ErrorAction SilentlyContinue | Measure-Object).Count
}

foreach ($p in @("$stateDir\fw-check.json", "$stateDir\fw-staged.json", "$stateDir\fw-skip.json",
                 "$stateDir\fw-apply-failed.txt", $appliedLog)) {
    Remove-Item $p -Force -ErrorAction SilentlyContinue
}
Remove-Item $updatesDir -Recurse -Force -ErrorAction SilentlyContinue

# ---- 3. launch and wait for the update window ------------------------------------
Step "launching the game through Steam"
Start-Process "steam://rungameid/1973530"
$deadline = (Get-Date).AddSeconds(180)
$seen = $false
while ((Get-Date) -lt $deadline) {
    $listing = & pwsh -NoProfile -File $click -List 2>&1 | Out-String
    if ($listing -match 'PortableLetheUpdateClass : [1-9]') { $seen = $true; break }
    Start-Sleep -Seconds 3
}
Check "update window popped up by itself" { $seen }

# ---- 4. click "update now" and wait for staging ----------------------------------
Step "clicking update-now"
$staged = Join-Path $stateDir "fw-staged.json"
Check "update-now button clicked" {
    Click-When "PortableLetheUpdateClass" 6001 "立即更新" 60
}
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ((Get-Date) -lt $deadline) {
    if (Test-Path $staged) { break }
    $caption = Get-ButtonText "PortableLetheUpdateClass" 6002
    Start-Sleep -Seconds 2
}
Check "download + verify + extract staged the release" { Test-Path $staged }
Check "staged version matches" {
    (Get-Content $staged -Raw | ConvertFrom-Json).version -eq $Version
}

# ---- 5. restart to apply ---------------------------------------------------------
Step "clicking restart-and-finish"
Check "restart button clicked" {
    Click-When "PortableLetheUpdateClass" 6001 "重启并完成更新" 60
}
$deadline = (Get-Date).AddSeconds(60)
while ((Get-Date) -lt $deadline) {
    if (-not (Get-Process LimbusCompany -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Seconds 2
}
Check "game exited after restart" { -not (Get-Process LimbusCompany -ErrorAction SilentlyContinue) }

Step "waiting for the helper to apply the staged tree"
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$applied = $false
while ((Get-Date) -lt $deadline) {
    $v = $null
    try { $v = (Get-Content $installedManifest -Raw | ConvertFrom-Json).version } catch { }
    if ($v -eq $Version -and -not (Test-Path $staged)) { $applied = $true; break }
    Start-Sleep -Seconds 2
}
Check "installed version became $Version" {
    (Get-Content $installedManifest -Raw | ConvertFrom-Json).version -eq $Version
}
Check "helper applied (staged state cleared)" { $applied }
Check "staging tree removed" { -not (Test-Path (Join-Path $updatesDir $Version)) }
Check "downloaded zip removed" {
    -not (Get-ChildItem $updatesDir -Filter "PortableLethe-$Version-win-x64.zip" -ErrorAction SilentlyContinue)
}
Check "no spurious failure marker" { -not (Test-Path "$stateDir\fw-apply-failed.txt") }
Check "apply recorded in update.log" {
    (Test-Path $appliedLog) -and ((Get-Content $appliedLog -Raw) -match [regex]::Escape($Version))
}

# ---- 6. user data survived -------------------------------------------------------
Step "checking user data"
$after = Get-Content $launcherJson -Raw | ConvertFrom-Json
Check "launcher.json kept its port" { $after.ServerPort -eq $userStateBefore.port }
Check "launcher.json kept the e2e manifest url" { $after.FrameworkManifestUrl -like "*127.0.0.1:$Port*" }
Check "static data untouched" {
    (Get-ChildItem (Join-Path $GameDir "PortableLethe\static") -Recurse -File -ErrorAction SilentlyContinue |
        Measure-Object).Count -eq $userStateBefore.staticFiles
}

# ---- 7. cleanup ------------------------------------------------------------------
Step "restoring launcher.json / stopping the test server"
Copy-Item $launcherBackup $launcherJson -Force
Remove-Item $launcherBackup -Force
Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue

Write-Host ""
Write-Host "==== result ===="
$failed = 0
foreach ($key in $results.Keys) {
    Write-Host ("{0,-52} {1}" -f $key, $results[$key])
    if ($results[$key] -ne "PASS") { $failed++ }
}
Write-Host ("{0}/{1} checks passed" -f ($results.Count - $failed), $results.Count)
if ($failed) { exit 1 }
exit 0
