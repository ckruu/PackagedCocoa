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
