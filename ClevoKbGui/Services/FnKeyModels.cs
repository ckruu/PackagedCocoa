namespace ClevoKbGui.Services;

/// <summary>EC ODM power profile exactly as Clevo Control Center's ModeType
/// encodes it (0 quiet / 1 power saving / 2 performance / 3 entertainment /
/// 4 quiet_plus) — the stock FnKey tray menu order.</summary>
public enum FnKeyPowerMode
{
    Quiet = 0,
    PowerSaving = 1,
    Performance = 2,
    Entertainment = 3,
    QuietPlus = 4,
}

/// <summary>One stock FnKey tray-menu power mode: stock label, the app's Home /
/// tray label for the same EC profile, icon glyph and stock OSD strings.</summary>
public sealed record FnKeyPowerModeInfo(
    FnKeyPowerMode Mode,
    string Label,
    string AppLabel,
    string Glyph,
    string StockOsdName,
    string StockOsdLabel,
    string Trigger);

/// <summary>One entry of FnKey's 18-item Language submenu (mtlanguage.ini).</summary>
public sealed record FnKeyLocale(string Tag, string Label, bool Hidden);

/// <summary>One option of FnKey's GPU Switch submenu (iGPU / dGPU / MSHybrid /
/// Dynamic, or the hybrid-only MSHybrid / Discrete variant).</summary>
public sealed record FnKeyGpuMode(string Id, string Label, string Glyph, string Note);

/// <summary>One stock Fn-key function (spec-fnkey.md §2.1/§2.2). Wired = a
/// PackagedCocoa write path exists; otherwise the row is state-only and
/// reserved for the standalone Fn-event engine.</summary>
public sealed record FnKeyFunctionInfo(
    string Id,
    string Label,
    string Trigger,
    string StockOsd,
    bool Wired,
    string Wiring,
    string Glyph = "",
    double FontSize = 22);

/// <summary>One stock FnKey right-click menu item (spec-fnkey.md §1.1).</summary>
public sealed record FnKeyTrayItemInfo(
    string Id,
    string Label,
    string Detail,
    string Status,
    string Wiring,
    string Glyph = "");

/// <summary>Result of the stock NVIDIA-GPU confirmation dialogs
/// (WarningForm_TurnOff_NV / WarningForm `_powersaving_message`).</summary>
public sealed record FnKeyDgpuDialogResult(bool Confirmed, bool CloseGpu, bool DontAsk);
