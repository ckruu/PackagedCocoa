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
///    to our pills (osd_fan_speed_max, osd_backlight_high, osd_touchpad_off,
///    osd_camera_on, osd_entetainment2 [the ModeType-3 profile the app calls
///    "Balanced"], ...). F11 airplane emits only Arg001^134 - code fallback.
/// 2. Fan duty-jump (Stash active): with CCDCHUService dead there are no OutLog
///    entries at all - the EC's notify latch has no reader, so Fn+1's firmware
///    fan toggle is detected AFTER the fact from the helper's 1 Hz telemetry
///    feed: Fan1Duty jumping to the 255 ceiling is exactly the Fn+1 press
///    (verified live under Stash, 2026-11-29).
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

    private readonly Func<OsdWindow> _osdFactory;
    private OsdWindow? _osd;
    private OsdWindow Osd => _osd ??= _osdFactory();
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private readonly Func<KbState> _state;

    private long _lastRecordId;
    private bool _outLogBroken;
    private string _lastPillKey = "";
    private DateTime _lastPillAt = DateTime.MinValue;

    // Stash fan-jump state
    private bool _stockAlive = true;
    private DateTime _lastProcessCheck = DateTime.MinValue;
    private DateTime _lastFanCheck = DateTime.MinValue;
    private int _lastDuty = -1;

    public HotkeyOsdService(Func<OsdWindow> osdFactory, Func<KbState> state)
    {
        _osdFactory = osdFactory;
        _state = state;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _timer = _dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(PollMs);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) => Tick();
        _lastRecordId = ReadLatestRecordId();
        _timer.Start();
    }

    /// <summary>Local echo: lets app-driven actions show pills too.</summary>
    public void Show(OsdWindow.Pill pill) => ShowInternal([pill]);

    private void Tick()
    {
        try
        {
            var state = _state();
            if (!state.OsdEnabled)
            {
                return;
            }

            RefreshStockAlive();

            var pills = new List<OsdWindow.Pill>();

            // Source 1: stock stack notifications (skip once the log proves
            // unreadable - missing/corrupt OutLog must not cost 250ms ticks).
            if (!_outLogBroken)
            {
                TailOutLog(pills);
            }

            // Source 2: firmware fan toggle under Stash.
            if (!_stockAlive)
            {
                DetectFanJump(pills);
            }

            if (pills.Count > 0)
            {
                ShowPills(pills);
            }
        }
        catch
        {
            // A bad tick must never kill the poll loop.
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

    private void TailOutLog(List<OsdWindow.Pill> pills)
    {
        try
        {
            // XPath record-id filter: the EventLog service itself skips past
            // the consumed events, so a quiet machine costs one indexed query.
            var query = new EventLogQuery("OutLog", PathType.LogName,
                $"*[System/EventRecordID > {_lastRecordId}]");
            using var reader = new EventLogReader(query);
            long maxId = _lastRecordId;
            var batchPills = new List<OsdWindow.Pill>();
            var batchCodes = new List<int>();

            while (reader.ReadEvent() is { } evt)
            {
                maxId = Math.Max(maxId, evt.RecordId ?? 0);
                var msg = evt.FormatDescription();
                if (string.IsNullOrEmpty(msg))
                {
                    continue;
                }

                // "ShowOSD:osd_x" shows; "ShowOSD done:osd_x" is the dismiss.
                if (msg.StartsWith("ShowOSD:", StringComparison.Ordinal) &&
                    !msg.StartsWith("ShowOSD done:", StringComparison.Ordinal))
                {
                    var name = msg["ShowOSD:".Length..].Trim();
                    if (MapOsdName(name) is { } pill)
                    {
                        batchPills.Add(pill);
                    }
                }
                else if (msg.Contains("Arg001^", StringComparison.Ordinal))
                {
                    var after = msg[(msg.IndexOf("Arg001^", StringComparison.Ordinal) + 7)..];
                    var digits = new string(after.TakeWhile(char.IsDigit).ToArray());
                    if (int.TryParse(digits, out var code))
                    {
                        batchCodes.Add(code);
                    }
                }
            }

            _lastRecordId = maxId;

            // Code fallbacks only for keys the ShowOSD names did not already
            // cover in this batch (one press logs both, milliseconds apart).
            foreach (var code in batchCodes)
            {
                if (MapCode(code) is { } pill &&
                    !batchPills.Any(p => p.Key == pill.Key))
                {
                    batchPills.Add(pill);
                }
            }

            pills.AddRange(batchPills);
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

    // ------------------------------------------------------- stash fan-jump

    private void DetectFanJump(List<OsdWindow.Pill> pills)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastFanCheck).TotalMilliseconds < StashFanPollMs)
        {
            return;
        }

        _lastFanCheck = now;
        try
        {
            var duty = HardwareBridge.Read().Fan1Duty;
            if (duty < 0)
            {
                return; // telemetry absent (helper down) - nothing to diff
            }

            if (_lastDuty >= 0 && _lastDuty < 250 && duty >= 250)
            {
                pills.Add(new OsdWindow.Pill("fan_max", "\uEC4A", "Fan Maximum", "Fan Max", true));
            }
            else if (_lastDuty >= 250 && duty < 250)
            {
                pills.Add(new OsdWindow.Pill("fan_auto", "\uEC4A", "Fan Auto", "Fan Auto", false));
            }

            _lastDuty = duty;
        }
        catch
        {
            // Telemetry read hiccup - skip a beat.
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

    private void ShowPills(List<OsdWindow.Pill> pills)
    {
        var state = _state();
        var now = DateTime.UtcNow;
        var key = pills[0].Key;
        if (key == _lastPillKey && (now - _lastPillAt).TotalMilliseconds < DuplicateWindowMs)
        {
            return; // the same key logged twice per press (Arg001 + ShowOSD across ticks)
        }

        _lastPillKey = key;
        _lastPillAt = now;
        Osd.ShowPills(pills, state.OsdStyle, state.OsdBackdrop, state.OsdPosition);
    }

    private void ShowInternal(List<OsdWindow.Pill> pills)
    {
        var state = _state();
        Osd.ShowPills(pills, state.OsdStyle, state.OsdBackdrop, state.OsdPosition);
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
        _timer.Stop();
    }
}
