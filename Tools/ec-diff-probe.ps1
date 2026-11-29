param(
    [int]$DurationSec = 360
)
# EC-buffer diff probe: snapshots the InsydeDCHU read surface every 250 ms and
# logs EVERY changed byte with a timestamp, alongside OutLog Arg001 press
# anchors. Termination = fixed duration ONLY (or the sentinel file
# %TEMP%\hk-done appearing) -- never an activity assumption, so multi-press
# windows cannot be cut short.
$ErrorActionPreference = "Continue"
$dir = "D:\Abima's User Folder\Desktop\Stuff\Home\Clevo Control Center\PackagedCocoa\Test\Build\Tools\evidence-2026-11-20-batch5\oem-hotkey"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$outFile = Join-Path $dir "ec-diff.txt"
function Say($t) {
    # Flush per line: a native AV in a DLL call kills the process silently --
    # only a per-line write survives to show the last successful step.
    Add-Content -Path $outFile -Value $t -ErrorAction SilentlyContinue
    Write-Host $t
}

$dllPath = "C:\Users\caake\AppData\Local\ClevoKb\gpu\InsydeDCHU.dll"
if (-not (Test-Path $dllPath)) { Say "FATAL: staged InsydeDCHU.dll missing"; exit 2 }

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class Dchu {
  [DllImport("C:/Users/caake/AppData/Local/ClevoKb/gpu/InsydeDCHU.dll", CallingConvention = CallingConvention.StdCall)]
  public static extern uint GetDCHU_Data_Buffer(uint command, byte[] buffer, uint length);
  [DllImport("C:/Users/caake/AppData/Local/ClevoKb/gpu/InsydeDCHU.dll", CallingConvention = CallingConvention.StdCall)]
  public static extern uint GetDCHU_Data_Integer(uint command);
  [DllImport("C:/Users/caake/AppData/Local/ClevoKb/gpu/InsydeDCHU.dll", CallingConvention = CallingConvention.StdCall)]
  public static extern uint ReadAppSettings(uint page, uint offset, uint length, byte[] buffer);
}
"@

# ---- the read surface -------------------------------------------------------
# cmd 103 block: 8 bytes (only [0] calibrated; 1-2,4-7 unknown = hotkey candidates).
# AppSettings pages 1-7 x 32 bytes: the persistent state area (profile byte etc).
# GetDCHU_Data_Integer for GET-ish commands: camera(34)/radio(19)/charging(119).
function ReadSurface {
    $snap = New-Object System.Collections.Generic.List[string]
    $b103 = New-Object byte[] 8
    $r = [Dchu]::GetDCHU_Data_Buffer(103, $b103, 8)
    $snap.Add(("103b:" + (($b103 | ForEach-Object { $_.ToString("x2") }) -join "")))
    for ($page = 1; $page -le 7; $page++) {
        $buf = New-Object byte[] 32
        $r = [Dchu]::ReadAppSettings($page, 0, 32, $buf)
        $snap.Add(("AS" + $page + ":" + (($buf | ForEach-Object { $_.ToString("x2") }) -join "")))
    }
    foreach ($cmd in @(19, 34, 119)) {
        try {
            $v = [Dchu]::GetDCHU_Data_Integer($cmd)
            $snap.Add(("INT" + $cmd + ":" + $v.ToString("x8")))
        } catch { $snap.Add(("INT" + $cmd + ":ERR")) }
    }
    return $snap
}

# ---- baseline ---------------------------------------------------------------
Say ("=== EC diff probe @ {0} (duration {1}s) ===" -f (Get-Date -Format "HH:mm:ss"), $DurationSec)
$prev = ReadSurface
Say ("surface: " + ($prev -join " | "))

$idOut = (Get-WinEvent -LogName "OutLog" -MaxEvents 1 -ErrorAction SilentlyContinue).RecordId
Say ("baseline OutLog id=$idOut")
Say ">>> PRESS HOTKEYS NOW (3x each with pauses). Ends at fixed duration or sentinel file. <<<"

$sentinel = Join-Path $env:TEMP "hk-done"
if (Test-Path $sentinel) { Remove-Item $sentinel -Force }

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$changeCount = 0
while ($sw.Elapsed.TotalSeconds -lt $DurationSec) {
    if (Test-Path $sentinel) { Say "sentinel file seen -- ending early"; break }

    # OutLog press anchors
    $e = Get-WinEvent -LogName "OutLog" -MaxEvents 5 -ErrorAction SilentlyContinue | Where-Object { $_.RecordId -gt $idOut }
    if ($e) {
        foreach ($x in ($e | Sort-Object RecordId)) {
            Say ("[" + $x.TimeCreated.ToString("HH:mm:ss.fff") + "] PRESS-ANCHOR " + $x.Message.Substring(0, [Math]::Min(60, $x.Message.Length)))
        }
        $idOut = ($e | Measure-Object -Property RecordId -Maximum).Maximum
    }

    # EC surface diff
    $cur = ReadSurface
    for ($i = 0; $i -lt [Math]::Max($cur.Count, $prev.Count); $i++) {
        if ($i -ge $prev.Count -or $i -ge $cur.Count) { break }
        if ($cur[$i] -ne $prev[$i]) {
            $changeCount++
            # byte-level diff for the changed entry
            $p = $prev[$i].Split(":")[1]; $c = $cur[$i].Split(":")[1]
            $diffs = @()
            for ($j = 0; $j -lt [Math]::Min($p.Length, $c.Length); $j += 2) {
                if ($p.Substring($j, 2) -ne $c.Substring($j, 2)) {
                    $diffs += ("off" + ($j / 2) + ": " + $p.Substring($j, 2) + "->" + $c.Substring($j, 2))
                }
            }
            Say ("[" + (Get-Date).ToString("HH:mm:ss.fff") + "] CHANGE " + $cur[$i].Split(":")[0] + "  " + ($diffs -join "  "))
        }
    }
    $prev = $cur
    Start-Sleep -Milliseconds 250
}

Say ("=== probe end: {0} surface changes logged ===" -f $changeCount)
Write-Host ("saved: " + $outFile)
