param([int]$From = 0, [int]$To = 130)
# Reads each command id once with a flush after every read; the last flushed
# line before a process death identifies the killer command.
$ErrorActionPreference = "Continue"
$outFile = "C:\Users\caake\AppData\Local\Temp\ec-av-" + $From + ".txt"
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class DchuF {
  [DllImport("C:/Users/caake/AppData/Local/ClevoKb/gpu/InsydeDCHU.dll", CallingConvention = CallingConvention.StdCall)]
  public static extern uint GetDCHU_Data_Buffer(uint command, byte[] buffer, uint length);
}
"@
function Flush($t) { Add-Content -Path $outFile -Value $t -ErrorAction SilentlyContinue }
Flush ("start " + $From + "-" + $To)
for ($cmd = $From; $cmd -le $To; $cmd++) {
    $b = New-Object byte[] 16
    $r = [DchuF]::GetDCHU_Data_Buffer([uint32]$cmd, $b, 16)
    Flush ("cmd $cmd r=$r bytes=" + (($b | ForEach-Object { $_.ToString("x2") }) -join ""))
}
Flush ("done $From-$To survived")
