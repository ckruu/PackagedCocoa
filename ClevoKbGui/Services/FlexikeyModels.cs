using System.Text;

namespace ClevoKbGui.Services;

/// <summary>Action type a Flexikey profile can assign to a key (CC40
/// KeyActionType). Express Key / Express Text / Disable are exposed in the
/// keyboard editor; Launch App is hidden by CC40's UI and registered through
/// CreateFilterSysEvent with AppEventId starting at 256 (consumer side is still
/// an open stock question — implemented exactly as CC40 does).</summary>
public enum FlexikeyActionType
{
    None = 0,
    ExpressKey = 1,
    LaunchApp = 2,
    ExpressText = 3,
    Disable = 4,
}

/// <summary>CC40 DeviceType: keyboard assignments are Device=1, mouse button
/// assignments Device=2 (stored in the same profile / XML schema).</summary>
public enum FlexikeyDeviceType
{
    None = 0,
    Keyboard = 1,
    Mouse = 2,
}

/// <summary>CC40 MakeBreak (XML "KeyMake" / "KeyBreak").</summary>
public enum FlexikeyMakeBreak
{
    KeyMake = 0,
    KeyBreak = 1,
}

/// <summary>One key event of an Express Key / Express Text sequence
/// (CC40 MacrokeyContent). ScanCode is a PS/2 set-1 scan code, with extended
/// keys encoded as 0xE000 | scan (57344 + scan, e.g. 57419 for Left).</summary>
public sealed class FlexikeyMacroStep
{
    public int ScanCode { get; set; }
    public FlexikeyMakeBreak MakeBreak { get; set; } = FlexikeyMakeBreak.KeyMake;
    public int DelayMs { get; set; }
    public string KeyDisplay { get; set; } = "";
    public int Group { get; set; }

    public FlexikeyMacroStep Clone() => new()
    {
        ScanCode = ScanCode,
        MakeBreak = MakeBreak,
        DelayMs = DelayMs,
        KeyDisplay = KeyDisplay,
        Group = Group,
    };
}

/// <summary>One key / mouse button assignment inside a Flexikey profile
/// (CC40 KeyInfo). KeyId is the keyboard catalog id ("k0".."k101") or the mouse
/// button id ("mLeft", "mRight", "mMiddle", "mBackward", "mForward").</summary>
public sealed class FlexikeyAssignment
{
    public string KeyId { get; set; } = "";
    public string KeyLabel { get; set; } = "";
    public string KeyDisplay { get; set; } = "";
    public string Tip { get; set; } = "";
    public string CheckBoxName { get; set; } = "";
    public FlexikeyDeviceType Device { get; set; } = FlexikeyDeviceType.Keyboard;

    /// <summary>Driver key code: keyboard scan code (0xE0xx as 57344+scan) or ClevoMouse button code (1/4/16/64/256).</summary>
    public int KeyCode { get; set; }

    public FlexikeyActionType ActionType { get; set; } = FlexikeyActionType.ExpressKey;

    /// <summary>Express Key target (KeyId + label of the single key it sends).</summary>
    public string TargetKeyId { get; set; } = "";
    public string TargetKeyLabel { get; set; } = "";

    /// <summary>Express Key sequence (CC40 MacroKey): make/break steps with delays.</summary>
    public List<FlexikeyMacroStep> MacroKey { get; } = new();

    /// <summary>Express Key: per-key delay between make and break (CC40 IsKeypressDelay).</summary>
    public bool IsKeypressDelay { get; set; }

    /// <summary>Express Text payload and optional start / send key sequences.</summary>
    public string Text { get; set; } = "";
    public List<FlexikeyMacroStep> StartKey { get; } = new();
    public List<FlexikeyMacroStep> SendKey { get; } = new();

    /// <summary>Launch App (CC40 launch action).</summary>
    public string AppPath { get; set; } = "";
    public int AppEventId { get; set; }

    /// <summary>Mouse Express Key bound to a recorded mouse macro (PackagedCocoa extension).</summary>
    public string RecordedMacroId { get; set; } = "";
    public string RecordedMacroName { get; set; } = "";

    public FlexikeyAssignment Clone()
    {
        var clone = new FlexikeyAssignment
        {
            KeyId = KeyId,
            KeyLabel = KeyLabel,
            KeyDisplay = KeyDisplay,
            Tip = Tip,
            CheckBoxName = CheckBoxName,
            Device = Device,
            KeyCode = KeyCode,
            ActionType = ActionType,
            TargetKeyId = TargetKeyId,
            TargetKeyLabel = TargetKeyLabel,
            IsKeypressDelay = IsKeypressDelay,
            Text = Text,
            AppPath = AppPath,
            AppEventId = AppEventId,
            RecordedMacroId = RecordedMacroId,
            RecordedMacroName = RecordedMacroName,
        };
        foreach (var step in MacroKey) clone.MacroKey.Add(step.Clone());
        foreach (var step in StartKey) clone.StartKey.Add(step.Clone());
        foreach (var step in SendKey) clone.SendKey.Add(step.Clone());
        return clone;
    }

