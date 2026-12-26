# Staging only. The caller supplies a fresh framework tree, never an installation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Stage,
    [Parameter(Mandatory)][string]$Seed,
    [Parameter(Mandatory)][string]$Runtime,
    [Parameter(Mandatory)][string]$WorkerDir
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath (Join-Path $Stage 'GameAssembly.dll')) { throw 'Refusing to edit an installed game' }
$pl = Join-Path $Stage 'PortableLethe'
$app = Join-Path $pl 'mapping'
$flag = Join-Path $pl 'config\mapping.enabled'
$cfg = Join-Path $Stage 'BepInEx\config\BepInEx.cfg'
foreach ($path in @($app, $flag, (Join-Path $pl 'runtime'), (Join-Path $Stage 'BepInEx\interop'))) {
    if (Test-Path -LiteralPath $path) { throw "Use a fresh stage, found $path" }
}
foreach ($path in @($Seed, $cfg, (Join-Path $Runtime 'dotnet.exe'), (Join-Path $WorkerDir 'PortableLethe.Mapping.Worker.dll'),
    (Join-Path $WorkerDir 'PortableLethe.Mapping.Worker.deps.json'), (Join-Path $WorkerDir 'PortableLethe.Mapping.Worker.runtimeconfig.json'),
    (Join-Path $Stage 'BepInEx\unity-libs\UnityEngine.CoreModule.dll'))) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing required input $path" }
}
$settings = @{
    UpdateInteropAssemblies = 'false'
    ScanMethodRefs = 'true'
    UnhollowerDeobfuscationRegex = ''
    IL2CPPInteropAssembliesPath = '{BepInEx}/../PortableLethe/state/mapping'
    GlobalMetadataPath = '{BepInEx}/decrypted-metadata.dat'
}
$lines = [IO.File]::ReadAllLines($cfg)
$inside = $false
for ($i = 0; $i -lt $lines.Length; $i++) {
    if ($lines[$i] -match '^\s*\[(.+)\]\s*$') { $inside = $Matches[1] -ceq 'IL2CPP'; continue }
    if ($inside -and $lines[$i] -match '^\s*(\w+)\s*=') {
        $key = $Matches[1]
        if ($settings.ContainsKey($key)) {
            $lines[$i] = "$key = " + $settings[$key]
            $settings.Remove($key)
        }
    }
}
if ($settings.Count) { throw "Missing IL2CPP settings: $($settings.Keys)" }
New-Item -ItemType Directory -Path $app | Out-Null
New-Item -ItemType Directory -Path (Split-Path -Parent $flag) -Force | Out-Null
Copy-Item -LiteralPath $Runtime -Destination (Join-Path $pl 'runtime') -Recurse
Get-ChildItem -LiteralPath $WorkerDir -File | Where-Object { $_.Extension -eq '.dll' -or $_.Name -match '^PortableLethe\.Mapping\.Worker\.(deps|runtimeconfig)\.json$' } |
    Copy-Item -Destination $app
Copy-Item -LiteralPath $Seed -Destination (Join-Path $app 'seed.gz')
$utf8 = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllLines($cfg, $lines, $utf8)
[IO.File]::WriteAllText($flag, 'v1', $utf8)
