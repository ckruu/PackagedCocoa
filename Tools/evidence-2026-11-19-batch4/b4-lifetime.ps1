Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool SetProcessDPIAware();
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool SetForegroundWindow(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool SetCursorPos(int x, int y);
'@ -Name WHG -Namespace WBC
[WBC.WHG]::SetProcessDPIAware() | Out-Null

$proc = Get-Process PackagedCocoa | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
$hwnd = $proc.MainWindowHandle
$win = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
[WBC.WHG]::SetForegroundWindow($hwnd) | Out-Null
Start-Sleep -Milliseconds 600

# navigate to Settings
$items = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
foreach ($i in $items) {
    if ($i.Current.Name -eq 'Settings') {
        $p = $null
        if ($i.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $p.Select() }
    }
}
Start-Sleep -Milliseconds 1200

# find the close-behavior combo and select "Keep helper running"
$comboCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'CloseBehaviorCombo')
$combo = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $comboCond)
if ($combo -eq $null) { Write-Host "combo not found"; exit 1 }
$cp = $null
if ($combo.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$cp)) {
    $cp.Expand()
    Start-Sleep -Milliseconds 700
    $items2 = $combo.FindAll([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
    foreach ($it in $items2) {
        Write-Host ("  combo item: '" + $it.Current.Name + "'")
        if ($it.Current.Name -like '*Keep helper*') {
            $p2 = $null
            if ($it.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p2)) { $p2.Select(); Write-Host "selected keep-helper" }
        }
    }
    Start-Sleep -Milliseconds 500
    $cp.Collapse()
} else { Write-Host "combo has no ExpandCollapse pattern" }

Start-Sleep -Milliseconds 800
$helperBefore = (Get-Item "$env:LOCALAPPDATA\ClevoKb\helper.pid" -ErrorAction SilentlyContinue).LastWriteTime
Write-Host ("helper.pid before close: " + $helperBefore)

# close the window via WM_CLOSE (UIA WindowPattern)
$wpat = $null
if ($win.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$wpat)) { $wpat.Close(); Write-Host "window close requested" }
Start-Sleep -Seconds 3

$alive = Get-Process PackagedCocoa -ErrorAction SilentlyContinue
if ($alive) { Write-Host ("PackagedCocoa STILL ALIVE pid " + $alive.Id) } else { Write-Host "PackagedCocoa EXITED" }
$helperProc = Get-Process KBInsydeColours -ErrorAction SilentlyContinue
if ($helperProc) { Write-Host ("KBInsydeColours STILL ALIVE pid " + $helperProc.Id) } else { Write-Host "KBInsydeColours EXITED" }