    public string TypeLabel => ActionType switch
    {
        FlexikeyActionType.ExpressKey => "Express Key",
        FlexikeyActionType.ExpressText => "Express Text",
        FlexikeyActionType.Disable => "Disable",
        FlexikeyActionType.LaunchApp => "Launch App",
        _ => "Unassigned",
    };

    public string ValueLabel => ActionType switch
    {
        FlexikeyActionType.ExpressKey => !string.IsNullOrEmpty(RecordedMacroId)
            ? "Macro \u00B7 " + (string.IsNullOrEmpty(RecordedMacroName) ? "recorded mouse macro" : RecordedMacroName)
            : "\u2192 " + (string.IsNullOrEmpty(TargetKeyLabel) ? "\u2014" : TargetKeyLabel),
        FlexikeyActionType.ExpressText => "\u201C" + Text + "\u201D",
        FlexikeyActionType.Disable => Device == FlexikeyDeviceType.Mouse ? "Button press ignored" : "Key press ignored",
        FlexikeyActionType.LaunchApp => "Launch " + (string.IsNullOrEmpty(AppPath) ? "\u2014" : System.IO.Path.GetFileName(AppPath)),
        _ => "Unassigned",
    };
}

/// <summary>One Flexikey keyboard profile (CC40 ProfileInfo).</summary>
public sealed class FlexikeyProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string IconPath { get; set; } = "";
    public int CurrentDevice { get; set; }
    public bool IsSelected { get; set; }
    public bool IsKbEnable { get; set; }
    public bool IsMouseEnable { get; set; }

    /// <summary>All assignments in this profile (keyboard Device=1 and mouse Device=2).</summary>
    public List<FlexikeyAssignment> Assignments { get; } = new();

    public IEnumerable<FlexikeyAssignment> KeyboardAssignments =>
        Assignments.Where(a => a.Device != FlexikeyDeviceType.Mouse);

    public IEnumerable<FlexikeyAssignment> MouseAssignments =>
        Assignments.Where(a => a.Device == FlexikeyDeviceType.Mouse);

    public FlexikeyAssignment? Find(string keyId) =>
        Assignments.FirstOrDefault(a => a.KeyId == keyId);

    public FlexikeyAssignment? FindKeyboard(string keyId) =>
        Assignments.FirstOrDefault(a => a.Device != FlexikeyDeviceType.Mouse && a.KeyId == keyId);

    public FlexikeyAssignment? FindMouse(int buttonCode) =>
        Assignments.FirstOrDefault(a => a.Device == FlexikeyDeviceType.Mouse && a.KeyCode == buttonCode);

    public void Upsert(FlexikeyAssignment assignment)
    {
        var index = Assignments.FindIndex(a => a.KeyId == assignment.KeyId && a.Device == assignment.Device);
        if (index >= 0)
        {
            Assignments[index] = assignment;
        }
        else
        {
            Assignments.Add(assignment);
        }
    }

    public bool Remove(string keyId)
    {
        var index = Assignments.FindIndex(a => a.KeyId == keyId);
        if (index < 0)
        {
            return false;
        }

        Assignments.RemoveAt(index);
        return true;
    }

    public bool RemoveMouse(int buttonCode)
    {
        var index = Assignments.FindIndex(a => a.Device == FlexikeyDeviceType.Mouse && a.KeyCode == buttonCode);
        if (index < 0)
        {
            return false;
        }

        Assignments.RemoveAt(index);
        return true;
    }
}

/// <summary>Mouse button constants (CC40 ClevoMouse == HKFLTRBTN_* bits).</summary>
public static class FlexikeyMouse
{
    public const int Left = 1;
    public const int Right = 4;
    public const int Middle = 16;
    public const int Backward = 64;
    public const int Forward = 256;

    public static readonly (int Code, string KeyId, string Name, string CheckBox)[] Buttons =
    {
        (Left, "mLeft", "Left", "CB_MouseMouse_Left"),
        (Right, "mRight", "Right", "CB_MouseMouse_Right"),
        (Middle, "mMiddle", "Middle", "CB_MouseMouse_Mid"),
        (Backward, "mBackward", "Backward", "CB_MouseMouse_Backward"),
        (Forward, "mForward", "Forward", "CB_MouseMouse_Foward"),
    };

