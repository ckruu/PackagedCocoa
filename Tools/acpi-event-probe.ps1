param([string]$ClassName = "AcpiTest_EventULong", [int]$WindowSec = 90)
# Listens for a single WMI event class (default: the generic ACPI notify
# surface) and dumps EVERY property of every fired event, with OutLog Arg001
# anchors alongside. Fixed-duration termination.
$ErrorActionPreference = "Continue"
$dir = "D:\Abima's User Folder\Desktop\Stuff\Home\Clevo Control Center\PackagedCocoa\Test\Build\Tools\evidence-2026-11-20-batch5\oem-hotkey"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$outFile = Join-Path $dir ("acpi-event-" + $ClassName + ".txt")
function Say($t) { Add-Content -Path $outFile -Value $t -ErrorAction SilentlyContinue; Write-Host $t }

Say ("=== ACPI event probe: {0} @ {1} (window {2}s) ===" -f $ClassName, (Get-Date -Format "HH:mm:ss"), $WindowSec)

$idOut = (Get-WinEvent -LogName "OutLog" -MaxEvents 1 -ErrorAction SilentlyContinue).RecordId
$watcher = New-Object System.Management.ManagementEventWatcher("root\wmi", "SELECT * FROM $ClassName")
$watcher.Options.Timeout = [System.TimeSpan]::FromMilliseconds(150)
Say "listener armed"
Say ">>> PRESS THE HOTKEY A FEW TIMES NOW <<<"

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$count = 0
$lastActivity = $null
$anyEvent = $false
while ($sw.Elapsed.TotalSeconds -lt $WindowSec) {
    $ne = $null
    try { $ne = $watcher.WaitForNextEvent() } catch { }
    if ($ne) {
        $count++
        $anyEvent = $true
        $props = ($ne.Properties | ForEach-Object { $_.Name + "=" + $_.Value }) -join "  "
        Say ("[" + (Get-Date).ToString("HH:mm:ss.fff") + "] EVENT #$count  " + $props)
        $lastActivity = Get-Date
    }

    $e = Get-WinEvent -LogName "OutLog" -MaxEvents 5 -ErrorAction SilentlyContinue | Where-Object { $_.RecordId -gt $idOut -and $_.Message -match "Arg001" }
    if ($e) {
        foreach ($x in ($e | Sort-Object RecordId)) {
            Say ("  ANCHOR " + $x.TimeCreated.ToString("HH:mm:ss.fff") + " " + $x.Message.Substring(0, [Math]::Min(40, $x.Message.Length)))
        }
        $idOut = ($e | Measure-Object -Property RecordId -Maximum).Maximum
        $lastActivity = Get-Date
    }

    if ($anyEvent -and $lastActivity -and ((Get-Date) - $lastActivity).TotalSeconds -ge 3) { break }
    Start-Sleep -Milliseconds 100
}
$watcher.Stop()
Say ("=== probe end: $count events ===")
