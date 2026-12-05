# Regenerate the embedded CN route table (core/PortableLethe.Core/Data/chnroute-cn.txt).
#
#   pwsh -File tools\gen-chnroute.ps1 [-Out <path>] [-Source <url>]
#
# The table answers one question: "is this egress address inside mainland China?" It is used
# only to *order* download candidates (see core/PortableLethe.Core/Router.cs); a wrong answer
# costs a few seconds, never a failed launch. That is why a compact, offline, deterministic
# list beats a live geolocation API: those APIs 403 / time out exactly when we need them
# (see docs/06-选路失败复盘.md).
#
# The file is plain CIDR text (one prefix per line); the loader turns it into sorted merged
# ranges at startup, so the runtime needs no CIDR arithmetic beyond that and no network.
#
# Sources, tried in order (the first that answers wins):
#   1. misakaio/chnroutes2  — aggregated from APNIC delegated stats, ~3.9k routes
#   2. the same file through our own acceleration prefixes (works when raw.githubusercontent
#      is blocked, which is the normal case in mainland China)
#   3. ispip.clang.cn/all_cn.txt — domestic mirror, plain CIDR list
#
# Regenerate when the CN allocation changes noticeably (a few times a year is plenty).

[CmdletBinding()]
param(
    [string]$Out,
    [string]$Source
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
if (-not $Out) { $Out = Join-Path $root "core\PortableLethe.Core\Data\chnroute-cn.txt" }

$sources = if ($Source) { @($Source) } else { @(
    "https://raw.githubusercontent.com/misakaio/chnroutes2/master/chnroutes.txt",
    "https://gh-proxy.org/https://raw.githubusercontent.com/misakaio/chnroutes2/master/chnroutes.txt",
    "https://ghfast.top/https://raw.githubusercontent.com/misakaio/chnroutes2/master/chnroutes.txt",
    "https://ispip.clang.cn/all_cn.txt"
) }

$cidrPattern = '^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})/(\d{1,2})$'
$routes = New-Object 'System.Collections.Generic.List[string]'
$seen = New-Object 'System.Collections.Generic.HashSet[string]'
$used = $null

foreach ($url in $sources) {
    Write-Host "fetch $url"
    $text = $null
    try {
        $ProgressPreference = "SilentlyContinue"
        $text = (Invoke-WebRequest -Uri $url -TimeoutSec 40 -UseBasicParsing -ErrorAction Stop).Content
    } catch {
        Write-Host "  miss ($($_.Exception.Message))"
        continue
    }

    $found = 0
    foreach ($line in ($text -split "`r?`n")) {
        $line = $line.Trim()
        if (-not $line -or $line.StartsWith('#')) { continue }
        $piece = ($line -split '\s+')[0]
        if ($piece -notmatch $cidrPattern) { continue }
        if (([int]$Matches[5]) -gt 32) { continue }
        $found++
        if ($seen.Add($piece)) { $routes.Add($piece) }
    }

    if ($found -eq 0) {
        Write-Host "  miss (no CIDR lines)"
        continue
    }

    $used = $url
    break
}

if (-not $used) { throw "no source answered; pass -Source <url>" }

$lines = New-Object 'System.Collections.Generic.List[string]'
$lines.Add("# CN IPv4 prefixes, one CIDR per line (merged into ranges by ChnRoute.cs at load).")
$lines.Add("# source   : $used")
$lines.Add("# generated: $((Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')) by tools/gen-chnroute.ps1")
$lines.Add("# prefixes : $($routes.Count)")
$lines.Add("# Consumers: Router/GeoProbe only, to *order* download candidates. Never a hard gate.")
foreach ($route in $routes) { $lines.Add($route) }

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Out) | Out-Null
[System.IO.File]::WriteAllText($Out, ($lines -join "`n") + "`n", (New-Object System.Text.UTF8Encoding($false)))

Write-Host ""
Write-Host "wrote $Out"
Write-Host "  source   : $used"
Write-Host "  prefixes : $($routes.Count)"
