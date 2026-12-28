# Assemble the PortableLethe release pack (BepInEx-style layout).
#
#   powershell -File packaging\build-pack.ps1 [-GameDir <path>] [-OutDir <path>] [-Version 0.1.0]
#
# The pack contains ONLY the framework layer:
#   winhttp.dll (our doorstop), icon.ico, doorstop_config.ini, dotnet/, BepInEx/{core,config,patchers,unity-libs},
#   PortableLethe/{i18n, host} and, with -MappingSeed, the mapping tools and progress UI
#
# Deliberately excluded (fetched/generated at runtime):
#   server packages, mods (BepInEx/plugins), static data, .NET runtime for the server,
#   BepInEx/interop (regenerated on first run, ~4-6 min) and all logs/state.

[CmdletBinding()]
param(
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Limbus Company",
    [string]$OutDir,
    [string]$Version = "0.1.0",
    [string]$DoorstopDll,
    [string]$PatcherDir,
    [string]$ShimDll,
    [string]$InteropDll,
    [string]$MappingSeed,
    # release notes text embedded in the published manifest (the update window shows it);
    # defaults to packaging\notes\framework-<version>.md when that file exists
    [string]$NotesFile
)

$ErrorActionPreference = "Stop"
# JSON manifests must be UTF-8 *without* a BOM: Windows PowerShell 5.1's
# -Encoding UTF8 writes one, and strict consumers (GitHub's JSON viewer, PowerShell 7's
# Invoke-RestMethod) choke on it even though our own parser tolerates it.
function Write-Utf8NoBom([string]$path, [string]$text) {
    [System.IO.File]::WriteAllText($path, $text, (New-Object System.Text.UTF8Encoding($false)))
}

# $PSScriptRoot is not available while parameter defaults are evaluated on Windows PowerShell 5.1
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $OutDir) { $OutDir = Join-Path $here "out" }
if (-not $DoorstopDll) { $DoorstopDll = Join-Path $here "..\doorstop\build\windows\x64\release\winhttp.dll" }
if (-not $PatcherDir) { $PatcherDir = Join-Path $here "..\core" }
if (-not $ShimDll) { $ShimDll = Join-Path $here "..\core\PortableLethe.Shim\bin\Release\net6.0\PortableLethe.Shim.dll" }
if (-not $InteropDll) { $InteropDll = Join-Path $here "out\Il2CppInterop.Runtime.dll" }
if (-not $NotesFile) {
    $guess = Join-Path $here "notes\framework-$Version.md"
    if (Test-Path $guess) { $NotesFile = $guess }
}

# The update window renders this text, so keep it plain and short enough for the dialog
# (the C side keeps 4096 wide chars, the body is also parsed from JSON so escaping matters).
$NotesText = ""
if ($NotesFile -and (Test-Path $NotesFile)) {
    $NotesText = (Get-Content $NotesFile -Raw -Encoding UTF8) -replace "`r`n", "`n"
    if ($NotesText.Length -gt 6000) { $NotesText = $NotesText.Substring(0, 6000) + "`n..." }
}

function Copy-Tree($from, $to, [string[]]$excludeNames = @()) {
    if (-not (Test-Path $from)) { throw "missing source: $from" }
    New-Item -ItemType Directory -Force -Path $to | Out-Null

    # robocopy copies the whole tree in one pass; the recursion below paid a PowerShell call (and a
    # Copy-Item) per file, and `dotnet\` alone is a few thousand of them. Exit codes 0-7 all mean
    # success or partial success for robocopy; 8 and up is a real failure.
    $robocopy = Get-Command robocopy.exe -ErrorAction SilentlyContinue
    if ($robocopy) {
        $rcArgs = @($from, $to, '/E', '/NFL', '/NJH', '/NJS', '/NP', '/R:1', '/W:1')
        if ($excludeNames.Count -gt 0) {
            $rcArgs = $rcArgs + @('/XD') + $excludeNames + @('/XF') + $excludeNames
        }

        & $robocopy.Source @rcArgs | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "robocopy failed (exit $LASTEXITCODE): $from -> $to" }
        return
    }

    Get-ChildItem -LiteralPath $from -Force | ForEach-Object {
        if ($excludeNames -contains $_.Name) { return }
        $target = Join-Path $to $_.Name
        if ($_.PSIsContainer) { Copy-Tree $_.FullName $target $excludeNames }
        else { Copy-Item -LiteralPath $_.FullName -Destination $target -Force }
    }
}

