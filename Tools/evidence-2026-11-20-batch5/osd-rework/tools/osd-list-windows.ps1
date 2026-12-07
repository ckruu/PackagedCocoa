param([int]$ProcId = 0)
# Lists the top-level windows of a process: handle, class, visibility, rect.
if (-not $ProcId) { $ProcId = (Get-Process -Name 'PackagedCocoa' | Select-Object -First 1).Id }
Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices; using System.Text;
public static class WinList {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int n);
  [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  public static string List(uint pid) {
    var o = new StringBuilder();
    EnumWindows((h, l) => {
      uint x; GetWindowThreadProcessId(h, out x);
      if (x == pid) {
        RECT r; GetWindowRect(h, out r);
        var c = new StringBuilder(128); GetClassName(h, c, 128);
        var t = new StringBuilder(128); GetWindowText(h, t, 128);
        o.AppendFormat("0x{0:X} vis={1} {2}x{3} at {4},{5} class={6} title='{7}' owner={8}\n", (long)h, IsWindowVisible(h), r.Right - r.Left, r.Bottom - r.Top, r.Left, r.Top, c, t, (long)GetWindow(h, 4));
      }
      return true; }, IntPtr.Zero);
    return o.ToString();
  }
}
"@
"pid=$ProcId"
[WinList]::List([uint32]$ProcId)
