namespace ClevoKbGui.Services;

/// <summary>
/// Stock FnKey.exe feature catalog (spec-fnkey.md §1.1, §2.1–§2.3; icons.md
/// §2–§5). Single source of truth for the FnKey page's state-only rows, the
/// tray-menu parity list, the 18 stock locales and the dialog texts' labels.
/// Glyphs are verified Segoe Fluent Icons codepoints from icons.md; the six
/// user SVGs stay PathIcons in FnKeyPage.xaml (same geometry as HomePage).
/// </summary>
public static class FnKeyCatalog
{
    /// <summary>Stock tray-menu power modes in menu order: Quiet / Power Saving
    /// / Performance / Entertainment / Quiet+ (profile 4 is hidden in stock
    /// unless the device feature bit enables it).</summary>
    public static IReadOnlyList<FnKeyPowerModeInfo> PowerModes { get; } = new[]
    {
        new FnKeyPowerModeInfo(FnKeyPowerMode.Quiet, "Quiet", "Quiet", "\uE708", "osd_quiet2", "QUIET", "Tray menu / Fn+3"),
        new FnKeyPowerModeInfo(FnKeyPowerMode.PowerSaving, "Power Saving", "Battery", "\uE8BE", "osd_powerSaving2", "POWER SAVING", "Tray menu / Fn+3"),
        new FnKeyPowerModeInfo(FnKeyPowerMode.Performance, "Performance", "Turbo", "\uEC4A", "osd_peformance2", "PERFORMANCE", "Tray menu / Fn+3"),
        new FnKeyPowerModeInfo(FnKeyPowerMode.Entertainment, "Entertainment", "Balanced", "\uE9E9", "osd_entetainment2", "ENTERTAINMENT", "Tray menu / Fn+3"),
        new FnKeyPowerModeInfo(FnKeyPowerMode.QuietPlus, "Quiet+", "Quiet+", "\uE708", "osd_quiet2", "QUIET", "Tray menu (hidden unless feature)"),
    };

    /// <summary>FnKey's 18-item Language submenu (en_us .. vi_vn + hidden
    /// ja_ep). Labels are the stock menu texts.</summary>
    public static IReadOnlyList<FnKeyLocale> Locales { get; } = new[]
    {
        new FnKeyLocale("en_us", "English (United States)", false),
        new FnKeyLocale("en_gb", "English (United Kingdom)", false),
        new FnKeyLocale("zh_tw", "\u4E2D\u6587-\u7E41\u9AD4 (Chinese Traditional)", false),
        new FnKeyLocale("zh_cn", "\u4E2D\u6587-\u7B80\u4F53 (Chinese Simplified)", false),
        new FnKeyLocale("fr_fr", "fran\u00E7ais (France)", false),
        new FnKeyLocale("fr_ca", "fran\u00E7ais (Canada)", false),
        new FnKeyLocale("de", "Deutsch (German)", false),
        new FnKeyLocale("it", "italiano (Italian)", false),
        new FnKeyLocale("ja", "\u65E5\u672C\u8A9E (Japanese)", false),
        new FnKeyLocale("pt_pt", "portugu\u00EAs (Portugal)", false),
        new FnKeyLocale("pt_br", "Portugu\u00EAs (Brazil)", false),
        new FnKeyLocale("es", "Espa\u00F1ol (Spanish)", false),
        new FnKeyLocale("ko", "\uD55C\uAD6D\uC5B4 (Korean)", false),
        new FnKeyLocale("tr_tr", "T\u00FCrk\u00E7e (Turkish)", false),
        new FnKeyLocale("th_th", "\u0E44\u0E17\u0E22 (Thai)", false),
        new FnKeyLocale("ru_ru", "\u0440\u0443\u0441\u0441\u043A\u0438\u0439 (Russian)", false),
        new FnKeyLocale("vi_vn", "Ti\u1EBFng Vi\u1EC7t (Vietnamese)", false),
        new FnKeyLocale("ja_ep", "\u65E5\u672C\u8A9E (Japanese)", true),
    };

