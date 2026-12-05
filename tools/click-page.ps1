# Click a PortableLethe start-page button from outside the game process.
# Usage: click-page.ps1 -Id 1002   (-Id 1001 = vanilla, 1002 = private)
param([int]$Id = 1002, [int]$TimeoutSeconds = 60)

Add-Type -Namespace LP -Name U -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, System.IntPtr l);
public delegate bool EnumProc(System.IntPtr h, System.IntPtr l);
[DllImport("user32.dll")] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern System.IntPtr GetDlgItem(System.IntPtr h, int id);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, System.IntPtr e);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
'@

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$win = [System.IntPtr]::Zero
while ((Get-Date) -lt $deadline) {
    $script:found = [System.IntPtr]::Zero
    $cb = [LP.U+EnumProc]{
        param($h, $l)
        $sb = New-Object System.Text.StringBuilder 64
        [LP.U]::GetClassName($h, $sb, 64) | Out-Null
        if ($sb.ToString() -eq 'PortableLethePageClass' -and [LP.U]::IsWindowVisible($h)) {
            $script:found = $h
        }
        return $true
    }
    [LP.U]::EnumWindows($cb, [System.IntPtr]::Zero) | Out-Null
    if ($script:found -ne [System.IntPtr]::Zero) { $win = $script:found; break }
    Start-Sleep -Milliseconds 500
}

if ($win -eq [System.IntPtr]::Zero) { Write-Output "page not found"; exit 2 }

$btn = [LP.U]::GetDlgItem($win, $Id)
if ($btn -eq [System.IntPtr]::Zero) { Write-Output "button $Id not found"; exit 3 }

$r = New-Object LP.U+RECT
[LP.U]::GetWindowRect($btn, [ref]$r) | Out-Null
$x = [int](($r.Left + $r.Right) / 2)
$y = [int](($r.Top + $r.Bottom) / 2)
[LP.U]::SetCursorPos($x, $y) | Out-Null
Start-Sleep -Milliseconds 200
[LP.U]::mouse_event(0x0002, 0, 0, 0, [System.IntPtr]::Zero)
Start-Sleep -Milliseconds 70
[LP.U]::mouse_event(0x0004, 0, 0, 0, [System.IntPtr]::Zero)
Write-Output "clicked $Id at $x,$y"
exit 0
