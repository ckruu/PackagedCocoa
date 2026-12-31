using System.Diagnostics;

namespace ClevoKbGui.Services;

/// <summary>
/// Shared write paths for state that several pages/tray surfaces drive.
/// Keeps the Home page, Battery page and tray flyout from drifting apart.
/// </summary>
public static class HardwareActions
{
    /// <summary>Pushes <paramref name="state"/>'s charge mode to the EC.</summary>
    public static void ApplyCharge(KbState state)
    {
        var (enabled, start, stop) = state.ChargeMode switch
        {
            "recommended" => (true, 70, 80),
            "custom" => (true, state.ChargeStart, state.ChargeStop),
            _ => (false, state.ChargeStart, state.ChargeStop),
        };

        HardwareBridge.SendCharge(enabled, start, stop);
    }

    /// <summary>Pushes <paramref name="state"/>'s fan mode/curve/offset to the EC.</summary>
    public static void ApplyFan(KbState state) =>
        HardwareBridge.SendConfigure(state.FanMode, state.FanCurve, state.FanMode == "custom", state.FanOffset);

    /// <summary>
    /// Re-applies the app's configured fan mode/offset after a stock Restore.
    /// FnKey is relaunched by Restore and its startup writes "Set Fan Mode by
    /// power mode | FanMode = 0 | FanOffset = N" (~10 s later, measured), which
    /// resets the EC fan mode to auto while the app still reports its own mode.
    /// The helper only rewrites the EC mode when the requested mode differs
    /// from its cached mode, so a non-auto mode is applied as auto -> mode -
    /// the same two-step transition the Home page performs - waiting for each
    /// command's ack so neither overwrites the other. Returns true when the
    /// final configure was acknowledged.
    /// </summary>
    public static async Task<bool> ReapplyFanAfterRestoreAsync(string fanMode, string fanCurve, int fanOffset)
    {
        try
        {
            var fnKeySeen = false;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 20000)
            {
                if (Process.GetProcessesByName(OemCenterService.FnKeyProcessName).Length > 0)
                {
                    fnKeySeen = true;
                    break;
                }

                await Task.Delay(500).ConfigureAwait(false);
            }

            if (fnKeySeen)
            {
                // FnKey's startup sequence finishes its fan write ~10 s after
                // it starts; wait past it so our mode is the last write.
                await Task.Delay(11000).ConfigureAwait(false);
            }

            if (!HelperProcess.IsRunning(out _))
            {
                if (!HelperProcess.EnsureRunning())
                {
                    App.Log("oem: fan re-apply skipped (helper not running)");
                    return false;
                }

                await Task.Delay(2000).ConfigureAwait(false);
            }

            var offset = fanOffset >= 0 ? fanOffset : -1;
            if (fanMode != "auto")
            {
                var first = HardwareBridge.SendConfigure("auto", fanCurve, false, offset);
                if (!await HardwareBridge.WaitForAckAsync(first, 5000).ConfigureAwait(false))
                {
                    App.Log("oem: fan re-apply step 1 (auto) not acknowledged");
                }
            }

            var last = HardwareBridge.SendConfigure(fanMode, fanCurve, fanMode == "custom", offset);
            var ok = await HardwareBridge.WaitForAckAsync(last, 5000).ConfigureAwait(false);
            App.Log(ok
                ? $"oem: fan re-applied after restore (mode={fanMode}, offset={offset}%)"
                : $"oem: fan re-apply after restore NOT acknowledged (mode={fanMode})");
            return ok;
        }
        catch (Exception ex)
        {
            App.Log("oem: fan re-apply after restore FAILED: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Applies a power profile (3 Balanced / 2 Turbo / 1 Battery / 0 Quiet) to
    /// <paramref name="state"/> with the CCC dGPU pairing: entering Battery
    /// powers the dGPU down (after <paramref name="confirm"/> when the user
    /// asked to be reminded), leaving Battery brings it back. Profile and
    /// dGPU travel as ONE command — separate sends overwrite each other.
    /// Returns Applied=false when the confirmation was cancelled; otherwise
    /// the dGPU action to send with the profile (0 detach / 1 restore / null
    /// unchanged).
    /// </summary>
    public static async Task<(bool Applied, int? DgpuAction)> ApplyProfileAsync(
        KbState state,
        int profile,
        Func<Task<(bool Confirmed, bool DontAsk)?>> confirm)
    {
        int? dgpuAction = null;
        if (profile == 1 && state.DgpuEnabled)
        {
            if (state.DgpuAskBeforeSwitch)
            {
                var confirmed = await confirm();
                if (confirmed is null)
                {
                    return (false, null);
                }

                if (confirmed.Value.DontAsk)
                {
                    state.DgpuAskBeforeSwitch = false;
                }
            }

            state.DgpuEnabled = false;
            dgpuAction = 0;
        }
        else if (profile != 1 && !state.DgpuEnabled)
        {
            state.DgpuEnabled = true;
            dgpuAction = 1;
        }

        state.PowerProfile = profile;
        return (true, dgpuAction);
    }
}
