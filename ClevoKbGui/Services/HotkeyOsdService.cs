using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using Microsoft.UI.Dispatching;

namespace ClevoKbGui.Services;

/// <summary>
/// Notification source for the native OSD. Sources, all passive:
///
/// 1. CCDCHUService OutLog tail (stock hotkey stack alive): the service logs
///    "ShowOSD:osd_&lt;name&gt;" once per press plus the raw "Arg001^&lt;code&gt;"
///    notification. The osd names are the stock OSD's own labels - they map 1:1
///    to our pill (osd_fan_speed_max, osd_backlight_high, osd_touchpad_off,
///    osd_camera_on, osd_entetainment2 [the ModeType-3 profile the app calls
///    "Balanced"], ...). State-bearing lines in the same log refine the pills:
///    "Clevo^Brightness^N" / "RGB KB SetBrightnessValue=V" carry the keyboard
///    backlight level (N 1-4 = 47/95/143/191 = 25/50/75/100 % of 191), and
///    "Fnkey:WMI_Write cmd=121 SubCMD=26 SetData=1/0" carries the airplane
///    state ~70 ms before Arg001^134.
/// 2. Passive OS-level signals (survive Stash): LockKeyMonitor's keyboard hook
///    sees the Ctrl+Win+F24 chord that ACPI\MSFT0001 emits on every F1
///    (touchpad) press, and RawHidMonitor sees the HID\INTC816 [08 01] report
///    emitted on every Fn+F11 (airplane) press. The state comes from Windows'
///    own registry (PrecisionTouchPad\Status\Enabled and SystemRadioState),
///    falling back to tracking the press when the registry does not move.
/// 3. Fan readback from the helper's 1 Hz telemetry (Stash active): with
///    CCDCHUService dead there are no OutLog entries at all - the EC's notify
///    latch has no reader, so Fn+F1's firmware fan toggle is detected after the
///    fact from hardware.ini: the EC fan-mode byte (AppSettings 4,5 readback,
///    written by the helper's Poll) when it moves, plus a hardened duty-jump
///    fallback (auto mode ramps ~10/s; a &gt;= 20 jump to the 255 ceiling in one
///    sample is the Fn+F1 signature).
///
/// The OSD shows ONE pill at a time (the mockup frames are variant sets, not
/// stacked lists - corrected 2026-11-29). When several presses land in one
/// poll batch, the MOST RECENT one wins - the pill replaces in place, never
/// stacks.
///
/// A fourth source shares none of that plumbing: Caps / Num / Scroll Lock and
/// Insert come from Windows itself (LockKeyMonitor) and work the same whether
/// the stock stack is running, stashed or uninstalled.
///
/// Display-only: this service never originates EC/bridge traffic and never
/// replicates captured codes - it only reads logs, Windows' own state and the
/// helper's telemetry file, per the standing safety rule.
/// </summary>
public sealed class HotkeyOsdService : IDisposable
{
    private const int PollMs = 250;
    private const int StashFanPollMs = 1000;
    private const int DuplicateWindowMs = 500;
    private const int FanPillCooldownS = 6;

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

    // The poll runs on a thread of its own (2026-12-06). On the UI thread it
    // formatted the stock stack's events four times per lock-key press, in
    // the middle of a burst of pill updates.
    private readonly Thread _pollThread;
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<KbState> _state;

    // Poll thread, unless noted.
    private long _lastRecordId;            // Interlocked: also set from the UI thread (ShowMasterState)
    private bool _outLogBroken;

    // Tracked states shared between the poll thread and the signal handlers.
    private readonly object _stateGate = new();
    private bool? _touchpadOn;
    private bool? _airplaneOn;

    // UI thread only.
    private string _lastPillKey = "";
    private DateTime _lastPillAt = DateTime.MinValue;
    private bool _lastPillFallback;

    // Backlight level tracking (poll thread): 0 = off, 1..191 = on level, -1 unknown.
    private int _backlightValue = -1;
    private int _backlightStatus = -1;

    // Stash fan state (poll thread)
    private bool _stockAlive = true;
    private DateTime _lastProcessCheck = DateTime.MinValue;
    private DateTime _lastFanCheck = DateTime.MinValue;
    private DateTime _lastFanPillAt = DateTime.MinValue;
    private int _lastDuty = -1;
    private DateTime _lastDutyAt = DateTime.MinValue;
    private int _lastEcFanMode = -2; // -2 = not baselined yet, -1 = unknown

