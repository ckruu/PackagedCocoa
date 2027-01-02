using System.Text;

namespace ClevoKbGui.Services;

/// <summary>Result of one ApplyProfile / ClearAndDisable pass: every kb.dll call
/// is logged with its return code (0 = HKFLTRLIB_ERROR_SUCCESS) and non-zero
/// results are surfaced to the page as errors.</summary>
public sealed class FlexikeyApplyReport
{
    public List<string> Errors { get; } = new();
    public List<string> Calls { get; } = new();
    public bool Success => Errors.Count == 0;

    public void Add(string name, int code)
    {
        Calls.Add(name + "=" + code);
        if (code != 0)
        {
            Errors.Add(name + " returned " + code);
        }
    }

    public void Error(string message)
    {
        Errors.Add(message);
        Calls.Add("ERROR " + message);
    }
}

/// <summary>
/// The Flexikey driver engine: builds the exact kb.dll/HKFltrLib call sequences
/// stock CC40 uses (spec-native.md §5–§7). Keyboard actions are registered
/// three times with hotkeys [key], [0xE077,key], [0xE078,key]; mouse actions
/// once with the ClevoMouse button code. All arrays are zero-initialised and
/// Express Text strings are UTF-16LE with two trailing zero bytes.
/// </summary>
internal sealed class FlexikeyEngine
{
    private const int PseudoHotkeyA = 57463; // 0xE077
    private const int PseudoHotkeyB = 57464; // 0xE078

    public FlexikeyApplyReport ClearAndDisable()
    {
        var report = new FlexikeyApplyReport();
        try
        {
            report.Add("ClearFilterMacro", KbDll.ClearFilterMacro());
            report.Add("ClearFilterMacro_Mouse", KbDll.ClearFilterMacro_Mouse());
            report.Add("DisableFilter", KbDll.DisableFilter());
            report.Add("DisableFilter_Mouse", KbDll.DisableFilter_Mouse());
        }
        catch (Exception ex)
        {
            report.Error("kb.dll: " + ex.Message);
        }
        return report;
    }

    /// <summary>Stock Set_Filiter_Driver sequence: clear both device tables; when
    /// neither filter is enabled disable both; otherwise toggle each filter per
    /// its flag, wait 50 ms and register every action of the active profile.</summary>
    public FlexikeyApplyReport ApplyProfile(
        FlexikeyProfile profile,
        bool kbEnabled,
        bool mouseEnabled,
        IReadOnlyList<FlexikeyMouseMacro> macros)
    {
        var report = new FlexikeyApplyReport();
        try
        {
            report.Add("ClearFilterMacro", KbDll.ClearFilterMacro());
            report.Add("ClearFilterMacro_Mouse", KbDll.ClearFilterMacro_Mouse());
            if (!kbEnabled && !mouseEnabled)
            {
                report.Add("DisableFilter", KbDll.DisableFilter());
                report.Add("DisableFilter_Mouse", KbDll.DisableFilter_Mouse());
                return report;
            }

            if (kbEnabled)
            {
                report.Add("EnableFilter", KbDll.EnableFilter());
            }
            else
            {
                report.Add("DisableFilter", KbDll.DisableFilter());
            }

            if (mouseEnabled)
            {
                report.Add("EnableFilter_Mouse", KbDll.EnableFilter_Mouse());
            }
            else
            {
                report.Add("DisableFilter_Mouse", KbDll.DisableFilter_Mouse());
            }

            Thread.Sleep(50);

            foreach (var assignment in profile.Assignments)
            {
                if (assignment.ActionType == FlexikeyActionType.None)
                {
                    continue;
                }

                if (assignment.Device == FlexikeyDeviceType.Mouse)
                {
                    if (mouseEnabled)
                    {
                        ApplyMouseAction(assignment, macros, report);
                    }
                }
                else if (kbEnabled)
                {
                    ApplyKeyboardAction(assignment, report);
                }
            }
        }
        catch (Exception ex)
        {
            report.Error("kb.dll: " + ex.Message);
        }
        return report;
    }

    // ------------------------------------------------------------- keyboard

