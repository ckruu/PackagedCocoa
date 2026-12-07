using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using Microsoft.UI.Dispatching;

namespace ClevoKbGui.Services;

/// <summary>
/// Notification source for the native OSD. Two sources, picked by machine state:
///
/// 1. CCDCHUService OutLog tail (stock hotkey stack alive): the service logs
///    "ShowOSD:osd_&lt;name&gt;" once per press plus the raw "Arg001^&lt;code&gt;"
///    notification. The osd names are the stock OSD's own labels - they map 1:1
///    to our pill (osd_fan_speed_max, osd_backlight_high, osd_touchpad_off,
///    osd_camera_on, osd_entetainment2 [the ModeType-3 profile the app calls
///    "Balanced"], ...). F11 airplane emits only Arg001^134 - code fallback.
/// 2. Fan duty-jump (Stash active): with CCDCHUService dead there are no OutLog
///    entries at all - the EC's notify latch has no reader, so Fn+1's firmware
///    fan toggle is detected AFTER the fact from the helper's 1 Hz telemetry
///    feed: Fan1Duty jumping to the 255 ceiling is exactly the Fn+1 press
///    (verified live under Stash, 2026-11-29).
///
/// The OSD shows ONE pill at a time (the mockup frames are variant sets, not
/// stacked lists - corrected 2026-11-29). When several presses land in one
/// poll batch, the MOST RECENT one wins - the pill replaces in place, never
/// stacks.
///
/// A third source shares none of that plumbing: Caps / Num / Scroll Lock and
/// Insert come from Windows itself (LockKeyMonitor) and work the same whether
/// the stock stack is running, stashed or uninstalled.
///
/// Display-only: this service never originates EC/bridge traffic and never
/// replicates captured codes - it only reads logs and the helper's telemetry
/// file, per the standing safety rule.
/// </summary>
public sealed class HotkeyOsdService : IDisposable
{
    private const int PollMs = 250;
    private const int StashFanPollMs = 1000;
    private const int DuplicateWindowMs = 350;
    private const int FanJumpLow = 240;   // hysteresis: duty jitters around 100%
    private const int FanJumpHigh = 250;
    private const int FanPillCooldownS = 6;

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

    // UI thread only.
    private string _lastPillKey = "";
    private DateTime _lastPillAt = DateTime.MinValue;

    // Stash fan-jump state (poll thread)
    private bool _stockAlive = true;
    private DateTime _lastProcessCheck = DateTime.MinValue;
    private DateTime _lastFanCheck = DateTime.MinValue;
    private DateTime _lastFanPillAt = DateTime.MinValue;
    private int _lastDuty = -1;

    public HotkeyOsdService(Func<OsdWindow> osdFactory, Func<KbState> state)
    {
        _osdFactory = osdFactory;
        _state = state;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _lastRecordId = ReadLatestRecordId();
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

    /// <summary>Poll thread: reads the two Fn-key sources; a pill goes to the UI thread to be shown.</summary>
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
    /// in the batch (null when nothing fired).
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
                var sawCode = false;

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
                    sawCode = true;
                    var after = msg[(msg.IndexOf("Arg001^", StringComparison.Ordinal) + 7)..];
                    var digits = new string(after.TakeWhile(char.IsDigit).ToArray());
                    if (int.TryParse(digits, out var code))
                    {
                        if (IsLockKeyNotification(null, code))
                        {
                            continue;
                        }

                        // Code fallback only when no ShowOSD pill exists yet
                        // for this batch (one press logs both).
                        pill ??= MapCode(code);
                    }
                }

