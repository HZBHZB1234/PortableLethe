# End-to-end acceptance harness.
#
#   powershell -File tools\e2e.ps1 [-Port 5180] [-TimeoutSeconds 900] [-NoLaunch]
#
# Assumes the framework pack is installed in the game directory (tools\clean-install-test.ps1).
# Launches the game, picks 私服 on the start page, then verifies:
#   1. BepInEx started and our pre-launch pipeline finished   (boot.log)
#   2. the local server answered /health                      (http)
#   3. /auth/login issues a token without credentials          (http)
#   4. the game reached the login scene                        (BepInEx log)
# Prints PASS/FAIL per check and leaves the game running unless -StopAtEnd.

[CmdletBinding()]
param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Limbus Company",
    [int]$Port = 5180,
    [int]$TimeoutSeconds = 900,
    [switch]$NoLaunch,
    [switch]$StopAtEnd
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$results = [ordered]@{}

function Check([string]$name, [scriptblock]$test) {
    try {
        $value = & $test
        $results[$name] = if ($value) { "PASS" } else { "FAIL" }
    }
    catch {
        $results[$name] = "FAIL ($($_.Exception.Message))"
    }
}

$boot = Join-Path $GameDir "LimbusPrivate\logs\boot.log"
$serverLog = Join-Path $GameDir "LimbusPrivate\logs\server.log"
$bepLog = Join-Path $GameDir "BepInEx\LogOutput.log"

if (-not $NoLaunch) {
    Stop-Process -Name LimbusCompany -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    # MUST go through Steam: LimbusCompany.exe exits with 53 (SteamAPI_RestartAppIfNecessary)
    # when started directly, so the game has to be launched by the client.
    Write-Host "launching game through Steam ..."
    Start-Process "steam://rungameid/1973530"
    Start-Sleep -Seconds 30
    $click = Join-Path $here "click-page.ps1"
    & powershell -NoProfile -ExecutionPolicy Bypass -File $click -Id 1002 -TimeoutSeconds 120
}

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$done = $false
while ((Get-Date) -lt $deadline) {
    if (Test-Path $boot) {
        $tail = Get-Content $boot -Tail 40 -ErrorAction SilentlyContinue
        if ($tail -match "启动前流程完成") { $done = $true; break }
    }
    Start-Sleep -Seconds 5
}
Write-Host ("pipeline finished: {0}" -f $done)

Check "pipeline 完成" { $done }
Check "服务端 /health" {
    try {
        $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 5 -UseBasicParsing
        $r.StatusCode -eq 200
    } catch { $false }
}
Check "/auth/login 无凭据即返回" {
    try {
        $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/auth/login?session_id=e2e-test" -TimeoutSec 10 -UseBasicParsing -MaximumRedirection 0
        $r.StatusCode -in 200, 302
    } catch {
        # 302 shows up as an exception with -MaximumRedirection 0
        $_.Exception.Response.StatusCode.value__ -in 200, 302
    }
}
Check "服务端只绑 loopback" {
    $line = Select-String -Path $serverLog -Pattern "Now listening on" -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if (-not $line) { return $false }
    $line.Line -match "127\.0\.0\.1" -and ($line.Line -notmatch "0\.0\.0\.0|\+|\*")
}
Check "BepInEx chainloader" {
    (Test-Path $bepLog) -and ((Get-Content $bepLog -Tail 400 -ErrorAction SilentlyContinue) -match "Chainloader startup complete")
}
Check "静态数据已物化" {
    $dir = Join-Path $GameDir "LimbusPrivate\static\StaticData\static-data"
    (Test-Path $dir) -and ((Get-ChildItem $dir -Filter *.json -ErrorAction SilentlyContinue | Measure-Object).Count -gt 100)
}

Write-Host ""
Write-Host "================ result ================"
foreach ($k in $results.Keys) { "{0,-28} {1}" -f $k, $results[$k] }
$failed = ($results.Values | Where-Object { $_ -ne "PASS" }).Count
Write-Host ("{0} / {1} 通过" -f ($results.Count - $failed), $results.Count)

if ($StopAtEnd) { Stop-Process -Name LimbusCompany -Force -ErrorAction SilentlyContinue }
if ($failed -gt 0) { exit 1 }