    /// <summary>FnKey's GPU Switch submenu (new variant: iGPU / dGPU / MSHybrid
    /// / Dynamic). Glyphs per icons.md §3: iGPU E950 Component, dGPU E7F4
    /// TVMonitor, MSHybrid/Dynamic E7F8 DeviceLaptopNoPic (no GPU glyph in
    /// Segoe Fluent Icons).</summary>
    public static IReadOnlyList<FnKeyGpuMode> GpuModes { get; } = new[]
    {
        new FnKeyGpuMode("igpu", "iGPU", "\uE950", "Integrated GPU only"),
        new FnKeyGpuMode("dgpu", "dGPU", "\uE7F4", "Discrete GPU only"),
        new FnKeyGpuMode("mshybrid", "MSHybrid", "\uE7F8", "Hybrid iGPU + dGPU"),
        new FnKeyGpuMode("dynamic", "Dynamic", "\uE7F8", "Dynamic MSHybrid / Discrete"),
    };

    /// <summary>Every stock Fn-key function from spec-fnkey.md §2.1/§2.2.
    /// Wired entries are implemented on FnKeyPage from existing PackagedCocoa
    /// paths; the rest are state-only and listed for the Fn-event engine.</summary>
    public static IReadOnlyList<FnKeyFunctionInfo> Functions { get; } = new[]
    {
        new FnKeyFunctionInfo("fan-speed", "Fan speed", "Fn+F1", "FAN SPEED MAX / FAN SPEED AUTO", true,
            "HardwareBridge.SendConfigure (Maximum \u2194 Automatic)", "\uF42F", 22.5),
        new FnKeyFunctionInfo("touchpad", "Touchpad", "F1", "TOUCHPAD ON / OFF", true,
            "HardwareBridge.SendTouchpad", "\uEFA5", 22),
        new FnKeyFunctionInfo("camera", "Camera", "Fn+F10", "CAMERA ON / OFF", true,
            "HardwareBridge.SendCamera", "\uE722", 21.5),
        new FnKeyFunctionInfo("camera-mic", "Camera mic", "Arg001 248 / 249", "BUILT-IN CAMERA MIC ON / OFF", false,
            "No built-in camera mic write path in PackagedCocoa", "\uE722", 21.5),
        new FnKeyFunctionInfo("airplane", "Airplane", "Fn+F11", "AIRPLANE MODE ON / OFF", true,
            "HardwareBridge.SendAirplane", "\uE709", 21.5),
        new FnKeyFunctionInfo("power-mode", "Power mode", "Fn+3", "QUIET / POWER SAVING / PERFORMANCE / ENTERTAINMENT", true,
            "FnKeyActions.CyclePowerModeAsync \u2192 HardwareBridge.SendProfile", "\uE9E9", 22),
        new FnKeyFunctionInfo("control-center", "Control Center", "numpad Fn+/", "(no OSD)", true,
            "Brings the PackagedCocoa window forward (replaces the CC40 launch)", "\uE80F", 22),
        new FnKeyFunctionInfo("backlight", "Backlight", "numpad Fn+*", "BACKLIGHT KEYBOARD ON / OFF", true,
            "EffectsPage backlight switch path (State.Mode off / last effect)", "\uED39", 22),
        new FnKeyFunctionInfo("backlight-down", "Backlight down", "Fn+-", "BACKLIGHT LOW", true,
            "State.Brightness step down (25% of 0..255)", "\uED3A", 22),
        new FnKeyFunctionInfo("backlight-up", "Backlight up", "Fn++", "BACKLIGHT HIGH", true,
            "State.Brightness step up (25% of 0..255)", "\uED39", 22),
        new FnKeyFunctionInfo("flexikey", "Flexikey", "Fn+Backspace", "FLEXIKEY ON / OFF", true,
            "FlexikeyService.SetEnabledAsync", "\uE92E", 22),
        new FnKeyFunctionInfo("fn-lock", "Fn-key Lock", "Arg001 37 / AppSettings 1,36", "FN LOCK / FN UNLOCK", true,
            "HardwareBridge.SendKeySettings(fnLock)", "\uE72E", 22),
        new FnKeyFunctionInfo("win-key-lock", "Win-key lock", "AppSettings 1,37", "(no stock OSD)", true,
            "HardwareBridge.SendKeySettings(winKeyLock)", "\uE72E", 22),
        new FnKeyFunctionInfo("swap-win-fn", "Swap Win-Fn", "AppSettings 1,38", "(no stock OSD)", true,
            "HardwareBridge.SendKeySettings(swapWinFn)", "\uE72E", 22),
        new FnKeyFunctionInfo("caps-lock", "Caps Lock", "Lock key", "CAPS LOCK ON / OFF", true,
            "keybd_event VK_CAPITAL (Home lock-key path)", "\uE72E", 22),
        new FnKeyFunctionInfo("num-lock", "Num Lock", "Lock key", "NUM LOCK ON / OFF", true,
            "keybd_event VK_NUMLOCK (Home lock-key path)", "\uE72E", 22),
        new FnKeyFunctionInfo("scr-lock", "Scr Lock", "Lock key", "SCR LOCK ON / OFF", true,
            "keybd_event VK_SCROLL (Home lock-key path)", "\uE72E", 22),
        new FnKeyFunctionInfo("insert", "Insert", "App extension", "(no stock OSD)", false,
            "No Insert lock state; app OSD pill only (no Fluent glyph \u2014 icon-less per icons.md)"),
        new FnKeyFunctionInfo("mic-mute", "Mic mute", "Arg001 38", "MIC MUTE / MIC UNMUTE (MCJ / Thirdwave)", false,
            "CoreAudio endpoint mute write not implemented in PackagedCocoa", "\uEC54", 22),
        new FnKeyFunctionInfo("gpu-oc", "GPU OC", "Arg001 254 / 208 (GPU Turbo 65/66/96/97)", "GPU OC ON / OFF, GPU TURBO ON / OFF", false,
            "ControlGPU.exe helper (WK001) is not ported", "\uE950", 22),
        new FnKeyFunctionInfo("docking", "Docking", "Arg001 166 / 167", "DOCKING STATION PLUGGED / UNPLUGGED", false,
            "EC / ACPI event only \u2014 no app action", "\uE952", 22),
        new FnKeyFunctionInfo("silent-mode", "Silent mode", "Arg001 222 / 223", "SILENT ON / OFF", false,
            "EC event; quiet / performance are handled by the power profiles", "\uE708", 22),
        new FnKeyFunctionInfo("flexiaccess", "FlexiAccess", "Arg001 301 / 302", "FLEXIACCESS ON / OFF", false,
            "Phone-app function, not part of PackagedCocoa", "\uE8EA", 22),
    };

