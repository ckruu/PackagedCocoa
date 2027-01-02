using System.Globalization;
using Windows.UI;

namespace ClevoKbGui.Services;

/// <summary>
/// The state file is the single source of truth shared between the GUI and the
/// background helper: the GUI writes <c>%LocalAppData%\ClevoKb\state.ini</c>,
/// the helper polls it and applies changes to the keyboard EC.
/// </summary>
public sealed class KbState
{
    public string Mode { get; set; } = "static";
    public Color Color { get; set; } = StateStore.FromRgb(0x00, 0x00, 0xFF);
    public double Speed { get; set; } = 1.0;
    public int Brightness { get; set; } = 255; // raw EC level 0..255
    public Dictionary<string, List<Color>> Palettes { get; } = new();
    public bool RestoreOnBoot { get; set; }
    public string SyncSource { get; set; } = "none";
    public string Schedule { get; set; } = "";
    // Music Pulse tuning: bass/mid/treble/full, envelope gain and slew.
    public string AudioBand { get; set; } = "bass";
    public double AudioIntensity { get; set; } = 1.0;
    public double AudioSmooth { get; set; } = 0.5;
    // Effect to return to when the backlight switch is turned back on.
    public string LastEffectMode { get; set; } = "static";
    // Most recent manual picks for the Static page ("HEX;HEX;...", newest first).
    public string RecentColors { get; set; } = "";
    // Most recently used effects ("key;key;...", newest first): built-in mode keys
    // and VIA effect keys for the flyout's Recent Effects rows.
    public string RecentEffects { get; set; } = "";
    public string ExternalRecentEffects { get; set; } = "";
    // Manually pinned effects ("key;key;..."), per device: the same-named effect
    // can be pinned on the built-in keyboard but not on the external one, since
    // their effect sets differ. Drives the flyout's Favorite Effects rows.
    public string PinnedEffects { get; set; } = "";
    public string ExternalPinnedEffects { get; set; } = "";
    // Window backdrop: "mica" | "micaalt" | "acrylic" | "none".
    public string Backdrop { get; set; } = "mica";
    // External VIA keyboard: mirrored lighting state + per-device trims.
    public bool ExternalSync { get; set; }
    public int ExternalEffect { get; set; } = 1;      // device effect id (0 = none)
    public int ExternalBrightness { get; set; } = 255; // protocol 0..255 (normalized)
    public int ExternalSpeed { get; set; } = 128;      // 0..255
    public int ExternalHue { get; set; } = 130;        // QMK hue 0..255
    public int ExternalSat { get; set; } = 255;        // QMK sat 0..255
    public List<int> ExternalDisabledEffects { get; set; } = new(); // trim editor
    public string ExternalDevice { get; set; } = "";   // "VID:PID" of the last device
    public string ExternalDeviceName { get; set; } = ""; // friendly name ("Essential75 Keyboard")
    // Tray flyout layout (Settings > Customization > Tray flyout controls).
    // Pages can be disabled, their sections reordered / hidden, and the shared
    // keyboard controls are toggled once for every device block.
    public bool TrayShowLaptopPage { get; set; } = true;            // "System" tab (renamed from Laptop; key kept for back-compat)
    public bool TrayShowKeyboardPage { get; set; } = true;
    public bool TrayShowMonitorsPage { get; set; } = true;
    public string TrayLastPage { get; set; } = "laptop";             // laptop (System) | keyboard | monitors
    public string TrayLaptopOrder { get; set; } = "profile;fanmode;builtinkb;flexicharge;osd";
    public string TrayLaptopHidden { get; set; } = "";
    public string TrayKeyboardOrder { get; set; } = "builtinkb;external";
    public string TrayKeyboardHidden { get; set; } = "";
    public bool TrayShowBacklightSwitch { get; set; } = true;
    public bool TrayShowBrightness { get; set; } = true;
    public bool TrayShowSpeed { get; set; } = true;
    public bool TrayShowRecent { get; set; } = true;
    public bool TrayShowFavorite { get; set; } = true;

    // Retired per-device / global-sync visibility flags. Parsed only so old
    // state.ini files can migrate into the unified TrayShow* flags above.
    public bool TrayShowSyncButton { get; set; } = true;
    public bool TrayInternalBrightness { get; set; } = true;
    public bool TrayInternalSpeed { get; set; } = true;
    public bool TrayInternalRecent { get; set; } = true;
    public bool TrayInternalFavorite { get; set; } = true;
    public bool TrayExternalBrightness { get; set; } = true;
    public bool TrayExternalSpeed { get; set; } = true;
    public bool TrayExternalRecent { get; set; } = true;
    public bool TrayExternalFavorite { get; set; } = true;
    public int Generation { get; set; }
    public string Command { get; set; } = "apply";

