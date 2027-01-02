using System.Runtime.InteropServices;

namespace ClevoKbGui.Services;

/// <summary>
/// File-based bridge to the helper's hardware module: reads the telemetry
/// snapshot from %LocalAppData%\ClevoKb\hardware.ini (helper -> GUI) and sends
/// commands via hardware-cmd.ini (GUI -> helper), mirroring the state.ini /
/// runtime.ini contract the keyboard side already uses.
/// </summary>
public sealed class HardwareBridge
{
    public sealed record HardwareSnapshot(
        bool FileExists,
        string Device,        // "wmi" (live) | "wmi-denied" | "none"
        bool Elevated,
        bool Valid,
        int Fan1Duty,         // raw 0-255
        int Fan1Temp,
        int Fan2Duty,
        int Fan2Temp,
        int Rpm1,             // calibrated fan RPM (DCHU 12, CC40 formula)
        int Rpm2,
        int Profile,          // 0-4, -1 unknown
        int ChargeStatus,     // 0/1
        int ChargeStart,
        int ChargeEnd,
        int Gc6,              // 0/1, -1 unknown
        int FanOffset,        // EC fan offset percent, -1 unknown
        int FnLock,           // EC AppSettings 1,36 Fn-key Lock, 0/1, -1 unknown
        int WinKeyLock,       // EC AppSettings 1,37 Win key lock, 0/1, -1 unknown
        int SwapWinFn,        // EC AppSettings 1,38 Swap Win-Fn, 0/1, -1 unknown
        int Touchpad,         // EC AppSettings 1,10 touchpad, 0/1, -1 unknown
        int Camera,           // EC AppSettings 1,6 camera, 0/1, -1 unknown
        int Airplane,         // HKLM SystemRadioState airplane mode, 0/1, -1 unknown
        int FanMode,          // 0 auto / 1 max / 2 custom / 3 iqst
        int CurveEnabled,
        int EcFanMode,        // EC AppSettings 4,5 fan-mode byte (0 auto / 1 max / 6 custom / 9 IQST), -1 unknown
        int OverrideBootEffect,   // EC AppSettings 2,7 Override Boot Effect, 0/1, -1 unknown
        int SleepTimerEnabled,    // EC AppSettings 2,36 Keyboard Sleep timer status, 0/1, -1 unknown
        int SleepTimerSeconds,    // EC AppSettings 2,37 H/M/S seconds (<5 reads as 30), -1 unknown
        int BootEffectSupported,  // DCHU 13 byte 43 bit 0, 0/1, -1 unknown
        int FlexikeyKbEnable,     // EC AppSettings 1,8 Flexikey keyboard enable, 0/1, -1 unknown
        int FlexikeyMouseEnable,  // EC AppSettings 1,9 Flexikey mouse enable, 0/1, -1 unknown
        int BacklightStatus,      // EC AppSettings 2,80 backlight status 0/1, -1 unknown
        int BacklightLevel,       // EC AppSettings 2,35 backlight level 1..4, -1 unknown
        int BacklightDuty,        // stock duty for status/level (47/95/143/191; 0 off), -1 unknown
        long Tick,
        long AckGeneration,
        string AckDetail);

    private const string CmdFileName = "hardware-cmd.ini";
    private const string TelemetryFileName = "hardware.ini";

    private static int _generation;

    public static bool ElevatedHint { get; private set; }

