# Minimal local HTTP file server for update testing (no URL ACL, no admin).
#
#   pwsh -File tools\fake-update-server.ps1 -Port 5199 -Root <dir> [-Log <file>]
#
# Serves GET requests for files directly under -Root over a raw TcpListener, so it works
# on a locked-down machine where HttpListener would need a netsh urlacl reservation.
# Every request is appended to -Log so a test can prove what the launcher actually fetched.

[CmdletBinding()]
param(
    [int]$Port = 5199,
    [Parameter(Mandatory = $true)][string]$Root,
    [string]$Log
)

$ErrorActionPreference = "Stop"
If (-not $Log) { $Log = Join-Path $env:TEMP "lp_fake_server.log" }

function Write-Log([string]$line) {
    "{0} {1}" -f (Get-Date -Format "HH:mm:ss"), $line | Add-Content -Path $Log -Encoding UTF8
}

$Root = (Resolve-Path $Root).Path
$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
$listener.Start()
Write-Log "listening on 127.0.0.1:$Port root=$Root"
Write-Host "fake update server: http://127.0.0.1:$Port/ -> $Root"

function Send-Response($stream, [int]$code, [string]$reason, [byte[]]$body, [string]$type) {
    $header = "HTTP/1.1 $code $reason`r`nContent-Length: $($body.Length)`r`n" +
              "Content-Type: $type`r`nConnection: close`r`n`r`n"
    $hb = [System.Text.Encoding]::ASCII.GetBytes($header)
    $stream.Write($hb, 0, $hb.Length)
    $stream.Write($body, 0, $body.Length)
    $stream.Flush()
}

while ($true) {
    $client = $listener.AcceptTcpClient()
    try {
        $stream = $client.GetStream()
        $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::ASCII, $false, 1024, $true)
        $request = $reader.ReadLine()
        if (-not $request) { $client.Close(); continue }
        while (($line = $reader.ReadLine()) -ne $null -and $line -ne "") { }

        $path = ($request -split " ")[1]
        $name = [System.IO.Path]::GetFileName((($path -replace "\?.*$", "")))
        $file = Join-Path $Root $name

        if ($name -and (Test-Path -LiteralPath $file -PathType Leaf)) {
            $bytes = [System.IO.File]::ReadAllBytes($file)
            $type = if ($name -like "*.json") { "application/json" } else { "application/octet-stream" }
            Send-Response $stream 200 "OK" $bytes $type
            Write-Log "200 $name ($($bytes.Length) bytes)"
        }
        else {
            $body = [System.Text.Encoding]::ASCII.GetBytes("not found")
            Send-Response $stream 404 "Not Found" $body "text/plain"
            Write-Log "404 $name"
        }
    }
    catch {
        Write-Log "error: $($_.Exception.Message)"
    }
    finally {
        try { $client.Close() } catch { }
    }
}