Write-Host "pack $Version from $GameDir"

if (-not (Test-Path $DoorstopDll)) { throw "doorstop build not found: $DoorstopDll (run doorstop\build_mingw.bat)" }
$coreDll = Join-Path $PatcherDir "PortableLethe.Core\bin\Release\net6.0\PortableLethe.Core.dll"
$patcherDll = Join-Path $PatcherDir "PortableLethe.Patcher\bin\Release\net6.0\PortableLethe.Patcher.dll"
if (-not (Test-Path $coreDll)) { throw "core not built: $coreDll (dotnet build core\PortableLethe.Patcher -c Release)" }
if (-not (Test-Path $patcherDll)) { throw "patcher not built: $patcherDll" }
$redirectDll = Join-Path $here "..\plugins\redirect\bin\Release\net6.0\PortableLethe.Redirect.dll"
if (-not (Test-Path $redirectDll)) {
    throw "redirect plugin not built: $redirectDll (dotnet build plugins\redirect -c Release; needs BepInEx\interop from a first game run)"
}
if (-not (Test-Path $ShimDll)) {
    throw "metadata shim not built: $ShimDll (dotnet build core\PortableLethe.Shim -c Release)"
}
if (-not (Test-Path $InteropDll)) {
    throw "Il2CppInterop.Runtime with export resolution not found: $InteropDll (build HZBHZB1234/Il2CppInterop limbusprivate-unity6 and copy it to packaging\out)"
}

$staging = Join-Path $OutDir "staging"
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Force -Path $staging | Out-Null

# 1. doorstop
Copy-Item $DoorstopDll (Join-Path $staging "winhttp.dll") -Force
# 1b. project icon: the start page and the settings view draw it in the header
#     (limbus_draw.c loads it from next to the DLL) and use it as the window icon.
$iconSrc = Join-Path $here "..\icon\icon.ico"
if (Test-Path $iconSrc) {
    Copy-Item $iconSrc (Join-Path $staging "icon.ico") -Force
} else {
    Write-Warning "icon.ico not found at $iconSrc; the launcher will fall back to a plain mark"
}

# 2. BepInEx framework (no plugins, no generated interop, no caches)
#    Exclude any LCTA/Zylarnex shim and the old interop from the game dir;
#    the PortableLethe shim and our export-aware interop are copied in below.
Copy-Tree (Join-Path $GameDir "BepInEx\core") (Join-Path $staging "BepInEx\core") @(
    "LctaBoot.dll", "LctaBoot.pdb", "LctaBoot.deps.json",
    "PortableLethe.Shim.dll", "PortableLethe.Shim.pdb",
    "Il2CppInterop.Runtime.dll"
)
Copy-Item $ShimDll (Join-Path $staging "BepInEx\core\PortableLethe.Shim.dll") -Force
Copy-Item $InteropDll (Join-Path $staging "BepInEx\core\Il2CppInterop.Runtime.dll") -Force
# only the core config ships: plugin configs (Lethe.cfg etc.) are created/updated at runtime
New-Item -ItemType Directory -Force -Path (Join-Path $staging "BepInEx\config") | Out-Null
Copy-Item (Join-Path $GameDir "BepInEx\config\BepInEx.cfg") (Join-Path $staging "BepInEx\config\BepInEx.cfg") -Force
# BepInEx must read the metadata artifact healed by PortableLethe.Shim.
$bepCfg = Join-Path $staging "BepInEx\config\BepInEx.cfg"
$bepText = Get-Content $bepCfg -Raw -Encoding UTF8
if ($bepText -notmatch "(?m)^GlobalMetadataPath\s*=") {
    throw "BepInEx.cfg has no GlobalMetadataPath key: $bepCfg"
}
$bepText = [regex]::Replace($bepText, "(?m)^GlobalMetadataPath\s*=.*$",
    "GlobalMetadataPath = {BepInEx}/decrypted-metadata.dat")
