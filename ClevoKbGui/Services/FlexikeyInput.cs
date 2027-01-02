using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClevoKbGui.Services;

/// <summary>
/// WH_MOUSE_LL recorder for the Flexikey Mouse Macro view. Lives on its own
/// message-loop thread (same pattern as LockKeyMonitor) so Windows never waits
/// on the UI thread. Records the five ClevoMouse buttons (Left/Right/Middle/
/// Backward/Forward) as make/break steps with millisecond delays; clicks on
/// PackagedCocoa's own windows (the Record/Stop button itself) are ignored so
/// stopping a recording never appends the Stop click.
/// </summary>
public sealed class FlexikeyMouseRecorder : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmQuit = 0x0012;
    private const int HcAction = 0;

    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const int WmMButtonDown = 0x0207;
    private const int WmMButtonUp = 0x0208;
    private const int WmXButtonDown = 0x020B;
    private const int WmXButtonUp = 0x020C;

    private delegate nint HookProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public Point Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point pt);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool GetMessageW(out Msg msg, nint hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out Msg msg, nint hwnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint threadId, uint msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? moduleName);

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public Point Pt;
    }

    private readonly object _gate = new();
    private readonly List<FlexikeyMouseStep> _steps = new();
    private readonly int _ownPid = Environment.ProcessId;
    private Thread? _thread;
    private ManualResetEventSlim? _ready;
    private HookProc? _proc;
    private nint _hook;
    private uint _threadId;
    private long _lastTick;
    private long _startTick;
    private int _failed;
    private int _disposed;

    public bool IsRecording => _thread is not null && Volatile.Read(ref _failed) == 0;

    public bool Start()
    {
        if (_thread is not null || Volatile.Read(ref _disposed) != 0)
        {
            return IsRecording;
        }

        lock (_gate)
        {
            _steps.Clear();
        }
        _failed = 0;
        _ready = new ManualResetEventSlim(false);
        _thread = new Thread(HookThread) { IsBackground = true, Name = "FlexikeyMouseRecorder" };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(3));
        if (_hook == 0)
        {
            _failed = 1;
            _thread = null;
            return false;
        }
        return true;
    }

    public List<FlexikeyMouseStep> Stop()
    {
        var thread = _thread;
        if (thread is null)
        {
            lock (_gate)
            {
                return _steps.Select(s => s.Clone()).ToList();
            }
        }

        if (_threadId != 0)
        {
            PostThreadMessageW(_threadId, WmQuit, 0, 0);
        }
        thread.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        _threadId = 0;
        lock (_gate)
        {
            var copy = _steps.Select(s => s.Clone()).ToList();
            _steps.Clear();
            return copy;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        Stop();
        _ready?.Dispose();
        _ready = null;
    }

    private void HookThread()
    {
        try
        {
            PeekMessageW(out _, 0, 0, 0, 0);
            _threadId = GetCurrentThreadId();
            _proc = HookCallback;
            _hook = SetWindowsHookExW(WhMouseLl, _proc, GetModuleHandleW(null), 0);
            if (_hook == 0)
            {
                App.Log("flexikey: mouse recorder hook FAILED err=" + Marshal.GetLastWin32Error());
                _ready?.Set();
                return;
            }
            App.Log("flexikey: mouse recorder hook installed");
            _ready?.Set();

            while (GetMessageW(out var msg, 0, 0, 0))
            {
                if (msg.Message == WmQuit)
                {
                    break;
                }
            }

            UnhookWindowsHookEx(_hook);
            _hook = 0;
        }
        catch (Exception ex)
        {
            if (_hook != 0)
            {
                UnhookWindowsHookEx(_hook);
                _hook = 0;
            }
            App.Log("flexikey: mouse recorder stopped: " + ex.Message);
            _failed = 1;
            _ready?.Set();
        }
    }

    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        try
        {
            if (nCode >= HcAction)
            {
                var msg = (int)wParam;
                if (TryDecodeButton(msg, lParam, out var button, out var isMake, out var pt))
                {
                    Record(button, isMake, pt);
                }
            }
        }
        catch
        {
            // Hooks must never throw: Windows unhooks a hook that faults.
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private bool TryDecodeButton(int msg, nint lParam, out int button, out bool isMake, out Point pt)
    {
        button = 0;
        isMake = false;
        pt = default;
        var data = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
        pt = data.Pt;
        switch (msg)
        {
            case WmLButtonDown: button = FlexikeyMouse.Left; isMake = true; break;
            case WmLButtonUp: button = FlexikeyMouse.Left; isMake = false; break;
            case WmRButtonDown: button = FlexikeyMouse.Right; isMake = true; break;
            case WmRButtonUp: button = FlexikeyMouse.Right; isMake = false; break;
            case WmMButtonDown: button = FlexikeyMouse.Middle; isMake = true; break;
            case WmMButtonUp: button = FlexikeyMouse.Middle; isMake = false; break;
            case WmXButtonDown:
            case WmXButtonUp:
            {
                var xButton = (data.MouseData >> 16) & 0xFFFF;
                button = xButton == 2 ? FlexikeyMouse.Forward : FlexikeyMouse.Backward;
                isMake = msg == WmXButtonDown;
                break;
            }
            default:
                return false;
        }
        return true;
    }

    private void Record(int button, bool isMake, Point pt)
    {
        // Ignore clicks on PackagedCocoa's own UI (Record/Stop, editor, etc.).
        var hwnd = WindowFromPoint(pt);
        if (hwnd != 0)
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == (uint)_ownPid)
            {
                return;
            }
        }

        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (_steps.Count == 0)
            {
                _startTick = now;
                _lastTick = now;
            }
            var elapsedMs = (int)Math.Round((now - _lastTick) * 1000.0 / Stopwatch.Frequency);
            elapsedMs = Math.Clamp(elapsedMs, 0, 5000);
            _lastTick = now;
            _steps.Add(new FlexikeyMouseStep { Button = button, IsMake = isMake, DelayMs = elapsedMs });
        }
    }

    public int ElapsedMs
    {
        get
        {
            lock (_gate)
            {
                if (_steps.Count == 0) return 0;
                return (int)Math.Round((_lastTick - _startTick) * 1000.0 / Stopwatch.Frequency);
            }
        }
    }
}

