[CmdletBinding()]
param([string]$Compiler = 'gcc')
$ErrorActionPreference = 'Stop'
$draw = (Resolve-Path "$PSScriptRoot\..\..\doorstop\src\windows").Path
$bin = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Path $bin -Force | Out-Null
# Reuse the launcher's renderer with the standard CRT in this standalone executable.
& $Compiler -std=gnu11 -O2 -Wall -Wno-incompatible-pointer-types -D_WIN32_WINNT=0x0A00 -municode -mwindows -static-libgcc -DUNICODE -D_UNICODE -DCRT_H -include stdlib.h -include string.h "-I$draw" `
    "$PSScriptRoot\progress.c" "$draw\limbus_draw.c" "$draw\vendor\yyjson\yyjson.c" `
    -o "$bin\PortableLethe.Progress.exe" -ld2d1 -ldwrite -lwindowscodecs -lole32 -luuid -lgdi32 -luser32 -lshell32
if ($LASTEXITCODE) { throw 'Cannot build PortableLethe.Progress' }