# A developer machine can have a manually installed map. Do not ship its
# regex or managed interop directory in a normal clean package.
$bepText = [regex]::Replace($bepText, '(?m)^UnhollowerDeobfuscationRegex[ \t]*=[^\r\n]*', 'UnhollowerDeobfuscationRegex =')
$bepText = [regex]::Replace($bepText, '(?m)^IL2CPPInteropAssembliesPath[ \t]*=[^\r\n]*', 'IL2CPPInteropAssembliesPath = {BepInEx}')
$bepText = [regex]::Replace($bepText, '(?m)^UpdateInteropAssemblies[ \t]*=[^\r\n]*', 'UpdateInteropAssemblies = true')
Write-Utf8NoBom $bepCfg $bepText
if (Test-Path (Join-Path $GameDir "BepInEx\unity-libs")) {
    Copy-Tree (Join-Path $GameDir "BepInEx\unity-libs") (Join-Path $staging "BepInEx\unity-libs")
}
New-Item -ItemType Directory -Force -Path (Join-Path $staging "BepInEx\plugins") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $staging "BepInEx\patchers") | Out-Null

# 3b. our in-process URL redirect plugin: points the game's API traffic at the single local port
Copy-Item $redirectDll (Join-Path $staging "BepInEx\plugins\PortableLethe.Redirect.dll") -Force

# 4. our managed core, loaded by the preloader before plugins
Copy-Item $coreDll (Join-Path $staging "BepInEx\patchers\PortableLethe.Core.dll") -Force
Copy-Item $patcherDll (Join-Path $staging "BepInEx\patchers\PortableLethe.Patcher.dll") -Force

