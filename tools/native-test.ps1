# Offline tests for the update pipeline's pure parts (no game needed).
#
#   pwsh -File tools\native-test.ps1 [-Zip <pack zip>]
#
# [1/4] checks that the built proxy DLL exports exactly src\windows\proxy\proxylist.txt
#       (skipped when nothing was built yet) -- a stale DLL shipped next to a newer
#       list is what broke wininet on Windows 11 (issue #1: the 6 proxy-manager exports
#       wininet resolves from the in-process winhttp.dll were missing).
# [2/4] builds tools\native_test_main.c together with the SAME sources the DLL uses
#       (limbus_hash.c, limbus_zip.c, wincrt.c, vendored miniz) into a tiny console exe
#       and checks SHA-256 against the FIPS 180-4 test vectors,
# [3/4] extracts the given pack zip with the native extractor,
# [4/4] extracts the same zip with Expand-Archive and compares every file's sha256.
#
# Default zip: the newest PortableLethe pack in packaging\out.

[CmdletBinding()]
param(
    [string]$Zip,
    [string]$WorkDir
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
$doorstop = Join-Path $root "doorstop"

$mingw = "E:\software\mingw64\bin"
if (-not (Test-Path (Join-Path $mingw "gcc.exe"))) { throw "gcc not found at $mingw" }
$env:PATH = "$mingw;$env:PATH"

# ---- [1/4] the built proxy must export exactly what proxylist.txt lists ----------
# A stale winhttp.dll shipped next to a newer list is how the Windows 11 wininet
# breakage (issue #1) could reach a release: the 6 proxy-manager entry points were
# missing from the export table, so InternetOpen failed with 127 in-process.
$proxyDll = Join-Path $doorstop "build\windows\x64\release\winhttp.dll"
$proxyList = Join-Path $doorstop "src\windows\proxy\proxylist.txt"
$exportOk = $true
if ((Test-Path $proxyDll) -and (Test-Path $proxyList)) {
    Write-Host "[1/4] proxy exports vs proxylist.txt ..."
    $names = @(Get-Content $proxyList | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $exported = @()
    $inTable = $false
    foreach ($line in (& (Join-Path $mingw "objdump.exe") -p $proxyDll)) {
        if ($line -match '^\[Ordinal/Name Pointer\] Table') { $inTable = $true; continue }
        if ($inTable -and $line -match '^\s*\[\s*\d+\]\s+\+base\[\s*\d+\]\s+[0-9a-fA-F]+\s+(\S+)\s*$') {
            $exported += $matches[1]
        }
    }
    $missing = @($names | Where-Object { $exported -notcontains $_ })
    $extra = @($exported | Where-Object { $names -notcontains $_ })
    Write-Host ("  proxylist: {0} names, dll: {1} exports" -f $names.Count, $exported.Count)
    if ($missing.Count) { Write-Host ("  MISSING from the DLL: " + ($missing -join ", ")) }
    if ($extra.Count) { Write-Host ("  exported but not in proxylist: " + ($extra -join ", ")) }
    if ($missing.Count -or $extra.Count) { $exportOk = $false }
}
else {
    Write-Host "[1/4] proxy exports: SKIP (no built DLL; run doorstop\build_mingw.bat)"
}

if (-not $Zip) {
    $Zip = Get-ChildItem (Join-Path $root "packaging\out") -Filter "PortableLethe-*-win-x64.zip" |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $Zip -or -not (Test-Path $Zip)) { throw "no pack zip found (run packaging\build-pack.ps1 first)" }
if (-not $WorkDir) { $WorkDir = Join-Path $env:TEMP "lp_native_test" }

New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
$exe = Join-Path $WorkDir "native_test.exe"

$sources = @(
    (Join-Path $here "native_test_main.c"),
    (Join-Path $doorstop "src\windows\limbus_hash.c"),
    (Join-Path $doorstop "src\windows\limbus_zip.c"),
    (Join-Path $doorstop "src\windows\limbus_str.c"),
    (Join-Path $doorstop "src\windows\wincrt.c"),
    (Join-Path $doorstop "src\windows\vendor\miniz\miniz.c")
)

$flags = @(
    "-Os", "-I.", "-I$doorstop", "-I$doorstop\src", "-I$doorstop\src\windows",
    "-I$doorstop\src\util", "-DUNICODE", "-DNDEBUG", "-DMINIZ_NO_STDIO", "-DMINIZ_NO_TIME",
    "-DMINIZ_NO_ARCHIVE_WRITING_APIS", "-DMINIZ_NO_ZLIB_COMPATIBLE_NAMES", "-std=gnu11",
    "-nostdlib", "-fno-tree-loop-distribute-patterns", "-Wno-unknown-pragmas",
    "-Wno-unused-parameter", "-Wno-error=incompatible-pointer-types",
    "-Wno-error=int-conversion", "-Wno-error=implicit-function-declaration",
    "-Wl,-e,test_main"
)

Write-Host "[2/4] building native test host ..."
Push-Location $root
try {
    # -lbcrypt: limbus_hash.c hashes through Windows CNG (an OS DLL, nothing shipped).
    & gcc @flags @sources -lgcc -lkernel32 -luser32 -lbcrypt -o $exe
    if ($LASTEXITCODE -ne 0) { throw "gcc failed (exit $LASTEXITCODE)" }
}
finally { Pop-Location }

Write-Host "[3/4] running native tests ..."
$dest = Join-Path $WorkDir "zip_native"
$ref = Join-Path $WorkDir "zip_ref"
foreach ($dir in @($dest, $ref)) {
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
}

$env:LP_ZIP = $Zip
$env:LP_DEST = $dest
$env:LP_OUT = Join-Path $WorkDir "result.txt"
& $exe
$nativeExit = $LASTEXITCODE
Get-Content (Join-Path $WorkDir "result.txt") | ForEach-Object { Write-Host "  $_" }

Write-Host "[4/4] comparing against Expand-Archive ..."
Expand-Archive -Path $Zip -DestinationPath $ref -Force

function Hash-List([string]$base) {
    Get-ChildItem $base -Recurse -File | ForEach-Object {
        "{0}|{1}|{2}" -f $_.FullName.Substring($base.Length + 1), $_.Length,
            (Get-FileHash $_.FullName -Algorithm SHA256).Hash
    } | Sort-Object
}

$a = Hash-List $dest
$b = Hash-List $ref
$diff = Compare-Object $a $b
Write-Host ("  native: {0} files, reference: {1} files" -f $a.Count, $b.Count)

if (-not $exportOk -or $nativeExit -ne 0 -or $diff) {
    if ($diff) { $diff | Select-Object -First 20 | Format-Table -AutoSize | Out-String | Write-Host }
    Write-Host "RESULT: FAIL"
    exit 1
}

Write-Host "RESULT: PASS (proxy exports == proxylist, sha256 vectors, native zip extraction == Expand-Archive)"
exit 0
