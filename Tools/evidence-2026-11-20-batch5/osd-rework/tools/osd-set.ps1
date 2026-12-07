param([string]$Actions = 'preview', [string]$Tag = 'set', [string]$Plan = '')
# Elevated: opens Settings -> On-screen display in the running app, runs the
# actions, then hides the window again. -Plan names a text file holding the
# action string (used when actions contain spaces).
# Actions, separated by ';':
#   set:<ComboAutomationId>=<item display name>   e.g. set:OsdBackdropCombo=Mica
#   toggle:<AutomationId>                          e.g. toggle:OsdToggle
#   preview                                        presses "Show sample"
#   wait:<ms>
#   shot:<name>                                    photographs the Settings window
$ErrorActionPreference = 'Continue'
$out = "$env:TEMP\osd-evidence"
New-Item -ItemType Directory -Force -Path $out | Out-Null
if ($Plan) { $Actions = [System.IO.File]::ReadAllText($Plan).Trim() }
$log = Join-Path $out "set-$Tag.txt"
Set-Content -Path $log -Value ''
function Out($t) { Add-Content -Path $log -Value ((Get-Date).ToString('HH:mm:ss.fff') + '  ' + $t) }
Out ("actions: " + $Actions)
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices;
public static class SetNative {
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hWnd, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
    // The largest visible, unowned top-level window of the process. With the
    // OSD keeping one parked window per backdrop material, Process.MainWindowHandle
    // can hand back a parked OSD window instead of the real main window.
    public static IntPtr LargestWindow(uint pid) {
        IntPtr best = IntPtr.Zero; long bestArea = 0;
        EnumWindows((h, l) => {
            uint x; GetWindowThreadProcessId(h, out x);
            if (x == pid && IsWindowVisible(h) && GetWindow(h, 4) == IntPtr.Zero) {
                RECT r; GetWindowRect(h, out r);
                long a = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (a > bestArea) { bestArea = a; best = h; }
            }
            return true; }, IntPtr.Zero);
        return best;
    }
}
"@
$A = [System.Windows.Automation.AutomationElement]
function ByName($root, $name) {
    $c = New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $name)
    return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $c)
}
function ById($root, $id) {
    $c = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $id)
    return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $c)
}
$exe = 'D:\Abima''s User Folder\Desktop\Stuff\Home\Clevo Control Center\PackagedCocoa\Test\Build\ClevoKbGui\bin\x64\Release\net8.0-windows10.0.22621.0\win-x64\PackagedCocoa.exe'

# Open the page (retried: right after a previous run hid the window, the tree
# can still be rebuilding when the first lookup happens).
$ready = $false
for ($attempt = 1; $attempt -le 4 -and -not $ready; $attempt++) {
    Start-Process -FilePath $exe      # single-instance handoff: shows the existing window
    Start-Sleep -Seconds 4
    $gui = @(Get-Process -Name 'PackagedCocoa' -ErrorAction SilentlyContinue) | Select-Object -First 1
    if (-not $gui) { Out 'NO GUI'; Out 'DONE'; exit }
    $hwnd = [SetNative]::LargestWindow([uint32]$gui.Id)
    if ($hwnd -eq [IntPtr]::Zero) { Out 'NO VISIBLE MAIN WINDOW'; Out 'DONE'; exit }
    $root = $A::FromHandle($hwnd)

    $item = @(ByName $root 'Settings') | Where-Object { $_.Current.ControlType.ProgrammaticName -match 'ListItem|Button|TabItem' } | Select-Object -First 1
    $p = $null
    if ($item -and $item.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $p.Select() }
    elseif ($item -and $item.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$p)) { $p.Invoke() }
    else { Out ("attempt " + $attempt + ": nav: Settings item NOT FOUND") }
    Start-Sleep -Seconds 2

    # The "On-screen display" expander (walk up from the header text to the element that owns the pattern).
    $exp = $null
    foreach ($e in @(ByName $root 'On-screen display')) {
        $walk = $e
        for ($i = 0; $i -lt 6 -and $walk; $i++) {
            $pp = $null
            if ($walk -is [System.Windows.Automation.AutomationElement] -and $walk.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$pp)) { $exp = $walk; break }
            $walk = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($walk)
        }
    }
    if ($exp) {
        $pp = $exp.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
        if ($pp.Current.ExpandCollapseState -eq [System.Windows.Automation.ExpandCollapseState]::Collapsed) { $pp.Expand(); Start-Sleep -Milliseconds 900 }
    }
    else { Out ("attempt " + $attempt + ": expander NOT FOUND") }

    $ready = @(ById $root 'OsdToggle').Count -gt 0
    if (-not $ready) { Out ("attempt " + $attempt + ": OSD controls not present, retrying"); Start-Sleep -Seconds 2 }
}
Out ("main window hwnd=0x{0:X}  ready={1}" -f [int64]$hwnd, $ready)

foreach ($id in 'OsdToggle', 'OsdStyleCombo', 'OsdPositionCombo', 'OsdBackdropCombo', 'OsdAnimationCombo', 'OsdPauseGamesToggle') {
    $e = @(ById $root $id) | Select-Object -First 1
    $state = ''
    if ($e) {
        $tp = $null
        if ($e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$tp)) { $state = ' state=' + $tp.Current.ToggleState }
        $sp = $null
        if ($e.TryGetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern, [ref]$sp)) { $sel = $sp.Current.GetSelection(); if ($sel.Length -gt 0) { $state = ' selected=' + $sel[0].Current.Name } }
    }
    Out ("  control " + $id + ": " + $(if ($e) { 'present' + $state } else { 'NOT FOUND' }))
}

