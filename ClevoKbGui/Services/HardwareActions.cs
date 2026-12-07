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
}
