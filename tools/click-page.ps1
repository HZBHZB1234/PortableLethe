# Click a PortableLethe native window button from outside the game process.
#
#   click-page.ps1 -Id 1002                                   # start page: private server
#   click-page.ps1 -Id 1004                                   # start page: official + mods
#   click-page.ps1 -Class PortableLetheUpdateClass -Id 6001    # update window: primary button
#   click-page.ps1 -List                                       # list windows + their buttons
#
# Button ids: start page 1001 = vanilla, 1002 = private, 1003 = settings,
#             1004 = official + mods (only present when PortableLethe\official has a dll);
#             update window 6001 = primary, 6002 = secondary/later, 6003 = skip,
#             6004 = release notes, 6005 = download manually, 6006 = retry;
#             settings 3015 = check updates, 3016 = open the save dashboard,
#             3017 = the "always on top" toggle (launcher.json WindowTopMost),
#             3005 = save, 3006 = cancel;
#             save dashboard window (PortableLetheDashboardClass) 4001 = open in browser,
#             4002 = stop and close.
param(
    [int]$Id = 1002,
    [string]$Class = "PortableLethePageClass",
    [int]$TimeoutSeconds = 60,
    [switch]$List
)

# UI Automation, not the physical mouse: the old click moved the real cursor with SetCursorPos and
# injected LEFTDOWN/LEFTUP, so an acceptance run took the machine over, needed the window in front,
# and reported success even when it clicked something else. Invoke() is a message to the button; a
# failure raises "element not found" instead of guessing.
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type -Namespace LP -Name U -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, System.IntPtr l);
public delegate bool EnumProc(System.IntPtr h, System.IntPtr l);
[DllImport("user32.dll")] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll")] public static extern int GetWindowText(System.IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern System.IntPtr GetDlgItem(System.IntPtr h, int id);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr h, uint msg, System.IntPtr wp, System.IntPtr lp);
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
             "PortableLetheModPolicyClass", "PortableLetheDashboardClass")
$allIds = @(1001, 1002, 1003, 1004, 6001, 6002, 6003, 6004, 6005, 6006, 3015, 3016, 3005, 3006, 4001, 4002)

if ($List) {
    foreach ($c in $classes) {
        $w = Find-Window $c
        if ($w -eq [System.IntPtr]::Zero) { "window $c : not found"; continue }
        "window $c : $w"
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
if ($win -eq [System.IntPtr]::Zero) { Write-Output "page not found"; exit 2 }

$btn = [LP.U]::GetDlgItem($win, $Id)
if ($btn -eq [System.IntPtr]::Zero) { Write-Output "button $Id not found"; exit 3 }

$element = [System.Windows.Automation.AutomationElement]::FromHandle($btn)
$invoke = $null
if ($element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$invoke)) {
    $invoke.Invoke()
    Write-Output "clicked $Class/$Id (UI Automation invoke)"
    exit 0
}

# An owner-draw button can refuse the Invoke pattern; BM_CLICK still reaches its parent as
# BN_CLICKED, which is the same path a real click takes.
if ([LP.U]::PostMessage($btn, 0x00F5, [System.IntPtr]::Zero, [System.IntPtr]::Zero)) {
    Write-Output "clicked $Class/$Id (BM_CLICK)"
    exit 0
}

Write-Output "button $Class/$Id did not accept a click"
exit 4
