using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace ClevoKbGui.Services;

/// <summary>
/// Passive RawInput listener for the Fn+F11 airplane press signal.
///
/// The Intel HID event filter (HID\INTC816, VID_8087&amp;PID_0A1E, usage page
/// 0x01 usage 0x0C wireless radio controls) emits the 2-byte report [08 01] on
/// every Fn+F11 press - observed in both the stack-alive and the stashed audit
/// rounds. The report is a press signal (same bytes for on and off); the state
/// comes from Windows (see HotkeyOsdService).
///
/// Read-only observer: it registers WM_INPUT on a hidden window with
/// RIDEV_INPUTSINK, never opens the device and never sends anything. Runs its
/// own thread with a message loop, like LockKeyMonitor.
/// </summary>
public sealed class RawHidMonitor : IDisposable
{
    /// <summary>Fn+F11 was pressed (Intel HID report [08 01]), on the UI thread.</summary>
    public event Action? AirplaneReport;

    private const ushort UsagePageWirelessRadio = 0x01;
    private const ushort UsageWirelessRadio = 0x0C;
    private const int ReportDebounceMs = 250;

    private const uint WM_INPUT = 0x00FF;
    private const uint WM_QUIT = 0x0012;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDI_DEVICENAME = 0x20000007;
    private const uint RIM_TYPEHID = 2;

    private readonly DispatcherQueue _dispatcher;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Dictionary<nint, bool> _deviceIsIntc816 = new();
    private readonly object _gate = new();
    private Thread? _thread;
    private WindowProc? _proc;
    private nint _hwnd;
    private uint _threadId;
    private int _disposed;
    private long _lastReportAt;

    public RawHidMonitor()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
    }

    /// <summary>Installs the listener. Idempotent; a failure is logged and leaves things as they were.</summary>
    public void Start()
    {
        if (_thread is not null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "RawHidSink" };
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
    }

    // ------------------------------------------------------------- sink thread

    private void ThreadMain()
    {
        try
        {
            PeekMessageW(out _, 0, 0, 0, 0); // the thread's message queue must exist before posting to it
            _threadId = GetCurrentThreadId();

            var className = "ClevoKbRawHidSink";
            _proc = WndProc;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = GetModuleHandle(null),
                lpszClassName = className,
            };
            if (RegisterClassEx(ref wc) == 0)
            {
                App.Log($"osd: raw-hid class FAILED, err={Marshal.GetLastWin32Error()}");
            }

            _hwnd = CreateWindowEx(0, className, "ClevoKbRawHidSink", 0, 0, 0, 0, 0,
                nint.Zero, nint.Zero, wc.hInstance, nint.Zero);
            if (_hwnd == 0)
            {
                App.Log($"osd: raw-hid window FAILED, err={Marshal.GetLastWin32Error()}");
                _ready.Set();
                return;
            }

            var reg = new RAWINPUTDEVICE
            {
                usUsagePage = UsagePageWirelessRadio,
                usUsage = UsageWirelessRadio,
                dwFlags = RIDEV_INPUTSINK,
                hwndTarget = _hwnd,
            };
            var ok = RegisterRawInputDevices(new[] { reg }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            App.Log(ok
                ? "osd: raw-hid listener registered (wireless radio usage, INTC816 airplane report)"
                : $"osd: raw-hid registration FAILED, err={Marshal.GetLastWin32Error()}");
            _ready.Set();

            while (GetMessageW(out var msg, nint.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            App.Log("osd: raw-hid listener stopped: " + ex.Message);
            _ready.Set();
        }
    }

    private nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            if (msg == WM_INPUT)
            {
                HandleRawInput(lParam);
                return nint.Zero;
            }
        }
        catch
        {
            // Never let an exception cross the native callback frame.
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void HandleRawInput(nint lParam)
    {
        uint size = 0;
        var headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        GetRawInputData(lParam, RID_INPUT, nint.Zero, ref size, headerSize);
        if (size == 0)
        {
            return;
        }

        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(lParam, RID_INPUT, buf, ref size, headerSize) != size)
            {
                return;
            }

            var hdr = Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
            if (hdr.dwType != RIM_TYPEHID)
            {
                return;
            }

            var off = Marshal.SizeOf<RAWINPUTHEADER>();
            var hid = Marshal.PtrToStructure<RAWHID>(buf + off);
            var dataOff = off + Marshal.SizeOf<RAWHID>();
            var dataLen = (int)(hid.dwSizeHid * hid.dwCount);
            if (dataLen < 2 || dataOff + dataLen > (int)size)
            {
                return;
            }

            if (Marshal.ReadByte(buf, dataOff) != 0x08 || Marshal.ReadByte(buf, dataOff + 1) != 0x01)
            {
                return;
            }

            if (!IsIntc816(hdr.hDevice))
            {
                return;
            }

            var now = Environment.TickCount64;
            lock (_gate)
            {
                if (now - _lastReportAt < ReportDebounceMs)
                {
                    return;
                }

                _lastReportAt = now;
            }

            if (!_dispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        AirplaneReport?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        App.Log("osd: airplane report handler FAILED: " + ex.Message);
                    }
                }))
            {
                App.Log("osd: airplane report dropped (dispatcher closed)");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>
    /// True for the Intel HID event filter device (HID\INTC816, VID_8087
    /// PID_0A1E). The device name is queried once per raw device handle.
    /// </summary>
    private bool IsIntc816(nint hDevice)
    {
        lock (_gate)
        {
            if (_deviceIsIntc816.TryGetValue(hDevice, out var cached))
            {
                return cached;
            }
        }

        var name = DeviceName(hDevice);
        var match = name.Contains("INTC816", StringComparison.OrdinalIgnoreCase)
            || name.Contains("VID_8087&PID_0A1E", StringComparison.OrdinalIgnoreCase);
        lock (_gate)
        {
            _deviceIsIntc816[hDevice] = match;
        }

        if (!match)
        {
            App.Log($"osd: raw-hid device ignored: {name}");
        }

        return match;
    }

    private static string DeviceName(nint hDevice)
    {
        uint size = 0;
        GetRawInputDeviceInfoW(hDevice, RIDI_DEVICENAME, nint.Zero, ref size);
        if (size == 0)
        {
            return "";
        }

        var buf = Marshal.AllocHGlobal((int)size * 2);
        try
        {
            return GetRawInputDeviceInfoW(hDevice, RIDI_DEVICENAME, buf, ref size) != 0
                ? Marshal.PtrToStringUni(buf) ?? ""
                : "";
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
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

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public nint hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public nint hDevice;
        public nint wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWHID
    {
        public uint dwSizeHid;
        public uint dwCount;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string windowName, uint style,
        int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProc(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint numDevices, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(nint hRawInput, uint command, nint data, ref uint size, uint headerSize);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetRawInputDeviceInfoW")]
    private static extern uint GetRawInputDeviceInfoW(nint hDevice, uint command, nint data, ref uint size);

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
