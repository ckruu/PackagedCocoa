using System.Runtime.InteropServices;

namespace ClevoKbGui.Services;

/// <summary>
/// Real-time HID interface arrival/removal notifications.
///
/// Registers a hidden message window with RegisterDeviceNotification scoped to
/// GUID_DEVINTERFACE_HID (DBT_DEVTYP_DEVICEINTERFACE) so WM_DEVICECHANGE
/// DBT_DEVICEARRIVAL / DBT_DEVICEREMOVECOMPLETE arrive the moment a HID
/// interface is plugged or unplugged, without polling. This is independent of
/// HidSharp's own DeviceList.Local.Changed watcher (which invalidates
/// HidSharp's cached enumeration): both feed ViaHidService, so replug
/// detection survives either mechanism failing.
/// </summary>
public sealed class HidDeviceWatcher : IDisposable
{
    private static readonly Guid HidInterfaceGuid = new("4d1e55b2-f16f-11cf-88cb-001111000030");
    private static int _classSequence;

    private const uint WM_DEVICECHANGE = 0x0219;
    private const uint WM_QUIT = 0x0012;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
    private const int DBT_DEVTYP_DEVICEINTERFACE = 5;
    private const int ErrorClassAlreadyExists = 1410;

    /// <summary>Device interface path arrived (e.g. <c>\\?\HID#VID_36B0&amp;PID_3058&amp;MI_01#...</c>).</summary>
    public event Action<string>? Arrived;

    /// <summary>Device interface path removed.</summary>
    public event Action<string>? Removed;

    private readonly ManualResetEventSlim _ready = new(false);
    private readonly string _className;
    private Thread? _thread;
    private WindowProc? _proc;
    private nint _hwnd;
    private uint _threadId;
    private nint _hInstance;
    private int _disposed;

    public HidDeviceWatcher()
    {
        _className = "ClevoKbHidWatch" + Interlocked.Increment(ref _classSequence);
    }

    /// <summary>Installs the hidden window and notification registration. Idempotent.</summary>
    public void Start()
    {
        if (_thread is not null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "HidDeviceWatcher" };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || _thread is null)
        {
            return;
        }

        _ready.Wait(TimeSpan.FromSeconds(2));
        if (_threadId != 0)
        {
            PostThreadMessage(_threadId, WM_QUIT, 0, 0);
        }

        _thread.Join(TimeSpan.FromSeconds(2));
        try
        {
            if (_hInstance != 0)
            {
                UnregisterClassW(_className, _hInstance);
            }
        }
        catch
        {
            // Process teardown cleans up the window class.
        }

        _ready.Dispose();
    }

    private void ThreadMain()
    {
        try
        {
            PeekMessageW(out _, 0, 0, 0, 0);
            _threadId = GetCurrentThreadId();
            _hInstance = GetModuleHandle(null);
            _proc = WndProc;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = _hInstance,
                lpszClassName = _className,
            };
            if (RegisterClassExW(ref wc) == 0)
            {
                var err = Marshal.GetLastWin32Error();
                if (err != ErrorClassAlreadyExists)
                {
                    ViaHidService.Log($"device watcher class FAILED, err={err}");
                }
            }

            _hwnd = CreateWindowExW(0, _className, _className, 0, 0, 0, 0, 0,
                nint.Zero, nint.Zero, _hInstance, nint.Zero);
            if (_hwnd == 0)
            {
                ViaHidService.Log($"device watcher window FAILED, err={Marshal.GetLastWin32Error()}");
                _ready.Set();
                return;
            }

            var filter = new DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = (uint)Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
                dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE,
                dbcc_classguid = HidInterfaceGuid,
            };
            var reg = RegisterDeviceNotificationW(_hwnd, ref filter, 0);
            ViaHidService.Log(reg != 0
                ? $"device watcher registered (GUID_DEVINTERFACE_HID)"
                : $"device watcher registration FAILED, err={Marshal.GetLastWin32Error()}");
            _ready.Set();

            while (GetMessageW(out var msg, nint.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            ViaHidService.Log($"device watcher stopped: {ex.Message}");
            _ready.Set();
        }
    }

    private nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            if (msg == WM_DEVICECHANGE)
            {
                var ev = (int)wParam;
                if ((ev == DBT_DEVICEARRIVAL || ev == DBT_DEVICEREMOVECOMPLETE) && lParam != 0
                    && Marshal.ReadInt32(lParam, 4) == DBT_DEVTYP_DEVICEINTERFACE)
                {
                    // DEV_BROADCAST_DEVICEINTERFACE_W: 3 DWORDs + GUID (16) = 28 bytes,
                    // then the variable-length WCHAR dbcc_name.
                    var path = Marshal.PtrToStringUni(lParam + 28) ?? "";
                    if (ev == DBT_DEVICEARRIVAL)
                    {
                        Arrived?.Invoke(path);
                    }
                    else
                    {
                        Removed?.Invoke(path);
                    }
                }

                return 1;
            }
        }
        catch
        {
            // Never let an exception cross the native callback frame.
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    // ---------------------------------------------------------------- interop

    private delegate nint WindowProc(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string? lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEV_BROADCAST_DEVICEINTERFACE
    {
        public uint dbcc_size;
        public uint dbcc_devicetype;
        public uint dbcc_reserved;
        public Guid dbcc_classguid;
        public char dbcc_name;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string className, nint instance);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint RegisterDeviceNotificationW(nint hRecipient,
        ref DEV_BROADCAST_DEVICEINTERFACE notificationFilter, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint Msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? lpModuleName);
}