# 3d. the panel host: runs the local server WITHOUT the game, for the settings dialog's
#     "存档面板" window. Framework-dependent and apphost-less on purpose: the launcher starts it
#     as PortableLethe\runtime\dotnet.exe host\PortableLethe.Host.dll, i.e. on the runtime the
#     server already needs - no second runtime, and nothing a user can double-click into a
#     "you must install .NET" dialog.
$hostProject = Join-Path $here "..\core\PortableLethe.Host\PortableLethe.Host.csproj"
$hostOut = Join-Path $staging "PortableLethe\host"
New-Item -ItemType Directory -Force -Path $hostOut | Out-Null
& dotnet publish $hostProject -c Release -o $hostOut --nologo -v q `
    -p:UseAppHost=false -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw "host publish failed (exit $LASTEXITCODE): $hostProject" }
if (-not (Test-Path (Join-Path $hostOut "PortableLethe.Host.dll"))) {
    throw "host publish produced no PortableLethe.Host.dll in $hostOut"
}

# 4. CoreCLR that BepInEx hosts (required, not a "resource")
Copy-Tree (Join-Path $GameDir "dotnet") (Join-Path $staging "dotnet")

# 5. framework settings (launcher.json is created on first run if absent)
New-Item -ItemType Directory -Force -Path (Join-Path $staging "PortableLethe") | Out-Null

# Experimental isolated interop. Only enabled for a dedicated staging build.
if ($MappingSeed) {
    $progressDir = Join-Path $here "..\core\PortableLethe.Progress"
    & (Join-Path $progressDir "build.ps1")
    Copy-Item -LiteralPath (Join-Path $progressDir "bin\PortableLethe.Progress.exe") -Destination (Join-Path $staging "PortableLethe")
    $worker = Join-Path $here "..\core\PortableLethe.Mapping.Worker"
    & dotnet build $worker -c Release "-p:BepCore=$GameDir\BepInEx\core" --nologo -v q
    if ($LASTEXITCODE) { throw 'Mapping worker build failed' }
    & (Join-Path $worker 'build-host.ps1')
    & (Join-Path $here "stage-mapping.ps1") -Stage $staging -Seed $MappingSeed -WorkerDir (Join-Path $worker 'bin\Release\net6.0')
}

# 5b. translation override format (the built-in tables live inside winhttp.dll)
New-Item -ItemType Directory -Force -Path (Join-Path $staging "PortableLethe\i18n") | Out-Null
Copy-Item (Join-Path $here "i18n-README.md") (Join-Path $staging "PortableLethe\i18n\README.md") -Force

# 6. doorstop config: inject BepInEx's IL2CPP entrypoint through our CoreCLR
$doorstopIni = @"
# Managed by PortableLethe. Do not edit by hand; use the start page settings.
[General]
enabled = true
target_assembly = BepInEx\core\PortableLethe.Shim.dll
redirect_output_log = false
boot_config_override =
ignore_disable_switch = false

[UnityMono]
dll_search_path_override =
debug_enabled = false
debug_address = 127.0.0.1:10000
debug_suspend = false

[Il2Cpp]
coreclr_path = dotnet\coreclr.dll
corlib_dir = dotnet

[PortableLethe]
il2cpp_ready = event-v1
"@
$doorstopIni | Set-Content -Path (Join-Path $staging "doorstop_config.ini") -Encoding UTF8

# 7. licenses / notices / quick-start readme
Copy-Item (Join-Path $here "..\THIRD-PARTY-NOTICES.md") (Join-Path $staging "THIRD-PARTY-NOTICES.md") -Force
Copy-Item (Join-Path $here "package-README.md") (Join-Path $staging "README.md") -Force

# 8. manifest for the framework itself.
#
# Two copies, deliberately:
#   in-zip   (staging\framework-manifest.json)  -> what the installed copy reports as its
#                                                  version, and the file list the updater
#                                                  verifies an extracted pack against
#   external (out\framework-manifest.json)      -> release asset the updater downloads from
#                                                  releases/latest/download/, so it also has
#                                                  to carry the zip url, its sha256 and size
$files = Get-ChildItem $staging -Recurse -File | ForEach-Object {
    [pscustomobject]@{
        path = $_.FullName.Substring($staging.Length + 1).Replace('\', '/')
        size = $_.Length
        sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}
$manifest = [pscustomobject]@{
    name = "PortableLethe"
    version = $Version
    builtAt = (Get-Date).ToUniversalTime().ToString("o")
    files = $files
}
$inZipJson = $manifest | ConvertTo-Json -Depth 4
Write-Utf8NoBom (Join-Path $staging "framework-manifest.json") $inZipJson

$zipName = "PortableLethe-{0}-win-x64.zip" -f $Version
$zip = Join-Path $OutDir $zipName
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $staging "*") -DestinationPath $zip -CompressionLevel Optimal

$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
$releaseManifest = [pscustomobject]@{
    name = "PortableLethe"
    version = $Version
    zipName = $zipName
    url = "https://github.com/HZBHZB1234/PortableLethe/releases/download/v$Version/$zipName"
    notesUrl = "https://github.com/HZBHZB1234/PortableLethe/releases/tag/v$Version"
    sha256 = $hash
    size = (Get-Item $zip).Length
    builtAt = (Get-Date).ToUniversalTime().ToString("o")
    notes = $NotesText
    files = $files
}
$releaseJson = $releaseManifest | ConvertTo-Json -Depth 4
Write-Utf8NoBom (Join-Path $OutDir "framework-manifest.json") $releaseJson

$size = (Get-Item $zip).Length
Write-Host ("pack ok: {0} ({1:N1} MB, {2} files, sha256 {3})" -f $zip, ($size / 1MB), $files.Count, $hash)
Write-Host ("manifest: {0}" -f (Join-Path $OutDir "framework-manifest.json"))
Write-Host ("staging: {0}" -f $staging)
# Windows PowerShell 5.1 has no ternary operator; the documented command line is
# `powershell -File packaging\build-pack.ps1`, so keep this 5.1-compatible.
$notesLabel = if ($NotesFile) { $NotesFile } else { "(none)" }
Write-Host ("notes:   {0} ({1} chars)" -f $notesLabel, $NotesText.Length)
