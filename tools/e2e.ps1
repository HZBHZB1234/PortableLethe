# End-to-end acceptance harness.
#
#   pwsh -File tools\e2e.ps1 [-Port 5180] [-TimeoutSeconds 900] [-NoLaunch] [-StopAtEnd]
#
# Assumes the framework pack is installed in the game directory (tools\clean-install-test.ps1)
# and the release assets exist (server-manifest.json + server zip).
#
# Launches the game through Steam, picks private mode on the start page, then verifies:
#   pipeline finished, server /health, /auth/login without credentials, loopback-only bind,
#   BepInEx chainloader, static data materialized.
#
# NOTE: run with pwsh (PowerShell 7). Windows PowerShell 5.1 mis-reads this file's encoding.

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

# Waits for a marker line, reading only what has been appended since the previous read.
# The old waits sampled `Get-Content -Tail <magic>` every 5 s, so a burst of log lines could push
# the marker out of the tail window and turn a successful run into a failure. A 256 ms interval and
# a byte offset have neither problem; a truncated/rotated file restarts the offset at zero.
function Wait-LogMarker([string]$Path, [string]$Pattern, [int]$TimeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $offset = 0L
    $carry = ""
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $Path) {
            try {
                $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open,
                    [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                try {
                    if ($stream.Length -lt $offset) { $offset = 0 }
                    [void]$stream.Seek($offset, [System.IO.SeekOrigin]::Begin)
                    $reader = New-Object System.IO.StreamReader($stream)
                    $text = $carry + $reader.ReadToEnd()
                    $offset = $stream.Position
                    $reader.Dispose()
                }
                finally { $stream.Dispose() }

                if ($text -match $Pattern) { return $true }
                $carry = if ($text.Length -gt 256) { $text.Substring($text.Length - 256) } else { $text }
            }
            catch {
                # transiently unreadable (the game is writing): try again on the next tick
            }
        }
        Start-Sleep -Milliseconds 256
    }
    return $false
}

$boot = Join-Path $GameDir "PortableLethe\logs\boot.log"
$serverLog = Join-Path $GameDir "PortableLethe\logs\server.log"
$bepLog = Join-Path $GameDir "BepInEx\LogOutput.log"

if (-not $NoLaunch) {
    Stop-Process -Name LimbusCompany -Force -ErrorAction SilentlyContinue
    Get-Process LimbusCompany -ErrorAction SilentlyContinue | Wait-Process -Timeout 20 -ErrorAction SilentlyContinue

    # rotate logs: the waits below match log markers, and a previous run's marker would let
    # them return before this launch has actually done anything
    foreach ($log in @($boot, $serverLog, $bepLog)) {
        for ($i = 0; $i -lt 20; $i++) {
            try {
                if (Test-Path $log) { Move-Item $log ($log + ".prev") -Force }
                break
            }
            catch {
                Start-Sleep -Milliseconds 500
            }
        }
    }

    Start-Sleep -Seconds 2
    # MUST go through Steam: LimbusCompany.exe exits with 53 (SteamAPI_RestartAppIfNecessary)
    # when started directly.
    Write-Host "launching game through Steam ..."
    Start-Process "steam://rungameid/1973530"
    Start-Sleep -Seconds 30
    # the start page is self-drawn; Enter activates the default (private) card
    & pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $here "click-page.ps1") `
        -Class PortableLethePageClass -Key Enter -TimeoutSeconds 150
}

$done = Wait-LogMarker $boot "启动前流程完成" $TimeoutSeconds
Write-Host ("pipeline finished: {0}" -f $done)

# the chainloader loads ~200 interop assemblies after the pipeline: wait for it instead of
# sampling once (a fresh install can need 1-2 minutes here)
$chain = Wait-LogMarker $bepLog "Chainloader startup complete" ([Math]::Min($TimeoutSeconds, 300))
Write-Host ("chainloader complete: {0}" -f $chain)

Check "pipeline finished" { $done }
Check "server /health" {
    try {
        $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 5 -UseBasicParsing
        $r.StatusCode -eq 200
    } catch { $false }
}
Check "/auth/login without credentials" {
    $sid = "jYFhGzLzndUz3YH_pljECDZUpsA_qacNXVD5ybmXT_k"
    try {
        $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/auth/login?session_id=$sid" -TimeoutSec 10 -UseBasicParsing
        $r.StatusCode -eq 200
    } catch { $false }
}
Check "server bound to loopback only" {
    $line = Select-String -Path $serverLog -Pattern "Now listening on" -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if (-not $line) { return $false }
    ($line.Line -match "127\.0\.0\.1") -and ($line.Line -notmatch "0\.0\.0\.0|\+|\*")
}
Check "BepInEx chainloader" { $chain }
Check "static data materialized" {
    $dir = Join-Path $GameDir "PortableLethe\static\StaticData\static-data"
    (Test-Path $dir) -and
        ((Get-ChildItem $dir -Filter *.json -ErrorAction SilentlyContinue | Measure-Object).Count -gt 100)
}
Check "Lethe got a login token" {
    # Lethe only logs this once the title screen is up, which can be a while after the
    # chainloader; wait for the marker instead of re-reading the file every few seconds.
    Wait-LogMarker $bepLog "Login token received|login complete" 180
}

Write-Host ""
Write-Host "================ result ================"
foreach ($k in $results.Keys) { "{0,-34} {1}" -f $k, $results[$k] }
$failed = ($results.Values | Where-Object { $_ -ne "PASS" }).Count
Write-Host ("{0} / {1} passed" -f ($results.Count - $failed), $results.Count)

if ($StopAtEnd) { Stop-Process -Name LimbusCompany -Force -ErrorAction SilentlyContinue }
if ($failed -gt 0) { exit 1 }
