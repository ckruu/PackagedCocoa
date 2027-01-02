using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace ClevoKbGui.Services;

/// <summary>
/// Fn-key actions built ONLY from write paths PackagedCocoa already ships:
/// the elevated helper's existing commands (HardwareBridge), EffectsPage's
/// backlight state (State.Mode / State.Brightness), FlexikeyService and the
/// OS lock-key keybd_event pair Home uses. Shared by FnKeyPage and the
/// standalone Fn-event engine thread so a hotkey and the page run the same
/// code — no new EC / DCHU / IOCTL writes are introduced here.
/// </summary>
public static class FnKeyActions
{
    public const int VkCapital = 0x14;
    public const int VkNumLock = 0x90;
    public const int VkScroll = 0x91;

    private const int KeyEventfExtendedKey = 0x0001;
    private const int KeyEventfKeyUp = 0x0002;
    // 25 % of the EC's 0..255 brightness per step (stock osd_backlight_0..4).
    private const int BacklightStep = 64;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int vk);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    /// <summary>Live OS lock state (Caps / Num / Scroll), same read as Home.</summary>
    public static bool IsLockOn(int vk) => (GetKeyState(vk) & 1) != 0;

    /// <summary>Flips an OS lock key with CC40's exact keybd_event pair (scan 69, extended flag).</summary>
    public static void ToggleLockKey(int vk)
    {
        keybd_event((byte)vk, 69, KeyEventfExtendedKey, UIntPtr.Zero);
        keybd_event((byte)vk, 69, KeyEventfExtendedKey | KeyEventfKeyUp, UIntPtr.Zero);
    }

    /// <summary>
    /// Applies a stock FnKey tray power mode (Quiet / Power Saving /
    /// Performance / Entertainment / Quiet+) through HardwareBridge.SendProfile.
    /// Power Saving and Quiet+ detach the dGPU like CCC (with the stock dGPU
    /// confirmation when DgpuAskBeforeSwitch is on); leaving them restores it.
    /// Profile + dGPU travel as ONE command (separate sends overwrite each
    /// other). Returns false when cancelled or unchanged.
    /// </summary>
    public static async Task<bool> ApplyPowerModeAsync(MainWindow shell, FnKeyPowerMode mode)
    {
        var state = shell.State;
        var profile = (int)mode;
        if (profile == state.PowerProfile)
        {
            return false;
        }

        var wantsDgpuOff = mode is FnKeyPowerMode.PowerSaving or FnKeyPowerMode.QuietPlus;
        int? dgpuAction = null;

        if (wantsDgpuOff && state.DgpuEnabled)
        {
            var closeGpu = true;
            if (state.DgpuAskBeforeSwitch)
            {
                var root = EnsureDialogRoot(shell);
                if (root is null)
                {
                    return false;
                }

                var result = mode == FnKeyPowerMode.PowerSaving
                    ? await FnKeyDialogs.ShowPowerSavingConfirmAsync(root, allowDontAsk: true)
                    : await FnKeyDialogs.ShowTurnOffNvAsync(root, allowDontAsk: true);
                if (!result.Confirmed)
                {
                    App.Log($"fnkey: power mode {mode} cancelled");
                    return false;
                }

                closeGpu = result.CloseGpu;
                if (result.DontAsk)
                {
                    state.DgpuAskBeforeSwitch = false;
                }
            }

            if (closeGpu)
            {
                state.DgpuEnabled = false;
                dgpuAction = 0;
            }
        }
        else if (!wantsDgpuOff && !state.DgpuEnabled)
        {
            state.DgpuEnabled = true;
            dgpuAction = 1;
        }

        state.PowerProfile = profile;
        shell.SaveState(applyLighting: false);
        HardwareBridge.SendProfile(profile, dgpuAction);
        shell.SyncPageState();
        App.Log($"fnkey: power mode -> {mode} (profile {profile}, dgpu={dgpuAction?.ToString() ?? "unchanged"})");
        return true;
    }

    /// <summary>Fn+3 cycle over the app's four modes Quiet → Power Saving →
    /// Performance → Entertainment → Quiet (stock's cycle table is device
    /// dependent; Quiet+ is applied from the tray-menu mode list).</summary>
    public static async Task<bool> CyclePowerModeAsync(MainWindow shell)
    {
        var current = Math.Clamp(shell.State.PowerProfile, 0, 3);
        var next = (FnKeyPowerMode)((current + 1) % 4);
        return await ApplyPowerModeAsync(shell, next);
    }

    /// <summary>Fan mode via the helper's configure command (Home's fan-mode path).</summary>
    public static void SetFanMode(MainWindow shell, string mode)
    {
        shell.State.FanMode = mode;
        shell.SaveState(applyLighting: false);
        HardwareBridge.SendConfigure(mode, shell.State.FanCurve, mode == "custom", shell.State.FanOffset);
        App.Log($"fnkey: fan mode -> {mode}");
    }

    /// <summary>Keyboard backlight on/off — the same State.Mode switch as EffectsPage.</summary>
    public static void ToggleBacklight(MainWindow shell)
    {
        var state = shell.State;
        if (state.Mode != "off")
        {
            state.LastEffectMode = state.Mode;
            state.Mode = "off";
        }
        else
        {
            state.Mode = state.LastEffectMode is "off" or null or "" ? "static" : state.LastEffectMode;
        }

        shell.SaveState();
        shell.UpdateStatusText();
        App.Log($"fnkey: backlight -> {state.Mode}");
    }

    /// <summary>Keyboard backlight brightness step (EffectsPage slider's State.Brightness path).</summary>
    public static void StepBacklight(MainWindow shell, int direction)
    {
        var state = shell.State;
        if (direction > 0 && state.Mode == "off")
        {
            state.Mode = state.LastEffectMode is "off" or null or "" ? "static" : state.LastEffectMode;
        }

        var step = Math.Sign(direction) * BacklightStep;
        state.Brightness = Math.Clamp(state.Brightness + step, 0, 255);
        shell.SaveState();
        shell.UpdateStatusText();
        App.Log($"fnkey: backlight brightness -> {state.Brightness} ({(int)Math.Round(state.Brightness * 100.0 / 255.0)}%)");
    }

    /// <summary>Brings the PackagedCocoa window forward (numpad Fn+/ Control Center slot).</summary>
    public static void OpenControlCenter(MainWindow shell) => shell.ShowFromTray();

    private static XamlRoot? EnsureDialogRoot(MainWindow shell)
    {
        var root = shell.Content?.XamlRoot;
        if (root is null)
        {
            shell.ShowFromTray();
            root = shell.Content?.XamlRoot;
        }

        return root;
    }
}
