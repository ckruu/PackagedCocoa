<#
  Verify-PageAlignment.ps1 — the mechanical alignment gate (DESIGN_SYSTEM.md §1).

  For each window size: launches a FRESH PackagedCocoa instance (a cached page
  re-shown after a resize keeps a stale layout), resizes the window, then walks
  every top-level page via UI Automation (SelectionItemPattern) and asserts
  that the page content root's LEFT edge and WIDTH are identical across all
  pages — the right edge is left + width.

  Geometry source: the PageShell itself publishes its exact layout-engine
  geometry (TransformToVisual origin + ActualWidth/Height) to
  %LocalAppData%\ClevoKb\layout-feed.log on every layout, and the script asserts
  on those numbers. Rationale: this Insider build (26340) returns corrupted
  BoundingRectangles through BOTH the legacy managed UIA wrapper and the raw COM
  API (get_CurrentBoundingRectangle returns uninitialized memory with S_OK; the
  VARIANT property path returns stale rects for the shell panel) — verified
  against the in-app TransformToVisual ground truth. UIA still drives the
  navigation and asserts each page's PageContentRoot element exists.

  Output: per-page table per size, PASS/FAIL summary, machine-readable JSON
  (Tools\align-result.json) and exit code 0 = PASS / 1 = FAIL.
#>

