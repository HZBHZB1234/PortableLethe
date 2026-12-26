# Publish PortableLethe releases with gh (no git push needed for assets).
#
#   powershell -File packaging\release.ps1 -Version 0.1.5 -PackVersion 0.1.8 `
#       [-ServerNotesFile <md>] [-PackNotesFile <md>] [-Context <checkout>] [-DryRun] [-SkipInterop]
#
# Steps
#   1. OpenLethe  : v<ver>  <- openlethe-server-<ver>-win-x64.zip + server-manifest.json
#   2. PortableLethe : v<pack> <- PortableLethe-<pack>-win-x64.zip (+ framework-manifest inside)
#   3. Il2CppInterop: interop-<unity> <- Il2CppInterop.Runtime.dll (patched build)
#
# The server and the framework pack keep separate version counters: the server
# ships on its own cadence (0.1.5) while the pack numbers the whole framework
# (0.1.8). -PackVersion defaults to -Version for the release where they match.
#
# The framework reads the server manifest from
#   https://github.com/<owner>/OpenLethe/releases/latest/download/server-manifest.json
# so the manifest MUST be uploaded as a release asset under exactly that name.

[CmdletBinding()]
param(
    [string]$Version = "0.1.0",
    [string]$PackVersion,
    [string]$Context,
    [string]$ServerRepo = "HZBHZB1234/OpenLethe",
    [string]$MainRepo = "HZBHZB1234/PortableLethe",
    [string]$InteropRepo = "HZBHZB1234/Il2CppInterop",
    [string]$ServerNotesFile,
    [string]$PackNotesFile,
    [switch]$DryRun,
    [switch]$SkipInterop,
    # publish only the framework pack (the server release already exists for this pairs-with version)
    [switch]$SkipServer
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $Context) { $Context = Split-Path -Parent $here }
if (-not $PackVersion) { $PackVersion = $Version }
$out = Join-Path $here "out"

$serverZip = Join-Path $out ("openlethe-server-{0}-win-x64.zip" -f $Version)
$serverManifest = Join-Path $out "server-manifest.json"
$packZip = Join-Path $out ("PortableLethe-{0}-win-x64.zip" -f $PackVersion)
# the framework's own manifest: the launcher checks releases/latest/download/framework-manifest.json
$packManifest = Join-Path $out "framework-manifest.json"
$gameInterop = Join-Path "C:\Program Files (x86)\Steam\steamapps\common\Limbus Company" "BepInEx\core\Il2CppInterop.Runtime.dll"

$required = @($packZip, $packManifest)
if (-not $SkipServer) { $required += @($serverZip, $serverManifest) }
foreach ($f in $required) {
    if (-not (Test-Path $f)) { throw "missing artifact: $f (run build-server.ps1 / build-pack.ps1)" }
}

function Invoke-Gh([string[]]$arguments) {
    if ($DryRun) { Write-Host ("[dry-run] gh " + ($arguments -join ' ')); return }
    & gh @arguments
    if ($LASTEXITCODE -ne 0) { throw ("gh failed: " + ($arguments -join ' ')) }
}

Write-Host "== release server $Version / framework pack $PackVersion =="

# 1. server
if ($SkipServer) {
    Write-Host "- skipping the server release (-SkipServer)"
}
else {
    $serverNotes = @"
PortableLethe 服务端 $Version（framework-dependent，需 .NET 9 / ASP.NET Core 9 运行时）。

- 无鉴权、单用户、SQLite；DLL 插件宿主
- 静态数据不进包，从本机 Unity 缓存解析
- 必须与框架包 v$PackVersion 配套
"@
    if ($ServerNotesFile) { $serverNotes = Get-Content $ServerNotesFile -Raw -Encoding UTF8 }
    Invoke-Gh @("release", "create", "v$Version", $serverZip, $serverManifest,
                 "-R", $ServerRepo, "--title", "server v$Version", "--notes", $serverNotes)
}

# 2. framework pack
$packNotes = @"
PortableLethe 框架包 $PackVersion（形似 BepInExPack）。

解压到游戏根目录即可；每次启动由启动页选择原版 / 私服。
服务端、模组、.NET 运行时、静态数据均在启动时按需处理。
必须与服务端 v$Version 配套。
"@
if ($PackNotesFile) { $packNotes = Get-Content $PackNotesFile -Raw -Encoding UTF8 }
# The manifest must be an asset of the framework release: it is what the launcher reads from
# releases/latest/download/framework-manifest.json to decide whether to update.
Invoke-Gh @("release", "create", "v$PackVersion", $packZip, $packManifest,
             "-R", $MainRepo, "--title", "framework v$PackVersion", "--notes", $packNotes)

# 3. interop build (source of truth for the fork branch)
if (-not $SkipInterop) {
    $src = $null
    # Prefer the fork build staged under packaging\out: the copy installed in
    # the game directory may be an older LCTA/interop build.
    if (Test-Path (Join-Path $out "Il2CppInterop.Runtime.dll")) { $src = Join-Path $out "Il2CppInterop.Runtime.dll" }
    elseif (Test-Path $gameInterop) { $src = $gameInterop }
    if ($src) {
        $target = Join-Path $out "Il2CppInterop.Runtime.dll"
        if ($src -ne $target) { Copy-Item $src $target -Force }
        Invoke-Gh @("release", "create", "interop-unity6-$Version", $target,
                     "-R", $InteropRepo, "--title", "interop $Version",
                     "--notes", "Il2CppInterop.Runtime 1.5.3 with Unity 6000 signatures and runtime il2cpp_mappings.txt export resolution (see branch limbusprivate-unity6).")
    }
    else {
        Write-Warning "Il2CppInterop.Runtime.dll not found; skipping interop release"
    }
}

Write-Host "done"