    // Hardware dashboard (Home + Battery pages). PowerProfile is the EC ODM
    // profile (0 quiet / 1 power saving / 2 performance / 3 entertainment /
    // 4 quiet_plus) exactly as Clevo Control Center's ModeType encodes it.
    public int PowerProfile { get; set; } = 0;
    public string FanMode { get; set; } = "auto";      // auto | max | custom | iqst
    public string FanCurve { get; set; } = "40:30,55:40,70:65,85:85,95:100"; // tempC:duty% csv
    public string ChargeMode { get; set; } = "maximum"; // maximum | recommended | custom
    public int ChargeStart { get; set; } = 70;
    public int ChargeStop { get; set; } = 80;
    public bool DgpuEnabled { get; set; } = true;       // false = dGPU powered off (detached)
    public bool ChargeToasts { get; set; } = true;
    public bool DgpuAskBeforeSwitch { get; set; } = true;  // confirm modal before Power Saving detaches the dGPU
    public int FanOffset { get; set; } = 0;             // automatic-mode fan increment, percent (EC fan offset)

    // Native hotkey OSD (Settings page "On-screen display" section). Mirrors the
    // Fn-key notifications via the CCDCHUService OutLog and shows our own pill
    // cards instead of / alongside the stock overlay.
    public bool OsdEnabled { get; set; } = true;
    public string OsdStyle { get; set; } = "full";       // full | compact
    public string OsdPosition { get; set; } = "bottom-center"; // bottom-left/center/right, top-left/center/right
    public string OsdBackdrop { get; set; } = "acrylic"; // acrylic | mica | micaAlt | none
    public string OsdAnimation { get; set; } = "win11";  // win11 (slide from behind the taskbar) | fade
    public bool OsdPauseInGames { get; set; } = true;    // hide the pill while a full-screen app runs

    // Per lock key (Caps / Num / Scroll Lock, Insert), read from Windows itself.
    // On by default (full replacement of the stock OSD and FluentFlyout); each
    // can be switched off so another app's flyout is not duplicated.
    public bool OsdLockCaps { get; set; } = true;
    public bool OsdLockNum { get; set; } = true;
    public bool OsdLockScroll { get; set; } = true;
    public bool OsdLockInsert { get; set; } = true;

    // Monitors tab (ported from PowerToys PowerDisplay): linked brightness and
    // the remembered per-monitor levels re-applied at app startup (boot).
    public bool MonitorLinked { get; set; }
    public bool MonitorRestoreOnStartup { get; set; } = true;
    public string MonitorInternalHardwareId { get; set; } = ""; // built-in panel id (EDID hardware id)
    public List<MonitorMemory> MonitorMemory { get; } = new();
}

/// <summary>Last levels PackagedCocoa set on one monitor (0..100, -1 = never set).</summary>
public sealed class MonitorMemory
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Brightness { get; set; } = -1;
    public int Contrast { get; set; } = -1;
    public int Volume { get; set; } = -1;

    public MonitorMemory Clone() => new()
    {
        Id = Id,
        Name = Name,
        Brightness = Brightness,
        Contrast = Contrast,
        Volume = Volume,
    };
}

public static class StateStore
{
    public const string DefaultPaletteBreathe = "FF0000,00FF00,0000FF";
    public const string DefaultPaletteColourBreathe = "FFFF00,FF0000,FF00FF,00FF00,FFFFFF,0000FF,FF7878";
    public const string DefaultPaletteTransform = "FF0000,00FF00,0000FF";
    public const string DefaultPaletteBlink = "87CEEB,228B22,FF4500,FF66CC";
    public const string DefaultPaletteMusic = "141414,FF3366";
    public const string DefaultSchedule = "08:00=FF8830;19:00=1A1040";
    public const string DefaultAudioBand = "bass";
    public const double DefaultAudioIntensity = 1.0;
    public const double DefaultAudioSmooth = 0.5;

    public static string[] AudioBands { get; } = { "bass", "mid", "treble", "full" };

    public static readonly string[] PaletteKeys = { "breathe", "colorbreathe", "transform", "blink", "music" };

    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClevoKb");

    public static string FilePath { get; } = Path.Combine(Directory, "state.ini");

    public static Color FromRgb(byte r, byte g, byte b) => Color.FromArgb(0xFF, r, g, b);

    public static string ToHex(Color c) => $"{c.R:X2}{c.G:X2}{c.B:X2}";

    private static readonly object _lock = new();

