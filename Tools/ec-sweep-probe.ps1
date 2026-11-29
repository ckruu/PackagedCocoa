param([int]$DurationSec = 360)
# Full-command EC sweep: reads GetDCHU_Data_Buffer for EVERY command id 0..130
# each tick and logs byte diffs, correlating with user press groups announced
# by wall-clock markers. FnKey + CCDCHUService must be STOPPED so nothing else
# competes for clear-on-read notification latches. Fixed-duration termination
# (+ %TEMP%\hk-done sentinel). Restore both services after the session.
$ErrorActionPreference = "Continue"
$dir = "D:\Abima's User Folder\Desktop\Stuff\Home\Clevo Control Center\PackagedCocoa\Test\Build\Tools\evidence-2026-11-20-batch5\oem-hotkey"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$outFile = Join-Path $dir "ec-sweep.txt"
function Say($t) { Add-Content -Path $outFile -Value $t -ErrorAction SilentlyContinue; Write-Host $t }

$dllPath = "C:\Users\caake\AppData\Local\ClevoKb\gpu\InsydeDCHU.dll"
if (-not (Test-Path $dllPath)) { Say "FATAL: staged InsydeDCHU.dll missing"; exit 2 }

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class DchuS {
  [DllImport("C:/Users/caake/AppData/Local/ClevoKb/gpu/InsydeDCHU.dll", CallingConvention = CallingConvention.StdCall)]
  public static extern uint GetDCHU_Data_Buffer(uint command, byte[] buffer, uint length);
}
"@

$cmds = 0..130
function ReadAll {
    # returns a string[] snapshot: "cmd:hex" per command (empty-string entries for failed reads)
    $snap = New-Object string[] ($cmds.Count)
    for ($i = 0; $i -lt $cmds.Count; $i++) {
        $b = New-Object byte[] 16
        try {
            $r = [DchuS]::GetDCHU_Data_Buffer([uint32]$cmds[$i], $b, 16)
            $snap[$i] = ("{0:x2}" -f $r) + ":" + (($b | ForEach-Object { $_.ToString("x2") }) -join "")
        } catch {
            $snap[$i] = "ERR"
        }
    }
    return $snap
}

Say ("=== EC full-command sweep @ {0} (duration {1}s, {2} commands/tick) ===" -f (Get-Date -Format "HH:mm:ss"), $DurationSec, $cmds.Count)
$prev = ReadAll
$nonErr = ($prev | Where-Object { $_ -and $_ -ne "ERR" }).Count
Say ("initial non-error commands: $nonErr / " + $cmds.Count)

$sentinel = Join-Path $env:TEMP "hk-done"
if (Test-Path $sentinel) { Remove-Item $sentinel -Force }

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$changes = 0
while ($sw.Elapsed.TotalSeconds -lt $DurationSec) {
    if (Test-Path $sentinel) { Say "sentinel seen - ending early"; break }
    $cur = ReadAll
    $ts = (Get-Date).ToString("HH:mm:ss.fff")
    for ($i = 0; $i -lt $cmds.Count; $i++) {
        if ($cur[$i] -eq "ERR") { continue }
        if ($prev[$i] -ne $cur[$i]) {
            $changes++
            # byte-level diff
            $p = $prev[$i].Split(":")[1]; $c = $cur[$i].Split(":")[1]
            $diffs = @()
            for ($j = 0; $j -lt [Math]::Min($p.Length, $c.Length); $j += 2) {
                if ($p.Substring($j, 2) -ne $c.Substring($j, 2)) {
                    $diffs += ("off" + ($j / 2) + ": " + $p.Substring($j, 2) + "->" + $c.Substring($j, 2))
                }
            }
            Say ("[$ts] CMD" + $cmds[$i] + "  " + ($diffs -join "  "))
        }
    }
    $prev = $cur
    Start-Sleep -Milliseconds 200
}
Say ("=== sweep end: $changes command-buffer changes logged ===")
