param([string]$Service, [int]$ObserveSeconds = 10)
# Live stop-test for one OEM service: snapshot -> stop (elevated) -> observe ->
# restart (elevated) -> verify. Everything is restored; results go to stdout
# and the evidence folder.
$ErrorActionPreference = "Continue"
$out = New-Object System.Collections.Generic.List[string]
function Say($t) { $out.Add($t); Write-Host $t }
function Snap {
    param([string]$tag)
    $svc = Get-Service $Service -ErrorAction SilentlyContinue
    $cim = Get-CimInstance Win32_Service -Filter ("Name='" + $Service + "'") -ErrorAction SilentlyContinue
    $fnkey = Get-Process FnKey -ErrorAction SilentlyContinue | Select-Object -First 1
    $helper = Get-Process KBInsydeColours -ErrorAction SilentlyContinue | Select-Object -First 1
    $counts = @{}
    foreach ($log in @("OutLog", "PowerBiosServerLog")) {
        try { $counts[$log] = (Get-WinEvent -LogName $log -MaxEvents 1 -ErrorAction SilentlyContinue).RecordId } catch { $counts[$log] = -1 }
        if (-not $counts.ContainsKey($log) -or $null -eq $counts[$log]) { $counts[$log] = -1 }
    }
    Say ("[{0}] service={1} startMode={2} pid={3} FnKey={4} helper={5} lastEventId OutLog={6} PowerBios={7}" -f `
        $tag, $svc.Status, $cim.StartMode, $cim.ProcessId, $(if ($fnkey) { $fnkey.Id } else { "dead" }), `
        $(if ($helper) { $helper.Id } else { "dead" }), $counts["OutLog"], $counts["PowerBiosServerLog"])
}
$stamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
Say ("=== stop-test {0} @ {1} ===" -f $Service, $stamp)
Snap "before"

Say ("stopping (elevated)...")
Start-Process powershell -Verb RunAs -Wait -WindowStyle Hidden -ArgumentList "-NoProfile -Command sc.exe stop $Service"
Start-Sleep -Seconds 3
Snap "stopped+3s"
Start-Sleep -Seconds $ObserveSeconds
Snap ("stopped+{0}s" -f ($ObserveSeconds + 3))

# What changed while stopped: new event log entries? new processes?
$evt = Get-WinEvent -LogName "PowerBiosServerLog" -MaxEvents 3 -ErrorAction SilentlyContinue
foreach ($e in $evt) { Say ("  PowerBios recent: " + $e.TimeCreated.ToString("HH:mm:ss.fff") + " " + $e.Message.Substring(0, [Math]::Min(140, $e.Message.Length))) }

Say "restarting (elevated)..."
Start-Process powershell -Verb RunAs -Wait -WindowStyle Hidden -ArgumentList "-NoProfile -Command sc.exe start $Service"
Start-Sleep -Seconds 3
Snap "restarted+3s"

$dir = "D:\Abima's User Folder\Desktop\Stuff\Home\Clevo Control Center\PackagedCocoa\Test\Build\Tools\evidence-2026-11-20-batch5"
$out | Set-Content (Join-Path $dir ("oem-stoptest-" + $Service + ".txt"))
Write-Host ("saved to evidence folder")
