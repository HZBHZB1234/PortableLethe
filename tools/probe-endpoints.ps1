# Live regression for the download-route chooser.
#
#   pwsh -File tools\probe-endpoints.ps1              # offline checks + live probe + resume check
#   pwsh -File tools\probe-endpoints.ps1 -SkipLive    # offline checks only (no network)
#
# The offline part is deterministic (embedded CN table, body classifier, candidate rules).
# The live part resolves the route from THIS machine exactly as the launcher does at boot and
# proves each candidate against a real release asset, so it answers the only question that
# matters: "would this machine have downloaded the 17 MB server package?"
#
# Run this before a release, and whenever a user reports "服务端更新失败" — it distinguishes
#     direct broken / mirror fine      -> routing bug (should be fixed by Router.cs)
#     every channel broken             -> upstream or the user's network
#     mirrors all unreachable          -> the prefixes themselves are down

[CmdletBinding()]
param(
    [switch]$SkipLive,
    [switch]$SkipResume,
    [string]$Project = "core\PortableLethe.Core.Tests",
    [string]$Asset,
    # Small by default so the check stays fast. It exercises the "server refuses the range (416)
    # -> restart clean" branch. Point it at the real package
    #   -ResumeUrl https://gh-proxy.org/https://github.com/HZBHZB1234/OpenLethe/releases/download/v0.1.5/openlethe-server-0.1.5-win-x64.zip
    # to exercise the "206 resume" branch instead (slow: that file is 17 MB).
    [string]$ResumeUrl = "https://raw.githubusercontent.com/misakaio/chnroutes2/master/chnroutes.txt",
    # Optional: run the real pre-launch pipeline against an installed game (no Unity). Verifies the
    # "1 manifest request, no egress probe, server starts" steady state end to end.
    [string]$Boot
)

$ErrorActionPreference = "Continue"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
Push-Location $root
$exit = 0

function Step([string]$name, [string[]]$runArgs) {
    Write-Host ""
    Write-Host "=== $name ===" -ForegroundColor Cyan
    & dotnet run --project $Project -c Release -- @runArgs 2>&1 |
        Where-Object { $_ -notmatch 'NETSDK1138' } |
        ForEach-Object { Write-Host $_ }
    $code = $LASTEXITCODE
    if ($code -eq 2) {
        # the harness says "could not verify this minute" (network), not "code is broken"
        Write-Host "  -> $name SKIPPED (network unavailable)" -ForegroundColor Yellow
        return
    }
    if ($code -ne 0) {
        Write-Host "  -> $name FAILED (exit $code)" -ForegroundColor Red
        $script:exit = 1
    }
}

Step "offline checks (no network)" @()

if (-not $SkipLive) {
    if ($Asset) { Step "live manifest order + egress + capability probe" @("--live", $Asset) }
    else { Step "live manifest order + egress + capability probe" @("--live") }
}

if (-not $SkipResume) {
    # proves the resumed-download path end to end: download, keep only the first 20 KB, download
    # again, compare hashes. Both server behaviours matter: 206 (resume from the offset) and 416
    # (range refused -> clean restart); the release-asset host answers 206, raw.githubusercontent
    # answers 416.
    Step "resumed download" @("--resume", $ResumeUrl)
}

if ($Boot) {
    # the real pipeline, no Unity: expects ONE manifest request, NO egress probe (nothing to
    # update), three 304 mods and a healthy server on the loopback port
    Step "real pre-launch pipeline (--boot)" @("--boot", $Boot)
}

Pop-Location
Write-Host ""
if ($exit -eq 0) { Write-Host "ALL CHECKS PASSED" -ForegroundColor Green }
else { Write-Host "SOME CHECKS FAILED" -ForegroundColor Red }
exit $exit
