using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace ClevoKbGui.Services;

/// <summary>
/// Lock-key source for the native OSD: Caps Lock, Num Lock, Scroll Lock and
/// Insert, straight from Windows through a low-level keyboard hook.
///
/// This source shares nothing with the Fn-key sources in HotkeyOsdService - no
/// OutLog, no WMI, no helper, no OEM service - so it behaves identically
/// whether the stock stack is running, stashed or uninstalled.
///
/// Windows holds every keystroke in the system until a low-level hook
/// procedure returns, so the hook lives on a thread of its own with nothing
/// else to do: it only recognises the four keys and hands the rest to the UI
/// thread.
///
/// Timing, measured 2026-12-05: when the hook sees a key-down, Windows has NOT
/// flipped the toggle yet (it does so ~15 ms later, once the whole hook chain
/// has returned), so a key-down reports the state the press WILL produce.
/// GetAsyncKeyState's low bit is not the toggle state (it resets itself),
/// GetKeyState's is.
///
/// Built for fast tapping (2026-12-06):
/// - Every real press counts. Only auto-repeat (the key is held down) is
///   limited. The first version limited every key-down to one notification
///   per 150 ms, real presses included; a press inside that window had no
///   pill until its key-up check replaced the pill with the real state, so
///   fast tapping showed about half of the presses late.
/// - The UI thread is woken at most once per key. A press that arrives while
///   an update for the same key is still waiting is folded into it (the
///   latest state wins), so a busy UI thread never builds a backlog of pills
///   that would play out long after the keys were pressed.
/// - Each press is checked against the real toggle a moment later. A press
///   that settles as announced raises nothing. One that does not (a later
///   hook or a driver swallowed or rewrote the key) raises Settled with the
///   real state, so the pill is corrected from what Windows actually did
///   rather than from a guess.
/// </summary>
public sealed class LockKeyMonitor : IDisposable
{
    public const int VkCapsLock = 0x14;
    public const int VkNumLock = 0x90;
    public const int VkScrollLock = 0x91;
    public const int VkInsert = 0x2D;

    // The F1 touchpad chord: LCtrl + LWin + F24 (ACPI\MSFT0001).
    private const int VkLControl = 0xA2;
    private const int VkLWin = 0x5B;
    private const int VkF24 = 0x87;
    private const int ChordDebounceMs = 300;

    /// <summary>
    /// While a key is held, Windows repeats its key-down about 30 times a
    /// second and every repeat flips the toggle again. Pills follow at most
    /// this often while that happens.
    /// </summary>
    private const int AutoRepeatLimitMs = 150;

    /// <summary>How often the hook thread reads the real toggle while a press is unconfirmed.</summary>
    private const uint SettlePollMs = 15;

    /// <summary>Latest moment for the announced toggle to appear; past it the real state is reported as it is.</summary>
    private const int SettleTimeoutMs = 1500;

    private const uint SettleTimerId = 0x4C4B;

    /// <summary>
    /// A key-down of one of the four keys, on the UI thread. The bool is the
    /// toggle state this press produces (Windows has not applied it yet).
    /// Insert never changes it: Windows keeps no toggle state for Insert.
    /// </summary>
    public event Action<int, bool, Timing>? Pressed;

    /// <summary>
    /// The real toggle state, on the UI thread, for a press after which the
    /// pill does not show the state Windows ended up in: a later hook or a
    /// driver swallowed or rewrote the key, or a held key's auto-repeat
    /// outpaced its limited pills. Raised only then, never when the pill is
    /// already right.
    /// </summary>
    public event Action<int, bool>? Settled;

    /// <summary>
    /// Insert key-up, on the UI thread, with the toggle bit Windows reports.
    /// Diagnostic only: Insert has no state to confirm.
    /// </summary>
    public event Action<int, bool>? Released;

    /// <summary>
    /// F1 (touchpad) press signal, on the UI thread: the firmware emits the
    /// standard LCtrl + LWin + F24 chord through ACPI\MSFT0001 on every press,
    /// whether the stock stack runs or is stashed (seen in both audit rounds).
    /// Passive observation only - the chord keys are passed on untouched.
    /// </summary>
    public event Action? ChordPressed;

    /// <summary>
    /// Timing of one press, for the log. EventAgeMs: how long after the key
    /// event occurred the hook saw it (time lost before this app). UiLagMs:
    /// how long the update waited for the UI thread (time lost inside it).
    /// SettledAfterMs: how long the previous press of the same key took until
    /// Windows showed the announced toggle, or -1 when it never did.
    /// </summary>
    public readonly record struct Timing(long EventAgeMs, long UiLagMs, int SettledAfterMs)
    {
        public override string ToString() =>
            $"event {EventAgeMs} ms old, ui +{UiLagMs} ms, last press settled in "
            + (SettledAfterMs < 0 ? "n/a" : SettledAfterMs + " ms");
    }

