using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace ClevoKbGui.Services;

/// <summary>
/// Notification source for the native OSD. Sources, all passive:
///
/// 1. CCDCHUService OutLog push (stock hotkey stack alive): an EventLogWatcher
///    on OutLog delivers every "PowerBIOSServer_Out" line within ~1-2 ms of it
///    being written (the old 250 ms EventLogReader poll cost 86-227 ms per
///    hotkey). "ShowOSD:osd_&lt;name&gt;" maps 1:1 to the stock OSD's own label
///    table (spec-fnkey.md §1.2). "Arg001^&lt;value&gt;" (low byte = code, high
///    byte = subcode) fires a fallback pill for the codes whose OSD line is
///    slow or missing (134 airplane, 131 Control Center, camera, fan,
///    docking, silent, 3G, camera mic, FlexiAccess, GPU OC) so the pill can
///    appear before FnKey writes ShowOSD; the state-bearing ShowOSD pill then
///    replaces the fallback in place. State-bearing lines in the same log
///    refine the pills: "Clevo^Brightness^N" / "RGB KB SetBrightnessValue=V"
///    carry the keyboard backlight level (N 1-4 = 47/95/143/191 =
///    25/50/75/100 % of 191), "Clevo^Status^N" its on/off status, and
///    "Fnkey:WMI_Write cmd=121 SubCMD=26 SetData=1/0" the airplane state
///    ~70 ms before Arg001^134. If the push subscription cannot be created
///    (or fails), the poll thread falls back to the old 250 ms query; while
///    the push is healthy the poll thread only does the Stash fallback
///    (5 s stock-alive check, 1 s fan readback) and never queries OutLog.
/// 2. Passive OS-level signals (survive Stash): LockKeyMonitor's keyboard hook
///    sees the Ctrl+Win+F24 chord that ACPI\MSFT0001 emits on every F1
///    (touchpad) press, and RawHidMonitor sees the HID\INTC816 [08 01] report
///    emitted on every Fn+F11 (airplane) press. Both show the predicted
///    toggle immediately (marked Fallback) and settle against Windows' own
///    state (PrecisionTouchPad\Status\Enabled and SystemRadioState) for
///    300 ms, correcting the pill only if the real state differs.
/// 3. Fan readback from the helper's 1 Hz telemetry (Stash active): with
///    CCDCHUService dead there are no OutLog entries at all - the EC's notify
///    latch has no reader, so Fn+F1's firmware fan toggle is detected after the
///    fact from hardware.ini: the EC fan-mode byte (AppSettings 4,5 readback,
///    written by the helper's Poll) when it moves, plus a hardened duty-jump
///    fallback (auto mode ramps ~10/s; a &gt;= 20 jump to the 255 ceiling in one
///    sample is the Fn+F1 signature).
///
/// The OSD shows ONE pill at a time (the mockup frames are variant sets, not
/// stacked lists - corrected 2026-11-29). When several presses land close
/// together, the MOST RECENT one wins - the pill replaces in place, never
/// stacks.
///
/// A fourth source shares none of that plumbing: Caps / Num / Scroll Lock and
/// Insert come from Windows itself (LockKeyMonitor) and work the same whether
/// the stock stack is running, stashed or uninstalled.
///
/// Display-only: this service never originates EC/bridge traffic and never
/// replicates captured codes - it only reads logs, Windows' own state and the
/// helper's telemetry file, per the standing safety rule. ShowArg001 is the
/// display entry point for the standalone Fn engine (CLEV-39): the engine
/// owns the actions and passes the Arg001 value here for the stock-parity
/// pill.
/// </summary>
public sealed class HotkeyOsdService : IDisposable
{
    private const int PollMs = 250;
    private const int StashFanPollMs = 1000;
    private const int DuplicateWindowMs = 200;
    private const int FanPillCooldownS = 6;
    private const int SettleStepMs = 15;
    private const int SettleWindowMs = 300;

    // Hardened duty-jump fallback: the EC's auto mode ramps ~8-12 raw duty per
    // second (measured 218->226->234->242->250->255 and 255->244->233->...),
    // so a >= 20 jump to the 255 ceiling within one sample is a mode change,
    // not a natural swing.
    private const int FanJumpCeiling = 250;
    private const int FanJumpFloor = 235;
    private const int FanJumpMinDelta = 20;
    private const int FanJumpMaxGapMs = 1600;

    private const int BacklightMax = 191; // 47/95/143/191 = 25/50/75/100 %

    private readonly Func<OsdWindow> _osdFactory;
    private OsdWindow? _osd;
    private OsdWindow Osd => _osd ??= _osdFactory();
    private readonly DispatcherQueue _dispatcher;

    // The poll thread is only the Stash fallback (and the OutLog fallback
    // when the push subscription cannot be created). It runs on a thread of
    // its own (2026-12-06) so a slow telemetry read never touches the UI.
    private readonly Thread _pollThread;
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<KbState> _state;

    // OutLog push (EventLogWatcher) and its poll fallback.
    private EventLogWatcher? _watcher;
    private readonly object _outLogGate = new();
    private long _lastRecordId;            // Interlocked: push + fallback cursor
    private volatile bool _pushFailed;     // subscription failed: poll thread tails the log
    private bool _outLogBroken;            // poll-thread fallback: log unavailable

    // Tracked states shared between the push thread, signal handlers and callers.
    private readonly object _stateGate = new();
    private bool? _touchpadOn;
    private bool? _airplaneOn;
    private bool? _fnLockOn;               // true = Fn-key Lock enabled
    private bool? _micMuted;
    private bool? _flexikeyOn;
    private bool? _backlightTrackedOn;
    private int _touchpadGen;
    private int _airplaneGen;

    // UI thread only.
    private string _lastPillKey = "";
    private DateTime _lastPillAt = DateTime.MinValue;
    private bool _lastPillFallback;

    // Backlight level tracking (push/poll thread): 0 = off, 1..191 = on level, -1 unknown.
    private int _backlightValue = -1;
    private int _backlightStatus = -1;

    // Stash fan state (poll thread)
    private volatile bool _stockAlive = true;
    private DateTime _lastProcessCheck = DateTime.MinValue;
    private DateTime _lastFanCheck = DateTime.MinValue;
    private DateTime _lastFanPillAt = DateTime.MinValue;
    private int _lastDuty = -1;
    private DateTime _lastDutyAt = DateTime.MinValue;
    private int _lastEcFanMode = -2; // -2 = not baselined yet, -1 = unknown

    // Settle tasks (background, serialized per signal).
    private readonly SemaphoreSlim _touchpadGate = new(1, 1);
    private readonly SemaphoreSlim _airplaneGate = new(1, 1);

    public HotkeyOsdService(Func<OsdWindow> osdFactory, Func<KbState> state)
    {
        _osdFactory = osdFactory;
        _state = state;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _lastRecordId = ReadLatestRecordId();
        _touchpadOn = ReadTouchpadOnFromRegistry();
        _airplaneOn = ReadAirplaneOnFromRegistry();
        StartOutLogWatcher();
        _pollThread = new Thread(PollLoop) { IsBackground = true, Name = "OsdPoll" };
        _pollThread.Start();
    }

    // ----------------------------------------------------------- OutLog push

