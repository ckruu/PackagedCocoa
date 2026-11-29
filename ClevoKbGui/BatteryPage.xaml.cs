using System.Diagnostics;
using ClevoKbGui.Controls;
using ClevoKbGui.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;

namespace ClevoKbGui;

/// <summary>
/// Power page: Windows-11-style battery indicator (multi-state replica control),
/// FlexiCharge mode (Maximum / Optimal / Custom with start/stop pickers snapped
/// to the firmware's allowed values), charge push notifications and the Windows
/// battery report. All expanders are the real toolkit SettingsExpander.
/// </summary>
public sealed partial class BatteryPage : Page
{
    private MainWindow? _shell;
    private DispatcherQueueTimer? _timer;
    private bool _updatingUi;
    private bool _healthLoaded;
    private bool _chargeAdopted;
    private bool _flyoutsBuilt;

    // Firmware-allowed snapping values (same table the helper enforces).
    private static readonly int[] ChargeStarts = { 40, 50, 60, 70, 80, 95 };
    private static readonly int[] ChargeStops = { 60, 70, 80, 90, 100 };

    private KbState State => _shell?.State ?? new KbState();
    private MainWindow Shell => _shell ?? App.Window!;

    public BatteryPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _shell = e.Parameter as MainWindow ?? App.Window;

        SetupChargeFlyouts();
        EchoState();
        UpdateLive();

        _timer ??= Shell.UiDispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => UpdateLive();
        _timer.Start();

        if (!_healthLoaded)
        {
            _healthLoaded = true;
            RefreshHealth();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _timer?.Stop();
    }

    private void EchoState()
    {
        _updatingUi = true;
        try
        {
            SetChecked(ChargeMaximum, State.ChargeMode == "maximum");
            SetChecked(ChargeRecommended, State.ChargeMode == "recommended");
            SetChecked(ChargeCustom, State.ChargeMode == "custom");

            var custom = State.ChargeMode == "custom";
            ChargeStartCard.IsEnabled = custom;
            ChargeStopCard.IsEnabled = custom;

            ChargeStartButton.Content = $"{State.ChargeStart}%";
            ChargeStopButton.Content = $"{State.ChargeStop}%";

            // The per-mode caption now lives on the expander's Description.
            ChargeExpander.Description = State.ChargeMode switch
            {
                "recommended" => "Limits charging to 80% and resumes under 70%",
                "custom" => $"Charges under {State.ChargeStart}% and stops at {State.ChargeStop}%",
                _ => "Constantly charge the battery to 100%",
            };

            ChargeToastsToggle.IsOn = State.ChargeToasts;
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private static void SetChecked(ToggleButton pill, bool on)
    {
        if (on)
        {
            pill.IsChecked = true;
        }
        else if (pill.IsChecked == true)
        {
            pill.IsChecked = false;
        }
    }

    /// <summary>Fills the start/stop flyout pickers once; values snap like the EC.</summary>
    private void SetupChargeFlyouts()
    {
        if (_flyoutsBuilt)
        {
            return;
        }

        _flyoutsBuilt = true;
        foreach (var value in ChargeStarts)
        {
            var v = value;
            var item = new MenuFlyoutItem { Text = $"{v}%" };
            item.Click += (_, _) => PickChargeStart(v);
            ChargeStartFlyout.Items.Add(item);
        }

        foreach (var value in ChargeStops)
        {
            var v = value;
            var item = new MenuFlyoutItem { Text = $"{v}%" };
            item.Click += (_, _) => PickChargeStop(v);
            ChargeStopFlyout.Items.Add(item);
        }
    }

    private void UpdateLive()
    {
        var live = BatteryMonitor.GetLive();
        var hw = HardwareBridge.Read();

        // Adopt the EC's actual charger state once per session (CCC may have
        // configured it): enabled 70/80 -> Optimal, enabled other -> Custom,
        // disabled -> Maximum.
        if (hw.Valid && !_chargeAdopted)
        {
            _chargeAdopted = true;
            if (hw.ChargeStatus == 1 && hw.ChargeStart == 70 && hw.ChargeEnd == 80)
            {
                State.ChargeMode = "recommended";
            }
            else if (hw.ChargeStatus == 1)
            {
                State.ChargeMode = "custom";
                State.ChargeStart = hw.ChargeStart;
                State.ChargeStop = hw.ChargeEnd;
            }
            else if (hw.ChargeStatus == 0)
            {
                State.ChargeMode = "maximum";
            }

            Shell.SaveState(applyLighting: false);
            EchoState();
        }

        if (!live.Valid)
        {
            LivePercentText.Text = "-";
            LiveStateText.Text = "No battery detected";
            BatteryGlyph.Percent = 0;
            BatteryGlyph.BatteryState = BatteryIndicator.BatteryStates.OnBattery;
            return;
        }

        LivePercentText.Text = $"{live.Percent}%";
        BatteryGlyph.Percent = live.Percent;

        // Indicator state, precedence per DESIGN_SYSTEM.md §7: power saving >
        // FlexiCharge > low > charging > plugged > on battery.
        if (State.PowerProfile == 1)
        {
            SetBatteryState(BatteryIndicator.BatteryStates.BatterySaver, "Power saving mode on");
        }
        else if (hw.Valid && hw.ChargeStatus == 1 && State.ChargeMode != "maximum")
        {
            SetBatteryState(BatteryIndicator.BatteryStates.FlexiCharge, "FlexiCharge on");
        }
        else if (!live.AcOnline && live.Percent <= 15)
        {
            SetBatteryState(BatteryIndicator.BatteryStates.Low, "Battery low");
        }
        else if (live.AcOnline && live.Percent >= 95)
        {
            SetBatteryState(BatteryIndicator.BatteryStates.PluggedIn, "Fully charged.");
        }
        else if (live.AcOnline)
        {
            SetBatteryState(
                live.Charging ? BatteryIndicator.BatteryStates.Charging : BatteryIndicator.BatteryStates.PluggedIn,
                live.Charging ? "Charging" : "Plugged in");
        }
        else
        {
            SetBatteryState(BatteryIndicator.BatteryStates.OnBattery, "On battery");
        }
    }

    private void SetBatteryState(BatteryIndicator.BatteryStates state, string caption)
    {
        LiveStateText.Text = caption;
        BatteryGlyph.BatteryState = state;
    }

    private void ChargeMode_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not ToggleButton pill || pill.Tag is not string mode)
        {
            EchoState();
            return;
        }

        State.ChargeMode = mode;
        if (mode == "recommended")
        {
            State.ChargeStart = 70;
            State.ChargeStop = 80;
        }

        Shell.SaveState(applyLighting: false);
        ApplyCharge();
        EchoState();
    }