foreach ($action in ($Actions -split ';' | Where-Object { $_.Trim() })) {
    $action = $action.Trim()
    $k = $action.Split(':')[0]
    $arg = if ($action.Contains(':')) { $action.Substring($k.Length + 1) } else { '' }
    switch ($k) {
        'set' {
            $pair = $arg.Split('=', 2)
            $combo = @(ById $root $pair[0]) | Select-Object -First 1
            if (-not $combo) { Out ("  combo " + $pair[0] + " NOT FOUND"); break }
            # A closed combo box changes its selection with the arrow keys. An open
            # dropdown would stay in the foreground (it is elevated) and swallow input.
            $order = @{
                OsdStyleCombo     = @('Full', 'Compact')
                OsdPositionCombo  = @('Bottom center', 'Bottom left', 'Bottom right', 'Top left', 'Top center', 'Top right')
                OsdBackdropCombo  = @('Acrylic', 'Mica', 'Mica Alt', 'None')
                OsdAnimationCombo = @('Windows 11', 'Fade')
            }
            $items = $order[$pair[0]]
            $target = [array]::IndexOf($items, $pair[1])
            if ($target -lt 0) { Out ("  unknown item '" + $pair[1] + "' for " + $pair[0]); break }
            $selPat = $combo.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
            $combo.SetFocus(); Start-Sleep -Milliseconds 250
            $now = '?'
            for ($try = 0; $try -lt 3; $try++) {
                [System.Windows.Forms.SendKeys]::SendWait('{UP 6}'); Start-Sleep -Milliseconds 250
                if ($target -gt 0) { [System.Windows.Forms.SendKeys]::SendWait('{DOWN ' + $target + '}') }
                Start-Sleep -Milliseconds 500
                $sel = $selPat.Current.GetSelection()
                $now = if ($sel.Length) { $sel[0].Current.Name } else { '?' }
                if ($now -eq $pair[1]) { break }
                $idx = [array]::IndexOf($items, $now)
                if ($idx -ge 0 -and $idx -ne $target) {
                    $keys = if ($idx -lt $target) { '{DOWN ' + ($target - $idx) + '}' } else { '{UP ' + ($idx - $target) + '}' }
                    [System.Windows.Forms.SendKeys]::SendWait($keys); Start-Sleep -Milliseconds 500
                }
            }
            $sel = $selPat.Current.GetSelection()
            $now = if ($sel.Length) { $sel[0].Current.Name } else { '?' }
            Out ("  set " + $pair[0] + " -> requested '" + $pair[1] + "', combo now shows '" + $now + "'")
        }
        'toggle' {
            $e = @(ById $root $arg) | Select-Object -First 1
            if (-not $e) { Out ("  toggle " + $arg + " NOT FOUND"); break }
            $tp = $e.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
            $tp.Toggle(); Start-Sleep -Milliseconds 700
            Out ("  toggle " + $arg + " -> " + $tp.Current.ToggleState)
        }
        'preview' {
            # A card and its inner button share the Name: take the Button.
            $btn = @(ByName $root 'Show sample') | Where-Object { $_.Current.ControlType.ProgrammaticName -match 'Button' } | Sort-Object { $_.Current.BoundingRectangle.Width } | Select-Object -First 1
            if (-not $btn) { Out '  Show sample button NOT FOUND'; break }
            $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            Out '  preview invoked'
        }
        'wait' { Start-Sleep -Milliseconds ([int]$arg); Out ("  waited " + $arg + " ms") }
        'shot' {
            $orig = New-Object SetNative+RECT
            [SetNative]::GetWindowRect($hwnd, [ref]$orig) | Out-Null
            [SetNative]::MoveWindow($hwnd, $orig.Left, 0, ($orig.Right - $orig.Left), 1030, $true) | Out-Null
            Start-Sleep -Milliseconds 1200
            $r = New-Object SetNative+RECT
            [SetNative]::GetClientRect($hwnd, [ref]$r) | Out-Null
            $bmp = New-Object System.Drawing.Bitmap(($r.Right - $r.Left), ($r.Bottom - $r.Top))
            $g = [System.Drawing.Graphics]::FromImage($bmp)
            $hdc = $g.GetHdc(); $ok = [SetNative]::PrintWindow($hwnd, $hdc, 2); $g.ReleaseHdc($hdc); $g.Dispose()
            $png = Join-Path $out ("settings-" + $arg + ".png")
            $bmp.Save($png, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
            Out ("  settings window captured: " + $png + "  PrintWindow=" + $ok)
            [SetNative]::MoveWindow($hwnd, $orig.Left, $orig.Top, ($orig.Right - $orig.Left), ($orig.Bottom - $orig.Top), $true) | Out-Null
            Start-Sleep -Milliseconds 500
        }
        default { Out ("  unknown action: " + $action) }
    }
}

$ini = Join-Path $env:LOCALAPPDATA 'ClevoKb\state.ini'
$on = $false
foreach ($l in Get-Content $ini) {
    if ($l -match '^\[(.+)\]') { $on = $Matches[1] -eq 'Osd' } elseif ($on -and $l -match '^(Enabled|Style|Position|Backdrop|Animation|PauseInGames)=') { Out ("  state.ini: " + $l) }
}
# Back to the tray (close = hide).
Start-Sleep -Milliseconds 600
[SetNative]::PostMessage($hwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
Start-Sleep -Milliseconds 1500
Out ("gui still running after hide: " + (@(Get-Process -Name 'PackagedCocoa' -ErrorAction SilentlyContinue).Count -eq 1))
Out 'DONE'
