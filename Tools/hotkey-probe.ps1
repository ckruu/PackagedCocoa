param(
    [Parameter(Mandatory = $true)][string]$Name,
    [int]$WindowSec = 60,
    [double]$TailSec = 3.5,
    [switch]$Fan
)
function FanState([string]$tag) {
    if (-not $Fan) { return }
    try {
        $i = Get-WmiObject -Namespace root\WMI -Class CLEVO_GET -ErrorAction Stop
        $r1 = $i.Fan1Info(); $r2 = $i.Fan2Info()
        Say ("  [{0}] Fan1Info Data={1} (rpm={2} duty={3})  Fan2Info Data={4}" -f `
            $tag, $r1.Data, ($r1.Data -band 0xFFFF), (($r1.Data -shr 16) -band 0xFFFF), $r2.Data)
    } catch { Say ("  [$tag] fan readback failed: " + $_.Exception.Message) }
}
# Live CLEVO_EVENT probe for ONE hotkey press session (elevated required to
# subscribe to root/WMI event classes). Arms the listener, waits for the first
# event (or the window to elapse), captures every fired event's ULong data code,
# the OutLog/PowerBiosServerLog deltas, EC brightness/profile state from
# runtime.ini, and a rapid screenshot burst to catch the OSD overlay.
$ErrorActionPreference = "Continue"
$dir = "D:\Abima's User Folder\Desktop\Stuff\Home\Clevo Control Center\PackagedCocoa\Test\Build\Tools\evidence-2026-11-20-batch5\oem-hotkey"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$out = New-Object System.Collections.Generic.List[string]
function Say($t) { $out.Add($t); Write-Host $t }

Add-Type -AssemblyName System.Drawing
Add-Type -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool SetProcessDPIAware();
'@ -Name ZHK -Namespace ZHK
[ZHK.ZHK]::SetProcessDPIAware() | Out-Null
function Snap([string]$tag) {
    try {
        $b = New-Object System.Drawing.Bitmap 1920, 1080
        $g = [System.Drawing.Graphics]::FromImage($b)
        $g.CopyFromScreen(0, 0, 0, 0, $b.Size)
        $g.Dispose()
        $b.Save((Join-Path $dir ($Name + "-" + $tag + ".png")), [System.Drawing.Imaging.ImageFormat]::Png)
        $b.Dispose()
        Say ("  screenshot saved: " + $Name + "-" + $tag + ".png")
    } catch { Say ("  screenshot failed: " + $_.Exception.Message) }
}
function ReadRuntime([string]$tag) {
    try {
        $text = Get-Content "C:\Users\caake\AppData\Local\ClevoKb\runtime.ini" -ErrorAction SilentlyContinue
        $bright = ($text | Where-Object { $_ -match "^Brightness=" }) -join " "
        $level = ($text | Where-Object { $_ -match "^Level=" }) -join " "
        $ec = ($text | Where-Object { $_ -match "^EcBrightness=" }) -join " "
        $enabled = ($text | Where-Object { $_ -match "^Enabled=" }) -join " "
        Say ("  [{0}] runtime.ini: {1} | {2} | {3} | {4}" -f $tag, $bright, $level, $ec, $enabled)
    } catch { Say ("  [$tag] runtime.ini read failed") }
}
function LogId([string]$log) {
    $e = Get-WinEvent -LogName $log -MaxEvents 1 -ErrorAction SilentlyContinue
    if ($e) { return $e.RecordId } else { return -1 }
}
function LogTail([string]$log, [int]$afterId) {
    $e = Get-WinEvent -LogName $log -MaxEvents 30 -ErrorAction SilentlyContinue | Where-Object { $_.RecordId -gt $afterId }
    foreach ($x in $e) {
        Say ("  [" + $log + " +" + $x.RecordId + "] " + $x.TimeCreated.ToString("HH:mm:ss.fff") + " " + $x.Message.Substring(0, [Math]::Min(150, $x.Message.Length)))
    }
}

# ---- baseline -------------------------------------------------------------
Say ("=== hotkey probe: {0} @ {1} ===" -f $Name, (Get-Date -Format "HH:mm:ss.fff"))
$idOutBefore = LogId "OutLog"
$idPbBefore = LogId "PowerBiosServerLog"
Say ("baseline OutLog id=$idOutBefore  PowerBios id=$idPbBefore")
ReadRuntime "before"
FanState "before"

# ---- arm ------------------------------------------------------------------
# Trigger on OutLog Arg001 activity (per-press observable from DCHUService),
# with the CLEVO_EVENT watcher checked alongside (it has caught nothing in 3
# sessions — recorded as a negative result, not an assumption).
$watcher = New-Object System.Management.ManagementEventWatcher("root\wmi", "SELECT * FROM CLEVO_EVENT")
$watcher.Options.Timeout = [System.TimeSpan]::FromMilliseconds(120)
Say "listener armed: OutLog trigger + CLEVO_EVENT watcher"
Say ">>> PRESS THE HOTKEY ONCE NOW <<<"

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$fired = @()
$osdShotsTaken = 0
$lastActivity = $null
while ($sw.Elapsed.TotalSeconds -lt $WindowSec) {
    $ne = $null
    try { $ne = $watcher.WaitForNextEvent() } catch { }
    if ($ne) {
        $ts = (Get-Date).ToString("HH:mm:ss.fff")
        $code = [uint32]$ne.Properties["ULong"].Value
        Say ("  EVENT @{0}: CLEVO_EVENT ULong=0x{1:X8} ({2})" -f $ts, $code, $code)
        $fired += ,@($ts, $code)
    }

    # OutLog activity check — trigger ONLY on hotkey-relevant entries
    # (Arg001 dispatch codes / ShowOSD) so unrelated noise does not fire it.
    $e = Get-WinEvent -LogName "OutLog" -MaxEvents 5 -ErrorAction SilentlyContinue | Where-Object { $_.RecordId -gt $idOutBefore }
    if ($e) {
        $relevant = $e | Where-Object { $_.Message -match "Arg001|ShowOSD" }
        foreach ($x in ($e | Sort-Object RecordId)) {
            Say ("  [OutLog +" + $x.RecordId + "] " + $x.TimeCreated.ToString("HH:mm:ss.fff") + " " + $x.Message.Substring(0, [Math]::Min(130, $x.Message.Length)))
        }
        $idOutBefore = ($e | Measure-Object -Property RecordId -Maximum).Maximum
        if ($relevant) {
            $lastActivity = Get-Date
            if ($osdShotsTaken -eq 0) {
                Snap "osd-0"
                Start-Sleep -Milliseconds 300
                Snap "osd-1"
                Start-Sleep -Milliseconds 600
                Snap "osd-2"
                Start-Sleep -Milliseconds 1200
                Snap "osd-3"
                $osdShotsTaken = 4
            }
        }
    }

    # End TailSec after the last OutLog activity (single-press sessions).
    if ($lastActivity -and ((Get-Date) - $lastActivity).TotalSeconds -ge $TailSec) {
        break
    }
    Start-Sleep -Milliseconds 250
}
$watcher.Stop()

# ---- collect ---------------------------------------------------------------
ReadRuntime "after"
FanState "after"
LogTail "OutLog" $idOutBefore
LogTail "PowerBiosServerLog" $idPbBefore

Unregister-Event -SourceIdentifier HKProbe -ErrorAction SilentlyContinue
Say ("summary: {0} CLEVO_EVENT(s) fired: " -f $fired.Count + (($fired | ForEach-Object { "0x{0:X8}@{1}" -f $_[1], $_[0] }) -join ", "))
Say "=== probe end ==="
$out | Set-Content (Join-Path $dir ($Name + ".txt"))
Write-Host ("saved: " + (Join-Path $dir ($Name + ".txt")))