    /// <summary>Stock FnKey right-click menu items that have no PackagedCocoa
    /// write path (or are N/A because PackagedCocoa replaces Control Center).
    /// Power modes and the OSD toggle are wired on FnKeyPage.</summary>
    public static IReadOnlyList<FnKeyTrayItemInfo> TrayStateOnly { get; } = new[]
    {
        new FnKeyTrayItemInfo("battery-save", "Battery Save", "Enable / Disable \u2014 hidden in stock unless supported (DCHU 1,13)", "State only",
            "No DCHU (1,13) battery-save write path in PackagedCocoa", "\uF432"),
        new FnKeyTrayItemInfo("open-cc", "Open ControlCenter 3.0", "Launches CC40 / CC30 (numpad Fn+/ handler)", "N/A",
            "PackagedCocoa replaces Control Center \u2014 the tray menu's Open PackagedCocoa covers it", "\uE8A7"),
        new FnKeyTrayItemInfo("system-update", "System Update", "Hidden in stock unless the device table enables it", "State only",
            "No system-update / Bangho updater path in PackagedCocoa", "\uE777"),
    };

    public static IEnumerable<FnKeyFunctionInfo> StateOnlyFunctions =>
        Functions.Where(f => !f.Wired);

    public static FnKeyPowerModeInfo PowerModeInfo(FnKeyPowerMode mode) =>
        PowerModes.First(m => m.Mode == mode);
}