    /// <summary>Per key. The fields under "hook thread" are touched by that thread only; the hand-off fields are guarded by Gate.</summary>
    private sealed class KeySlot
    {
        public readonly object Gate = new();
        public int Vk;

        // hook thread
        public bool Down;
        public long LastNotify;
        public bool Target;       // state the last key-down will produce
        public bool Notified;     // state the last notified key-down announced (what the pill shows)
        public bool CheckOnSettle; // a released key whose last flip still has to be compared with the pill
        public long PressAt;
        public bool Pending;
        public bool TimedOut;
        public int SettleMs = -1;

        // hand-off to the UI thread, under Gate
        public bool Queued;
        public bool HasPress;
        public bool PressState;
        public bool HasFix;
        public bool FixState;
        public bool HasRelease;
        public bool ReleaseState;
        public long EventAgeMs;
        public long QueuedAt;
    }

    private readonly DispatcherQueue _dispatcher;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly KeySlot[] _slots =
    {
        new() { Vk = VkCapsLock },
        new() { Vk = VkNumLock },
        new() { Vk = VkScrollLock },
        new() { Vk = VkInsert },
    };
    private Thread? _thread;
    private HookProcedure? _proc;
    private nint _hook;
    private uint _threadId;
    private int _disposed;
    private bool _timerOn;
    private bool _settleBlind;

    // Hook thread only: the touchpad chord state.
    private bool _chordCtrlDown;
    private bool _chordWinDown;
    private long _lastChordAt;
    private int _chordQueued;

    /// <summary>
    /// Test seam for the OSD harness only, null in the app. When set it
    /// replaces Windows' toggle state, the settle timer stays off (the
    /// harness pumps the checks itself) and TestPress feeds key events.
    /// </summary>
    internal static Func<int, bool>? TestToggle = null;