    // Signal handlers (background tasks, serialized per signal).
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
        _pollThread = new Thread(PollLoop) { IsBackground = true, Name = "OsdPoll" };
        _pollThread.Start();
    }

    /// <summary>
    /// Poll thread. A slow poll simply delays the next one; polls never pile
    /// up behind a busy machine.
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
    /// pill, independent of the enabled state and of every hotkey. Turning
    /// the OSD back on also fast-forwards the OutLog cursor, so nothing
    /// pressed while it was off replays afterwards.
    /// </summary>
    internal void ShowMasterState(bool on)
    {
        var state = _state();
        Interlocked.Exchange(ref _lastRecordId, ReadLatestRecordId());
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

    /// <summary>
    /// F1 press seen by LockKeyMonitor as the firmware's Ctrl+Win+F24 chord
    /// (ACPI\MSFT0001). Works with the stack alive and stashed. The state is
    /// Windows' PrecisionTouchPad\Status\Enabled (the same value the stock
    /// TPStatus.exe reads); when the registry does not move the press is
    /// tracked as a toggle.
    /// </summary>
    internal void ShowTrackpadSignal()
    {
        if (!_state().OsdEnabled)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await _touchpadGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await ResolveTouchpadAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                App.Log("osd: trackpad signal FAILED: " + ex.Message);
            }
            finally
            {
                _touchpadGate.Release();
            }
        });
    }

    private async Task ResolveTouchpadAsync()
    {
        var before = TouchpadState ?? ReadTouchpadOnFromRegistry();
        bool? os = null;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 900)
        {
            await Task.Delay(100).ConfigureAwait(false);
            os = ReadTouchpadOnFromRegistry();
            if (os is not null && (before is null || os != before))
            {
                break;
            }
        }

        bool? next;
        if (os is not null && (before is null || os != before))
        {
            next = os;            // Windows moved to the new state
        }
        else if (before is not null)
        {
            next = !before;       // registry did not move: track the press
        }
        else
        {
            next = os;            // state unknown
        }

        TouchpadState = next;
        var pill = TouchpadPill(next);
        App.Log($"osd: trackpad chord -> {pill.FullLabel}");
        _dispatcher.TryEnqueue(() => Show(pill));
    }

    /// <summary>
    /// Fn+F11 press seen by RawHidMonitor as the HID\INTC816 [08 01] report.
    /// The report is a press signal only; the state is Windows' SystemRadioState
    /// (0 off / 1 on), with the press tracked as a toggle when the registry
    /// does not move.
    /// </summary>
    internal void ShowAirplaneReport()
    {
        if (!_state().OsdEnabled)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await _airplaneGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await ResolveAirplaneAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                App.Log("osd: airplane report FAILED: " + ex.Message);
            }
            finally
            {
                _airplaneGate.Release();
            }
        });
    }

    private async Task ResolveAirplaneAsync()
    {
        var before = AirplaneState ?? ReadAirplaneOnFromRegistry();
        bool? os = null;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 1200)
        {
            await Task.Delay(120).ConfigureAwait(false);
            os = ReadAirplaneOnFromRegistry();
            if (os is not null && (before is null || os != before))
            {
                break;
            }
        }

        bool? next;
        if (os is not null && (before is null || os != before))
        {
            next = os;
        }
        else if (before is not null)
        {
            next = !before;
        }
        else
        {
            next = os;
        }

        AirplaneState = next;
        var pill = AirplanePill(next);
        App.Log($"osd: airplane report -> {pill.FullLabel}");
        _dispatcher.TryEnqueue(() => Show(pill));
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

    /// <summary>Poll thread: reads the OutLog / Stash sources; a pill goes to the UI thread to be shown.</summary>
    private void Poll()
    {
        try
        {
            var state = _state();
            if (!state.OsdEnabled)
            {
                // Stay at "now" while off, so re-enabling never replays what
                // was pressed in the meantime.
                Interlocked.Exchange(ref _lastRecordId, ReadLatestRecordId());
                return;
            }

            RefreshStockAlive();

            // ONE pill per poll: the most recent press in the batch wins
            // (ShowOSD names are preferred over raw Arg001 codes for the same
            // press because they carry the state word - off/on/low/high).
            OsdWindow.Pill? current = null;

            if (!_outLogBroken)
            {
                current = TailOutLog();
            }

            if (!_stockAlive)
            {
                current = DetectFanJump() ?? current;
            }

            if (current is not null)
            {
                var pill = current;
                _dispatcher.TryEnqueue(() => Show(pill));
            }
        }
        catch
        {
            // A bad poll must never kill the poll loop.
        }
    }

    // ------------------------------------------------------------- OutLog tail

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
    /// Reads new OutLog events and returns the pill for the most recent press
    /// in the batch (null when nothing fired). State-bearing lines update the
    /// tracked backlight level, touchpad and airplane states; they never make
    /// a pill themselves (FnKey logs several of them at startup too).
    /// </summary>
    private OsdWindow.Pill? TailOutLog()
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
            var current = (OsdWindow.Pill?)null;

            while (reader.ReadEvent() is { } evt)
            {
                maxId = Math.Max(maxId, evt.RecordId ?? 0);
                var msg = evt.FormatDescription();
                if (string.IsNullOrEmpty(msg))
                {
                    continue;
                }

                OsdWindow.Pill? pill = null;

                // "ShowOSD:osd_x" shows; "ShowOSD done:osd_x" is the dismiss.
                if (msg.StartsWith("ShowOSD:", StringComparison.Ordinal) &&
                    !msg.StartsWith("ShowOSD done:", StringComparison.Ordinal))
                {
                    var name = msg["ShowOSD:".Length..].Trim();
                    if (IsLockKeyNotification(name, null))
                    {
                        continue;
                    }

                    pill = MapOsdName(name);
                }
                else if (msg.Contains("Arg001^", StringComparison.Ordinal))
                {
                    var after = msg[(msg.IndexOf("Arg001^", StringComparison.Ordinal) + 7)..];
                    var digits = new string(after.TakeWhile(char.IsDigit).ToArray());
                    if (int.TryParse(digits, out var code))
                    {
                        if (IsLockKeyNotification(null, code))
                        {
                            continue;
                        }

                        // Code fallback only for codes with no ShowOSD line of
                        // their own (airplane 134, Control Center 131); the
                        // state-less codes are left to ShowOSD so a fallback
                        // can never win the poll-tick race against the
                        // state-bearing pill.
                        pill = MapCode(code);
                    }
                }
                else
                {
                    TrackStateLines(msg);
                }

                if (pill is not null)
                {
                    // Later events in the batch overwrite earlier ones - the
                    // most recent press is the one the user last triggered.
                    current = pill;
                }
            }

            // Never moves backwards: the UI thread may have fast-forwarded the
            // cursor (ShowMasterState) while this batch was being read.
            AdvanceRecordId(maxId);
            return current;
        }
        catch (Exception ex) when (ex is EventLogNotFoundException or EventLogInvalidDataException
            or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _outLogBroken = true;
            App.Log("osd: OutLog unavailable (" + ex.GetType().Name + "); tail disabled");
            return null;
        }
        catch
        {
            // Transient (log cleared mid-read etc.) - retry next tick.
            return null;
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
                _backlightValue = BacklightValueForLevel(level);
            }
        }
        else if (msg.Contains("RGB KB SetBrightnessValue=", StringComparison.Ordinal))
        {
            if (TryParseIntAfter(msg, "RGB KB SetBrightnessValue=", out var value))
            {
                _backlightValue = Math.Clamp(value, 0, BacklightMax);
            }
        }
        else if (msg.Contains("Clevo^Status^", StringComparison.Ordinal))
        {
            if (TryParseIntAfter(msg, "Clevo^Status^", out var status))
            {
                _backlightStatus = status;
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
            // Assume stock alive; the OutLog tail stays authoritative.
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

    /// <summary>Stock OSD name → pill. Unknown names degrade to a generic pill.</summary>
    internal OsdWindow.Pill? MapOsdName(string name)
    {
        var key = name.Trim().ToLowerInvariant();
        switch (key)
        {
            case "osd_fan_speed_max":
                return FanMaxPill();
            case "osd_fan_speed_auto":
                return FanAutoPill();
            case "osd_fan_speed_turbo":
                return new OsdWindow.Pill("fan_turbo", "\uEC4A", "Fan Turbo", "Fan Turbo", true);
            case "osd_fan_speed_maxq":
                return new OsdWindow.Pill("fan_maxq", "\uEC4A", "Fan Max-Q", "Fan Max-Q", true);
            case "osd_fan_speed_custom":
                return new OsdWindow.Pill("fan_custom", "\uEC4A", "Fan Custom", "Fan Custom", true);
            case "osd_fan_speed_silent":
                return new OsdWindow.Pill("fan_silent", "\uEC4A", "Fan Silent", "Fan Silent", true);
            case "osd_fan_speed_antidustruning":
                return new OsdWindow.Pill("fan_dust", "\uEC4A", "Fan Anti-Dust", "Fan Anti-Dust", true);

            case "osd_backlight_off":
                return BacklightPill(0);
            case "osd_backlight_on":
                return _backlightValue > 0
                    ? BacklightPill(_backlightValue)
                    : new OsdWindow.Pill("backlight_on", "\uE706", "Backlight On", "Backlight", true);
            case "osd_backlight_low":
                return _backlightValue > 0
                    ? BacklightPill(_backlightValue)
                    : _backlightStatus == 0
                        ? BacklightPill(0)
                        : new OsdWindow.Pill("backlight_low", "\uE706", "Backlight Low", "Backlight", false);
            case "osd_backlight_high":
                return _backlightValue > 0
                    ? BacklightPill(_backlightValue)
                    : _backlightStatus == 0
                        ? BacklightPill(0)
                        : new OsdWindow.Pill("backlight_high", "\uE706", "Backlight High", "Backlight", true);
            case "osd_backlight_0":
            case "osd_backlight_1":
            case "osd_backlight_2":
            case "osd_backlight_3":
            case "osd_backlight_4":
            case "osd_backlight_5":
                return BacklightPill(BacklightValueForLevel(key[^1] - '0'));

            case "osd_touchpad_off":
                TouchpadState = false;
                return TouchpadPill(false);
            case "osd_touchpad_on":
                TouchpadState = true;
                return TouchpadPill(true);
            case "osd_camera_on":
                return new OsdWindow.Pill("camera_on", "\uE722", "Camera On", "Camera", true);
            case "osd_camera_off":
                return new OsdWindow.Pill("camera_off", "\uE722", "Camera Off", "Camera", false);
            case "osd_airplane_on":
                AirplaneState = true;
                return AirplanePill(true);
            case "osd_airplane_off":
                AirplaneState = false;
                return AirplanePill(false);

            // ODM ModeType profiles. The stock FnKey enum spells Performance
            // "peformance" and suffixes the ModeType-3 names with 2; the app
            // labels byte 3 "Balanced" (CCC's "Entertainment" slot) and byte 1
            // "Battery" ("Power Saving").
            case "osd_entetainment2":
            case "osd_balanced":
            case "osd_balanced2":
            case "osd_epson_balanced":
                return ProfilePill("balanced", "\uE9E9", "Balanced");
            case "osd_peformance2":
            case "osd_performance":
            case "osd_performance2":
            case "osd_epson_peformance":
            case "osd_epson_performance":
                return ProfilePill("performance", "\uEC4A", "Performance");
            case "osd_powersaving2":
            case "osd_powersaving":
                return ProfilePill("battery", "\uE8BE", "Battery");
            case "osd_quiet2":
            case "osd_quiet":
            case "osd_epson_quiet":
                return ProfilePill("silent", "\uE708", "Silent");
            case "osd_quiet_plus":
            case "osd_quiet_plus2":
                return ProfilePill("silent_plus", "\uE708", "Silent Plus");
            case "osd_gaming":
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
    /// Arg001 code → pill, only for keys with no ShowOSD line of their own:
    /// 134 airplane (state from the cmd=121 SubCMD=26 line) and 131 Control
    /// Center. The state-less codes (93 touchpad, 247 camera, 159/129/130
    /// backlight, 89 profile, 143/112 fan) are left to ShowOSD: a code
    /// fallback pill shown in an earlier poll tick than its ShowOSD line used
    /// to be dropped by the duplicate window, losing the state word.
    /// </summary>
    internal OsdWindow.Pill? MapCode(int code)
    {
        return code switch
        {
            134 => AirplanePill(AirplaneState) with { Fallback = true },
            131 => new OsdWindow.Pill("cc", "\uE765", "Control Center", "CC", true, true),
            _ => null,
        };
    }

    public void Dispose()
    {
        _stop.Cancel();
    }
}