    private static void ApplyKeyboardAction(FlexikeyAssignment assignment, FlexikeyApplyReport report)
    {
        var keyCode = assignment.KeyCode;
        if (keyCode == 0)
        {
            return;
        }

        switch (assignment.ActionType)
        {
            case FlexikeyActionType.ExpressKey:
            {
                if (assignment.MacroKey.Count == 0)
                {
                    return;
                }
                var macro = BuildMacroKeyEx(assignment.MacroKey, assignment.IsKeypressDelay);
                RegisterKeyboardTriple("CreateMacroKeyEx", keyCode, hot => KbDll.CreateMacroKeyEx(hot, macro), report);
                break;
            }

            case FlexikeyActionType.ExpressText:
            {
                if (string.IsNullOrEmpty(assignment.Text))
                {
                    return;
                }
                var start = BuildMacroKey(assignment.StartKey, 6);
                var end = BuildMacroKey(assignment.SendKey, 6);
                var text = BuildUtf16z(assignment.Text);
                RegisterKeyboardTriple("CreateStringKey", keyCode, hot => KbDll.CreateStringKey(hot, start, text, end), report);
                break;
            }

            case FlexikeyActionType.Disable:
            {
                var empty = new KbDll.ClevoKB[16];
                RegisterKeyboardTriple("CreateMacroKey", keyCode, hot => KbDll.CreateMacroKey(hot, empty), report);
                break;
            }

            case FlexikeyActionType.LaunchApp:
            {
                RegisterKeyboardTriple("CreateFilterSysEvent", keyCode, hot => KbDll.CreateFilterSysEvent(hot, assignment.AppEventId), report);
                break;
            }
        }
    }

    private static void RegisterKeyboardTriple(string name, int keyCode, Func<KbDll.ClevoKB[], int> call, FlexikeyApplyReport report)
    {
        var hot = new KbDll.ClevoKB[2];
        hot[0].VK_Key = keyCode;
        report.Add(name + "[" + keyCode + "]", call(hot));
        hot[0].VK_Key = PseudoHotkeyA;
        hot[1].VK_Key = keyCode;
        report.Add(name + "[" + PseudoHotkeyA + "," + keyCode + "]", call(hot));
        hot[0].VK_Key = PseudoHotkeyB;
        report.Add(name + "[" + PseudoHotkeyB + "," + keyCode + "]", call(hot));
    }

    /// <summary>CC40 SetupMacroKeyEx (spec-managed.md §5.3): max 32 events,
    /// first entry forced to make with its delay taken from the next entry, last
    /// entry a break terminator. status 1 = make/down, 0 = break/up.</summary>
    internal static KbDll.ClevoKeyEx[] BuildMacroKeyEx(IReadOnlyList<FlexikeyMacroStep> steps, bool isDelay)
    {
        var keys = new KbDll.ClevoKeyEx[255];
        if (steps.Count == 0)
        {
            return keys;
        }

        var max = Math.Min(steps.Count, 32);
        keys[0].key = steps[0].ScanCode;
        keys[0].status = 1;
        keys[0].DelayTime = steps.Count > 1 ? steps[1].DelayMs : 0;
        var j = 1;
        for (var i = 1; i < max - 1; i++)
        {
            if (steps[i].ScanCode == 0)
            {
                continue;
            }
            keys[i].key = steps[i].ScanCode;
            keys[i].status = steps[i].MakeBreak == FlexikeyMakeBreak.KeyMake ? 1 : 0;
            keys[i].DelayTime = isDelay ? (i + 1 < steps.Count ? steps[i + 1].DelayMs : 0) : 0;
            j++;
        }

        var terminator = Math.Min(j, steps.Count - 1);
        if (j < keys.Length)
        {
            keys[j].key = terminator >= 0 ? steps[terminator].ScanCode : 0;
            keys[j].status = 0;
            keys[j].DelayTime = 0;
        }
        return keys;
    }

