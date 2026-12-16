# Prove that the community artifact cannot reach Project Moon.
#
#   pwsh -File tools\audit-egress.ps1                     # check the built community DLLs
#   pwsh -File tools\audit-egress.ps1 -List               # print the whole inventory, no verdict
#   pwsh -File tools\audit-egress.ps1 -Files a.dll,b.dll  # check explicit files
#
# Two independent checks, because they fail differently:
#
#   1. Byte search for every `ban` entry (as UTF-16LE and as ASCII). This cannot be fooled by
#      whether a string happens to be a well-formed URL or sits at an odd heap offset: if the
#      characters are in the file, it is a failure.
#   2. Extraction of every http(s) literal (both alignments of the UTF-16 string heap) matched
#      against the list: an `ok` line passes, a `ban` line fails, and *no match at all also
#      fails* - a new endpoint has to be added to packaging\egress-allowlist.txt on purpose.
#
# The point of running it on the shipped bytes rather than trusting a runtime flag: a user (or a
# community moderator) can run the same script on the released DLLs and get the same answer.

[CmdletBinding()]
param(
    [string[]]$Files,
    [string]$AllowList,
    [switch]$List
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here

if (-not $AllowList) { $AllowList = Join-Path $root "packaging\egress-allowlist.txt" }
if ($Files -and $Files.Count -gt 0) {
    $Files = @($Files | ForEach-Object { $_ -split ';' } | Where-Object { $_ })
}
if (-not $Files -or $Files.Count -eq 0) {
    $Files = @(
        (Join-Path $root "core\PortableLethe.Patcher\bin\community\net6.0\PortableLethe.Patcher.dll"),
        (Join-Path $root "plugins\redirect\bin\community\net6.0\PortableLethe.Redirect.dll")
    )
}

if (-not (Test-Path $AllowList)) { throw "allow-list not found: $AllowList" }

$ban = New-Object System.Collections.Generic.List[string]
$ok = New-Object System.Collections.Generic.List[string]
foreach ($line in Get-Content $AllowList -Encoding UTF8) {
    $text = $line.Trim()
    if ($text.Length -eq 0 -or $text.StartsWith("#")) { continue }
    if ($text -match '^(ban|ok)\s+(\S+)') {
        if ($Matches[1] -eq "ban") { $ban.Add($Matches[2]) } else { $ok.Add($Matches[2]) }
    }
}

function Test-ContainsBytes([byte[]]$bytes, [string]$needle) {
    # UTF-16LE, i.e. what a .NET string literal looks like in the #US heap
    $utf16 = [System.Text.Encoding]::Unicode.GetBytes($needle)
    if (Test-BytePattern $bytes $utf16) { return $true }
    # ASCII, i.e. what a URL looks like in assembly metadata or an attribute
    $ascii = [System.Text.Encoding]::ASCII.GetBytes($needle)
    return (Test-BytePattern $bytes $ascii)
}

function Test-BytePattern([byte[]]$haystack, [byte[]]$needle) {
    if ($needle.Length -eq 0 -or $haystack.Length -lt $needle.Length) { return $false }
    $limit = $haystack.Length - $needle.Length
    $first = $needle[0]
    $i = 0
    while ($i -le $limit) {
        $idx = [Array]::IndexOf($haystack, $first, $i)
        if ($idx -lt 0 -or $idx -gt $limit) { return $false }
        $hit = $true
        for ($k = 1; $k -lt $needle.Length; $k++) {
            if ($haystack[$idx + $k] -ne $needle[$k]) { $hit = $false; break }
        }
        if ($hit) { return $true }
        $i = $idx + 1
    }
    return $false
}

function Get-UrlLiterals([string]$path) {
    $bytes = [System.IO.File]::ReadAllBytes($path)

    # The #US heap is not guaranteed to start at an even offset, so decode both alignments.
    $texts = @(
        [System.Text.Encoding]::Unicode.GetString($bytes),
        [System.Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1),
        [System.Text.Encoding]::ASCII.GetString($bytes)
    )

    $found = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($text in $texts) {
        foreach ($m in [regex]::Matches($text, 'https?://[A-Za-z0-9._~:/?#\[\]@!$&()+;,%=%-]+')) {
            $found.Add($m.Value.TrimEnd('.', ',', ';', ')', ']', '"', '''')) | Out-Null
        }
    }
    return @($found | Sort-Object)
}

$failures = 0
$checked = 0

foreach ($file in $Files) {
    if (-not (Test-Path $file)) { throw "binary not found: $file (build it first)" }
    $bytes = [System.IO.File]::ReadAllBytes($file)

    Write-Host ""
    Write-Host ("=== {0} ({1:N0} bytes) ===" -f (Split-Path $file -Leaf), $bytes.Length) -ForegroundColor Cyan

    foreach ($needle in $ban) {
        if (Test-ContainsBytes $bytes $needle) {
            Write-Host ("  BANNED  {0}" -f $needle) -ForegroundColor Red
            $failures++
        } elseif ($List) {
            Write-Host ("  clean   {0}" -f $needle) -ForegroundColor DarkGray
        }
    }

    $urls = Get-UrlLiterals $file
    if ($List) { Write-Host ("  -- {0} url literal(s) --" -f $urls.Count) }
    foreach ($url in $urls) {
        $checked++
        $classified = $false
        foreach ($needle in $ban) { if ($url.Contains($needle)) { $classified = "BAN"; break } }
        if (-not $classified) {
            foreach ($needle in $ok) { if ($url.Contains($needle)) { $classified = "OK"; break } }
        }

        if ($classified -eq "BAN") {
            Write-Host ("  BANNED  {0}" -f $url) -ForegroundColor Red
            $failures++
        } elseif ($classified -eq "OK") {
            if ($List) { Write-Host ("  ok      {0}" -f $url) -ForegroundColor DarkGray }
        } else {
            Write-Host ("  UNKNOWN {0}" -f $url) -ForegroundColor Yellow
            $failures++
        }
    }

    # Host-only matchers never show up as URLs. Report them so a reviewer sees that
    # "limbuscompanycdn.org" in the binary is the redirect table, nothing more.
    foreach ($m in @("limbuscompanycdn.org", "limbuscompanyapi.com", "cloudfront.net")) {
        if (Test-ContainsBytes $bytes $m) {
            $n = [regex]::Matches([System.Text.Encoding]::Unicode.GetString($bytes), [regex]::Escape($m)).Count
            Write-Host ("  matcher {0,-22} x{1}" -f $m, $n) -ForegroundColor DarkGray
        }
    }
}

Write-Host ""
if ($failures -eq 0) {
    Write-Host ("AUDIT PASSED: {0} ban rule(s), {1} url literal(s), 0 problems" -f $ban.Count, $checked) -ForegroundColor Green
    exit 0
}

Write-Host ("AUDIT FAILED: {0} problem(s) - see the lines above" -f $failures) -ForegroundColor Red
exit 1
