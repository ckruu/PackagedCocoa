param([string]$Tag = 'auto', [int]$Seconds = 20, [switch]$Burst, [int]$Max = 1, [switch]$Trace)
# Watches gui.log for "osd: show" lines. For each show: a screen capture of
# the pill at rest (~480 ms after the show line) and, with -Burst, frame
# series of the entrance and the exit. Screen captures use BitBlt with
# CAPTUREBLT so layered (None) content is included.
$ErrorActionPreference = 'Continue'
$out = "$env:TEMP\osd-evidence"
New-Item -ItemType Directory -Force -Path $out | Out-Null
$log = Join-Path $out "watch-$Tag.txt"
Set-Content -Path $log -Value ''
function Out($t) { Add-Content -Path $log -Value ((Get-Date).ToString('HH:mm:ss.fff') + '  ' + $t) }
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices;
public static class Cap {
  [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
  [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
  [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, uint rop);
  [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
  [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int n);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  public static string Small(uint pid) {
    var sb = new System.Text.StringBuilder();
    EnumWindows((h, l) => {
      uint x; GetWindowThreadProcessId(h, out x);
      if (x == pid) {
        RECT r; GetWindowRect(h, out r);
        int w = r.Right - r.Left, hh = r.Bottom - r.Top;
        if (w > 0 && hh > 0 && hh < 400 && w < 900) {
          var c = new System.Text.StringBuilder(96); GetClassName(h, c, 96);
          sb.Append(c.ToString()).Append(IsWindowVisible(h) ? ":vis:" : ":hid:").Append(r.Left).Append(',').Append(r.Top).Append(' ').Append(w).Append('x').Append(hh).Append(" | ");
        }
      }
      return true; }, IntPtr.Zero);
    return sb.ToString();
  }
}
"@
function Grab([int]$x, [int]$y, [int]$w, [int]$h) {
  $bmp = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $hdc = $g.GetHdc(); $sdc = [Cap]::GetDC([IntPtr]::Zero)
  [Cap]::BitBlt($hdc, 0, 0, $w, $h, $sdc, $x, $y, 0x40CC0020) | Out-Null
  [Cap]::ReleaseDC([IntPtr]::Zero, $sdc) | Out-Null; $g.ReleaseHdc($hdc); $g.Dispose()
  return $bmp
}
function WaitMs([double]$until, $sw) { while ($sw.Elapsed.TotalMilliseconds -lt $until) { [System.Threading.Thread]::Sleep(1) } }

[Cap]::timeBeginPeriod(1) | Out-Null
$warm = Grab 0 0 64 64; $warm.Dispose()   # first GDI+ capture is slow: do it before anything is timed
$guiPid = [uint32](Get-Process -Name 'PackagedCocoa' | Select-Object -First 1).Id
$guiLog = Join-Path $env:LOCALAPPDATA 'ClevoKb\gui.log'
$pos = (Get-Item $guiLog).Length
$end = (Get-Date).AddSeconds($Seconds)
$count = 0
Out ("watching gui.log for $Seconds s (burst=" + $Burst + ")")
while ((Get-Date) -lt $end -and $count -lt $Max) {
  $len = (Get-Item $guiLog).Length
  if ($len -le $pos) { [System.Threading.Thread]::Sleep(4); continue }
  $fs = [System.IO.File]::Open($guiLog, 'Open', 'Read', 'ReadWrite'); $fs.Seek($pos, 'Begin') | Out-Null
  $sr = New-Object System.IO.StreamReader($fs); $new = $sr.ReadToEnd(); $sr.Close(); $fs.Close()
  $pos = $len
  foreach ($line in ($new -split "`n")) {
    $line = $line.Trim()
    if ($line -notmatch 'osd: ') { continue }
    if ($line -notmatch 'osd: show .*?mode=(\w+) size=(\d+)x(\d+) at (-?\d+),(-?\d+) start=(-?\d+) anim=(\w+)') { Out ("log: " + $line); continue }
    if ($count -ge $Max) { break }
    $mode = $Matches[1]; $w = [int]$Matches[2]; $h = [int]$Matches[3]; $px = [int]$Matches[4]; $py = [int]$Matches[5]; $anim = $Matches[7]
    $count++
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $dir = Join-Path $out ("burst-" + $Tag + "-" + $count)
    $frames = New-Object System.Collections.ArrayList
    $bx = 0; $by = 0; $bw = 0; $bh = 0
    if ($Burst) {
      # Region around the pill, wide enough for the slide and the taskbar edge below it.
      $bx = [Math]::Max(0, $px - 220); $by = [Math]::Max(0, $py - 92); $bw = [Math]::Min(1920 - $bx, $w + 440); $bh = [Math]::Min(1080 - $by, $h + 92 + 70)
      # Entrance window.
      $next = 0.0; $lastTrace = ''
      while ($sw.Elapsed.TotalMilliseconds -lt 560) {
        $t = $sw.Elapsed.TotalMilliseconds
        if ($t -ge $next) { $null = $frames.Add(@($t, (Grab $bx $by $bw $bh))); $next = $t + 8 }
        if ($Trace) {
          $tr = [Cap]::Small($guiPid)
          if ($tr -ne $lastTrace) { Out ("  windows +" + [int]$t + " ms: " + $tr); $lastTrace = $tr }
        }
        [System.Threading.Thread]::Sleep(0)
      }
    }
    Out ("show #" + $count + ": mode=$mode size=${w}x${h} at ${px},${py} anim=$anim")
    if ($Burst) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    # Rest capture: tight crop with margins (the pill holds until ~2.3 s after the show).
    WaitMs 600 $sw
    $cx = [Math]::Max(0, $px - 70); $cy = [Math]::Max(0, $py - 50)
    $cwd = [Math]::Min(1920 - $cx, $w + 140); $chd = [Math]::Min(1080 - $cy, $h + 50 + 62)
    $rest = Grab $cx $cy $cwd $chd
    $path = Join-Path $out ("pill-" + $Tag + "-" + $count + ".png")
    $rest.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); $rest.Dispose()
    Out ("  rest capture: " + (Split-Path $path -Leaf) + "  crop " + $cx + "," + $cy + " " + $cwd + "x" + $chd + "  at +" + [int]$sw.Elapsed.TotalMilliseconds + " ms")
    if ($Burst) {
      # Exit window: the 2000 ms hold counts from the show line, the exit follows at once.
      WaitMs 1800 $sw
      while ($sw.Elapsed.TotalMilliseconds -lt 2350) {
        $t = $sw.Elapsed.TotalMilliseconds
        if ($t -ge $next -or $t -ge 1800) { $null = $frames.Add(@($t, (Grab $bx $by $bw $bh))); $next = $t + 8 }
        [System.Threading.Thread]::Sleep(0)
      }
      $csv = New-Object System.Text.StringBuilder
      $i = 0
      foreach ($f in $frames) {
        $p2 = Join-Path $dir ("{0:D4}-{1}.bmp" -f $i, [int][Math]::Floor($f[0]))
        $f[1].Save($p2, [System.Drawing.Imaging.ImageFormat]::Bmp); $f[1].Dispose()
        $null = $csv.AppendLine(("{0},{1:F1}" -f $i, $f[0]))
        $i++
      }
      [System.IO.File]::WriteAllText((Join-Path $dir 'frames.csv'), $csv.ToString())
      Out ("  burst frames: " + $i + " in " + (Split-Path $dir -Leaf) + "  (region " + $bx + "," + $by + " " + $bw + "x" + $bh + ")")
    }
  }
}
[Cap]::timeEndPeriod(1) | Out-Null
Out ("shows captured: " + $count)
Out 'DONE'
