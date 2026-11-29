using Microsoft.Toolkit.Uwp.Notifications;

namespace ClevoKbGui.Services;

/// <summary>
/// Charge start/stop detection + Windows toast notifications. Windows has no
/// push API for charging-state transitions (only AC/DC via power-setting
/// notifications), so this uses a light 2-second GetSystemPowerStatus poll -
/// cheap, and the same poll the dashboard tiles consume.
/// </summary>
public sealed class ChargeNotifier
{
    private bool _lastValid;
    private bool _lastAc;
    private bool _lastCharging;
    private int _lastPercent = -1;
    private bool _lowBatteryNotified;

    /// <summary>Live battery snapshot after the poll; pages can consume it.</summary>
    public event Action<BatteryMonitor.BatteryLive>? LiveUpdated;

    public BatteryMonitor.BatteryLive LastLive { get; private set; } =
        new(0, false, false, Valid: false);

    private readonly Func<KbState> _state;

    public ChargeNotifier(Func<KbState> state)
    {
        _state = state;
    }

    /// <summary>Called from a UI timer (~2 s). Fires toasts on transitions.</summary>
    public void Poll()
    {
        var live = BatteryMonitor.GetLive();
        LastLive = live;
        LiveUpdated?.Invoke(live);

        if (!live.Valid)
        {
            return;
        }

        try
        {
            var state = _state();
            if (!state.ChargeToasts)
            {
                _lastValid = true;
                _lastAc = live.AcOnline;
                _lastCharging = live.Charging;
                _lastPercent = live.Percent;
                return;
            }

            if (_lastValid)
            {
                if (!_lastAc && live.AcOnline)
                {
                    Toast(live.Charging
                        ? $"Charging started at {live.Percent}%"
                        : $"Plugged in at {live.Percent}%" +
                          (state.ChargeMode != "maximum" ? $" (FlexiCharge limit {state.ChargeStop}%)" : ""));
                }
                else if (_lastAc && !live.AcOnline)
                {
                    Toast($"Running on battery at {live.Percent}%");
                }
                else if (live.AcOnline && _lastCharging && !live.Charging)
                {
                    Toast($"Charging paused at {live.Percent}%" +
                          (state.ChargeMode != "maximum" ? $" (FlexiCharge limit {state.ChargeStop}%)" : ""));
                }
                else if (live.AcOnline && !_lastCharging && live.Charging)
                {
                    Toast($"Charging resumed at {live.Percent}%");
                }
            }

            // Low battery: one toast per crossing while discharging; re-armed
            // once the charger returns (or the level climbs back above 20).
            if (!live.AcOnline && live.Percent <= 15 && !_lowBatteryNotified)
            {
                _lowBatteryNotified = true;
                Toast($"Battery low - {live.Percent}% remaining");
            }
            else if (live.AcOnline || live.Percent > 20)
            {
                _lowBatteryNotified = false;
            }

            _lastValid = true;
            _lastAc = live.AcOnline;
            _lastCharging = live.Charging;
            _lastPercent = live.Percent;
        }
        catch
        {
            // Toast failures (no shortcut yet, notification service busy) are
            // non-fatal; the next transition retries.
            _lastValid = true;
            _lastAc = live.AcOnline;
            _lastCharging = live.Charging;
        }
    }

    private static void Toast(string message)
    {
        try
        {
            new ToastContentBuilder()
                .AddText("PackagedCocoa")
                .AddText(message)
                .Show();
        }
        catch
        {
        }
    }
}