    /// <summary>
    /// Subscribes to new OutLog events (EvtSubscribe via EventLogWatcher).
    /// Delivery measured 0.7-1.6 ms warm vs 86-227 ms for the 250 ms poll.
    /// Public EventLogWatcher constructors start at future events only, so the
    /// record-id baseline read above keeps the old "only presses while the app
    /// runs become pills" contract. The message is read from
    /// Properties[0].Value (0.02 ms) - FormatDescription() JITs for ~62 ms on
    /// its first call and would stall the events behind it.
    /// </summary>
    private void StartOutLogWatcher()
    {
        try
        {
            var query = new EventLogQuery("OutLog", PathType.LogName,
                "*[System/Provider/@Name='PowerBIOSServer_Out']");
            var watcher = new EventLogWatcher(query);
            watcher.EventRecordWritten += OnOutLogEvent;
            watcher.Enabled = true;
            _watcher = watcher;
            App.Log("osd: OutLog push watcher subscribed (EventLogWatcher, read-only)");
        }
        catch (Exception ex)
        {
            _pushFailed = true;
            App.Log("osd: OutLog push watcher unavailable (" + ex.GetType().Name + ": " + ex.Message
                + "); falling back to 250 ms poll");
        }
    }

    private void OnOutLogEvent(object? sender, EventRecordWrittenEventArgs e)
    {
        try
        {
            if (e.EventException is not null)
            {
                FallBackToPoll("push error: " + e.EventException.Message);
                return;
            }

            var rec = e.EventRecord;
            if (rec is null)
            {
                return;
            }

            long id = 0;
            string? msg = null;
            try
            {
                id = rec.RecordId ?? 0;
                var props = rec.Properties;
                if (props is { Count: > 0 })
                {
                    msg = props[0].Value as string;
                }
            }
            catch
            {
                // Property access hiccup - try the formatted text below.
            }

            if (string.IsNullOrEmpty(msg))
            {
                try
                {
                    msg = rec.FormatDescription();
                }
                catch
                {
                    // Unreadable event: skip.
                }
            }

            rec.Dispose();
            if (!string.IsNullOrEmpty(msg))
            {
                HandleOutLogEvent(id, msg);
            }
        }
        catch (Exception ex)
        {
            App.Log("osd: OutLog push handler error: " + ex.Message);
        }
    }

    private void FallBackToPoll(string reason)
    {
        if (_pushFailed)
        {
            return;
        }
        _pushFailed = true;
        try
        {
            if (_watcher is not null)
            {
                _watcher.EventRecordWritten -= OnOutLogEvent;
                _watcher.Enabled = false;
                _watcher.Dispose();
            }
        }
        catch
        {
            // Best effort only.
        }
        _watcher = null;
        App.Log("osd: OutLog push disabled (" + reason + "); falling back to 250 ms poll");
    }

    private void HandleOutLogEvent(long id, string msg)
    {
        lock (_outLogGate)
        {
            if (id > 0)
            {
                if (id <= Interlocked.Read(ref _lastRecordId))
                {
                    return; // written before the watcher started (or already handled)
                }
                Interlocked.Exchange(ref _lastRecordId, id);
            }

            if (!_state().OsdEnabled)
            {
                return; // events while off are ignored, never replayed on re-enable
            }

            HandleOutLogLine(msg);
        }
    }

    /// <summary>
    /// Poll thread. With the push healthy this only does the Stash fallback:
    /// RefreshStockAlive (5 s) and, while the stock stack is dead, the 1 s fan
    /// readback - no OutLog query at all in the normal case. When the push
    /// subscription failed it tails OutLog with the old 250 ms query.
    /// </summary>
    private void PollLoop()
    {
        var next = Environment.TickCount64 + PollMs;
        while (!_stop.IsCancellationRequested)
        {
            Poll();
            next += PollMs;
            var wait = next - Environment.TickCount64;
            if (wait < 0)
            {
                next = Environment.TickCount64;
            }
            else
            {
                _stop.Token.WaitHandle.WaitOne((int)wait);
            }
        }
    }

    /// <summary>Poll thread: Stash fan fallback and (only when the push failed) the OutLog query fallback.</summary>
    private void Poll()
    {
        try
        {
            RefreshStockAlive();
            if (!_state().OsdEnabled)
            {
                // Stay at "now" while off, so re-enabling never replays what
                // was pressed in the meantime (fallback tail only; the push
                // handler simply ignores events while off).
                if (_pushFailed)
                {
                    Interlocked.Exchange(ref _lastRecordId, ReadLatestRecordId());
                }
                return;
            }

            if (!_stockAlive)
            {
                var pill = DetectFanJump();
                if (pill is not null)
                {
                    _dispatcher.TryEnqueue(() => Show(pill));
                }
            }

            if (_pushFailed && !_outLogBroken)
            {
                TailOutLog();
            }
        }
        catch
        {
            // A bad poll must never kill the poll loop.
        }
    }

    /// <summary>Local echo: lets app-driven actions show the pill too (deduped).</summary>
    internal void ShowLocal(OsdWindow.Pill pill) => Show(pill);

    // ------------------------------------------------------------- lock keys

    /// <summary>How long after a lock-key press its settle check may still correct the pill.</summary>
    private const int LockConfirmWindowS = 5;

    private const string LockGlyph = "\uE72E";   // Segoe Fluent Icons: Lock
    private const string UnlockGlyph = "\uE785"; // Segoe Fluent Icons: Unlock

    // What the last lock-key pill claimed, per key, so the settle check can correct it.
    private readonly Dictionary<int, (bool Toggled, DateTime At)> _lockShown = new();

    /// <summary>
    /// Caps / Num / Scroll Lock and Insert, from LockKeyMonitor: Windows itself,
    /// independent of the two sources above. Called on key-down with the state
    /// the press produces (Windows applies it once the hook chain has returned).
    /// Straight onto the pill window: one key-down is one pill, never queued
    /// behind the poll and never dropped for arriving soon after the
    /// previous one.
    /// </summary>
    internal void ShowLockKey(int vk, bool toggled, LockKeyMonitor.Timing timing = default)
    {
        var state = _state();
        var pill = LockPill(vk, toggled);
        if (!state.OsdEnabled || PausedForFullscreen(state) || pill is null || !LockKeyShown(state, vk))
        {
            return;
        }

        _lockShown[vk] = (toggled, DateTime.UtcNow);

        // One hook event is one press - nothing arrives twice here, so the
        // pill is shown directly (Show() drops a repeat of the same key).
        Present(pill, state);
        App.Log($"osd: lock key \"{pill.FullLabel}\" ({timing})");
    }

    /// <summary>
    /// Feedback for the OSD switch itself: a dedicated "OSD On" / "OSD Off"
    /// pill, independent of the enabled state and of every hotkey. Events
    /// written while the OSD is off are ignored by the push handler, so
    /// re-enabling never replays what was pressed in the meantime.
    /// </summary>
    internal void ShowMasterState(bool on)
    {
        var state = _state();
        _lastPillKey = "";
        _lastPillFallback = false;
        var text = on ? "OSD On" : "OSD Off";
        Present(new OsdWindow.Pill(on ? "osd_on" : "osd_off", null, text, text, null), state);
        App.Log($"osd: master switch -> {text.ToLowerInvariant()}");
    }

    private bool PausedForFullscreen(KbState state)
    {
        if (!state.OsdPauseInGames || !FullscreenGate.IsFullscreenAppRunning())
        {
            return false;
        }
        App.Log($"osd: pill suppressed ({FullscreenGate.Describe()})");
        return true;
    }

    private void Present(OsdWindow.Pill pill, KbState state) =>
        Osd.ShowPill(pill, state.OsdStyle, state.OsdBackdrop, state.OsdPosition, state.OsdAnimation);

    /// <summary>
    /// LockKeyMonitor.Settled: Windows did not end up in the toggle state the
    /// key-down pill announced. The pill is replaced with the real state. A
    /// press that settled as announced never gets here.
    /// </summary>
    internal void ConfirmLockKey(int vk, bool toggled)
    {
        if (vk == LockKeyMonitor.VkInsert)
        {
            // Nothing to confirm (LockKeyMonitor.Released, at key-up); this
            // only records whether Windows tracks a toggle for Insert.
            App.Log($"osd: insert released (Windows toggle bit: {toggled})");
            return;
        }

        if (_lockShown.TryGetValue(vk, out var shown) && shown.Toggled != toggled
            && (DateTime.UtcNow - shown.At).TotalSeconds < LockConfirmWindowS)
        {
            App.Log($"osd: lock key vk=0x{vk:X2} settled as toggled={toggled}; pill corrected");
            ShowLockKey(vk, toggled);
        }
    }