    private void PickChargeStart(int value)
    {
        if (State.ChargeMode != "custom")
        {
            return;
        }

        State.ChargeStart = value;
        if (State.ChargeStop <= value)
        {
            State.ChargeStop = value switch { <= 50 => 60, <= 60 => 70, <= 70 => 80, <= 80 => 90, _ => 100 };
        }

        Shell.SaveState(applyLighting: false);
        ApplyCharge();
        EchoState();
    }

    private void PickChargeStop(int value)
    {
        if (State.ChargeMode != "custom")
        {
            return;
        }

        State.ChargeStop = value;
        if (State.ChargeStart >= value)
        {
            State.ChargeStart = value switch { >= 90 => 80, >= 80 => 70, >= 70 => 60, _ => 40 };
        }

        Shell.SaveState(applyLighting: false);
        ApplyCharge();
        EchoState();
    }

    private void ApplyCharge()
    {
        var (enabled, start, stop) = State.ChargeMode switch
        {
            "recommended" => (true, 70, 80),
            "custom" => (true, State.ChargeStart, State.ChargeStop),
            _ => (false, State.ChargeStart, State.ChargeStop),
        };

        HardwareBridge.SendCharge(enabled, start, stop);
    }

    private void ChargeToasts_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingUi)
        {
            return;
        }

        State.ChargeToasts = ChargeToastsToggle.IsOn;
        Shell.SaveState(applyLighting: false);
    }

    private async void HealthRefresh_Click(object sender, RoutedEventArgs e)
    {
        HealthLine1.Text = "Reading battery report...";
        await RenderHealthAsync(force: true);
    }

    private async void Report_Click(object sender, RoutedEventArgs e)
    {
        ReportButton.IsEnabled = false;
        ViewReportButton.IsEnabled = false;
        try
        {
            var health = await BatteryMonitor.GetHealthAsync(force: true);
            RenderHealth(health);
            if (health.Valid)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(StateStore.Directory, "battery-report.html"),
                    UseShellExecute = true,
                });
            }
        }
        finally
        {
            ReportButton.IsEnabled = true;
            ViewReportButton.IsEnabled = true;
        }
    }

    private async void RefreshHealth()
    {
        await RenderHealthAsync(force: false);
    }

    private async Task RenderHealthAsync(bool force)
    {
        var health = await BatteryMonitor.GetHealthAsync(force);
        RenderHealth(health);
    }

    private void RenderHealth(BatteryMonitor.BatteryHealth health)
    {
        // HealthSummaryCard is always visible; the header carries the left side,
        // the content slot shows the estimate percent + the report action.
        if (!health.Valid)
        {
            HealthLine1.Text = "unavailable";
            HealthSummaryCard.Description = "Windows' battery report could not be generated.";
            return;
        }

        HealthLine1.Text = $"{health.HealthPct:0.#}%";
        HealthSummaryCard.Description =
            $"Design capacity: {health.DesignMwh / 1000.0:0.#} Wh · Full charge capacity: {health.FullMwh / 1000.0:0.#} Wh";
    }
}