    public static string KeyIdFor(int code) => Buttons.FirstOrDefault(b => b.Code == code).KeyId ?? "";
    public static string NameFor(int code) => Buttons.FirstOrDefault(b => b.Code == code).Name ?? "Button";
    public static string CheckBoxFor(int code) => Buttons.FirstOrDefault(b => b.Code == code).CheckBox ?? "CB_MouseMouse_Left";
    public static int CodeForKeyId(string keyId) => Buttons.FirstOrDefault(b => b.KeyId == keyId).Code;
    public static int CodeForCheckBox(string? checkBox) => Buttons.FirstOrDefault(b => b.CheckBox == checkBox).Code;
}

/// <summary>Per-key press counter shown by the Statistics view (CC40 KbStaClass).
/// Heat levels follow CC40: presses &lt;=4 → 1, &lt;=8 → 2, &lt;=12 → 3,
/// &lt;=16 → 4, &gt;16 → 5.</summary>
public sealed class FlexikeyKeyStat
{
    public string KeyId { get; set; } = "";
    public string KeyLabel { get; set; } = "";
    public int ScanCode { get; set; }
    public int PressCount { get; set; }

    public int HeatLevel => LevelFor(PressCount);

    public static int LevelFor(int presses)
    {
        if (presses <= 0) return 0;
        if (presses <= 4) return 1;
        if (presses <= 8) return 2;
        if (presses <= 12) return 3;
        if (presses <= 16) return 4;
        return 5;
    }
}

/// <summary>One recorded event of a mouse macro (WH_MOUSE_LL recorder).</summary>
public sealed class FlexikeyMouseStep
{
    /// <summary>ClevoMouse button code (1/4/16/64/256).</summary>
    public int Button { get; set; }
    public bool IsMake { get; set; }
    public int DelayMs { get; set; }

    public FlexikeyMouseStep Clone() => new() { Button = Button, IsMake = IsMake, DelayMs = DelayMs };
}

/// <summary>One recorded mouse macro (Mouse Macro view): a sequence of mouse
/// button clicks with delays, captured through WH_MOUSE_LL. Recorded macros
/// are PackagedCocoa's layer on top of CC40's per-button actions: a macro can
/// be replayed from the UI (SendInput) or bound to a mouse button (the driver
/// replays it through HKFltrLib mouse-button nodes).</summary>
public sealed class FlexikeyMouseMacro
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int DurationMs { get; set; }
    public List<FlexikeyMouseStep> Steps { get; } = new();

    public int ClickCount => Steps.Count(s => s.IsMake);

    public string Summary
    {
        get
        {
            if (Steps.Count == 0) return "Empty";
            var makes = Steps.Where(s => s.IsMake).Select(s => FlexikeyMouse.NameFor(s.Button)).ToList();
            if (makes.Count == 0) return "Empty";
            var distinct = makes.Distinct().ToList();
            if (distinct.Count == 1)
            {
                var name = distinct[0];
                return makes.Count == 1 ? name + " click" : name + " click \u00D7 " + makes.Count;
            }

            var parts = new List<string>();
            for (var i = 0; i < makes.Count && i < 4; i++)
            {
                parts.Add(makes[i]);
            }
            return string.Join(" \u00B7 ", parts) + (makes.Count > 4 ? " \u2026" : "");
        }
    }

    public string Duration => DurationMs < 1000 ? DurationMs + " ms" : (DurationMs / 1000.0).ToString("0.0") + " s";

    public FlexikeyMouseMacro Clone()
    {
        var copy = new FlexikeyMouseMacro { Id = Id, Name = Name, DurationMs = DurationMs };
        foreach (var step in Steps) copy.Steps.Add(step.Clone());
        return copy;
    }
}

/// <summary>Complete Flexikey state rendered by the page.</summary>
public sealed class FlexikeyState
{
    public bool Enabled { get; set; }
    public bool KeyboardEnabled { get; set; }
    public bool MouseEnabled { get; set; }
    public string ActiveProfileId { get; set; } = "";
    public List<FlexikeyProfile> Profiles { get; } = new();
    public List<FlexikeyKeyStat> KeyStats { get; } = new();
    public List<FlexikeyMouseMacro> MouseMacros { get; } = new();

    public FlexikeyProfile? ActiveProfile =>
        Profiles.FirstOrDefault(p => p.Id == ActiveProfileId) ?? Profiles.FirstOrDefault();

    public FlexikeyMouseMacro? FindMacro(string? id) =>
        string.IsNullOrEmpty(id) ? null : MouseMacros.FirstOrDefault(m => m.Id == id);
}
