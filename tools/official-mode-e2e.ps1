# End-to-end acceptance for the "official + mods" launch (PortableLethe\official\).
#
#   pwsh -File tools\official-mode-e2e.ps1 [-Mode official|private] [-TimeoutSeconds 420] [-StopAtEnd]
#
# What it proves, with the game actually running:
#   official  -> BepInEx loads, the ONLY plugin directory is PortableLethe\official,
#                BepInEx\plugins (Lethe.dll, PortableLethe.Redirect.dll, ...) is never scanned,
#                no local server is started and the private pipeline does not run.
#   private   -> the old behaviour is untouched: mods come from BepInEx\plugins, the probe in
#                PortableLethe\official is NOT loaded, the local server comes up.
#
# Prerequisite: -- at least one dll in PortableLethe\official (the probe is enough):
#   dotnet build tools\official-probe\OfficialProbe.csproj -c Release
#   copy tools\official-probe\bin\Release\net6.0\OfficialProbe.dll "<game>\PortableLethe\official\"
#
# The start page's framework-update window is dismissed first (click "later"): leaving it open
# while picking a card is a known way to stall the launch, and it would otherwise overlap the run.
#
# NOTE: run with pwsh (PowerShell 7). Windows PowerShell 5.1 mis-reads this file's encoding.

[CmdletBinding()]
param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Limbus Company",
    [ValidateSet("official", "private")]
    [string]$Mode = "official",
    [int]$TimeoutSeconds = 420,
    [switch]$NoLaunch,
    [switch]$StopAtEnd
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$results = [ordered]@{}
$RunStart = Get-Date

function Check([string]$name, [scriptblock]$test) {
    try {
        $value = & $test
        $results[$name] = if ($value) { "PASS" } else { "FAIL" }
    }
    catch {
        $results[$name] = "FAIL ($($_.Exception.Message))"
    }
}

function Wait-LogMarker([string]$Path, [string]$Pattern, [int]$TimeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $Path) {
            try {
                $text = Get-Content -LiteralPath $Path -Raw -ErrorAction Stop
                if ($text -match $Pattern) { return $true }
            }
            catch {
                # transiently unreadable (the game is writing): try again on the next tick
            }
        }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

function Click-PageKey([string]$class, [string]$key, [int]$timeout) {
    & pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $here "click-page.ps1") `
        -Class $class -Key $key -TimeoutSeconds $timeout
}

$bep = Join-Path $GameDir "BepInEx\LogOutput.log"
$boot = Join-Path $GameDir "PortableLethe\logs\boot.log"
$officialLog = Join-Path $GameDir "PortableLethe\logs\official.log"
$officialDir = Join-Path $GameDir "PortableLethe\official"

$mods = @(Get-ChildItem -LiteralPath $officialDir -Filter *.dll -ErrorAction SilentlyContinue)
if ($mods.Count -eq 0) {
    Write-Host "no dll in $officialDir - the start page will not offer 'official + mods'." -ForegroundColor Yellow
    Write-Host "build and drop tools\official-probe\OfficialProbe.dll in first (see the header)."
    exit 2
}
Write-Host ("official mods: " + (($mods | ForEach-Object Name) -join ", "))

if (-not $NoLaunch) {
    Get-Process LimbusCompany -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Get-Process LimbusCompany -ErrorAction SilentlyContinue | Wait-Process -Timeout 20 -ErrorAction SilentlyContinue

    foreach ($log in @($bep, $boot, $officialLog)) {
        for ($i = 0; $i -lt 20; $i++) {
            try {
                if (Test-Path $log) { Move-Item $log ($log + ".prev") -Force }
                break
            }
            catch { Start-Sleep -Milliseconds 500 }
        }
    }
    Start-Sleep -Seconds 2

    Write-Host "launching game through Steam ..."
    Start-Process "steam://rungameid/1973530"
    Start-Sleep -Seconds 45

    # the update window is modeless and topmost; Esc dismisses it ("later"), otherwise it
    # stalls the launch after the card
    $null = Click-PageKey "PortableLetheUpdateClass" "esc" 8
    Start-Sleep -Seconds 2

    # the page is self-drawn: the default hot card is private; official is one Right away
    if ($Mode -eq "official") {
        Write-Host "selecting the official+mods card (Right, Enter) ..."
        Click-PageKey "PortableLethePageClass" "right" 120 | Out-Null
        Start-Sleep -Milliseconds 400
        Click-PageKey "PortableLethePageClass" "enter" 30 | Out-Null
    } else {
        Write-Host "selecting the private card (Enter) ..."
        Click-PageKey "PortableLethePageClass" "enter" 120 | Out-Null
    }
}

$chain = Wait-LogMarker $bep "Chainloader startup complete" $TimeoutSeconds
Write-Host ("chainloader complete: {0}" -f $chain)

$log = ""
$officialCore = ""
if (Test-Path $bep) { $log = Get-Content -LiteralPath $bep -Raw }
if (Test-Path $officialLog) { $officialCore = Get-Content -LiteralPath $officialLog -Raw }

if ($Mode -eq "official") {
    Check "chainloader ran" { $chain }
    Check "launch mode logged as official" { $officialCore -match "官服 \+ 模组模式" }
    Check "plugin dir switched to PortableLethe\official" {
        $officialCore -match "BepInEx 插件目录已切换"
    }
    Check "probe loaded from PortableLethe\official" {
        $log -match "Loading \[Official Probe" -and
        $log -match "\[official-probe\] loaded from .*PortableLethe\\official"
    }
    Check "private mod Lethe not loaded" { $log -notmatch "Loading \[Lethe " }
    Check "redirect plugin not loaded" { $log -notmatch "PortableLethe Redirect" }
    Check "only one plugin to load" { $log -match "1 plugin to load" }
    Check "no local server process" {
        -not (Get-Process OpenLethe.Server -ErrorAction SilentlyContinue)
    }
    Check "private pipeline did not run (no boot.log this launch)" {
        # rotated before the launch: the file only exists again if Boot.Run's private branch ran
        -not (Test-Path $boot)
    }
    Check "no server.pid written by this launch" {
        # a leftover pid file from an earlier private run is expected; only a fresh one means
        # this launch started a server
        $pidFile = Join-Path $GameDir "PortableLethe\state\server.pid"
        -not (Test-Path $pidFile) -or ((Get-Item $pidFile).LastWriteTime -lt $script:RunStart)
    }
}
else {
    Check "chainloader ran" { $chain }
    Check "private mods loaded from BepInEx\plugins" {
        $log -match "Loading \[Lethe " -and $log -match "PortableLethe Redirect"
    }
    Check "probe in PortableLethe\official NOT loaded" {
        $log -notmatch "Official Probe" -and $log -notmatch "official-probe"
    }
    Check "official-mode core log not written" { -not (Test-Path $officialLog) }
    Check "local server came up" {
        (Get-Process OpenLethe.Server -ErrorAction SilentlyContinue) -and
        (Test-Path (Join-Path $GameDir "PortableLethe\state\server.pid"))
    }
}

if ($StopAtEnd) {
    Get-Process LimbusCompany -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}

$fail = 0
foreach ($key in $results.Keys) {
    Write-Host ("{0,-52} {1}" -f $key, $results[$key])
    if ($results[$key] -ne "PASS") { $fail++ }
}
Write-Host ("`n{0} checks, {1} failed" -f $results.Count, $fail)
exit ([int]($fail -gt 0))