param(
    # Optional single size override, e.g. -SingleSize 1315,642
    [int[]]$SingleSize
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms

$exe = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\ClevoKbGui\bin\x64\Release\net8.0-windows10.0.22621.0\win-x64\PackagedCocoa.exe'))

# ---------------------------------------------------------------------------
# Raw COM UIA interop (vtable order verified against
# Windows SDK 10.0.26100 um/UIAutomationClient.h)
# ---------------------------------------------------------------------------
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace UiaCom
{
    [StructLayout(LayoutKind.Sequential)]
    public struct UiaRect
    {
        public double Left;
        public double Top;
        public double Width;
        public double Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X; public int Y; }

    [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
    public class CUIAutomationClass { }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomation
    {
        // slot order matches SDK header IUIAutomation : public IUnknown
        [PreserveSig] int CompareElements(IntPtr e1, IntPtr e2, out int same);
        [PreserveSig] int CompareRuntimeIds(IntPtr a, IntPtr b, out int same);
        [PreserveSig] int GetRootElement(out IUIAutomationElement root);
        [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement element);
        [PreserveSig] int ElementFromPoint(POINT pt, out IUIAutomationElement element);
        [PreserveSig] int GetFocusedElement(out IUIAutomationElement element);
        [PreserveSig] int GetRootElementBuildCache(IntPtr cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int ElementFromHandleBuildCache(IntPtr hwnd, IntPtr cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int ElementFromPointBuildCache(POINT pt, IntPtr cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int GetFocusedElementBuildCache(IntPtr cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int CreateTreeWalker(IntPtr scope, out IntPtr walker);
        [PreserveSig] int get_ControlViewWalker(out IntPtr walker);
        [PreserveSig] int get_ContentViewWalker(out IntPtr walker);
        [PreserveSig] int get_RawViewWalker(out IntPtr walker);
        [PreserveSig] int get_RawViewCondition(out IntPtr cond);
        [PreserveSig] int get_ControlViewCondition(out IntPtr cond);
        [PreserveSig] int get_ContentViewCondition(out IntPtr cond);
        [PreserveSig] int CreateCacheRequest(out IntPtr request);
        [PreserveSig] int CreateTrueCondition(out IntPtr cond);
        [PreserveSig] int CreateFalseCondition(out IntPtr cond);
        [PreserveSig] int CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, out IntPtr cond);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationElement
    {
        // slot order matches SDK header IUIAutomationElement : public IUnknown
        [PreserveSig] int SetFocus();
        [PreserveSig] int GetRuntimeId(out IntPtr runtimeId);
        [PreserveSig] int FindFirst(int scope, IntPtr condition, out IUIAutomationElement found);
        [PreserveSig] int FindAll(int scope, IntPtr condition, out IntPtr found);
        [PreserveSig] int FindFirstBuildCache(int scope, IntPtr condition, IntPtr cacheRequest, out IUIAutomationElement found);
        [PreserveSig] int FindAllBuildCache(int scope, IntPtr condition, IntPtr cacheRequest, out IntPtr found);
        [PreserveSig] int BuildUpdatedCache(IntPtr cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object value);
        [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object value, int ignoreDefaultValue);
        [PreserveSig] int GetCachedPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object value);
        [PreserveSig] int GetCachedPropertyValueEx(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object value, int ignoreDefaultValue);
        [PreserveSig] int GetCurrentPatternAs(int patternId, ref Guid riid, out IntPtr pattern);
        [PreserveSig] int GetCachedPatternAs(int patternId, ref Guid riid, out IntPtr pattern);
        [PreserveSig] int GetCurrentPattern(int patternId, out IntPtr pattern);
        [PreserveSig] int GetCachedPattern(int patternId, out IntPtr pattern);
        [PreserveSig] int GetCachedParent(out IUIAutomationElement parent);
        [PreserveSig] int GetCachedChildren(out IntPtr children);
        [PreserveSig] int get_CurrentProcessId(out int pid);
        [PreserveSig] int get_CurrentControlType(out int controlType);
        [PreserveSig] int get_CurrentLocalizedControlType([MarshalAs(UnmanagedType.BStr)] out string value);
        [PreserveSig] int get_CurrentName([MarshalAs(UnmanagedType.BStr)] out string value);
        [PreserveSig] int get_CurrentAutomationId([MarshalAs(UnmanagedType.BStr)] out string value);
    }

    public static class Native
    {
        public const int UIA_BoundingRectanglePropertyId = 30001;
        public const int UIA_AutomationIdPropertyId = 30011;
        public const int TreeScope_Descendants = 4;

        public static IUIAutomation Create()
        {
            return (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e")));
        }

        // Find an element under the window by AutomationId, COM API, and read its
        // bounding rectangle via the VARIANT property path — the dedicated
        // get_CurrentBoundingRectangle returns uninitialized garbage on this
        // Insider build (26340), while GetCurrentPropertyValue works.
        public static UiaRect? FindRectByAutomationId(object uiaObj, IntPtr hwnd, string automationId)
        {
            IUIAutomation uia = (IUIAutomation)uiaObj; // cast performs QueryInterface
            IUIAutomationElement windowEl;
            int hr = uia.ElementFromHandle(hwnd, out windowEl);
            if (hr != 0) throw new COMException("ElementFromHandle failed", hr);

            IntPtr cond;
            hr = uia.CreatePropertyCondition(UIA_AutomationIdPropertyId, automationId, out cond);
            if (hr != 0) throw new COMException("CreatePropertyCondition failed", hr);

            IUIAutomationElement found;
            hr = windowEl.FindFirst(TreeScope_Descendants, cond, out found);
            if (hr != 0) throw new COMException("FindFirst failed", hr);
            if (found == null) return null;

            object value;
            hr = found.GetCurrentPropertyValue(UIA_BoundingRectanglePropertyId, out value);
            if (hr != 0) throw new COMException("GetCurrentPropertyValue(BoundingRectangle) failed", hr);

            Array arr = value as Array;
            if (arr == null || arr.Length < 4) return null;
            UiaRect rect;
            rect.Left = Convert.ToDouble(arr.GetValue(0));
            rect.Top = Convert.ToDouble(arr.GetValue(1));
            rect.Width = Convert.ToDouble(arr.GetValue(2));
            rect.Height = Convert.ToDouble(arr.GetValue(3));
            if (rect.Width <= 0 || rect.Height <= 0) return null;
            return rect;
        }
    }
}
'@

# ---------------------------------------------------------------------------
# A cached page re-shown after a window resize keeps a stale layout position,
# so every size runs against a FRESH app instance: launch, resize, then visit
# each page once — every page's first layout happens at the measured size.
# ---------------------------------------------------------------------------
$pages = @('Home', 'Built-in Keyboard', 'Power', 'Flexikey', 'Fn Key', 'External Keyboard', 'Settings')
$wa = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea

if ($SingleSize -and $SingleSize.Count -eq 2) {
    $sizes = @(@($SingleSize[0], $SingleSize[1]))
} else {
    $sizes = @(@(@(1315, 642), @(1600, 900)))
}

Add-Type -Namespace Win32 -Name Natives -MemberDefinition @"
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool MoveWindow(System.IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool ShowWindow(System.IntPtr hWnd, int nCmdShow);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool SetForegroundWindow(System.IntPtr hWnd);
"@

function Get-AppWindow {
    $proc = Get-Process -Name 'PackagedCocoa' -ErrorAction SilentlyContinue |
        Where-Object { $_.MainWindowHandle -ne 0 } |
        Select-Object -First 1
    if (-not $proc) { return $null }
    return @{ Proc = $proc; Hwnd = $proc.MainWindowHandle; Element = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle) }
}

$feedPath = Join-Path $env:LOCALAPPDATA 'ClevoKb\layout-feed.log'
$selItem = [System.Windows.Automation.SelectionItemPattern]::Pattern

# nav item name -> PageShell Title (the feed keys on the shell title)
$pageTitles = @{
    'Home'              = 'Home'
    'Built-in Keyboard'  = 'Built-in Keyboard'
    'Power'             = 'Power'
    'Flexikey'          = 'Flexikey'
    'Fn Key'            = 'Fn Key'
    'External Keyboard' = 'External Keyboard'
    'Settings'          = 'Settings'
}

function Read-Feed {
    param([string]$Page)
    $title = $pageTitles[$Page]
    if (-not (Test-Path $feedPath)) { return $null }
    # The External Keyboard page renames its shell to the connected device
    # ("Essential75 Keyboard"), so accept either shell title for it.
    $prefixes = @("PageShell[$title]")
    if ($Page -eq 'External Keyboard') { $prefixes += 'PageShell[Essential75 Keyboard]' }
    if ($Page -eq 'Built-in Keyboard') { $prefixes += 'PageShell[Built-in Keyboard Backlight]' }
    $lines = Get-Content $feedPath -ErrorAction SilentlyContinue |
        Where-Object { $p = $_; ($prefixes | Where-Object { $p.StartsWith($_) }).Count -gt 0 }
    if (-not $lines) { return $null }
    $line = $lines | Select-Object -Last 1
    $x = if ($line -match 'x=(-?[\d.]+)') { [double]$Matches[1] } else { $null }
    $y = if ($line -match 'y=(-?[\d.]+)') { [double]$Matches[1] } else { $null }
    $w = if ($line -match ' w=([\d.]+)') { [double]$Matches[1] } else { $null }
    if ($null -eq $x -or $null -eq $w) { return $null }
    return @{ X = $x; Y = $y; W = $w }
}

$results = @()
$overallPass = $true

foreach ($size in $sizes) {
    # fresh instance per size
    Get-Process -Name 'PackagedCocoa' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 800
    if (Test-Path $feedPath) { Remove-Item $feedPath -Force -ErrorAction SilentlyContinue }
    Start-Process -FilePath $exe
    Start-Sleep -Milliseconds 5000

    $app = $null
    for ($i = 0; $i -lt 20; $i++) { $app = Get-AppWindow; if ($app) { break }; Start-Sleep -Milliseconds 500 }
    if (-not $app) {
        Write-Host 'FAIL: PackagedCocoa window not found after launch.'
        exit 1
    }
    $hwnd = $app.Hwnd
    [Win32.Natives]::ShowWindow($hwnd, 9) | Out-Null
    [Win32.Natives]::SetForegroundWindow($hwnd) | Out-Null

    $w = [Math]::Min($size[0], $wa.Width - 20)
    $h = [Math]::Min($size[1], $wa.Height - 40)
    [Win32.Natives]::MoveWindow($hwnd, 40, 40, $w, $h, $true) | Out-Null
    Start-Sleep -Milliseconds 900

    Write-Host ''
    Write-Host ("== window {0} x {1}  (pid {2}) ==" -f $w, $h, $app.Proc.Id)

    $rows = @()
    foreach ($page in $pages) {
        # The external-device nav item renames itself to the connected keyboard
        # ("Essential75 Keyboard") — find it by AutomationId, the others by name.
        if ($page -eq 'External Keyboard') {
            $cond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'ExternalNavItem')
            $matches = $app.Element.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
        } else {
            $cond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, $page)
            $matches = $app.Element.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
        }
        $navItem = $null
        $rootSeen = $false
        foreach ($el in $matches) {
            $pat = $null
            if ($el.TryGetCurrentPattern($selItem, [ref]$pat)) { $navItem = $pat; break }
        }
        if (-not $navItem) {
            Write-Host ("  {0,-20} MISSING nav item" -f $page)
            $rows += [pscustomobject]@{ Page = $page; X = $null; W = $null }
            $overallPass = $false
            continue
        }

        $navItem.Select()

        # wait for the page's shell to exist in the UIA tree ...
        $rootFound = $false
        for ($i = 0; $i -lt 25; $i++) {
            Start-Sleep -Milliseconds 120
            $idCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'PageContentRoot')
            $root = $app.Element.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $idCond)
            if ($root) { $rootFound = $true; break }
        }
        if (-not $rootFound) {
            Write-Host ("  {0,-20} PageContentRoot element NOT FOUND in UIA tree" -f $page)
            $rows += [pscustomobject]@{ Page = $page; X = $null; W = $null }
            $overallPass = $false
            continue
        }

        # ... then read the geometry the shell itself published after this visit.
        # The entrance transition animates x for ~0.4 s, so wait it out and only
        # accept a value that stays identical across two reads.
        Start-Sleep -Milliseconds 800
        $geo = $null
        for ($i = 0; $i -lt 12; $i++) {
            $g1 = Read-Feed $page
            Start-Sleep -Milliseconds 350
            $g2 = Read-Feed $page
            if ($g1 -and $g2 -and $g1.W -gt 100 -and $g1.X -eq $g2.X -and $g1.W -eq $g2.W) { $geo = $g2; break }
        }
        if (-not $geo) { $geo = Read-Feed $page }
        if (-not $geo) {
            Write-Host ("  {0,-20} layout-feed entry missing" -f $page)
            $rows += [pscustomobject]@{ Page = $page; X = $null; W = $null }
            $overallPass = $false
            continue
        }

        $rows += [pscustomobject]@{ Page = $page; X = [Math]::Round($geo.X, 1); W = [Math]::Round($geo.W, 1) }
        Write-Host ("  {0,-20} X={1,8:N1}  Width={2,8:N1}  (y={3:N0})" -f $page, $geo.X, $geo.W, $geo.Y)
    }

    $xs = $rows | Where-Object { $null -ne $_.X } | ForEach-Object { $_.X }
    $ws = $rows | Where-Object { $null -ne $_.W } | ForEach-Object { $_.W }
    if ($xs.Count -ne $pages.Count) { $overallPass = $false; continue }

    $xSpread = [Math]::Round((($xs | Measure-Object -Maximum).Maximum) - (($xs | Measure-Object -Minimum).Minimum), 1)
    $wSpread = [Math]::Round((($ws | Measure-Object -Maximum).Maximum) - (($ws | Measure-Object -Minimum).Minimum), 1)
    $sizePass = ($xSpread -le 1.0) -and ($wSpread -le 1.0)
    if (-not $sizePass) { $overallPass = $false }

    Write-Host ("  spread: left {0}px  width {1}px  ->  {2}" -f $xSpread, $wSpread, $(if ($sizePass) { 'PASS' } else { 'FAIL' }))
    $results += [pscustomobject]@{
        WindowWidth = $w; WindowHeight = $h
        LeftSpread = $xSpread; WidthSpread = $wSpread
        Pass = $sizePass
        Rows = $rows
    }
}

# leave a fresh instance at the primary working size
Get-Process -Name 'PackagedCocoa' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800
Start-Process -FilePath $exe
Start-Sleep -Milliseconds 4000
$app = Get-AppWindow
if ($app) { [Win32.Natives]::MoveWindow($app.Hwnd, 111, 104, 1315, 642, $true) | Out-Null }

$toolDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$results | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $toolDir 'align-result.json') -Encoding UTF8

Write-Host ''
if ($overallPass) {
    Write-Host 'RESULT: PASS - every page content root shares the same left edge and width.'
    exit 0
} else {
    Write-Host 'RESULT: FAIL - page content edges diverge; see the table above.'
    exit 1
}
