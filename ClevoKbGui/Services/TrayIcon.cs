using System.IO;
using System.Runtime.InteropServices;

namespace ClevoKbGui.Services;

/// <summary>
/// System tray icon (Win32 Shell_NotifyIcon). Left clicks raise
/// LeftClickRequested to toggle the flyout. A double-click arrives as
/// WM_LBUTTONUP, WM_LBUTTONDBLCLK, WM_LBUTTONUP: the first UP toggles and the
/// DBLCLK/UP pair of the second click is swallowed so one gesture is one
/// toggle. Right click raises RightClickRequested with the screen cursor
/// position for the context menu.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_TRAYICON = 0x0400 + 1;          // WM_USER + 1
    private const int NIM_ADD = 0x0;
    private const int NIM_MODIFY = 0x1;
    private const int NIM_DELETE = 0x2;
    private const int NIF_MESSAGE = 0x1;
    private const int NIF_ICON = 0x2;
    private const int NIF_TIP = 0x4;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private WndProcDelegate? _wndProc;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private uint _taskbarCreatedMsg;
    private bool _created;
    private bool _swallowNextUp;
    private string _tooltip = "PackagedCocoa";

    /// <summary>Raised on any left click (toggle the flyout).</summary>
    public event Action? LeftClickRequested;

    /// <summary>Raised on right click with the cursor position (context menu).</summary>
    public event Action<int, int>? RightClickRequested;

    public bool Ready { get; private set; }

    public void Create()
    {
        try
        {
            _wndProc = WndProc;
            _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

            var cls = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                lpszClassName = "ClevoKbTrayWindow",
                hInstance = GetModuleHandleW(null),
            };
            if (RegisterClassExW(ref cls) == 0)
            {
                return;
            }

            // Message-only window; it receives the tray callback messages.
            _hwnd = CreateWindowExW(0, "ClevoKbTrayWindow", "ClevoKbTray", 0, 0, 0, 0, 0,
                new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            _hIcon = LoadTrayIcon();

            var data = new NOTIFYICONDATAW
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_TRAYICON,
                hIcon = _hIcon,
                szTip = _tooltip,
            };

            _created = Shell_NotifyIconW(NIM_ADD, ref data);
            Ready = _created;
            if (!_created)
            {
                App.Log("TrayIcon: Shell_NotifyIcon(NIM_ADD) failed");
            }
        }
        catch (Exception ex)
        {
            App.Log("TrayIcon create FAILED: " + ex.Message);
        }
    }

    public void SetHelperState(bool running, int pid)
    {
        // Kept for API compatibility; the flyout polls HelperProcess directly.
    }

    public void SetTooltip(string tooltip)
    {
        // szTip is a 128-char buffer (127 chars + NUL); newlines separate lines.
        var text = string.IsNullOrWhiteSpace(tooltip) ? "PackagedCocoa" : tooltip.TrimEnd('\n', '\r');
        if (text.Length > 127)
        {
            text = text[..127];
        }

        // Callers poll (2 s status tick + state/helper events); only notify the
        // shell when the text actually changed so NIM_MODIFY is not spammed.
        if (text == _tooltip)
        {
            return;
        }

        _tooltip = text;
        if (!_created)
        {
            return;
        }

        var data = new NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_TIP,
            szTip = text,
        };
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    /// <summary>
    /// The tray icon's current screen rect via Shell_NotifyIconGetRect — the
    /// anchor source for the flyout (item 3: position from the icon, never
    /// from the cursor). Returns false when the icon is parked in the taskbar
    /// overflow (the shell reports E_FAIL for hidden icons; callers fall back
    /// to a cursor-derived anchor, once per open).
    /// </summary>
    public bool TryGetScreenRect(out int left, out int top, out int right, out int bottom)
    {
        left = top = right = bottom = 0;
        if (!_created || _hwnd == IntPtr.Zero)
        {
            return false;
        }

        var identifier = new NOTIFYICONIDENTIFIER
        {
            cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = _hwnd,
            uID = 1,
            guidItem = Guid.Empty,
        };
        var hr = Shell_NotifyIconGetRect(ref identifier, out var rect);
        if (hr != 0)
        {
            return false;
        }

        left = rect.Left;
        top = rect.Top;
        right = rect.Right;
        bottom = rect.Bottom;
        return true;
    }

    public void Dispose()
    {
        if (_created && _hwnd != IntPtr.Zero)
        {
            var data = new NOTIFYICONDATAW
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1,
            };
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _created = false;
        }

        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == (uint)WM_TRAYICON)
        {
            var mouseMsg = (int)lParam & 0xFFFF;
            if (mouseMsg == WM_LBUTTONDBLCLK)
            {
                // Second click of a double-click: the first UP already toggled.
                _swallowNextUp = true;
            }
            else if (mouseMsg == WM_LBUTTONUP)
            {
                if (_swallowNextUp)
                {
                    _swallowNextUp = false;
                }
                else
                {
                    LeftClickRequested?.Invoke();
                }
            }
            else if (mouseMsg == WM_RBUTTONUP)
            {
                GetCursorPos(out var pt);
                RightClickRequested?.Invoke(pt.X, pt.Y);
            }
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            // Explorer restarted: re-add the icon.
            var data = new NOTIFYICONDATAW
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_TRAYICON,
                hIcon = _hIcon,
                szTip = _tooltip,
            };
            Shell_NotifyIconW(NIM_ADD, ref data);
            return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static IntPtr LoadTrayIcon()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "tray.ico");
        try
        {
            if (File.Exists(path))
            {
                var cx = GetSystemMetrics(SM_CXSMICON);
                var cy = GetSystemMetrics(SM_CYSMICON);
                var hIcon = LoadImageW(IntPtr.Zero, path, IMAGE_ICON, cx, cy, LR_LOADFROMFILE);
                if (hIcon != IntPtr.Zero)
                {
                    App.Log($"TrayIcon: using Assets\\tray.ico ({cx}x{cy}) {path}");
                    return hIcon;
                }

                App.Log($"TrayIcon: LoadImageW failed for {path} (err {Marshal.GetLastWin32Error()})");
            }
            else
            {
                App.Log($"TrayIcon: {path} missing");
            }
        }
        catch (Exception ex)
        {
            App.Log("TrayIcon: tray.ico load failed (" + ex.Message + ")");
        }

        App.Log("TrayIcon: using embedded exe icon");
        return ExtractOwnIcon();
    }

    private static IntPtr ExtractOwnIcon()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (exePath is not null)
            {
                var icons = new IntPtr[1];
                var ids = new uint[1];
                if (PrivateExtractIconsW(exePath, 0, 32, 32, icons, ids, 1, 0) > 0 && icons[0] != IntPtr.Zero)
                {
                    return icons[0];
                }
            }
        }
        catch
        {
            // Fall through to the generic application icon.
        }

        return LoadIconW(IntPtr.Zero, (IntPtr)32512 /* IDI_APPLICATION */);
    }

    // ---------------------------------------------------------------- interop

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public int dwInfoFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(int dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIconsW(string szFileName, int nIconIndex,
        int cxIcon, int cyIcon, IntPtr[]? phIcon, uint[]? pIconId, uint nIcons, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);
}