    /// <summary>
    /// Lock-key pill. Caps / Num / Scroll Lock take FluentFlyout's wording (key
    /// name + on/off) and its padlock idea, expressed as two glyphs: shut when
    /// on, open when off. Insert has no state to show - Windows keeps no toggle
    /// for it and every program decides for itself what Insert does - so it is
    /// a plain "pressed" pill, as in FluentFlyout.
    /// </summary>
    internal static OsdWindow.Pill? LockPill(int vk, bool toggled) => vk switch
    {
        LockKeyMonitor.VkCapsLock => LockPill("caps", "Caps Lock", toggled),
        LockKeyMonitor.VkNumLock => LockPill("num", "Num Lock", toggled),
        LockKeyMonitor.VkScrollLock => LockPill("scroll", "Scroll Lock", toggled),
        LockKeyMonitor.VkInsert => new OsdWindow.Pill("insert", "\uEF60", "Insert Pressed", "Insert", true),
        _ => null,
    };

    private static OsdWindow.Pill LockPill(string key, string name, bool toggled) => new(
        key + (toggled ? "_on" : "_off"),
        toggled ? LockGlyph : UnlockGlyph,
        name + (toggled ? " On" : " Off"),
        name.Split(' ')[0] + " LK",
        toggled);

    private static bool LockKeyShown(KbState state, int vk) => vk switch
    {
        LockKeyMonitor.VkCapsLock => state.OsdLockCaps,
        LockKeyMonitor.VkNumLock => state.OsdLockNum,
        LockKeyMonitor.VkScrollLock => state.OsdLockScroll,
        LockKeyMonitor.VkInsert => state.OsdLockInsert,
        _ => false,
    };

    // ------------------------------------------------- passive OS-level signals

    private bool? TouchpadState
    {
        get { lock (_stateGate) { return _touchpadOn; } }
        set { lock (_stateGate) { _touchpadOn = value; } }
    }

    private bool? AirplaneState
    {
        get { lock (_stateGate) { return _airplaneOn; } }
        set { lock (_stateGate) { _airplaneOn = value; } }
    }

    private bool? FnLockState
    {
        get { lock (_stateGate) { return _fnLockOn; } }
        set { lock (_stateGate) { _fnLockOn = value; } }
    }

    private bool? MicMuteState
    {
        get { lock (_stateGate) { return _micMuted; } }
        set { lock (_stateGate) { _micMuted = value; } }
    }

    private bool? FlexikeyState
    {
        get { lock (_stateGate) { return _flexikeyOn; } }
        set { lock (_stateGate) { _flexikeyOn = value; } }
    }

    private bool? BacklightTrackedOn
    {
        get { lock (_stateGate) { return _backlightTrackedOn; } }
        set { lock (_stateGate) { _backlightTrackedOn = value; } }
    }

    private int BacklightValue
    {
        get { lock (_stateGate) { return _backlightValue; } }
        set { lock (_stateGate) { _backlightValue = value; } }
    }

    private int BacklightStatus
    {
        get { lock (_stateGate) { return _backlightStatus; } }
        set { lock (_stateGate) { _backlightStatus = value; } }
    }

    private void ShowNow(OsdWindow.Pill pill)
    {
        if (_dispatcher.HasThreadAccess)
        {
            Show(pill);
        }
        else
        {
            _dispatcher.TryEnqueue(() => Show(pill));
        }
    }

    /// <summary>
    /// F1 press seen by LockKeyMonitor as the firmware's Ctrl+Win+F24 chord
    /// (ACPI\MSFT0001). Works with the stack alive and stashed. The pill shows
    /// the predicted toggle immediately (Fallback); a short settle check reads
    /// Windows' PrecisionTouchPad\Status\Enabled (the same value the stock
    /// TPStatus.exe writes) and corrects the pill only if the real state
    /// differs. When the registry does not move the press is tracked as a
    /// toggle.
    /// </summary>
    internal void ShowTrackpadSignal() => ShowTouchpadOptimistic("trackpad chord");

    private void ShowTouchpadOptimistic(string source)
    {
        if (!_state().OsdEnabled)
        {
            return;
        }

        var tracked = TouchpadState;
        var reg = ReadTouchpadOnFromRegistry();
        var alreadyMoved = reg is not null && tracked is not null && reg != tracked;
        var before = tracked ?? reg;
        bool? predicted = alreadyMoved ? reg : (before is not null ? !before : (bool?)null);

        var gen = Interlocked.Increment(ref _touchpadGen);
        TouchpadState = predicted;
        var pill = TouchpadPill(predicted) with { Fallback = true };
        App.Log($"osd: {source} -> {pill.FullLabel}");
        ShowNow(pill);

        if (!alreadyMoved)
        {
            _ = Task.Run(() => SettleTouchpadAsync(gen, before, predicted));
        }
    }

    private async Task SettleTouchpadAsync(int gen, bool? before, bool? predicted)
    {
        await _touchpadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool? os = null;
            var moved = false;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < SettleWindowMs)
            {
                if (gen != Volatile.Read(ref _touchpadGen))
                {
                    return; // a newer press owns the pill now
                }
                await Task.Delay(SettleStepMs).ConfigureAwait(false);
                os = ReadTouchpadOnFromRegistry();
                if (os is not null && (before is null || os != before))
                {
                    moved = true;
                    break;
                }
            }

            if (gen != Volatile.Read(ref _touchpadGen))
            {
                return;
            }

