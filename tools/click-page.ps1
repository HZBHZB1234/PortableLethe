# Drive a PortableLethe native window from outside the game process.
#
#   click-page.ps1 -Class PortableLethePageClass -Key Enter         # keyboard (default hot card = private)
#   click-page.ps1 -Class PortableLethePageClass -At "518,204"      # click DIP client coordinates
#   click-page.ps1 -Class PortableLetheUpdateClass -Key Enter       # update window: primary action
#   click-page.ps1 -Id 3001                                        # legacy: a native child control by id
#   click-page.ps1 -List                                           # list windows + native children
#
# The launcher's page/settings/update/dashboard are self-drawn since framework 0.1.14, so
# the old "GetDlgItem + Invoke" path only finds the three native EDIT fields (settings
# 3001/3003/3004). Use -Key or -At for the drawn controls. Coordinates given to -At are DIPs
# relative to the client area (the same units the UI is laid out in).
param(
    [int]$Id = 0,
    [string]$Class = "PortableLethePageClass",
    [string]$Key = "",
    [string]$At = "",
    [int]$TimeoutSeconds = 60,
    [switch]$List
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type -Namespace LP -Name U -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, System.IntPtr l);
public delegate bool EnumProc(System.IntPtr h, System.IntPtr l);
[DllImport("user32.dll")] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll")] public static extern int GetWindowText(System.IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern bool GetClientRect(System.IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern System.IntPtr GetDlgItem(System.IntPtr h, int id);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr h, uint msg, System.IntPtr wp, System.IntPtr lp);
[DllImport("user32.dll")] public static extern uint GetDpiForWindow(System.IntPtr h);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
'@

function Find-Window([string]$className) {
    $script:found = [System.IntPtr]::Zero
    $cb = [LP.U+EnumProc]{
        param($h, $l)
        $sb = New-Object System.Text.StringBuilder 128
        [LP.U]::GetClassName($h, $sb, 128) | Out-Null
        if ($sb.ToString() -eq $className -and [LP.U]::IsWindowVisible($h)) { $script:found = $h }
        return $true
    }
    [LP.U]::EnumWindows($cb, [System.IntPtr]::Zero) | Out-Null
    return $script:found
}

function Show-Buttons([System.IntPtr]$win, [int[]]$ids) {
    foreach ($id in $ids) {
        $b = [LP.U]::GetDlgItem($win, $id)
        if ($b -eq [System.IntPtr]::Zero) { continue }
        $text = New-Object System.Text.StringBuilder 128
        [LP.U]::GetWindowText($b, $text, 128) | Out-Null
        $r = New-Object LP.U+RECT
        [LP.U]::GetWindowRect($b, [ref]$r) | Out-Null
        "  id=$id text='$($text.ToString())' rect=$($r.Left),$($r.Top),$($r.Right),$($r.Bottom)"
    }
}

$classes = @("PortableLethePageClass", "PortableLetheUpdateClass", "PortableLetheSettingsClass",
             "PortableLetheDashboardClass")
$allIds = @(3001, 3003, 3004)

if ($List) {
    foreach ($c in $classes) {
        $w = Find-Window $c
        if ($w -eq [System.IntPtr]::Zero) { "window $c : not found"; continue }
        $wr = New-Object LP.U+RECT
        $cr = New-Object LP.U+RECT
        [LP.U]::GetWindowRect($w, [ref]$wr) | Out-Null
        [LP.U]::GetClientRect($w, [ref]$cr) | Out-Null
        "window $c : $w client=$($cr.Right)x$($cr.Bottom) dpi=$([LP.U]::GetDpiForWindow($w))"
        Show-Buttons $w $allIds
    }
    exit 0
}

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$win = [System.IntPtr]::Zero
while ((Get-Date) -lt $deadline) {
    $win = Find-Window $Class
    if ($win -ne [System.IntPtr]::Zero) { break }
    Start-Sleep -Milliseconds 500
}
if ($win -eq [System.IntPtr]::Zero) { Write-Output "window $Class not found"; exit 2 }

if ($At -ne "") {
    $parts = $At.Split(",")
    if ($parts.Count -ne 2) { Write-Output "bad -At, expected 'x,y' in DIPs"; exit 3 }
    $dipX = [double]$parts[0]
    $dipY = [double]$parts[1]
    $dpi = [int][LP.U]::GetDpiForWindow($win)
    if ($dpi -le 0) { $dpi = 96 }
    $px = [int][math]::Round($dipX * $dpi / 96.0)
    $py = [int][math]::Round($dipY * $dpi / 96.0)
    $lp = [System.IntPtr](($py -shl 16) -bor ($px -band 0xFFFF))
    [LP.U]::PostMessage($win, 0x0200, [System.IntPtr]::Zero, $lp) | Out-Null
    [LP.U]::PostMessage($win, 0x0201, [System.IntPtr]1, $lp) | Out-Null
    [LP.U]::PostMessage($win, 0x0202, [System.IntPtr]::Zero, $lp) | Out-Null
    Write-Output "clicked $Class at DIP $($dipX),$($dipY) (px $px,$py)"
    exit 0
}

if ($Key -ne "") {
    $vk = switch ($Key.ToLowerInvariant()) {
        "enter" { 0x0D } "esc" { 0x1B } "escape" { 0x1B } "space" { 0x20 }
        "left" { 0x25 } "up" { 0x26 } "right" { 0x27 } "down" { 0x28 }
        "tab" { 0x09 } "back" { 0x08 }
        default {
            if ($Key.Length -eq 1) { [int][char]$Key.ToUpperInvariant() } else { $null }
        }
    }
    if ($null -eq $vk) { Write-Output "unknown -Key '$Key'"; exit 3 }
    [LP.U]::PostMessage($win, 0x0100, [System.IntPtr]$vk, [System.IntPtr]1) | Out-Null
    [LP.U]::PostMessage($win, 0x0101, [System.IntPtr]$vk, [System.IntPtr]($vk -bor 0x80000000)) | Out-Null
    Write-Output "sent key $Key (vk=$vk) to $Class"
    exit 0
}

if ($Id -eq 0) { Write-Output "nothing to do: pass -Id, -Key or -At"; exit 3 }
$btn = [LP.U]::GetDlgItem($win, $Id)
if ($btn -eq [System.IntPtr]::Zero) { Write-Output "control $Id not found"; exit 3 }

$element = [System.Windows.Automation.AutomationElement]::FromHandle($btn)
$invoke = $null
if ($element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$invoke)) {
    $invoke.Invoke()
    Write-Output "clicked $Class/$Id (UI Automation invoke)"
    exit 0
}
if ([LP.U]::PostMessage($btn, 0x00F5, [System.IntPtr]::Zero, [System.IntPtr]::Zero)) {
    Write-Output "clicked $Class/$Id (BM_CLICK)"
    exit 0
}
Write-Output "control $Class/$Id did not accept a click"
exit 4
