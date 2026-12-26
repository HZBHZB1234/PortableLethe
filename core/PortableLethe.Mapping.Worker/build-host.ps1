[CmdletBinding()]
param([string]$Compiler = 'gcc')
$ErrorActionPreference = 'Stop'
$bin = Join-Path $PSScriptRoot 'bin\Release\net6.0'
New-Item -ItemType Directory -Path $bin -Force | Out-Null
& $Compiler -m64 -std=gnu11 -Os -Wall -Wextra -Werror -s -municode -static-libgcc '-Wl,--no-insert-timestamp' "$PSScriptRoot\host.c" -o "$bin\PortableLethe.Mapping.Host.exe"
if ($LASTEXITCODE) { throw 'Cannot build PortableLethe.Mapping.Host' }