    public static HardwareSnapshot Read()
    {
        var path = Path.Combine(StateStore.Directory, TelemetryFileName);
        if (!File.Exists(path))
        {
            return new HardwareSnapshot(false, "none", false, false, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 0, 0, "");
        }

        ElevatedHint = Ini(path, "Hardware", "Elevated") == "1";
        var device = Ini(path, "Hardware", "Device") is { Length: > 0 } d ? d : "none";
        var valid = Ini(path, "Hardware", "Valid") == "1";

        return new HardwareSnapshot(
            true,
            device,
            ElevatedHint,
            valid,
            IniInt(path, "Hardware", "Fan1Duty"),
            IniInt(path, "Hardware", "Fan1Temp"),
            IniInt(path, "Hardware", "Fan2Duty"),
            IniInt(path, "Hardware", "Fan2Temp"),
            IniInt(path, "Hardware", "Rpm1"),
            IniInt(path, "Hardware", "Rpm2"),
            IniInt(path, "Hardware", "Profile"),
            IniInt(path, "Hardware", "ChargeStatus"),
            IniInt(path, "Hardware", "ChargeStart"),
            IniInt(path, "Hardware", "ChargeEnd"),
            IniInt(path, "Hardware", "Gc6"),
            IniInt(path, "Hardware", "FanOffset"),
            IniInt(path, "Hardware", "FnLock"),
            IniInt(path, "Hardware", "WinKeyLock"),
            IniInt(path, "Hardware", "SwapWinFn"),
            IniInt(path, "Hardware", "Touchpad"),
            IniInt(path, "Hardware", "Camera"),
            IniInt(path, "Hardware", "Airplane"),
            IniInt(path, "Hardware", "FanMode"),
            IniInt(path, "Hardware", "CurveEnabled"),
            IniInt(path, "Hardware", "EcFanMode"),
            IniInt(path, "Hardware", "OverrideBootEffect"),
            IniInt(path, "Hardware", "SleepTimerEnabled"),
            IniInt(path, "Hardware", "SleepTimerSeconds"),
            IniInt(path, "Hardware", "BootEffectSupported"),
            IniInt(path, "Hardware", "FlexikeyKb"),
            IniInt(path, "Hardware", "FlexikeyMouse"),
            IniInt(path, "Hardware", "BacklightStatus"),
            IniInt(path, "Hardware", "BacklightLevel"),
            IniInt(path, "Hardware", "BacklightDuty"),
            IniLong(path, "Hardware", "Tick"),
            // The helper's ack generation survives in [Last] Generation; the
            // [Ack] section is only present in the write that acks a command.
            IniLong(path, "Last", "Generation") is var lastGen and > 0
                ? lastGen
                : IniLong(path, "Ack", "Generation"),
            Ini(path, "Last", "Detail") ?? Ini(path, "Ack", "Detail") ?? "");
    }