/// <summary>Replays a recorded mouse macro through SendInput (the Mouse Macro
/// view's Play button). Runs on a worker thread so the UI stays responsive.</summary>
public static class FlexikeyMousePlayer
{
    private const uint InputMouse = 0;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMiddleDown = 0x0020;
    private const uint MouseEventMiddleUp = 0x0040;
    private const uint MouseEventXDown = 0x0080;
    private const uint MouseEventXUp = 0x0100;

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeybdInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);

    public static bool Play(IReadOnlyList<FlexikeyMouseStep> steps)
    {
        try
        {
            foreach (var step in steps)
            {
                if (step.DelayMs > 0)
                {
                    Thread.Sleep(Math.Clamp(step.DelayMs, 0, 5000));
                }
                SendMouse(step.Button, step.IsMake);
            }
            return true;
        }
        catch (Exception ex)
        {
            App.Log("flexikey: mouse playback FAILED: " + ex.Message);
            return false;
        }
    }

    private static void SendMouse(int button, bool down)
    {
        uint flags;
        uint data = 0;
        switch (button)
        {
            case FlexikeyMouse.Left:
                flags = down ? MouseEventLeftDown : MouseEventLeftUp;
                break;
            case FlexikeyMouse.Right:
                flags = down ? MouseEventRightDown : MouseEventRightUp;
                break;
            case FlexikeyMouse.Middle:
                flags = down ? MouseEventMiddleDown : MouseEventMiddleUp;
                break;
            case FlexikeyMouse.Backward:
                flags = down ? MouseEventXDown : MouseEventXUp;
                data = 1;
                break;
            case FlexikeyMouse.Forward:
                flags = down ? MouseEventXDown : MouseEventXUp;
                data = 2;
                break;
            default:
                return;
        }

        var input = new Input[1];
        input[0].Type = InputMouse;
        input[0].Union.Mouse = new MouseInput { MouseData = data, Flags = flags };
        SendInput(1, input, Marshal.SizeOf<Input>());
    }
}
