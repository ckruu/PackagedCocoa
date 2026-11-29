Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool GetWindowRect(System.IntPtr h, out RECTG r);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool MoveWindow(System.IntPtr h, int x, int y, int w, int hh, bool r);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool SetProcessDPIAware();
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool SetForegroundWindow(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.IntPtr extra);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool SetCursorPos(int x, int y);
public struct RECTG { public int L; public int T; public int R; public int B; }
'@ -Name WHC -Namespace WBC
[WBC.WHC]::SetProcessDPIAware() | Out-Null
$dir = 'C:\Users\caake\AppData\Local\Temp\cocoa-batch'

$proc = Get-Process PackagedCocoa | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
$hwnd = $proc.MainWindowHandle
$win = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)

Add-Type -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool ShowWindow(System.IntPtr h, int cmd);
'@ -Name WHC2 -Namespace WBC
[WBC.WHC2]::ShowWindow($hwnd, 9) | Out-Null
Start-Sleep -Milliseconds 600

[WBC.WHC]::MoveWindow($hwnd, 40, 40, 1426, 747, $true) | Out-Null
[WBC.WHC]::SetForegroundWindow($hwnd) | Out-Null
Start-Sleep -Milliseconds 800
[WBC.WHC]::SetCursorPos(960, 1050) | Out-Null
Start-Sleep -Milliseconds 1400

$r = New-Object WBC.WHC+RECTG
[WBC.WHC]::GetWindowRect($hwnd, [ref]$r) | Out-Null
Write-Host ("window rect: " + $r.L + "," + $r.T + " " + ($r.R-$r.L) + "x" + ($r.B-$r.T))

# --- dump all buttons in the top 56 px of the window (title bar) ---
$btnCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
$buttons = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $btnCond)
Write-Host "--- title-bar buttons (rect within top 56px of window) ---"
foreach ($b in $buttons) {
    $br = $b.Current.BoundingRectangle
    if ($br.Y -ge $r.T - 2 -and $br.Y -lt $r.T + 56) {
        Write-Host ("  name='" + $b.Current.Name + "' id='" + $b.Current.AutomationId + "' rect=" + [int]$br.X + "," + [int]$br.Y + " " + [int]$br.Width + "x" + [int]$br.Height + " enabled=" + $b.Current.IsEnabled)
    }
}

function Snap($name, $x, $y, $w, $h) {
    $b = New-Object System.Drawing.Rectangle $x, $y, $w, $h
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $bmp.Save("$dir\$name.png", [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    Write-Host "saved $name ($w x $h at $x,$y)"
}

# title bar strip screenshot
Snap "b4-titlebar-rest.png" $r.L $r.T ($r.R-$r.L) 56

# sample pixel colors: back button center vs adjacent background (rest state)
Start-Sleep -Milliseconds 300
$bmp = New-Object System.Drawing.Bitmap (($r.R-$r.L), 56)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($r.L, $r.T, 0, 0, $bmp.Size)
$g.Dispose()
foreach ($sx in @(10, 16, 22, 28, 34, 40, 48, 56, 64, 72, 80, 90, 100, 120)) {
    $c = $bmp.GetPixel($sx, 28)
    Write-Host ("  px(" + $sx + ",28) = R" + $c.R + " G" + $c.G + " B" + $c.B)
}
$bmp.Dispose()

# --- navigate to Effects page ---
$selPat = [System.Windows.Automation.SelectionItemPattern]::Pattern
$items = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
$nav = $null
foreach ($i in $items) { if ($i.Current.Name -eq 'Effects') { $nav = $i } }
if ($nav -ne $null) {
    if ($nav.TryGetCurrentPattern($selPat, [ref]$null)) { }
    $p = $null
    if ($nav.TryGetCurrentPattern($selPat, [ref]$p)) { $p.Select(); Write-Host "selected Effects" }
} else { Write-Host "Effects nav item NOT FOUND (pane may be closed)" }
Start-Sleep -Milliseconds 1200
[WBC.WHC]::SetCursorPos(960, 1050) | Out-Null
Start-Sleep -Milliseconds 1400

# --- measure picker geometry ---
function ElemRect($idOrName, $label) {
    $c1 = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $idOrName)
    $e = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c1)
    if ($e -eq $null) {
        $c2 = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $idOrName)
        $e = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c2)
    }
    if ($e -ne $null) {
        $er = $e.Current.BoundingRectangle
        Write-Host ($label + ": " + [int]$er.X + "," + [int]$er.Y + " " + [int]$er.Width + "x" + [int]$er.Height + "  (rel window: x=" + [int]($er.X - $r.L) + " y=" + [int]($er.Y - $r.T) + ")")
        return $er
    } else { Write-Host ($label + ": NOT FOUND"); return $null }
}
ElemRect "ColorPick" "ColorPick" | Out-Null
ElemRect "Static" "pill-Static" | Out-Null
ElemRect "Effect customization" "header-EffectCustomization" | Out-Null
ElemRect "Effect colors" "header-EffectColors" | Out-Null
ElemRect "ModeCaption" "ModeCaption" | Out-Null

Snap "b4-effects-before.png" $r.L $r.T ($r.R-$r.L) ($r.B-$r.T)
Write-Host "done"