            var actual = moved ? os : predicted;
            TouchpadState = actual;
            if (actual != predicted)
            {
                var pill = TouchpadPill(actual);
                App.Log($"osd: trackpad corrected -> {pill.FullLabel}");
                _dispatcher.TryEnqueue(() => Show(pill));
            }
        }
        catch (Exception ex)
        {
            App.Log("osd: trackpad settle FAILED: " + ex.Message);
        }
        finally
        {
            _touchpadGate.Release();
        }
    }

    /// <summary>
    /// Fn+F11 press seen by RawHidMonitor as the HID\INTC816 [08 01] report.
    /// The report is a press signal only; the pill shows the predicted toggle
    /// immediately (Fallback) and settles against Windows' SystemRadioState
    /// (0 off / 1 on), correcting the pill only if the real state differs.
    /// When the stock stack is alive the OutLog state line
    /// (cmd=121 SubCMD=26 SetData=1/0) + Arg001^134 remain authoritative and
    /// replace the optimistic pill if they disagree.
    /// </summary>
    internal void ShowAirplaneReport() => ShowAirplaneOptimistic("airplane report");

    private void ShowAirplaneOptimistic(string source)
    {
        if (!_state().OsdEnabled)
        {
            return;
        }

        var tracked = AirplaneState;
        var reg = ReadAirplaneOnFromRegistry();
        var alreadyMoved = reg is not null && tracked is not null && reg != tracked;
        var before = tracked ?? reg;
        bool? predicted = alreadyMoved ? reg : (before is not null ? !before : (bool?)null);

        var gen = Interlocked.Increment(ref _airplaneGen);
        AirplaneState = predicted;
        var pill = AirplanePill(predicted) with { Fallback = true };
        App.Log($"osd: {source} -> {pill.FullLabel}");
        ShowNow(pill);

        if (!alreadyMoved)
        {
            _ = Task.Run(() => SettleAirplaneAsync(gen, before, predicted));
        }
    }

    private async Task SettleAirplaneAsync(int gen, bool? before, bool? predicted)
    {
        await _airplaneGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool? os = null;
            var moved = false;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < SettleWindowMs)
            {
                if (gen != Volatile.Read(ref _airplaneGen))
                {
                    return;
                }
                await Task.Delay(SettleStepMs).ConfigureAwait(false);
                os = ReadAirplaneOnFromRegistry();
                if (os is not null && (before is null || os != before))
                {
                    moved = true;
                    break;
                }
            }

            if (gen != Volatile.Read(ref _airplaneGen))
            {
                return;
            }

            var actual = moved ? os : predicted;
            AirplaneState = actual;
            if (actual != predicted)
            {
                var pill = AirplanePill(actual);
                App.Log($"osd: airplane corrected -> {pill.FullLabel}");
                _dispatcher.TryEnqueue(() => Show(pill));
            }
        }
        catch (Exception ex)
        {
            App.Log("osd: airplane settle FAILED: " + ex.Message);
        }
        finally
        {
            _airplaneGate.Release();
        }
    }

    /// <summary>HKCU PrecisionTouchPad\Status\Enabled (1 = touchpad on).</summary>
    private static bool? ReadTouchpadOnFromRegistry()
    {
        try
        {
            var value = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status",
                "Enabled", null);
            return value switch
            {
                int i => i == 1,
                long l => l == 1,
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>HKLM ...\Control\RadioManagement\SystemRadioState (default value: 0 off, 1 on).</summary>
    private static bool? ReadAirplaneOnFromRegistry()
    {
        try
        {
            var value = Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\RadioManagement\SystemRadioState",
                "", null);
            return value switch
            {
                int i => i != 0,
                long l => l != 0,
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------- OutLog lines

    private long ReadLatestRecordId()
    {
        try
        {
            // Start the tail at "now": only presses that happen while the app
            // runs become pills (a boot-time backlog would flash stale pills).
            var query = new EventLogQuery("OutLog", PathType.LogName, "*")
            {
                ReverseDirection = true,
            };
            using var reader = new EventLogReader(query);
            return reader.ReadEvent()?.RecordId ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Handles one OutLog message in arrival order (push thread, or the poll
    /// thread when the push fell back): ShowOSD names and Arg001 fallbacks
    /// enqueue a pill, state-bearing lines update the tracked backlight /
    /// touchpad / airplane state and never make a pill themselves (FnKey logs
    /// several of them at startup too).
    /// </summary>
    private void HandleOutLogLine(string msg)
    {
        msg = msg.TrimEnd('\r', '\n');
        if (msg.Length == 0)
        {
            return;
        }

        // "ShowOSD:osd_x" shows; "ShowOSD done:osd_x" is the dismiss.
        if (msg.StartsWith("ShowOSD:", StringComparison.Ordinal) &&
            !msg.StartsWith("ShowOSD done:", StringComparison.Ordinal))
        {
            var name = msg["ShowOSD:".Length..].Trim();
            if (IsLockKeyNotification(name, null))
            {
                return;
            }

            var pill = MapOsdName(name);
            if (pill is not null)
            {
                _dispatcher.TryEnqueue(() => Show(pill));
            }
            return;
        }

        if (msg.Contains("Arg001^", StringComparison.Ordinal))
        {
            var after = msg[(msg.IndexOf("Arg001^", StringComparison.Ordinal) + 7)..];
            var digits = new string(after.TakeWhile(char.IsDigit).ToArray());
            if (!int.TryParse(digits, out var value))
            {
                return;
            }

            var code = value & 0xFF;
            if (IsLockKeyNotification(null, code))
            {
                return;
            }

            // Arg001 fallbacks only for codes whose OSD line either never
            // comes (134 airplane, 131 Control Center) or carries the state in
            // the code itself (camera, fan, docking, silent, 3G, camera mic,
            // FlexiAccess, GPU OC). State-less codes (backlight, profile,
            // combo, Fn lock, mic, touchpad) are left to ShowOSD or to the
            // optimistic chord/report paths so a fallback can never race the
            // state-bearing pill.
            if (HasArg001Fallback(code))
            {
                ShowArg001(value, notify: false);
            }
            return;
        }

        TrackStateLines(msg);
    }

    private static bool HasArg001Fallback(int code) => code switch
    {
        134 or 131 => true,
        246 or 247 or 248 or 249 => true,
        143 or 112 or 64 or 106 or 107 or 58 => true,
        166 or 167 => true,
        222 or 223 => true,
        234 or 235 => true,
        301 or 302 or 303 or 304 => true,
        _ => false,
    };

    /// <summary>
    /// Fallback tail (only when the push subscription failed): reads new
    /// OutLog events with the old 250 ms query and feeds them through the same
    /// line handler, so behaviour matches the push path.
    /// </summary>
    private void TailOutLog()
    {
        try
        {
            // XPath record-id filter: the EventLog service itself skips past
            // the consumed events, so a quiet machine costs one indexed query.
            long from = Interlocked.Read(ref _lastRecordId);
            var query = new EventLogQuery("OutLog", PathType.LogName,
                $"*[System/EventRecordID > {from}]");
            using var reader = new EventLogReader(query);
            long maxId = from;

            while (reader.ReadEvent() is { } evt)
            {
                using (evt)
                {
                    maxId = Math.Max(maxId, evt.RecordId ?? 0);
                    var msg = evt.FormatDescription();
                    if (!string.IsNullOrEmpty(msg))
                    {
                        HandleOutLogLine(msg);
                    }
                }
            }

            // Never moves backwards: the push handler advances the same cursor.
            AdvanceRecordId(maxId);
        }
        catch (Exception ex) when (ex is EventLogNotFoundException or EventLogInvalidDataException
            or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _outLogBroken = true;
            App.Log("osd: OutLog unavailable (" + ex.GetType().Name + "); tail disabled");
        }
        catch
        {
            // Transient (log cleared mid-read etc.) - retry next tick.
        }
    }

    /// <summary>
    /// State-bearing OutLog lines (no pills of their own):
    /// - Clevo^Brightness^N (1-4 = 47/95/143/191) and RGB KB SetBrightnessValue=V (0-191)
    /// - Clevo^Status^N (backlight on/off)
    /// - WMI_Write cmd=121 SubCMD=26 SetData=1/0 (airplane on/off)
    /// - UpdateTouchPadStatus, status= N (touchpad on/off)
    /// </summary>
    private void TrackStateLines(string msg)
    {
        if (msg.Contains("Clevo^Brightness^", StringComparison.Ordinal))
        {
            if (TryParseIntAfter(msg, "Clevo^Brightness^", out var level))
            {
                BacklightValue = BacklightValueForLevel(level);
            }
        }
        else if (msg.Contains("RGB KB SetBrightnessValue=", StringComparison.Ordinal))
        {
            if (TryParseIntAfter(msg, "RGB KB SetBrightnessValue=", out var value))
            {
                BacklightValue = Math.Clamp(value, 0, BacklightMax);
            }
        }
        else if (msg.Contains("Clevo^Status^", StringComparison.Ordinal))
        {
            if (TryParseIntAfter(msg, "Clevo^Status^", out var status))
            {
                BacklightStatus = status;
                BacklightTrackedOn = status != 0;
            }
        }
        else if (msg.Contains("cmd=121 SubCMD=26 SetData=", StringComparison.Ordinal))
        {
            if (TryParseIntAfter(msg, "cmd=121 SubCMD=26 SetData=", out var state))
            {
                AirplaneState = state != 0;
            }
        }
        else if (msg.Contains("UpdateTouchPadStatus", StringComparison.Ordinal)
            && TryParseIntAfter(msg, "status=", out var status))
        {
            TouchpadState = status != 0;
        }
    }

    private static bool TryParseIntAfter(string msg, string marker, out int value)
    {
        value = 0;
        var idx = msg.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
        {
            return false;
        }

        var after = msg[(idx + marker.Length)..].TrimStart();
        var digits = new string(after.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out value);
    }

    // ------------------------------------------------------- stash fan-jump

    /// <summary>Advances the OutLog cursor; it never moves backwards.</summary>
    private void AdvanceRecordId(long id)
    {
        var current = Interlocked.Read(ref _lastRecordId);
        while (id > current)
        {
            var seen = Interlocked.CompareExchange(ref _lastRecordId, id, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    /// <summary>
    /// Fn+F1 under Stash → the Fan Maximum / Fan Auto pill (or null). Two
    /// passive sources from the helper's 1 Hz hardware.ini telemetry:
    /// 1. EcFanMode: the EC's AppSettings 4,5 fan-mode byte readback (stock
    ///    values 0 auto / 1 max / 6 custom / 9 IQST) - a move to max or away
    ///    from it is the firmware toggle.
    /// 2. Hardened duty-jump fallback (also covers an EC that does not persist
    ///    the byte): a sudden >= 20 raw duty jump into the 255 ceiling from
    ///    <= 235 within one sample, or the reverse drop, with both fans at the
    ///    ceiling on the max transition. Natural ramps move ~10/s.
    /// </summary>
    private OsdWindow.Pill? DetectFanJump()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastFanCheck).TotalMilliseconds < StashFanPollMs)
        {
            return null;
        }

        _lastFanCheck = now;
        try
        {
            var hw = HardwareBridge.Read();
            if (!hw.FileExists || hw.Fan1Duty < 0)
            {
                return null; // telemetry absent (helper down) - nothing to diff
            }

            if (FnEventClient.ReadStateFile() == FnEventClient.EngineState.Owned)
            {
                // The standalone engine already shows the Fn+F1 pill from the
                // Arg001 notify (143/112); diffing telemetry here would repeat it.
                _lastEcFanMode = hw.EcFanMode;
                _lastDuty = hw.Fan1Duty;
                _lastDutyAt = now;
                return null;
            }

            OsdWindow.Pill? pill = null;

            // 1. EC fan-mode byte readback: an authoritative state change, so
            // no cooldown (a quick second Fn+F1 must show the reverse pill).
            var ecMode = hw.EcFanMode;
            if (_lastEcFanMode == -2)
            {
                _lastEcFanMode = ecMode;
            }
            else if (ecMode >= 0 && _lastEcFanMode >= 0 && ecMode != _lastEcFanMode)
            {
                var isMax = ecMode == 1;
                var wasMax = _lastEcFanMode == 1;
                if (isMax && !wasMax)
                {
                    pill = FanMaxPill();
                }
                else if (!isMax && wasMax)
                {
                    pill = FanAutoPill();
                }

                _lastEcFanMode = ecMode;
            }
            else if (ecMode >= 0)
            {
                _lastEcFanMode = ecMode;
            }

            // 2. Hardened duty-jump fallback.
            var duty = hw.Fan1Duty;
            if (pill is null && _lastDuty >= 0 && (now - _lastFanPillAt).TotalSeconds >= FanPillCooldownS)
            {
                var gapMs = (now - _lastDutyAt).TotalMilliseconds;
                if (gapMs <= FanJumpMaxGapMs)
                {
                    if (_lastDuty <= FanJumpFloor && duty >= FanJumpCeiling
                        && duty - _lastDuty >= FanJumpMinDelta && hw.Fan2Duty >= FanJumpCeiling - 5)
                    {
                        pill = FanMaxPill();
                    }
                    else if (_lastDuty >= FanJumpCeiling && duty <= FanJumpFloor
                        && _lastDuty - duty >= FanJumpMinDelta)
                    {
                        pill = FanAutoPill();
                    }
                }
            }

            if (pill is not null)
            {
                _lastFanPillAt = now;
            }

            _lastDuty = duty;
            _lastDutyAt = now;
            return pill;
        }
        catch
        {
            // Telemetry read hiccup - skip a beat.
            return null;
        }
    }

    private void RefreshStockAlive()
    {
        if ((DateTime.UtcNow - _lastProcessCheck).TotalSeconds < 5)
        {
            return;
        }

        _lastProcessCheck = DateTime.UtcNow;
        try
        {
            var alive = Process.GetProcessesByName("DCHUService").Length > 0;
            if (alive != _stockAlive)
            {
                // Baseline both fan sources on every mode transition so the
                // first Fn+F1 after Stash (or after Restore) diffs cleanly.
                var hw = HardwareBridge.Read();
                _lastDuty = hw.Fan1Duty;
                _lastDutyAt = DateTime.UtcNow;
                _lastEcFanMode = hw.EcFanMode >= 0 ? hw.EcFanMode : -2;
                _lastFanPillAt = DateTime.MinValue;
            }

            _stockAlive = alive;
        }
        catch
        {
            // Assume stock alive; the OutLog push stays authoritative.
        }
    }

    // ------------------------------------------------------------- pill maps

    /// <summary>
    /// The stock stack's lock-key notifications: Arg001 199-204 (Num off/on,
    /// Caps off/on, Scroll off/on) and ShowOSD:osd_caps_* / osd_num_* /
    /// osd_scr_*. Lock keys come from Windows itself (LockKeyMonitor), which
    /// works under Stash too - a pill from here would replace that one about
    /// 150 ms after it appears.
    /// </summary>
    private static bool IsLockKeyNotification(string? osdName, int? code) =>
        code is >= 199 and <= 204
        || (osdName is not null
            && (osdName.StartsWith("osd_caps", StringComparison.OrdinalIgnoreCase)
                || osdName.StartsWith("osd_num", StringComparison.OrdinalIgnoreCase)
                || osdName.StartsWith("osd_scr", StringComparison.OrdinalIgnoreCase)));

    private void Show(OsdWindow.Pill pill)
    {
        var state = _state();
        if (!state.OsdEnabled)
        {
            return;
        }
        var now = DateTime.UtcNow;
        if (pill.Key == _lastPillKey && (now - _lastPillAt).TotalMilliseconds < DuplicateWindowMs
            && !(_lastPillFallback && !pill.Fallback))
        {
            return; // the same key logged twice per press (Arg001 + ShowOSD across ticks)
        }

        _lastPillKey = pill.Key;
        _lastPillAt = now;
        _lastPillFallback = pill.Fallback;
        if (PausedForFullscreen(state))
        {
            return;
        }

        App.Log($"osd: pill \"{pill.FullLabel}\" (key={pill.Key}{(pill.Fallback ? ", fallback" : "")})");
        Present(pill, state);
    }

    private static OsdWindow.Pill FanMaxPill() => new("fan_max", "\uEC4A", "Fan Maximum", "Fan Max", true);

    private static OsdWindow.Pill FanAutoPill() => new("fan_auto", "\uEC4A", "Fan Auto", "Fan Auto", false);

    private static OsdWindow.Pill FanTurboPill() => new("fan_turbo", "\uEC4A", "Fan Turbo", "Fan Turbo", true);

    private static OsdWindow.Pill FanMaxQPill() => new("fan_maxq", "\uEC4A", "Fan Max-Q", "Fan Max-Q", true);

    private static OsdWindow.Pill FanCustomPill() => new("fan_custom", "\uEC4A", "Fan Custom", "Fan Custom", true);

    private static OsdWindow.Pill FanSilentPill() => new("fan_silent", "\uEC4A", "Fan Silent", "Fan Silent", true);

    private static OsdWindow.Pill FanDustPill() => new("fan_dust", "\uEC4A", "Fan Anti-Dust", "Fan Anti-Dust", true);

    private static OsdWindow.Pill TouchpadPill(bool? on) => on switch
    {
        true => new OsdWindow.Pill("touchpad_on", "\uE7C9", "Touchpad On", "Touchpad", true),
        false => new OsdWindow.Pill("touchpad_off", "\uE7C9", "Touchpad Off", "Touchpad", false),
        _ => new OsdWindow.Pill("touchpad", "\uE7C9", "Touchpad", "Touchpad", true, true),
    };

    private static OsdWindow.Pill AirplanePill(bool? on) => on switch
    {
        true => new OsdWindow.Pill("airplane_on", "\uE709", "Airplane Mode On", "Airplane On", true),
        false => new OsdWindow.Pill("airplane_off", "\uE709", "Airplane Mode Off", "Airplane Off", false),
        _ => new OsdWindow.Pill("airplane", "\uE709", "Airplane Mode", "Airplane", true, true),
    };

    private static OsdWindow.Pill CameraPill(bool on) => new(
        on ? "camera_on" : "camera_off", "\uE722", on ? "Camera On" : "Camera Off", "Camera", on);

    private static OsdWindow.Pill CameraMicPill(bool on) => new(
        on ? "cameramic_on" : "cameramic_off", "\uE722",
        on ? "Built-in Camera Mic On" : "Built-in Camera Mic Off", "Camera Mic", on);

    private static OsdWindow.Pill DockingPill(bool on) => new(
        on ? "docking_on" : "docking_off", "\uE952",
        on ? "Docking Station Plugged" : "Docking Station Unplugged", "Docking", on);

    private static OsdWindow.Pill SilentPill(bool on) => new(
        on ? "silent_on" : "silent_off", "\uE708", on ? "Silent" : "Silent Off", on ? "Silent" : "Silent Off", on);

    private static OsdWindow.Pill ThreeGPill(bool on) => new(
        on ? "3g_on" : "3g_off", on ? "\uE870" : "\uE871", on ? "3G On" : "3G Off", on ? "3G On" : "3G Off", on);

    private static OsdWindow.Pill FlexiAccessPill(bool on) => new(
        on ? "flexiaccess_on" : "flexiaccess_off", "\uE8EA",
        on ? "FlexiAccess On" : "FlexiAccess Off", "FlexiAccess", on);

    private static OsdWindow.Pill GpuOcPill(bool on) => new(
        on ? "gc_on" : "gc_off", "\uE950", on ? "GPU OC On" : "GPU OC Off", "GPU OC", on);

    private static OsdWindow.Pill GpsPill(bool on) => new(
        on ? "gps_on" : "gps_off", "\uE707", on ? "GPS On" : "GPS Off", "GPS", on);

    private static OsdWindow.Pill WirelessPill(bool on) => new(
        on ? "wireless_on" : "wireless_off", "\uE701", on ? "Wireless On" : "Wireless Off", "Wireless", on);

    private static OsdWindow.Pill BluetoothPill(bool on) => new(
        on ? "bluetooth_on" : "bluetooth_off", "\uE702", on ? "Bluetooth On" : "Bluetooth Off", "Bluetooth", on);

    private static OsdWindow.Pill FlexikeyPill(bool on) => new(
        on ? "combo_on" : "combo_off", "\uE92E", on ? "Flexikey On" : "Flexikey Off", "Flexikey", on);

    // Stock label table (spec-fnkey.md §1.2) inverts the Fn-lock names:
    // osd_fn_off is labelled "FN LOCK" and osd_fn_on "FN UNLOCK".
    private static OsdWindow.Pill FnLockPill(bool locked) => locked
        ? new OsdWindow.Pill("fn_lock", LockGlyph, "Fn Lock", "Fn Lock", true)
        : new OsdWindow.Pill("fn_unlock", UnlockGlyph, "Fn Unlock", "Fn Unlock", false);

    private static OsdWindow.Pill MicPill(bool muted) => muted
        ? new OsdWindow.Pill("mic_mute", "\uEC54", "Mic Mute", "Mic Mute", false)
        : new OsdWindow.Pill("mic_unmute", "\uEC71", "Mic Unmute", "Mic Unmute", true);

    private static OsdWindow.Pill TpLedPill(bool on) => new(
        on ? "tp_led_on" : "tp_led_off", "\uEFA5", on ? "Touchpad LED On" : "Touchpad LED Off", "Touchpad LED", on);

    private static OsdWindow.Pill ProfilePill(string name, string glyph, string label) =>
        new("profile_" + name, glyph, label, label, true);

    private static int BacklightValueForLevel(int level) => level switch
    {
        <= 0 => 0,
        1 => 47,
        2 => 95,
        3 => 143,
        _ => BacklightMax,
    };

    private static OsdWindow.Pill BacklightPill(int value)
    {
        if (value <= 0)
        {
            return new OsdWindow.Pill("backlight_0", "\uE706", "Backlight Off", "Backlight", false);
        }

        var clamped = Math.Clamp(value, 1, BacklightMax);
        var percent = Math.Clamp((int)Math.Round(clamped * 100.0 / BacklightMax), 1, 100);
        var label = $"Backlight {percent}%";
        return new OsdWindow.Pill($"backlight_{percent}", "\uE706", label, label, true);
    }

    private OsdWindow.Pill BacklightOnPill() =>
        BacklightValue > 0
            ? BacklightPill(BacklightValue)
            : new OsdWindow.Pill("backlight_on", "\uE706", "Backlight On", "Backlight", true);

    private OsdWindow.Pill BacklightStepPill(bool low)
    {
        var value = BacklightValue;
        if (value > 0)
        {
            return BacklightPill(value);
        }
        if (BacklightStatus == 0)
        {
            return BacklightPill(0);
        }
        return low
            ? new OsdWindow.Pill("backlight_low", "\uE706", "Backlight Low", "Backlight", false)
            : new OsdWindow.Pill("backlight_high", "\uE706", "Backlight High", "Backlight", true);
    }

    /// <summary>Stock OSD name → pill (full stock label table, spec-fnkey.md §1.2). Unknown names degrade to a generic pill.</summary>
    internal OsdWindow.Pill? MapOsdName(string name)
    {
        var key = name.Trim().ToLowerInvariant();
        switch (key)
        {
            case "osd_fan_speed_max":
                return FanMaxPill();
            case "osd_fan_speed_auto":
            case "osd_fan_speed_auto_soundperformance":
            case "osd_fan_speed_auto_soundsaver":
                return FanAutoPill();
            case "osd_fan_speed_turbo":
                return FanTurboPill();
            case "osd_fan_speed_maxq":
                return FanMaxQPill();
            case "osd_fan_speed_custom":
                return FanCustomPill();
            case "osd_fan_speed_silent":
                return FanSilentPill();
            case "osd_fan_speed_antidustruning":
                return FanDustPill();

            case "osd_backlight_off":
                BacklightTrackedOn = false;
                return BacklightPill(0);
            case "osd_backlight_on":
                BacklightTrackedOn = true;
                return BacklightOnPill();
            case "osd_backlight_low":
                BacklightTrackedOn = true;
                return BacklightStepPill(low: true);
            case "osd_backlight_high":
                BacklightTrackedOn = true;
                return BacklightStepPill(low: false);
            case "osd_backlight_0":
            case "osd_backlight_1":
            case "osd_backlight_2":
            case "osd_backlight_3":
            case "osd_backlight_4":
            case "osd_backlight_5":
            {
                var level = key[^1] - '0';
                BacklightTrackedOn = level != 0;
                return BacklightPill(BacklightValueForLevel(level));
            }

            case "osd_touchpad_off":
                TouchpadState = false;
                return TouchpadPill(false);
            case "osd_touchpad_on":
                TouchpadState = true;
                return TouchpadPill(true);
            case "osd_camera_on":
                return CameraPill(true);
            case "osd_camera_off":
                return CameraPill(false);
            case "osd_cameramic_on":
                return CameraMicPill(true);
            case "osd_cameramic_off":
                return CameraMicPill(false);
            case "osd_airplane_on":
                AirplaneState = true;
                return AirplanePill(true);
            case "osd_airplane_off":
                AirplaneState = false;
                return AirplanePill(false);

            case "osd_docking_on":
                return DockingPill(true);
            case "osd_docking_off":
                return DockingPill(false);
            case "osd_flexiaccess_on":
                return FlexiAccessPill(true);
            case "osd_flexiaccess_off":
                return FlexiAccessPill(false);
            case "osd_gc_on":
                return GpuOcPill(true);
            case "osd_gc_off":
                return GpuOcPill(false);
            case "osd_gps_on":
                return GpsPill(true);
            case "osd_gps_off":
                return GpsPill(false);
            case "osd_wireless_on":
                return WirelessPill(true);
            case "osd_wireless_off":
                return WirelessPill(false);
            case "osd_bluetooth_on":
                return BluetoothPill(true);
            case "osd_bluetooth_off":
                return BluetoothPill(false);
            case "osd_3g_on":
                return ThreeGPill(true);
            case "osd_3g_off":
                return ThreeGPill(false);
            case "osd_silent_on":
                return SilentPill(true);
            case "osd_silent_off":
                return SilentPill(false);
            case "osd_combo_on":
                FlexikeyState = true;
                return FlexikeyPill(true);
            case "osd_combo_off":
                FlexikeyState = false;
                return FlexikeyPill(false);

            // Stock's inverted Fn-lock names (see FnLockPill).
            case "osd_fn_off":
            case "osd_fn_lock_enable":
            case "mcj_fnlock":
                FnLockState = true;
                return FnLockPill(true);
            case "osd_fn_on":
            case "osd_fn_lock_disable":
            case "mcj_fnunlock":
                FnLockState = false;
                return FnLockPill(false);

            case "mcj_micmute":
            case "thirdwave_micmute":
                MicMuteState = true;
                return MicPill(true);
            case "thirdwave_micunmute":
                MicMuteState = false;
                return MicPill(false);

            case "osd_tp_led_on":
                return TpLedPill(true);
            case "osd_tp_led_off":
                return TpLedPill(false);
            case "osd_mute":
            case "osd_volume_mute":
                return new OsdWindow.Pill("mute", "\uE74F", "Mute", "Mute", false);
            case "osd_volume":
                return new OsdWindow.Pill("volume", "\uE767", "Volume", "Volume", true);
            case "osd_volume_max":
                return new OsdWindow.Pill("volume_max", "\uE995", "Volume Max", "Volume Max", true);
            case "osd_volume_min":
                return new OsdWindow.Pill("volume_min", "\uE992", "Volume Min", "Volume Min", true);
            case "osd_brightness":
                return new OsdWindow.Pill("brightness", "\uE706", "Brightness", "Brightness", true);
            case "osd_brightness_max":
                return new OsdWindow.Pill("brightness_max", "\uE706", "Brightness Max", "Brightness Max", true);
            case "osd_brightness_min":
                return new OsdWindow.Pill("brightness_min", "\uE706", "Brightness Min", "Brightness Min", true);
            case "osd_battery_on":
                return new OsdWindow.Pill("battery_on", "\uE862", "Battery On", "Battery On", true);
            case "osd_battery_off":
                return new OsdWindow.Pill("battery_off", "\uE850", "Battery Off", "Battery Off", false);

            // ODM ModeType profiles. The stock FnKey enum spells Performance
            // "peformance" and suffixes the ModeType-3 names with 2; the app
            // labels byte 3 "Balanced" (CCC's "Entertainment" slot) and byte 1
            // "Battery" ("Power Saving").
            case "osd_entetainment2":
            case "osd_balanced":
            case "osd_balanced2":
            case "osd_entertainment":
            case "osd_entertainment2":
            case "osd_epson_balanced":
                return ProfilePill("balanced", "\uE9E9", "Balanced");
            case "osd_peformance2":
            case "osd_peformance":
            case "osd_performance":
            case "osd_performance2":
            case "osd_epson_peformance":
            case "osd_epson_performance":
                return ProfilePill("performance", "\uEC4A", "Performance");
            case "osd_powersaving2":
            case "osd_powersaving":
            case "osd_power_saving":
                return ProfilePill("battery", "\uE8BE", "Battery");
            case "osd_quiet2":
            case "osd_quiet":
            case "osd_epson_quiet":
                return ProfilePill("silent", "\uE708", "Silent");
            case "osd_quiet_plus":
            case "osd_quiet_plus2":
                return ProfilePill("silent_plus", "\uE708", "Silent Plus");
            case "osd_gaming":
            case "osd_epson_gaming":
                return ProfilePill("gaming", "\uE7FC", "Gaming");

            default:
                return PrettifyUnknown(name);
        }
    }

    private static OsdWindow.Pill? PrettifyUnknown(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var text = name.StartsWith("osd_", StringComparison.OrdinalIgnoreCase) ? name["osd_".Length..] : name;
        text = text.TrimEnd();
        while (text.Length > 0 && char.IsDigit(text[^1]))
        {
            text = text[..^1]; // strip variant suffixes (osd_entetainment2)
        }

        if (text.Length == 0)
        {
            return null;
        }

        var label = char.ToUpperInvariant(text[0]) + text[1..].Replace('_', ' ');
        return new OsdWindow.Pill("osd:" + name, "\uE765", label, label, true);
    }

    /// <summary>
    /// Seeds the tracked backlight state before ShowArg001 for helper-engine
    /// events (under Stash there are no OutLog Clevo^Brightness^N /
    /// RGB KB SetBrightnessValue= / Clevo^Status^N state lines to track).
    /// </summary>
    internal void SeedBacklight(bool? on, int value)
    {
        if (on is { } state)
        {
            BacklightStatus = state ? 1 : 0;
            BacklightTrackedOn = state;
        }

        if (value >= 0)
        {
            BacklightValue = Math.Clamp(value, 0, 255);
        }
    }

    /// <summary>Seeds the tracked Fn-lock state before ShowArg001(37) (the mapper flips it).</summary>
    internal void SeedFnLock(bool locked) => FnLockState = locked;

    // ------------------------------------------------------- Arg001 mapping

    /// <summary>
    /// Display entry point for the standalone Fn engine (and the OutLog
    /// Arg001 fallbacks): maps an Arg001 value (low byte = code, high byte =
    /// subcode) to the stock-parity pill for every code that produces an OSD
    /// in the stock dispatch table (spec-fnkey.md §2.2) and shows it through
    /// the same dedup/fullscreen logic as the OutLog path. notify=true marks
    /// an event delivered by the helper engine. State-dependent codes: 89
    /// reads State.PowerProfile (set it before calling if the engine applied
    /// the profile); 37 (Fn lock), 38 (mic mute) and 123 (Flexikey) flip the
    /// tracked state (seeded from the helper readback / CoreAudio /
    /// FlexikeyService on first use); 93/252/253 (touchpad) and 134 (airplane)
    /// show the predicted state and settle against Windows' registry. Call
    /// after applying the action, as stock does.
    /// </summary>
    public void ShowArg001(int value, bool notify = false)
    {
        try
        {
            if (!_state().OsdEnabled)
            {
                return;
            }

            var code = value & 0xFF;
            var sub = (value >> 8) & 0xFF;

            if (code is 199 or 200 or 201 or 202 or 203 or 204)
            {
                var vk = code switch
                {
                    199 or 200 => LockKeyMonitor.VkNumLock,
                    201 or 202 => LockKeyMonitor.VkCapsLock,
                    _ => LockKeyMonitor.VkScrollLock,
                };
                if (!LockKeyShown(_state(), vk))
                {
                    return;
                }
            }

            if (code is 93 or 252 or 253)
            {
                if (notify)
                {
                    App.Log($"osd: arg001^0x{value:X} (notify) touchpad");
                }
                ShowTouchpadOptimistic("arg001 touchpad");
                return;
            }

            if (code == 134 && notify)
            {
                ShowAirplaneOptimistic("arg001 airplane");
                return;
            }

            var pill = MapArg001(code, sub);
            if (pill is null)
            {
                return;
            }

            if (notify)
            {
                App.Log($"osd: arg001^0x{value:X} (notify) -> {pill.FullLabel}");
            }

            _dispatcher.TryEnqueue(() => Show(pill));
        }
        catch (Exception ex)
        {
            App.Log("osd: ShowArg001 FAILED: " + ex.Message);
        }
    }

    /// <summary>
    /// Arg001 code → pill (fallback=true: the authoritative ShowOSD pill, when
    /// one follows, replaces it in place). Covers every stock code that shows
    /// an OSD; state-only codes read the live state where the code itself
    /// does not carry it.
    /// </summary>
    internal OsdWindow.Pill? MapArg001(int code, int sub)
    {
        switch (code)
        {
            case 143:
                return FanMaxPill() with { Fallback = true };
            case 112:
                return FanAutoPill() with { Fallback = true };
            case 58:
                return FanTurboPill() with { Fallback = true };
            case 106:
                return FanMaxQPill() with { Fallback = true };
            case 107:
                return FanCustomPill() with { Fallback = true };
            case 64:
                return FanDustPill() with { Fallback = true };
            case 246:
                return CameraPill(false) with { Fallback = true };
            case 247:
                return CameraPill(true) with { Fallback = true };
            case 248:
                return CameraMicPill(false) with { Fallback = true };
            case 249:
                return CameraMicPill(true) with { Fallback = true };
            case 166:
                return DockingPill(true) with { Fallback = true };
            case 167:
                return DockingPill(false) with { Fallback = true };
            case 222:
                return SilentPill(true) with { Fallback = true };
            case 223:
                return SilentPill(false) with { Fallback = true };
            case 234:
                return ThreeGPill(false) with { Fallback = true };
            case 235:
                return ThreeGPill(true) with { Fallback = true };
            case 301:
                return FlexiAccessPill(true) with { Fallback = true };
            case 302:
                return FlexiAccessPill(false) with { Fallback = true };
            case 303:
                return GpuOcPill(true) with { Fallback = true };
            case 304:
                return GpuOcPill(false) with { Fallback = true };

            // Codes with no ShowOSD line in stock.
            case 134:
                return AirplanePill(AirplaneState) with { Fallback = true };
            case 131:
                return new OsdWindow.Pill("cc", "\uE765", "Control Center", "CC", true, true);

            // State-dependent codes: the live state at call time.
            case 89:
                return ProfileCyclePill() with { Fallback = true };
            case 37:
                return FnLockPill(ToggleFnLock()) with { Fallback = true };
            case 38:
                return MicPill(ToggleMicMute()) with { Fallback = true };
            case 123:
                return FlexikeyPill(ToggleFlexikey()) with { Fallback = true };
            case 129:
            case 32:
                BacklightStatus = 1;
                BacklightTrackedOn = true;
                return BacklightStepPill(low: true) with { Fallback = true };
            case 130:
            case 33:
                BacklightStatus = 1;
                BacklightTrackedOn = true;
                return BacklightStepPill(low: false) with { Fallback = true };
            case 63:
            case 138:
            case 158:
            case 159:
                return BacklightTogglePill() with { Fallback = true };
            case 199:
                return LockArgPill(LockKeyMonitor.VkNumLock, false);
            case 200:
                return LockArgPill(LockKeyMonitor.VkNumLock, true);
            case 201:
                return LockArgPill(LockKeyMonitor.VkCapsLock, false);
            case 202:
                return LockArgPill(LockKeyMonitor.VkCapsLock, true);
            case 203:
                return LockArgPill(LockKeyMonitor.VkScrollLock, false);
            case 204:
                return LockArgPill(LockKeyMonitor.VkScrollLock, true);

            default:
                return null;
        }
    }

    private static OsdWindow.Pill? LockArgPill(int vk, bool toggled) =>
        LockPill(vk, toggled) is { } pill ? pill with { Fallback = true } : null;

    private OsdWindow.Pill ProfileCyclePill()
    {
        var profile = _state().PowerProfile;
        return profile switch
        {
            0 or 4 => ProfilePill("silent", "\uE708", "Silent"),
            1 => ProfilePill("battery", "\uE8BE", "Battery"),
            2 => ProfilePill("performance", "\uEC4A", "Performance"),
            _ => ProfilePill("balanced", "\uE9E9", "Balanced"),
        };
    }

    private bool ToggleFnLock()
    {
        var cur = FnLockState;
        if (cur is null)
        {
            try
            {
                var hw = HardwareBridge.Read();
                cur = hw.FnLock >= 0 ? hw.FnLock == 1 : false;
            }
            catch
            {
                cur = false;
            }
        }
        var next = !cur.Value;
        FnLockState = next;
        return next;
    }

    private bool ToggleMicMute()
    {
        var cur = MicMuteState;
        if (cur is null)
        {
            cur = ReadCaptureMute() ?? false;
        }
        var next = !cur.Value;
        MicMuteState = next;
        return next;
    }

    private bool ToggleFlexikey()
    {
        var cur = FlexikeyState;
        if (cur is null)
        {
            var enabled = false;
            try
            {
                enabled = FlexikeyService.Instance.State.Enabled;
            }
            catch
            {
                // Service not ready: fall through to the helper readback.
            }
            if (!enabled)
            {
                try
                {
                    var hw = HardwareBridge.Read();
                    if (hw.FlexikeyKbEnable >= 0 || hw.FlexikeyMouseEnable >= 0)
                    {
                        enabled = hw.FlexikeyKbEnable == 1 || hw.FlexikeyMouseEnable == 1;
                    }
                }
                catch
                {
                    // Best effort only.
                }
            }
            cur = enabled;
        }
        var next = !cur.Value;
        FlexikeyState = next;
        return next;
    }

    private OsdWindow.Pill BacklightTogglePill()
    {
        var status = BacklightStatus;
        var value = BacklightValue;
        bool current;
        if (status >= 0)
        {
            current = status != 0;
        }
        else if (value >= 0)
        {
            current = value > 0;
        }
        else
        {
            current = BacklightTrackedOn ?? true;
        }
        var next = !current;
        BacklightStatus = next ? 1 : 0;
        BacklightTrackedOn = next;
        return next ? BacklightOnPill() : BacklightPill(0);
    }

    /// <summary>Capture-endpoint mute state via CoreAudio (read-only); null when unavailable.</summary>
    private static bool? ReadCaptureMute()
    {
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.GetDefaultAudioEndpoint(1, 0, out var device) != 0 || device is null)
            {
                return null;
            }
            var iid = typeof(IAudioEndpointVolume).GUID;
            if (device.Activate(ref iid, 23, IntPtr.Zero, out var obj) != 0 || obj is not IAudioEndpointVolume volume)
            {
                return null;
            }
            return volume.GetMute(out var muted) == 0 ? muted : null;
        }
        catch
        {
            return null;
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        [PreserveSig] int GetVolumeStepInfo(out uint step, out uint stepCount);
        [PreserveSig] int VolumeStepUp(ref Guid eventContext);
        [PreserveSig] int VolumeStepDown(ref Guid eventContext);
        [PreserveSig] int QueryHardwareSupport(out uint mask);
        [PreserveSig] int GetVolumeRange(out float min, out float max, out float inc);
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            if (_watcher is not null)
            {
                _watcher.EventRecordWritten -= OnOutLogEvent;
                _watcher.Enabled = false;
                _watcher.Dispose();
                _watcher = null;
            }
        }
        catch
        {
            // Best effort only.
        }
    }
}