    public LockKeyMonitor()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
    }

    public static bool IsLockKey(int vk) => vk is VkCapsLock or VkNumLock or VkScrollLock or VkInsert;

    /// <summary>Windows' toggle state of a lock key: the low bit of GetKeyState.</summary>
    public static bool IsToggled(int vk) => (GetKeyState(vk) & 0x0001) != 0;

    /// <summary>Installs the hook. Idempotent; a failure is logged and leaves things as they were.</summary>
    public void Start()
    {
        if (_thread is not null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _thread = new Thread(HookThread) { IsBackground = true, Name = "LockKeyHook" };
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

    // ------------------------------------------------------------------ hook thread

    private void HookThread()
    {
        try
        {
            PeekMessageW(out _, 0, 0, 0, 0); // this thread's message queue must exist before anything is posted to it
            _threadId = GetCurrentThreadId();
            _proc = HookProc; // the delegate is referenced for as long as the hook lives
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
            App.Log(_hook != 0
                ? "osd: lock-key keyboard hook installed"
                : $"osd: lock-key keyboard hook FAILED, err={Marshal.GetLastWin32Error()}");
            _ready.Set();
            if (_hook == 0)
            {
                return;
            }

            // Hook callbacks are messages to this thread: pump until asked to stop.
            // The settle timer is a thread timer, so its message arrives here too.
            while (GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                if (msg.Message == WM_TIMER && msg.WParam == (nint)SettleTimerId)
                {
                    CheckSettled();
                }
            }

            if (_timerOn)
            {
                KillTimer(IntPtr.Zero, SettleTimerId);
                _timerOn = false;
            }

            UnhookWindowsHookEx(_hook);
            _hook = 0;
        }
        catch (Exception ex)
        {
            // Without the loop the hook would time out on every keystroke: take it down.
            if (_hook != 0)
            {
                UnhookWindowsHookEx(_hook);
                _hook = 0;
            }

            App.Log("osd: lock-key keyboard hook stopped: " + ex.Message);
            _ready.Set();
        }
    }

    private nint HookProc(int code, nint wParam, nint lParam)
    {
        try
        {
            var down = wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN;
            var up = wParam == WM_KEYUP || wParam == WM_SYSKEYUP;
            if (code == HC_ACTION && (down || up))
            {
                int vk = Marshal.ReadInt32(lParam);
                if (IsLockKey(vk))
                {
                    Notify(SlotOf(vk), up, down ? EventAge(lParam) : 0);
                }
                else
                {
                    TrackChord(vk, down);
                }
            }
        }
        catch
        {
            // Never let an exception cross the native callback frame.
        }

        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    /// <summary>
    /// Watches for the firmware's touchpad chord (LCtrl down, LWin down, F24
    /// down) on the hook thread. Fires once per chord, handed to the UI thread.
    /// </summary>
    private void TrackChord(int vk, bool down)
    {
        if (vk == VkLControl)
        {
            _chordCtrlDown = down;
            return;
        }

        if (vk == VkLWin)
        {
            _chordWinDown = down;
            return;
        }

        if (vk != VkF24 || !down || !_chordCtrlDown || !_chordWinDown)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _lastChordAt < ChordDebounceMs)
        {
            return;
        }

        _lastChordAt = now;
        if (Interlocked.Exchange(ref _chordQueued, 1) != 0)
        {
            return;
        }

        if (!_dispatcher.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _chordQueued, 0);
                try
                {
                    ChordPressed?.Invoke();
                }
                catch (Exception ex)
                {
                    App.Log("osd: chord handler FAILED: " + ex.Message);
                }
            }))
        {
            Interlocked.Exchange(ref _chordQueued, 0);
        }
    }

    /// <summary>
    /// How long ago the key event occurred. KBDLLHOOKSTRUCT.time is the tick
    /// count Windows stamped the event with, before any hook saw it.
    /// </summary>
    private static long EventAge(nint lParam)
    {
        // Both are 32-bit tick counts; the difference is right across the wrap.
        return unchecked((uint)Environment.TickCount - (uint)Marshal.ReadInt32(lParam, 12));
    }

    private void Notify(KeySlot s, bool up, long eventAge)
    {
        var now = Environment.TickCount64;
        if (up)
        {
            s.Down = false;
            if (s.Vk == VkInsert)
            {
                lock (s.Gate)
                {
                    s.HasRelease = true;
                    s.ReleaseState = ReadToggle(s.Vk);
                }

                Post(s);
            }
            else if (s.Target != s.Notified)
            {
                // A held key's auto-repeat outpaced its limited pills. Once
                // the last flip has landed, the pill is brought to the final
                // state; the repeats in between are not corrected.
                s.CheckOnSettle = true;
                s.Pending = !_settleBlind;
            }

            UpdateTimer();
            return;
        }

        var repeat = s.Down;
        s.Down = true;

        // The toggle as Windows has it in this very callback, which is
        // before the flip for this press. The press turns it into its
        // opposite once the hook chain has returned.
        var before = ReadToggle(s.Vk);

        if (s.TimedOut)
        {
            // The previous press never showed its announced toggle to the
            // settle checks. If it did happen after all, those checks cannot
            // see toggle flips on this system: switch them off for good,
            // so they can never "correct" a right pill.
            s.TimedOut = false;
            if (!_settleBlind && before == s.Target)
            {
                _settleBlind = true;
                App.Log("osd: lock-key settle check is blind here (a toggle flip it timed out on had happened); corrections off");
            }
        }

        s.Target = !before;
        s.PressAt = now;
        s.Pending = s.Vk != VkInsert && !_settleBlind;

        if (!repeat || now - s.LastNotify >= AutoRepeatLimitMs)
        {
            s.LastNotify = now;
            s.Notified = s.Target;
            lock (s.Gate)
            {
                s.HasPress = true;
                s.PressState = s.Target;
                s.EventAgeMs = eventAge;
            }

            Post(s);
        }

        UpdateTimer();
    }

    /// <summary>
    /// Reads the real toggle of each unconfirmed press. Settled as announced:
    /// nothing to do. Not the announced state when the deadline passes: the
    /// real state is handed to the UI thread for a correction.
    /// </summary>
    private void CheckSettled()
    {
        var now = Environment.TickCount64;
        foreach (var s in _slots)
        {
            if (!s.Pending)
            {
                continue;
            }

            var observed = FreshToggle(s.Vk);
            if (observed == s.Target && now > s.PressAt)
            {
                // Windows ended up where the last key-down said it would.
                s.Pending = false;
                s.SettleMs = (int)Math.Min(now - s.PressAt, int.MaxValue);
                if (s.CheckOnSettle)
                {
                    s.CheckOnSettle = false;
                    if (observed != s.Notified)
                    {
                        PostFix(s, observed);
                    }
                }

                continue;
            }

            if (now - s.PressAt >= SettleTimeoutMs)
            {
                s.Pending = false;
                s.TimedOut = true;
                s.SettleMs = -1;
                if (observed != s.Notified)
                {
                    PostFix(s, observed);
                }

                continue;
            }
        }

        UpdateTimer();
    }

    /// <summary>Hands the real toggle state to the UI thread for a correction of the pill.</summary>
    private void PostFix(KeySlot s, bool state)
    {
        lock (s.Gate)
        {
            s.HasFix = true;
            s.FixState = state;
        }

        Post(s);
    }

    /// <summary>
    /// The toggle as Windows has it right now. A thread's key state is only
    /// brought up to date when the thread reads its message queue, so the
    /// queue is read first (nothing is removed). Never call this inside the
    /// hook callback: a read there can deliver the next key's callback
    /// before this one has been passed on.
    /// </summary>
    private static bool FreshToggle(int vk)
    {
        PeekMessageW(out _, 0, 0, 0, PM_NOREMOVE);
        return ReadToggle(vk);
    }

    private static bool ReadToggle(int vk) => TestToggle?.Invoke(vk) ?? IsToggled(vk);

    /// <summary>
    /// Keeps the settle timer on exactly while some key is unconfirmed. Reads
    /// the slots at call time: a key event can arrive nested while a settle
    /// check reads its message queue, so a caller-passed flag could be stale.
    /// </summary>
    private void UpdateTimer()
    {
        if (TestToggle is not null)
        {
            return;
        }

        var needed = _slots.Any(s => s.Pending);
        if (needed == _timerOn)
        {
            return;
        }

        if (needed)
        {
            _timerOn = SetTimer(IntPtr.Zero, SettleTimerId, SettlePollMs, IntPtr.Zero) != 0;
            if (!_timerOn)
            {
                App.Log($"osd: lock-key settle timer FAILED, err={Marshal.GetLastWin32Error()}");
            }
        }
        else
        {
            KillTimer(IntPtr.Zero, SettleTimerId);
            _timerOn = false;
        }
    }

    /// <summary>Queues one UI callback per key unless one is already waiting for it.</summary>
    private void Post(KeySlot s)
    {
        lock (s.Gate)
        {
            if (s.Queued)
            {
                return; // the waiting callback picks the new state up
            }

            s.Queued = true;
            s.QueuedAt = Environment.TickCount64;
        }

        if (!_dispatcher.TryEnqueue(() => Deliver(s)))
        {
            lock (s.Gate)
            {
                s.Queued = false; // the queue is shutting down
            }
        }
    }

    /// <summary>
    /// UI thread. Takes everything that piled up for one key and raises one
    /// event per kind with the latest state, so the number of pills never
    /// exceeds the number of UI turns however fast the keys came in.
    /// </summary>
    private void Deliver(KeySlot s)
    {
        bool press, pressState, fix, fixState, release, releaseState;
        long queuedAt, eventAge;
        int settledAfter;
        lock (s.Gate)
        {
            press = s.HasPress;
            pressState = s.PressState;
            fix = s.HasFix;
            fixState = s.FixState;
            release = s.HasRelease;
            releaseState = s.ReleaseState;
            eventAge = s.EventAgeMs;
            settledAfter = s.SettleMs;
            s.HasPress = s.HasFix = s.HasRelease = false;
            s.Queued = false;
            queuedAt = s.QueuedAt;
        }

        try
        {
            if (press)
            {
                Pressed?.Invoke(s.Vk, pressState, new Timing(eventAge, Environment.TickCount64 - queuedAt, settledAfter));
            }

            if (fix)
            {
                Settled?.Invoke(s.Vk, fixState);
            }

            if (release)
            {
                Released?.Invoke(s.Vk, releaseState);
            }
        }
        catch (Exception ex)
        {
            // A dispatcher callback has no caller to hand this to.
            App.Log("osd: lock-key handler FAILED: " + ex.Message);
        }
    }

    // ------------------------------------------------------- harness test seam

    /// <summary>Harness only (TestToggle set): one synthetic key event, called from a thread that is not the UI thread.</summary>
    internal void TestPress(int vk, bool up) => Notify(SlotOf(vk), up, up ? 0 : 3);

    /// <summary>Harness only (TestToggle set): one settle check, as the hook thread's timer would run it.</summary>
    internal void TestPump() => CheckSettled();

    internal bool TestSettleBlind => _settleBlind;

    private KeySlot SlotOf(int vk) => _slots[vk == VkCapsLock ? 0 : vk == VkNumLock ? 1 : vk == VkScrollLock ? 2 : 3];

    // ------------------------------------------------------------------ interop

    private delegate nint HookProcedure(int code, nint wParam, nint lParam);

    private const int WH_KEYBOARD_LL = 13;
    private const int HC_ACTION = 0;
    private const nint WM_KEYDOWN = 0x0100;
    private const nint WM_SYSKEYDOWN = 0x0104;
    private const nint WM_KEYUP = 0x0101;
    private const nint WM_SYSKEYUP = 0x0105;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_QUIT = 0x0012;
    private const uint PM_NOREMOVE = 0;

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, HookProcedure lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nuint SetTimer(nint hWnd, uint nIDEvent, uint uElapse, nint lpTimerFunc);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool KillTimer(nint hWnd, uint uIDEvent);

    [DllImport("user32.dll")]
    private static extern sbyte GetKeyState(int nVirtKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint Msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? lpModuleName);
}