    public static KbState Load()
    {
        var state = new KbState();

        // Default palettes are always present in memory (same values as the helper
        // falls back to), even before the first state file exists.
        state.Palettes["breathe"] = ParseColorList(DefaultPaletteBreathe);
        state.Palettes["colorbreathe"] = ParseColorList(DefaultPaletteColourBreathe);
        state.Palettes["transform"] = ParseColorList(DefaultPaletteTransform);
        state.Palettes["blink"] = ParseColorList(DefaultPaletteBlink);
        state.Palettes["music"] = ParseColorList(DefaultPaletteMusic);

        try
        {
            if (!File.Exists(FilePath))
            {
                return state;
            }

            string? section = null;
            var palettes = new Dictionary<string, string>();

            // Nullable so an explicit new key wins over the retired pair; absent
            // keys fall back to the defaults (all shown).
            bool? showBright = null, showSpeed = null, showRecent = null, showFav = null;
            bool? oldIntBright = null, oldExtBright = null;
            bool? oldIntSpeed = null, oldExtSpeed = null;
            bool? oldIntRecent = null, oldExtRecent = null;
            bool? oldIntFav = null, oldExtFav = null;
            var monitorMemory = new SortedDictionary<int, MonitorMemory>();

            foreach (var rawLine in File.ReadAllLines(FilePath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                {
                    continue;
                }

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    section = line[1..^1].Trim();
                    continue;
                }

                var eq = line.IndexOf('=');
                if (eq <= 0 || section is null)
                {
                    continue;
                }

                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();

                switch (section, key)
                {
                    case ("Control", "Generation") when int.TryParse(value, out var gen):
                        state.Generation = gen;
                        break;
                    case ("Control", "Command"):
                        state.Command = value;
                        break;
                    case ("State", "Mode"):
                        state.Mode = value.ToLowerInvariant();
                        break;
                    case ("State", "Color"):
                        state.Color = ParseColor(value) ?? state.Color;
                        break;
                    case ("State", "Speed") when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed):
                        state.Speed = Math.Clamp(speed, 0.25, 4.0);
                        break;
                    case ("State", "Brightness") when int.TryParse(value, out var bright):
                        state.Brightness = Math.Clamp(bright, 0, 255);
                        break;
                    // ("Gui","CloseBehavior")/"KeepRunningOnClose" keys in old
                    // state.ini files are intentionally ignored since batch 4
                    // item 11: closing the window always hides to the tray now.
                    case ("Gui", "RestoreOnBoot"):
                        state.RestoreOnBoot = value == "1";
                        break;
                    case ("Gui", "LastMode"):
                        var lastMode = value.ToLowerInvariant();
                        if (lastMode is "static" or "breathe" or "colorbreathe" or "transform" or "blink" or "music" or "dynamic")
                        {
                            state.LastEffectMode = lastMode;
                        }
                        break;
                    case ("Gui", "RecentColors"):
                        state.RecentColors = value;
                        break;
                    case ("Gui", "RecentEffects"):
                        state.RecentEffects = value;
                        break;
                    case ("Gui", "ExternalRecentEffects"):
                        state.ExternalRecentEffects = value;
                        break;
                    case ("Gui", "PinnedEffects"):
                        state.PinnedEffects = value;
                        break;
                    case ("Gui", "ExternalPinnedEffects"):
                        state.ExternalPinnedEffects = value;
                        break;
                    case ("Gui", "Backdrop"):
                        state.Backdrop = value.ToLowerInvariant() switch
                        {
                            "mica" or "micaalt" or "acrylic" or "none" => value.ToLowerInvariant(),
                            _ => "mica",
                        };
                        break;
                    case ("Gui", "PowerProfile") when int.TryParse(value, out var profile):
                        state.PowerProfile = Math.Clamp(profile, 0, 4);
                        break;
                    case ("Gui", "FanMode"):
                        state.FanMode = value.ToLowerInvariant() switch
                        {
                            "auto" or "max" or "custom" or "iqst" => value.ToLowerInvariant(),
                            _ => "auto",
                        };
                        break;
                    case ("Gui", "FanCurve"):
                        state.FanCurve = value;
                        break;
                    case ("Gui", "ChargeMode"):
                        state.ChargeMode = value.ToLowerInvariant() switch
                        {
                            "maximum" or "recommended" or "custom" => value.ToLowerInvariant(),
                            _ => "maximum",
                        };
                        break;
                    case ("Gui", "ChargeStart") when int.TryParse(value, out var chargeStart):
                        state.ChargeStart = Math.Clamp(chargeStart, 40, 95);
                        break;
                    case ("Gui", "ChargeStop") when int.TryParse(value, out var chargeStop):
                        state.ChargeStop = Math.Clamp(chargeStop, 60, 100);
                        break;
                    case ("Gui", "DgpuEnabled"):
                        state.DgpuEnabled = value == "1";
                        break;
                    case ("Gui", "ChargeToasts"):
                        state.ChargeToasts = value == "1";
                        break;
                    case ("Gui", "DgpuAskBeforeSwitch"):
                        state.DgpuAskBeforeSwitch = value == "1";
                        break;
                    case ("Gui", "FanOffset") when int.TryParse(value, out var fanOffset):
                        state.FanOffset = Math.Clamp(fanOffset, 0, 100);
                        break;
                    case ("StaticSync", "Source"):
                        state.SyncSource = value.ToLowerInvariant();
                        break;
                    case ("StaticSync", "Schedule"):
                        state.Schedule = value;
                        break;
                    case ("Audio", "Band"):
                        state.AudioBand = AudioBands.Contains(value.ToLowerInvariant()) ? value.ToLowerInvariant() : "bass";
                        break;
                    case ("Audio", "Intensity") when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var intensity):
                        state.AudioIntensity = Math.Clamp(intensity, 0.25, 2.0);
                        break;
                    case ("Audio", "Smooth") when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var smooth):
                        state.AudioSmooth = Math.Clamp(smooth, 0.0, 1.0);
                        break;
                    case ("External", "Sync"):
                        state.ExternalSync = value == "1";
                        break;
                    case ("External", "Effect") when int.TryParse(value, out var extEffect):
                        state.ExternalEffect = extEffect;
                        break;
                    case ("External", "Brightness") when int.TryParse(value, out var extBright):
                        state.ExternalBrightness = Math.Clamp(extBright, 0, 255);
                        break;
                    case ("External", "Speed") when int.TryParse(value, out var extSpeed):
                        state.ExternalSpeed = Math.Clamp(extSpeed, 0, 255);
                        break;
                    case ("External", "Hue") when int.TryParse(value, out var extHue):
                        state.ExternalHue = Math.Clamp(extHue, 0, 255);
                        break;
                    case ("External", "Sat") when int.TryParse(value, out var extSat):
                        state.ExternalSat = Math.Clamp(extSat, 0, 255);
                        break;
                    case ("External", "Disabled"):
                        state.ExternalDisabledEffects = value
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(s => int.TryParse(s, out var n) ? n : -1)
                            .Where(n => n >= 0)
                            .ToList();
                        break;
                    case ("External", "Device"):
                        state.ExternalDevice = value;
                        break;
                    case ("External", "DeviceName"):
                        state.ExternalDeviceName = value;
                        break;
                    // New unified layout keys.
                    case ("Tray", "ShowLaptopPage"):
                        state.TrayShowLaptopPage = value == "1";
                        break;
                    case ("Tray", "ShowKeyboardPage"):
                        state.TrayShowKeyboardPage = value == "1";
                        break;
                    case ("Tray", "LastPage"):
                        state.TrayLastPage = value.ToLowerInvariant() switch
                        {
                            "laptop" or "system" => "laptop",
                            "keyboard" => "keyboard",
                            "monitors" => "monitors",
                            _ => "laptop",
                        };
                        break;
                    case ("Tray", "ShowMonitorsPage"):
                        state.TrayShowMonitorsPage = value == "1";
                        break;
                    case ("Tray", "LaptopOrder"):
                        state.TrayLaptopOrder = value;
                        break;
                    case ("Tray", "LaptopHidden"):
                        state.TrayLaptopHidden = value;
                        break;
                    case ("Tray", "KeyboardOrder"):
                        state.TrayKeyboardOrder = value;
                        break;
                    case ("Tray", "KeyboardHidden"):
                        state.TrayKeyboardHidden = value;
                        break;
                    case ("Tray", "ShowBacklightSwitch"):
                        state.TrayShowBacklightSwitch = value == "1";
                        break;
                    case ("Tray", "ShowBrightness"):
                        showBright = value == "1";
                        break;
                    case ("Tray", "ShowSpeed"):
                        showSpeed = value == "1";
                        break;
                    case ("Tray", "ShowRecent"):
                        showRecent = value == "1";
                        break;
                    case ("Tray", "ShowFavorite"):
                        showFav = value == "1";
                        break;
                    // Retired keys: captured for one-version migration only.
                    case ("Tray", "SyncButton"):
                        state.TrayShowSyncButton = value == "1";
                        break;
                    case ("Tray", "InternalBrightness"):
                        state.TrayInternalBrightness = value == "1";
                        oldIntBright = state.TrayInternalBrightness;
                        break;
                    case ("Tray", "InternalSpeed"):
                        state.TrayInternalSpeed = value == "1";
                        oldIntSpeed = state.TrayInternalSpeed;
                        break;
                    case ("Tray", "InternalRecent"):
                        state.TrayInternalRecent = value == "1";
                        oldIntRecent = state.TrayInternalRecent;
                        break;
                    case ("Tray", "InternalFavorite"):
                        state.TrayInternalFavorite = value == "1";
                        oldIntFav = state.TrayInternalFavorite;
                        break;
                    case ("Tray", "ExternalBrightness"):
                        state.TrayExternalBrightness = value == "1";
                        oldExtBright = state.TrayExternalBrightness;
                        break;
                    case ("Tray", "ExternalSpeed"):
                        state.TrayExternalSpeed = value == "1";
                        oldExtSpeed = state.TrayExternalSpeed;
                        break;
                    case ("Tray", "ExternalRecent"):
                        state.TrayExternalRecent = value == "1";
                        oldExtRecent = state.TrayExternalRecent;
                        break;
                    case ("Tray", "ExternalFavorite"):
                        state.TrayExternalFavorite = value == "1";
                        oldExtFav = state.TrayExternalFavorite;
                        break;
                    case ("Osd", "Enabled"):
                        state.OsdEnabled = value == "1";
                        break;
                    case ("Osd", "Style") when value is "full" or "compact":
                        state.OsdStyle = value;
                        break;
                    case ("Osd", "Position") when value is "bottom-left" or "bottom-center" or "bottom-right"
                        or "top-left" or "top-center" or "top-right":
                        state.OsdPosition = value;
                        break;
                    case ("Osd", "Backdrop") when value is "acrylic" or "mica" or "micaAlt" or "none":
                        state.OsdBackdrop = value;
                        break;
                    case ("Osd", "Backdrop") when value == "dark":
                        // The opaque "Dark" option was removed; the default material replaces it.
                        state.OsdBackdrop = "acrylic";
                        break;
                    case ("Osd", "Animation") when value is "win11" or "fade":
                        state.OsdAnimation = value;
                        break;
                    case ("Osd", "PauseInGames"):
                        state.OsdPauseInGames = value == "1";
                        break;
                    case ("Osd", "LockCaps"):
                        state.OsdLockCaps = value == "1";
                        break;
                    case ("Osd", "LockNum"):
                        state.OsdLockNum = value == "1";
                        break;
                    case ("Osd", "LockScroll"):
                        state.OsdLockScroll = value == "1";
                        break;
                    case ("Osd", "LockInsert"):
                        state.OsdLockInsert = value == "1";
                        break;
                    case ("Monitors", "Linked"):
                        state.MonitorLinked = value == "1";
                        break;
                    case ("Monitors", "RestoreOnStartup"):
                        state.MonitorRestoreOnStartup = value == "1";
                        break;
                    case ("Monitors", "InternalHardwareId"):
                        state.MonitorInternalHardwareId = value;
                        break;
                    default:
                        if (section == "Monitors" && key.Length > 1 && key[0] == 'M')
                        {
                            var dot = key.IndexOf('.');
                            if (dot > 1 && int.TryParse(key[1..dot], out var mIdx))
                            {
                                if (!monitorMemory.TryGetValue(mIdx, out var mem))
                                {
                                    mem = new MonitorMemory();
                                    monitorMemory[mIdx] = mem;
                                }

                                var field = key[(dot + 1)..];
                                switch (field)
                                {
                                    case "Id":
                                        mem.Id = value;
                                        break;
                                    case "Name":
                                        mem.Name = value;
                                        break;
                                    case "Brightness" when int.TryParse(value, out var mb):
                                        mem.Brightness = Math.Clamp(mb, -1, 100);
                                        break;
                                    case "Contrast" when int.TryParse(value, out var mc):
                                        mem.Contrast = Math.Clamp(mc, -1, 100);
                                        break;
                                    case "Volume" when int.TryParse(value, out var mv):
                                        mem.Volume = Math.Clamp(mv, -1, 100);
                                        break;
                                }
                            }
                        }

                        break;
                        if (section.StartsWith("Palette_") && key == "Colors")
                        {
                            palettes[section["Palette_".Length..]] = value;
                        }
                        break;
                }
            }

            // Tray migration: the retired per-device flags collapse into one
            // switch per shared keyboard-control row. An explicit new key wins;
            // otherwise show the row if either device previously showed it.
            if (showBright is null && (oldIntBright is not null || oldExtBright is not null))
            {
                showBright = (oldIntBright ?? false) || (oldExtBright ?? false);
            }
            if (showSpeed is null && (oldIntSpeed is not null || oldExtSpeed is not null))
            {
                showSpeed = (oldIntSpeed ?? false) || (oldExtSpeed ?? false);
            }
            if (showRecent is null && (oldIntRecent is not null || oldExtRecent is not null))
            {
                showRecent = (oldIntRecent ?? false) || (oldExtRecent ?? false);
            }
            if (showFav is null && (oldIntFav is not null || oldExtFav is not null))
            {
                showFav = (oldIntFav ?? false) || (oldExtFav ?? false);
            }

            state.TrayShowBrightness = showBright ?? state.TrayShowBrightness;
            state.TrayShowSpeed = showSpeed ?? state.TrayShowSpeed;
            state.TrayShowRecent = showRecent ?? state.TrayShowRecent;
            state.TrayShowFavorite = showFav ?? state.TrayShowFavorite;

            // Explicit palettes from the file replace the defaults; missing ones keep them.
            foreach (var (key, iniName) in new[]
                     {
                         ("breathe", "Breathe"),
                         ("colorbreathe", "ColourBreathe"),
                         ("transform", "Transform"),
                         ("blink", "Blink"),
                         ("music", "Music"),
                     })
            {
                if (palettes.TryGetValue(iniName, out var csv) && ParseColorList(csv).Count > 0)
                {
                    state.Palettes[key] = ParseColorList(csv);
                }
            }

            // v3 migration: the time-of-day schedule moved out of the static
            // colour sources into its own "Dynamic" effect.
            if (state.Mode == "static" && state.SyncSource == "schedule")
            {
                state.Mode = "dynamic";
                state.SyncSource = "none";
            }

            foreach (var mem in monitorMemory.Values)
            {
                if (!string.IsNullOrEmpty(mem.Id))
                {
                    state.MonitorMemory.Add(mem);
                }
            }
        }
        catch
        {
            // Corrupt or unreadable state: keep defaults.
        }

        return state;
    }

    /// <summary>
    /// Bumps the generation and persists the state. <paramref name="applyLighting"/>
    /// controls the Command verb: only lighting UI changes send "apply" (the helper
    /// re-sends the full keyboard colour state for it). Fan / charge / profile /
    /// app-settings saves send "none" — the helper still reads the file
    /// (fan mode etc. feed telemetry) but does not touch the keyboard, which is
    /// what used to flash both backlights on unrelated setting changes.
    /// </summary>
    public static void Save(KbState state, bool applyLighting = true)
    {
        lock (_lock)
        {
            try
            {
                var command = applyLighting ? "apply" : "none";
                System.IO.Directory.CreateDirectory(Directory);
                state.Generation++;
                state.Command = command;

                var sb = new System.Text.StringBuilder();
                sb.AppendLine("[Control]");
                sb.AppendLine($"Generation={state.Generation}");
                sb.AppendLine($"Command={command}");
                sb.AppendLine();
                sb.AppendLine("[State]");
                sb.AppendLine($"Mode={state.Mode}");
                sb.AppendLine($"Color={ToHex(state.Color)}");
                sb.AppendLine($"Speed={state.Speed.ToString("0.##", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"Brightness={state.Brightness}");
                sb.AppendLine();
                sb.AppendLine("[Gui]");
                sb.AppendLine($"RestoreOnBoot={(state.RestoreOnBoot ? 1 : 0)}");
                sb.AppendLine($"LastMode={state.LastEffectMode}");
                sb.AppendLine($"RecentColors={state.RecentColors}");
                sb.AppendLine($"RecentEffects={state.RecentEffects}");
                sb.AppendLine($"ExternalRecentEffects={state.ExternalRecentEffects}");
                sb.AppendLine($"PinnedEffects={state.PinnedEffects}");
                sb.AppendLine($"ExternalPinnedEffects={state.ExternalPinnedEffects}");
                sb.AppendLine($"Backdrop={state.Backdrop}");
                sb.AppendLine($"PowerProfile={state.PowerProfile}");
                sb.AppendLine($"FanMode={state.FanMode}");
                sb.AppendLine($"FanCurve={state.FanCurve}");
                sb.AppendLine($"ChargeMode={state.ChargeMode}");
                sb.AppendLine($"ChargeStart={state.ChargeStart}");
                sb.AppendLine($"ChargeStop={state.ChargeStop}");
                sb.AppendLine($"DgpuEnabled={(state.DgpuEnabled ? 1 : 0)}");
                sb.AppendLine($"ChargeToasts={(state.ChargeToasts ? 1 : 0)}");
                sb.AppendLine($"DgpuAskBeforeSwitch={(state.DgpuAskBeforeSwitch ? 1 : 0)}");
                sb.AppendLine($"FanOffset={state.FanOffset}");
                sb.AppendLine();
                sb.AppendLine("[StaticSync]");
                sb.AppendLine($"Source={state.SyncSource}");
                sb.AppendLine($"Schedule={state.Schedule}");
                sb.AppendLine();
                sb.AppendLine("[Audio]");
                sb.AppendLine($"Band={state.AudioBand}");
                sb.AppendLine($"Intensity={state.AudioIntensity.ToString("0.##", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"Smooth={state.AudioSmooth.ToString("0.##", CultureInfo.InvariantCulture)}");
                sb.AppendLine();
                sb.AppendLine("[Palette_Breathe]");
                sb.AppendLine($"Colors={Join(state.Palettes, "breathe", DefaultPaletteBreathe)}");
                sb.AppendLine();
                sb.AppendLine("[Palette_ColourBreathe]");
                sb.AppendLine($"Colors={Join(state.Palettes, "colorbreathe", DefaultPaletteColourBreathe)}");
                sb.AppendLine();
                sb.AppendLine("[Palette_Transform]");
                sb.AppendLine($"Colors={Join(state.Palettes, "transform", DefaultPaletteTransform)}");
                sb.AppendLine();
                sb.AppendLine("[Palette_Blink]");
                sb.AppendLine($"Colors={Join(state.Palettes, "blink", DefaultPaletteBlink)}");
                sb.AppendLine();
                sb.AppendLine("[Palette_Music]");
                sb.AppendLine($"Colors={Join(state.Palettes, "music", DefaultPaletteMusic)}");
                sb.AppendLine();
                sb.AppendLine("[External]");
                sb.AppendLine($"Sync={(state.ExternalSync ? 1 : 0)}");
                sb.AppendLine($"Effect={state.ExternalEffect}");
                sb.AppendLine($"Brightness={state.ExternalBrightness}");
                sb.AppendLine($"Speed={state.ExternalSpeed}");
                sb.AppendLine($"Hue={state.ExternalHue}");
                sb.AppendLine($"Sat={state.ExternalSat}");
                sb.AppendLine($"Disabled={string.Join(',', state.ExternalDisabledEffects)}");
                sb.AppendLine($"Device={state.ExternalDevice}");
                sb.AppendLine($"DeviceName={state.ExternalDeviceName}");
                sb.AppendLine();
                sb.AppendLine("[Tray]");
                sb.AppendLine($"ShowLaptopPage={(state.TrayShowLaptopPage ? 1 : 0)}");
                sb.AppendLine($"ShowKeyboardPage={(state.TrayShowKeyboardPage ? 1 : 0)}");
                sb.AppendLine($"ShowMonitorsPage={(state.TrayShowMonitorsPage ? 1 : 0)}");
                sb.AppendLine($"LastPage={state.TrayLastPage}");
                sb.AppendLine($"LaptopOrder={state.TrayLaptopOrder}");
                sb.AppendLine($"LaptopHidden={state.TrayLaptopHidden}");
                sb.AppendLine($"KeyboardOrder={state.TrayKeyboardOrder}");
                sb.AppendLine($"KeyboardHidden={state.TrayKeyboardHidden}");
                sb.AppendLine($"ShowBacklightSwitch={(state.TrayShowBacklightSwitch ? 1 : 0)}");
                sb.AppendLine($"ShowBrightness={(state.TrayShowBrightness ? 1 : 0)}");
                sb.AppendLine($"ShowSpeed={(state.TrayShowSpeed ? 1 : 0)}");
                sb.AppendLine($"ShowRecent={(state.TrayShowRecent ? 1 : 0)}");
                sb.AppendLine($"ShowFavorite={(state.TrayShowFavorite ? 1 : 0)}");
                sb.AppendLine();
                sb.AppendLine("[Osd]");
                sb.AppendLine($"Enabled={(state.OsdEnabled ? 1 : 0)}");
                sb.AppendLine($"Style={state.OsdStyle}");
                sb.AppendLine($"Position={state.OsdPosition}");
                sb.AppendLine($"Backdrop={state.OsdBackdrop}");
                sb.AppendLine($"Animation={state.OsdAnimation}");
                sb.AppendLine($"PauseInGames={(state.OsdPauseInGames ? 1 : 0)}");
                sb.AppendLine($"LockCaps={(state.OsdLockCaps ? 1 : 0)}");
                sb.AppendLine($"LockNum={(state.OsdLockNum ? 1 : 0)}");
                sb.AppendLine($"LockScroll={(state.OsdLockScroll ? 1 : 0)}");
                sb.AppendLine($"LockInsert={(state.OsdLockInsert ? 1 : 0)}");
                sb.AppendLine();
                sb.AppendLine("[Monitors]");
                sb.AppendLine($"Linked={(state.MonitorLinked ? 1 : 0)}");
                sb.AppendLine($"RestoreOnStartup={(state.MonitorRestoreOnStartup ? 1 : 0)}");
                sb.AppendLine($"InternalHardwareId={state.MonitorInternalHardwareId}");
                sb.AppendLine($"Count={state.MonitorMemory.Count}");
                for (var i = 0; i < state.MonitorMemory.Count; i++)
                {
                    var mem = state.MonitorMemory[i];
                    sb.AppendLine($"M{i}.Id={mem.Id}");
                    sb.AppendLine($"M{i}.Name={mem.Name}");
                    sb.AppendLine($"M{i}.Brightness={mem.Brightness}");
                    sb.AppendLine($"M{i}.Contrast={mem.Contrast}");
                    sb.AppendLine($"M{i}.Volume={mem.Volume}");
                }

                // Write to a temp file and move over the top so the helper never
                // reads a half-written file.
                var temp = FilePath + ".tmp";
                File.WriteAllText(temp, sb.ToString());
                File.Move(temp, FilePath, overwrite: true);
            }
            catch
            {
                // State writes are best-effort; never crash the GUI over them.
            }
        }
    }

    /// <summary>Writes Command=exit (keeping the last visual state) so the helper stops.</summary>
    public static void RequestHelperExit()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return;
                }

                var lines = File.ReadAllLines(FilePath).ToList();
                for (var i = 0; i < lines.Count; i++)
                {
                    // Command is "apply" after a lighting save but "none" after any
                    // other setting (profile, OSD, startup, prefs): both must turn
                    // into exit or the helper keeps running after a full shutdown.
                    if (lines[i].Trim().StartsWith("Command=", StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = "Command=exit";
                    }
                    else if (lines[i].Trim().StartsWith("Generation=", StringComparison.OrdinalIgnoreCase))
                    {
                        if (int.TryParse(lines[i]["Generation=".Length..].Trim(), out var gen))
                        {
                            lines[i] = $"Generation={gen + 1}";
                        }
                    }
                }

                var temp = FilePath + ".tmp";
                File.WriteAllLines(temp, lines);
                File.Move(temp, FilePath, overwrite: true);
            }
            catch
            {
                // Best-effort.
            }
        }
    }

    private static string Join(Dictionary<string, List<Color>> palettes, string key, string fallback)
    {
        if (!palettes.TryGetValue(key, out var colours) || colours.Count == 0)
        {
            return fallback;
        }

        return string.Join(',', colours.Select(ToHex));
    }

    private static List<Color> ParseColorList(string csv) =>
        csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .Select(ParseColor)
           .Where(c => c is not null)
           .Select(c => c!.Value)
           .ToList();

    public static Color? ParseColorSafe(string hex) => ParseColor(hex);

    /// <summary>Splits a semicolon-separated layout key list, dropping blanks.</summary>
    public static List<string> ParseKeys(string csv) => csv
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToList();

    /// <summary>Joins layout keys into the canonical semicolon-separated form.</summary>
    public static string JoinKeys(IEnumerable<string> keys) => string.Join(';', keys);

    public static List<Color> ParseRecentColors(string csv) => csv
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(ParseColorSafe)
        .Where(c => c is not null)
        .Select(c => c!.Value)
        .ToList();

    /// <summary>Moves a colour to the front of the recent list (max 8, deduped).</summary>
    public static string PushRecentColor(string recent, Color colour)
    {
        var hex = ToHex(colour);
        var list = recent
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(h => !h.Equals(hex, StringComparison.OrdinalIgnoreCase))
            .ToList();
        list.Insert(0, hex);
        return string.Join(';', list.Take(8));
    }

    /// <summary>Moves an effect key to the front of a recent-effects list (max 7, deduped).</summary>
    public static string PushRecentEffects(string recent, string key, int cap = 7)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return recent;
        }

        var list = recent
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(k => !k.Equals(key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        list.Insert(0, key);
        return string.Join(';', list.Take(cap));
    }

    /// <summary>
    /// Adds or removes an effect key in a pinned-effects list (pin order kept;
    /// unpinned entries removed). The list is uncapped - the flyout's two-line
    /// chip cap handles overflow.
    /// </summary>
    public static string TogglePinnedEffect(string pinned, string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return pinned;
        }

        var list = pinned
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (list.RemoveAll(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            return string.Join(';', list);
        }

        list.Add(key);
        return string.Join(';', list);
    }

    public static List<(int Minutes, Color Colour)> ParseSchedule(string csv)
    {
        var result = new List<(int Minutes, Color Colour)>();

        foreach (var entry in csv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0 || entry.Length != eq + 7)
            {
                continue;
            }

            if (!TimeSpan.TryParseExact(entry[..eq], @"hh\:mm", null, out var time))
            {
                continue;
            }

            var colour = ParseColor(entry[(eq + 1)..]);
            if (colour is null)
            {
                continue;
            }

            result.Add(((int)time.TotalMinutes, colour.Value));
        }

        return result.OrderBy(p => p.Minutes).ToList();
    }

    private static Color? ParseColor(string hex)
    {
        hex = hex.Trim();
        if (hex.Length != 6)
        {
            return null;
        }

        try
        {
            var raw = Convert.ToInt32(hex, 16);
            return FromRgb((byte)((raw >> 16) & 0xFF), (byte)((raw >> 8) & 0xFF), (byte)(raw & 0xFF));
        }
        catch
        {
            return null;
        }
    }
}