                if (pill is not null || sawCode)
                {
                    // Later events in the batch overwrite earlier ones - the
                    // most recent press is the one the user last triggered.
                    current = pill ?? current;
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

    /// <summary>Fan duty ceiling jump under Stash → the Fn+1 pill (or null).</summary>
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
            var duty = HardwareBridge.Read().Fan1Duty;
            if (duty < 0)
            {
                return null; // telemetry absent (helper down) - nothing to diff
            }

            OsdWindow.Pill? pill = null;
            // Hysteresis (240 vs 250) + cooldown: duty jitters around 100%
            // under load; raw 250-crossing detection would spam pills.
            if (_lastDuty >= 0 && (now - _lastFanPillAt).TotalSeconds >= FanPillCooldownS)
            {
                if (_lastDuty < FanJumpLow && duty >= FanJumpHigh)
                {
                    pill = new OsdWindow.Pill("fan_max", "\uEC4A", "Fan Maximum", "Fan Max", true);
                }
                else if (_lastDuty >= FanJumpHigh && duty < FanJumpLow)
                {
                    pill = new OsdWindow.Pill("fan_auto", "\uEC4A", "Fan Auto", "Fan Auto", false);
                }
            }

            if (pill is not null)
            {
                _lastFanPillAt = now;
            }

            _lastDuty = duty;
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
            if (_stockAlive && !alive)
            {
                _lastDuty = HardwareBridge.Read().Fan1Duty; // baseline the diff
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
        if (pill.Key == _lastPillKey && (now - _lastPillAt).TotalMilliseconds < DuplicateWindowMs)
        {
            return; // the same key logged twice per press (Arg001 + ShowOSD across ticks)
        }

        _lastPillKey = pill.Key;
        _lastPillAt = now;
        if (PausedForFullscreen(state))
        {
            return;
        }
        Present(pill, state);
    }

    /// <summary>Stock OSD name → pill. Unknown names degrade to a generic pill.</summary>
    internal static OsdWindow.Pill? MapOsdName(string name)
    {
        return name switch
        {
            "osd_fan_speed_max" => new OsdWindow.Pill("fan_max", "\uEC4A", "Fan Maximum", "Fan Max", true),
            "osd_fan_speed_auto" => new OsdWindow.Pill("fan_auto", "\uEC4A", "Fan Auto", "Fan Auto", false),
            "osd_backlight_off" => new OsdWindow.Pill("backlight", "\uE706", "Backlight Off", "Backlight", false),
            "osd_backlight_low" => new OsdWindow.Pill("backlight", "\uE706", "Backlight Low", "Backlight", false),
            "osd_backlight_high" => new OsdWindow.Pill("backlight", "\uE706", "Backlight High", "Backlight", true),
            "osd_touchpad_off" => new OsdWindow.Pill("touchpad", "\uE7C9", "Touchpad Off", "Touchpad", false),
            "osd_touchpad_on" => new OsdWindow.Pill("touchpad", "\uE7C9", "Touchpad On", "Touchpad", true),
            "osd_camera_on" => new OsdWindow.Pill("camera", "\uE722", "Camera On", "Camera", true),
            "osd_camera_off" => new OsdWindow.Pill("camera", "\uE722", "Camera Off", "Camera", false),

            // ODM ModeType profiles; the app labels byte 3 "Balanced" (it is
            // CCC's "Entertainment" slot), byte 1 "Battery" ("Power Saving").
            "osd_entetainment2" => new OsdWindow.Pill("profile", "\uE9E9", "Balanced", "Balanced", true),
            "osd_performance" => new OsdWindow.Pill("profile", "\uEC4A", "Performance", "Performance", true),
            "osd_powersaving" => new OsdWindow.Pill("profile", "\uE8BE", "Battery", "Battery", true),
            "osd_quiet" => new OsdWindow.Pill("profile", "\uE708", "Silent", "Silent", true),
            "osd_quiet_plus" => new OsdWindow.Pill("profile", "\uE708", "Silent Plus", "Silent+", true),

            _ => PrettifyUnknown(name),
        };
    }

    private static OsdWindow.Pill? PrettifyUnknown(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var text = name.StartsWith("osd_", StringComparison.Ordinal) ? name["osd_".Length..] : name;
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

    /// <summary>Arg001 code → pill, for keys with no ShowOSD line (F11 airplane).</summary>
    internal static OsdWindow.Pill? MapCode(int code)
    {
        return code switch
        {
            134 => new OsdWindow.Pill("airplane", "\uE709", "Airplane Mode", "Airplane", true),
            131 => new OsdWindow.Pill("cc", "\uE765", "Control Center", "CC", true),
            143 => new OsdWindow.Pill("fan_max", "\uEC4A", "Fan Maximum", "Fan Max", true),
            112 => new OsdWindow.Pill("fan_auto", "\uEC4A", "Fan Auto", "Fan Auto", false),
            159 => new OsdWindow.Pill("backlight", "\uE706", "Backlight Off", "Backlight", false),
            129 => new OsdWindow.Pill("backlight", "\uE706", "Backlight Low", "Backlight", false),
            130 => new OsdWindow.Pill("backlight", "\uE706", "Backlight High", "Backlight", true),
            89 => new OsdWindow.Pill("profile", "\uE9E9", "Profile", "Profile", true),
            93 => new OsdWindow.Pill("touchpad", "\uE7C9", "Touchpad", "Touchpad", true),
            247 => new OsdWindow.Pill("camera", "\uE722", "Camera", "Camera", true),
            _ => null,
        };
    }

    public void Dispose()
    {
        _stop.Cancel();
    }
}