    /// <summary>CC40 SetupMacroKey (start/send key taps and mouse macro lists):
    /// only make entries become ClevoKB taps; max length*2 input entries, at
    /// most `length` taps.</summary>
    internal static KbDll.ClevoKB[] BuildMacroKey(IReadOnlyList<FlexikeyMacroStep> steps, int length)
    {
        var result = new KbDll.ClevoKB[length];
        if (steps.Count == 0 || steps[0].ScanCode == 0)
        {
            return result;
        }

        var count = Math.Min(steps.Count, length * 2);
        var taps = new List<KbDll.ClevoKB>();
        for (var i = 0; i < count; i++)
        {
            if (steps[i].MakeBreak == FlexikeyMakeBreak.KeyBreak)
            {
                continue;
            }
            var item = new KbDll.ClevoKB { VK_Key = steps[i].ScanCode };
            item.DownDelay = i + 1 >= steps.Count ? 0 : steps[i + 1].DelayMs;
            item.UpDelay = i + 2 >= count ? 0 : steps[i + 2].DelayMs;
            taps.Add(item);
        }

        for (var j = 0; j < taps.Count && j < length; j++)
        {
            result[j].VK_Key = taps[j].VK_Key;
            // Express Text start/send taps are always registered without timing
            // (CC40 SetupMacroKey(..., bTimeRecord: false)).
            result[j].DownDelay = 0;
            result[j].UpDelay = 0;
        }
        return result;
    }

    internal static byte[] BuildUtf16z(string text)
    {
        // NUL-terminated UTF-16LE: kb.dll/HKFltrLib scans with wcslen, and stock
        // CC40 passes the bytes without a terminator (latent over-read).
        var bytes = new byte[text.Length * 2 + 2];
        Encoding.Unicode.GetBytes(text, 0, text.Length, bytes, 0);
        return bytes;
    }

    // --------------------------------------------------------------- mouse

    private static void ApplyMouseAction(FlexikeyAssignment assignment, IReadOnlyList<FlexikeyMouseMacro> macros, FlexikeyApplyReport report)
    {
        var button = assignment.KeyCode;
        if (button == 0)
        {
            return;
        }

        switch (assignment.ActionType)
        {
            case FlexikeyActionType.ExpressKey:
            {
                if (!string.IsNullOrEmpty(assignment.RecordedMacroId))
                {
                    var macro = macros.FirstOrDefault(m => m.Id == assignment.RecordedMacroId);
                    if (macro is null || macro.Steps.Count == 0)
                    {
                        report.Error("Recorded mouse macro '" + assignment.RecordedMacroId + "' not found");
                        return;
                    }
                    RegisterMouseRecordedMacro(button, macro, report);
                    return;
                }
                if (assignment.MacroKey.Count == 0)
                {
                    return;
                }
                var keys = BuildMacroKeyEx(assignment.MacroKey, assignment.IsKeypressDelay);
                report.Add("CreateMacroKey_MouseEx[" + button + "]", KbDll.CreateMacroKey_MouseEx(button, keys));
                break;
            }

            case FlexikeyActionType.ExpressText:
            {
                if (string.IsNullOrEmpty(assignment.Text))
                {
                    return;
                }
                var start = BuildMacroKey(assignment.StartKey, 6);
                var end = BuildMacroKey(assignment.SendKey, 6);
                var text = BuildUtf16z(assignment.Text);
                report.Add("CreateStringKey_Mouse[" + button + "]", KbDll.CreateStringKey_Mouse(button, start, text, end));
                break;
            }

            case FlexikeyActionType.Disable:
            {
                var empty = new KbDll.ClevoKB[16];
                report.Add("CreateMacroKey_Mouse[" + button + "]", KbDll.CreateMacroKey_Mouse(button, empty));
                break;
            }

            case FlexikeyActionType.LaunchApp:
            {
                report.Add("CreateFilterSysEvent_Mouse[" + button + "]", KbDll.CreateFilterSysEvent_Mouse(button, assignment.AppEventId));
                break;
            }
        }
    }

    private readonly record struct MouseTap(int Button, int HoldMs, int GapMs);

    private static List<MouseTap> BuildMouseTaps(IReadOnlyList<FlexikeyMouseStep> steps)
    {
        var taps = new List<MouseTap>();
        var consumed = new bool[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            if (consumed[i] || !steps[i].IsMake)
            {
                continue;
            }
            var button = steps[i].Button;
            var hold = 40;
            var next = i + 1;
            for (var j = i + 1; j < steps.Count; j++)
            {
                if (!consumed[j] && !steps[j].IsMake && steps[j].Button == button)
                {
                    hold = Math.Clamp(steps[j].DelayMs, 10, 5000);
                    consumed[j] = true;
                    next = j + 1;
                    break;
                }
            }
            var gap = next < steps.Count ? Math.Clamp(steps[next].DelayMs, 0, 5000) : 0;
            taps.Add(new MouseTap(button, hold, gap));
        }
        return taps;
    }