    /// <summary>Writes one command; returns its generation (0 when it could not be written).</summary>
    private static int Send(string action, Dictionary<string, string> args)
    {
        var path = Path.Combine(StateStore.Directory, CmdFileName);
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            // Seed from tick count so a restarted GUI never re-issues a
            // generation the already-running helper has acked.
            if (_generation == 0)
            {
                _generation = Math.Abs(Environment.TickCount) + 1;
            }

            _generation++;
            IniWrite(path, "Command", "Generation", _generation.ToString());
            IniWrite(path, "Command", "Action", action);
            foreach (var (key, value) in args)
            {
                IniWrite(path, "Command", key, value);
            }

            return _generation;
        }
        catch
        {
            // Command sends are best-effort; the helper polls defensively.
            return 0;
        }
    }

    /// <summary>
    /// Fan configuration. <paramref name="incrementPercent"/> (0-100) drives the
    /// EC's automatic-mode fan offset (CCC parity); -1 leaves the EC value alone.
    /// Returns the command generation (0 when it could not be written).
    /// </summary>
    public static int SendConfigure(string fanMode, string fanCurveCsv, bool curveEnabled, int incrementPercent = -1)
    {
        var args = new Dictionary<string, string>
        {
            ["FanMode"] = fanMode,
            ["CurveEnabled"] = curveEnabled ? "1" : "0",
            ["Curve"] = fanCurveCsv,
        };
        if (incrementPercent >= 0)
        {
            args["Increment"] = incrementPercent.ToString();
        }

        return Send("configure", args);
    }

    /// <summary>Waits until hardware.ini reports the command generation as acknowledged.</summary>
    public static async Task<bool> WaitForAckAsync(int generation, int timeoutMs)
    {
        if (generation <= 0)
        {
            return false;
        }

        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (Read().AckGeneration >= generation)
            {
                return true;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        return Read().AckGeneration >= generation;
    }

    /// <summary>Profile switch with an optional atomic dGPU detach/restore (0/1).</summary>
    public static void SendProfile(int profile, int? dgpu = null)
    {
        var args = new Dictionary<string, string> { ["Profile"] = profile.ToString() };
        if (dgpu is { } d)
        {
            args["Dgpu"] = d.ToString();
        }

        Send("setprofile", args);
    }

    public static void SendCharge(bool enabled, int start, int stop) =>
        Send("setcharge", new Dictionary<string, string>
        {
            ["Enabled"] = enabled ? "1" : "0",
            ["Start"] = start.ToString(),
            ["End"] = stop.ToString(),
        });

    public static void SendGc6(bool enabled) =>
        Send("setgc6", new Dictionary<string, string> { ["Enabled"] = enabled ? "1" : "0" });

    /// <summary>Detaches (false) or restores (true) the dGPU via the OEM's own cc30wk tool.</summary>
    public static void SendDgpu(bool enabled) =>
        Send("setdgpu", new Dictionary<string, string> { ["Enabled"] = enabled ? "1" : "0" });

    /// <summary>
    /// CC40 keyboard settings block (Fn-key Lock / Win key lock / Swap Win-Fn):
    /// a null argument keeps that byte as the helper reads it from the EC.
    /// </summary>
    public static int SendKeySettings(int? fnLock = null, int? winKeyLock = null, int? swapWinFn = null)
    {
        var args = new Dictionary<string, string>();
        if (fnLock is { } fn)
        {
            args["FnLock"] = fn.ToString();
        }

        if (winKeyLock is { } win)
        {
            args["WinKeyLock"] = win.ToString();
        }

        if (swapWinFn is { } swap)
        {
            args["SwapWinFn"] = swap.ToString();
        }

        return Send("setkeysettings", args);
    }

    /// <summary>Touchpad via CC40's LCtrl+LWin+F24 chord + AppSettings 1,10.</summary>
    public static int SendTouchpad(bool enabled) =>
        Send("settouchpad", new Dictionary<string, string> { ["Enabled"] = enabled ? "1" : "0" });

    /// <summary>Camera via CC40's AppSettings 1,6 + DCHU 34 (+ OutLog cc40^f6/f7).</summary>
    public static int SendCamera(bool enabled) =>
        Send("setcamera", new Dictionary<string, string> { ["Enabled"] = enabled ? "1" : "0" });

    /// <summary>Airplane mode via CC40's DCHU 121/26 + SetAirplaneMode + DCHU 109.</summary>
    public static int SendAirplane(bool enabled) =>
        Send("setairplane", new Dictionary<string, string> { ["Enabled"] = enabled ? "1" : "0" });

    /// <summary>Override Boot Effect via CC40's DCHU 121/30 + AppSettings 2,7.</summary>
    public static int SendBootEffect(bool enabled) =>
        Send("setbooteffect", new Dictionary<string, string> { ["Enabled"] = enabled ? "1" : "0" });

    /// <summary>Keyboard Sleep timer via CC40's DCHU 121/24 + AppSettings 2,37/2,36 + 103/244 brightness re-apply.</summary>
    public static int SendSleepTimer(bool enabled, int seconds) =>
        Send("setsleeptimer", new Dictionary<string, string>
        {
            ["Enabled"] = enabled ? "1" : "0",
            ["Seconds"] = seconds.ToString(),
        });

    /// <summary>Flexikey enable bits via the helper's InsydeDCHU wrapper:
    /// AppSettings (1,8) keyboard enable and (1,9) mouse enable (CC40 writes
    /// the same bytes). A null argument leaves that byte untouched.</summary>
    public static int SendFlexikey(bool? kb, bool? mouse)
    {
        var args = new Dictionary<string, string>();
        if (kb is { } kbValue)
        {
            args["Kb"] = kbValue ? "1" : "0";
        }
        if (mouse is { } mouseValue)
        {
            args["Mouse"] = mouseValue ? "1" : "0";
        }
        return Send("setflexikey", args);
    }

    /// <summary>Fn-key backlight action (helper setbacklight): Op = toggle |
    /// dim | bright | setlevel | setstatus; Level 1..4 for setlevel; Status 0/1
    /// for setstatus. Returns the command generation (0 when not written).</summary>
    public static int SendBacklight(string op, int? level = null, int? status = null)
    {
        var args = new Dictionary<string, string> { ["Op"] = op };
        if (level is { } l)
        {
            args["Level"] = l.ToString();
        }

        if (status is { } s)
        {
            args["Status"] = s.ToString();
        }

        return Send("setbacklight", args);
    }

    private static string? Ini(string file, string section, string key)
    {
        var buffer = new char[512];
        var len = GetPrivateProfileStringW(section, key, "", buffer, (uint)buffer.Length, file);
        return len > 0 ? new string(buffer, 0, (int)len) : null;
    }

    private static int IniInt(string file, string section, string key) =>
        int.TryParse(Ini(file, section, key), out var value) ? value : -1;

    private static long IniLong(string file, string section, string key) =>
        long.TryParse(Ini(file, section, key), out var value) ? value : 0;

    private static void IniWrite(string file, string section, string key, string value) =>
        WritePrivateProfileStringW(section, key, value, file);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetPrivateProfileStringW(
        string section, string key, string fallback, char[] buffer, uint size, string file);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool WritePrivateProfileStringW(
        string section, string key, string? value, string file);
}