    private static void RegisterMouseRecordedMacro(int button, FlexikeyMouseMacro macro, FlexikeyApplyReport report)
    {
        var taps = BuildMouseTaps(macro.Steps);
        if (taps.Count == 0)
        {
            report.Error("Recorded mouse macro has no clicks");
            return;
        }

        IntPtr hot = IntPtr.Zero, mac = IntPtr.Zero, dev = IntPtr.Zero;
        try
        {
            hot = HkFltrLib.HKFltrLib_CreateKeyCollection();
            mac = HkFltrLib.HKFltrLib_CreateKeyCollection();
            if (hot == IntPtr.Zero || mac == IntPtr.Zero)
            {
                report.Error("HKFltrLib_CreateKeyCollection returned null");
                return;
            }

            var result = HkFltrLib.HKFltrLib_AddKeyCode(hot, HkFltrLib.KeyMouse, (ushort)button, 0, 0);
            if (result == 0)
            {
                foreach (var tap in taps)
                {
                    result = HkFltrLib.HKFltrLib_AddKeyCode(mac, HkFltrLib.KeyMouse, (ushort)tap.Button, (uint)tap.HoldMs, (uint)tap.GapMs);
                    if (result != 0)
                    {
                        break;
                    }
                }
            }
            if (result == 0)
            {
                dev = HkFltrLib.HKFltrLib_OpenDevice(HkFltrLib.DevMouse);
                if (dev == IntPtr.Zero)
                {
                    result = HkFltrLib.HKFltrLib_GetError();
                    if (result == 0)
                    {
                        result = 9; // DEVICE_NOT_EXIST
                    }
                }
                else
                {
                    result = HkFltrLib.HKFltrLib_AddFilterMacro(dev, hot, mac);
                }
            }

            report.Add("CreateRecordedMouseMacro[" + button + "," + taps.Count + "]", result);
        }
        catch (Exception ex)
        {
            report.Error("HKFltrLib: " + ex.Message);
        }
        finally
        {
            if (dev != IntPtr.Zero)
            {
                HkFltrLib.HKFltrLib_CloseDevice(dev);
            }
            if (hot != IntPtr.Zero)
            {
                HkFltrLib.HKFltrLib_DeleteKeyCollection(hot);
            }
            if (mac != IntPtr.Zero)
            {
                HkFltrLib.HKFltrLib_DeleteKeyCollection(mac);
            }
        }
    }

    // ---------------------------------------------------------- statistics

    public int StartLog() => KbDll.StartFilterLog();
    public int StopLog() => KbDll.StopFilterLog();

    /// <summary>Reads the driver's keyboard filter log: BreakCount is the press
    /// count per scan code (CC40 GetKbStaLog); heat levels are derived by
    /// <see cref="FlexikeyKeyStat.LevelFor"/>.</summary>
    public List<(int ScanCode, int Presses)> ReadLog()
    {
        var result = new List<(int, int)>();
        try
        {
            var count = KbDll.CountFilterLog();
            if (count <= 0)
            {
                return result;
            }
            var totals = new Dictionary<int, int>();
            for (var i = 0; i < count; i++)
            {
                var log = default(KbDll.KeyboardFilterLog);
                var r = KbDll.GetFilterLog(i, ref log);
                if (r != 0)
                {
                    continue;
                }
                var keyCode = log.KeyCode & 0xFFFF;
                var presses = (ushort)log.BreakCount;
                if (keyCode == 0 || presses == 0)
                {
                    continue;
                }
                totals[keyCode] = totals.TryGetValue(keyCode, out var existing) ? existing + presses : presses;
            }
            foreach (var pair in totals)
            {
                result.Add((pair.Key, pair.Value));
            }
        }
        catch (Exception ex)
        {
            App.Log("flexikey: ReadLog FAILED: " + ex.Message);
        }
        return result;
    }
}
