using System;
using System.Threading.Tasks;
using ClevoKbGui.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace ClevoKbGui;

/// <summary>
/// Fn Key page: the stock Clevo FnKey.exe feature surface (spec-fnkey.md /
/// icons.md) as a WinUI 3 page. Wired tiles call only existing PackagedCocoa
/// paths (Services/FnKeyActions.cs): HardwareBridge key settings / touchpad /
/// camera / airplane, the EffectsPage backlight state, HardwareBridge fan
/// configure + profile switch, FlexikeyService and the Home lock-key chord.
/// State-only rows come from FnKeyCatalog; stock dialogs come from
/// FnKeyDialogs. No new EC / DCHU / IOCTL writes live here.
/// </summary>
public sealed partial class FnKeyPage : Page
{
    private enum KbFunction
    {
        WinKeyLock,
        SwapWinFn,
        FnLock,
        Touchpad,
        Camera,
        Airplane,
    }

    private readonly FlexikeyService _flexikey = FlexikeyService.Instance;
    private MainWindow? _shell;
    private DispatcherQueueTimer? _timer;
    private HardwareBridge.HardwareSnapshot? _lastHw;
    private bool _loaded;
    private bool _updatingUi;
    private bool _busy;
    private bool _flexikeyBusy;
    private bool _powerBusy;
    private bool _profileAdopted;

    public FnKeyPage()
    {
        InitializeComponent();
        Loaded += (_, _) => EnsureLoaded();
        _flexikey.StateChanged += OnFlexikeyStateChanged;
    }

    private MainWindow Shell => _shell ?? App.Window!;

    private KbState State => _shell?.State ?? new KbState();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _shell = e.Parameter as MainWindow ?? App.Window;
        EnsureLoaded();
        EchoState();
        StartTimer();
        App.Log($"fnkey: navigated (profile={State.PowerProfile}, fan={State.FanMode}, osd={State.OsdEnabled})");
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _timer?.Stop();
    }

    private void StartTimer()
    {
        if (_timer is null)
        {
            _timer = Shell.UiDispatcher.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.IsRepeating = true;
            _timer.Tick += (_, _) => EchoState();
        }

        _timer.Start();
    }

    // ------------------------------------------------------------- catalog rows

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;

        foreach (var fn in FnKeyCatalog.StateOnlyFunctions)
        {
            AddStateRow(
                StateOnlyHost,
                IconFor(fn),
                fn.Label,
                $"{fn.Trigger} \u00B7 {fn.StockOsd}",
                fn.Wiring,
                "State only");
        }

        foreach (var gpu in FnKeyCatalog.GpuModes)
        {
            AddStateRow(
                GpuSwitchHost,
                GlyphIcon(gpu.Glyph),
                gpu.Label,
                $"{gpu.Note} \u00B7 stock GPU Switch option",
                "DCHU (1,6)/(34) GPU-switch write not implemented",
                "State only");
        }

        foreach (var item in FnKeyCatalog.TrayStateOnly)
        {
            AddStateRow(
                TrayStateOnlyHost,
                GlyphIcon(item.Glyph),
                item.Label,
                item.Detail,
                item.Wiring,
                item.Status);
        }

        foreach (var locale in FnKeyCatalog.Locales)
        {
            var chip = new Border
            {
                Style = (Style)Application.Current.Resources["KeyCap"],
                Opacity = locale.Hidden ? 0.55 : 1.0,
            };
            chip.Child = new TextBlock
            {
                Text = locale.Label,
                Style = (Style)Application.Current.Resources["FlexiCaptionTextStyle"],
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
            };
            ToolTipService.SetToolTip(chip, locale.Hidden ? locale.Tag + " (hidden in stock)" : locale.Tag);
            LocaleHost.Children.Add(chip);
        }
    }

    private static FontIcon? IconFor(FnKeyFunctionInfo fn) =>
        string.IsNullOrEmpty(fn.Glyph) ? null : GlyphIcon(fn.Glyph);

    private static FontIcon GlyphIcon(string glyph) => new()
    {
        Glyph = glyph,
        Style = (Style)Application.Current.Resources["FnKeyRowIconStyle"],
    };

    /// <summary>State-only row: 24px icon box · label 14 + trigger/OSD caption
    /// 12 + wiring caption 12 · "State only" badge. Rows are separated by the
    /// shared 1px divider.</summary>
    private static void AddStateRow(StackPanel host, FontIcon? icon, string label, string caption, string wiring, string badge)
    {
        if (host.Children.Count > 0)
        {
            host.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["FlexiRowDividerStyle"],
            });
        }

        var grid = new Grid
        {
            ColumnSpacing = 12,
            Padding = new Thickness(0, 9, 0, 9),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (icon is not null)
        {
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);
        }

        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = label, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock
        {
            Text = caption,
            Style = (Style)Application.Current.Resources["FlexiCaptionTextStyle"],
            TextWrapping = TextWrapping.Wrap,
        });
        text.Children.Add(new TextBlock
        {
            Text = wiring,
            Style = (Style)Application.Current.Resources["FlexiCaptionTextStyle"],
            Opacity = 0.8,
            TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var badgeBorder = new Border
        {
            Style = (Style)Application.Current.Resources["FnKeyStateBadgeStyle"],
        };
        badgeBorder.Child = new TextBlock
        {
            Text = badge,
            Style = (Style)Application.Current.Resources["FlexiCaptionTextStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(badgeBorder, 2);
        grid.Children.Add(badgeBorder);

        host.Children.Add(grid);
    }

    // ------------------------------------------------------------- state echo

    private void EchoState()
    {
        if (_shell is null)
        {
            return;
        }

        var hw = HardwareBridge.Read();
        _lastHw = hw;
        UpdateFnEngineStatus();

        var adopted = false;
        if (hw.Valid && !_profileAdopted && hw.Profile >= 0)
        {
            _profileAdopted = true;
            if (hw.Profile != State.PowerProfile)
            {
                State.PowerProfile = hw.Profile;
                Shell.SaveState(applyLighting: false);
                adopted = true;
            }
        }

        _updatingUi = true;
        try
        {
            if (!_busy)
            {
                RefreshHardwareTiles(hw);
            }

            RefreshLockTiles();
            RefreshPowerModeTiles();
            RefreshFanModeTiles();
            if (!_flexikeyBusy)
            {
                SetChecked(FnFlexikey, _flexikey.State.Enabled);
            }

            SetChecked(FnBacklight, State.Mode != "off");
            if (OsdToggle.IsOn != State.OsdEnabled)
            {
                OsdToggle.IsOn = State.OsdEnabled;
            }
        }
        finally
        {
            _updatingUi = false;
        }

        if (adopted)
        {
            Shell.SyncPageState();
        }
    }

    private void UpdateFnEngineStatus()
    {
        try
        {
            var client = Shell.FnEvents;
            if (client is not null)
            {
                client.RefreshEngineState();
                FnEngineStatusText.Text = "Fn event source: " + FnEventClient.Describe(client.State);
            }
            else
            {
                FnEngineStatusText.Text = "Fn event source: " + FnEventClient.Describe(FnEventClient.ReadStateFile());
            }
        }
        catch
        {
            FnEngineStatusText.Text = "Fn event source: unknown (helper offline)";
        }
    }

    private void RefreshHardwareTiles(HardwareBridge.HardwareSnapshot hw)
    {
        SetChecked(FnKeyLock, hw.FnLock == 1);
        SetChecked(FnWinKeyLock, hw.WinKeyLock == 1);
        SetChecked(FnSwapWinFn, hw.SwapWinFn == 1);
        SetChecked(FnTouchpad, hw.Touchpad == 1);
        SetChecked(FnCamera, hw.Camera == 1);
        SetChecked(FnAirplane, hw.Airplane == 1);
    }

    private void RefreshLockTiles()
    {
        SetChecked(FnCapsLock, FnKeyActions.IsLockOn(FnKeyActions.VkCapital));
        SetChecked(FnNumLock, FnKeyActions.IsLockOn(FnKeyActions.VkNumLock));
        SetChecked(FnScrLock, FnKeyActions.IsLockOn(FnKeyActions.VkScroll));
    }

    private void RefreshPowerModeTiles()
    {
        var profile = State.PowerProfile;
        SetChecked(ModeQuiet, profile == 0);
        SetChecked(ModePowerSaving, profile == 1);
        SetChecked(ModePerformance, profile == 2);
        SetChecked(ModeEntertainment, profile == 3);
        SetChecked(ModeQuietPlus, profile == 4);
    }

    private void RefreshFanModeTiles()
    {
        var mode = State.FanMode;
        SetChecked(FnFanMax, mode == "max");
        SetChecked(FanAutoSegment, mode == "auto");
        SetChecked(FanMaxSegment, mode == "max");
        SetChecked(FanCustomSegment, mode == "custom");
        SetChecked(FanIqstSegment, mode == "iqst");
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

    private void OnFlexikeyStateChanged()
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            if (_loaded)
            {
                EchoState();
            }
        }
        else
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_loaded)
                {
                    EchoState();
                }
            });
        }
    }

    // ------------------------------------------------------------- function tiles

    private int FunctionState(KbFunction kind)
    {
        var hw = _lastHw;
        if (hw is null)
        {
            return -1;
        }

        return kind switch
        {
            KbFunction.WinKeyLock => hw.WinKeyLock,
            KbFunction.SwapWinFn => hw.SwapWinFn,
            KbFunction.FnLock => hw.FnLock,
            KbFunction.Touchpad => hw.Touchpad,
            KbFunction.Camera => hw.Camera,
            KbFunction.Airplane => hw.Airplane,
            _ => -1,
        };
    }

    private async void WinKeyLock_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.WinKeyLock);
    private async void SwapWinFn_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.SwapWinFn);
    private async void FnLock_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.FnLock);
    private async void Touchpad_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.Touchpad);
    private async void Camera_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.Camera);
    private async void Airplane_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.Airplane);

    private async Task ToggleFunctionAsync(KbFunction kind)
    {
        if (_updatingUi)
        {
            return;
        }

        if (_busy)
        {
            EchoState();
            return;
        }

        var target = FunctionState(kind) != 1;
        _busy = true;
        try
        {
            var generation = kind switch
            {
                KbFunction.WinKeyLock => HardwareBridge.SendKeySettings(winKeyLock: target ? 1 : 0),
                KbFunction.SwapWinFn => HardwareBridge.SendKeySettings(swapWinFn: target ? 1 : 0),
                KbFunction.FnLock => HardwareBridge.SendKeySettings(fnLock: target ? 1 : 0),
                KbFunction.Touchpad => HardwareBridge.SendTouchpad(target),
                KbFunction.Camera => HardwareBridge.SendCamera(target),
                KbFunction.Airplane => HardwareBridge.SendAirplane(target),
                _ => 0,
            };

            App.Log($"fnkey: {kind} -> {target} (gen={generation})");
            await HardwareBridge.WaitForAckAsync(generation, 2500);
            if (kind == KbFunction.Airplane)
            {
                // Same wait as Home: the EC notification that flips
                // SystemRadioState lands ~0.5 s after 121/26, then the helper's
                // 1 Hz poll picks it up.
                await Task.Delay(1400);
            }

            EchoState();
        }
        finally
        {
            _busy = false;
            EchoState();
        }
    }

    private async void FanMax_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi)
        {
            return;
        }

        var target = State.FanMode == "max" ? "auto" : "max";
        FnKeyActions.SetFanMode(Shell, target);
        await Task.Yield();
        EchoState();
    }

    private void FanMode_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not ToggleButton pill || pill.Tag is not string mode)
        {
            EchoState();
            return;
        }

        FnKeyActions.SetFanMode(Shell, mode);
        EchoState();
    }

    private async void PowerModeCycle_Click(object sender, RoutedEventArgs e)
    {
        if (_powerBusy)
        {
            return;
        }

        _powerBusy = true;
        try
        {
            await FnKeyActions.CyclePowerModeAsync(Shell);
        }
        finally
        {
            _powerBusy = false;
            EchoState();
        }
    }

    private void ControlCenter_Click(object sender, RoutedEventArgs e) => FnKeyActions.OpenControlCenter(Shell);

    private void Backlight_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi)
        {
            return;
        }

        FnKeyActions.ToggleBacklight(Shell);
        EchoState();
    }

    private void BacklightDown_Click(object sender, RoutedEventArgs e)
    {
        FnKeyActions.StepBacklight(Shell, -1);
        EchoState();
    }

    private void BacklightUp_Click(object sender, RoutedEventArgs e)
    {
        FnKeyActions.StepBacklight(Shell, 1);
        EchoState();
    }

    private async void Flexikey_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || _flexikeyBusy)
        {
            EchoState();
            return;
        }

        var target = !_flexikey.State.Enabled;
        _flexikeyBusy = true;
        try
        {
            var report = await _flexikey.SetEnabledAsync(target);
            var ok = report is { Success: true };
            App.Log($"fnkey: flexikey toggle -> {target} ok={ok}");
            if (!ok && report is not null && report.Errors.Count > 0)
            {
                ShowNotice("Flexikey", string.Join("; ", report.Errors), InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            App.Log("fnkey: flexikey toggle FAILED: " + ex.Message);
        }
        finally
        {
            _flexikeyBusy = false;
            EchoState();
        }
    }

    private async void CapsLock_Click(object sender, RoutedEventArgs e) => await ToggleLockAsync(FnKeyActions.VkCapital);
    private async void NumLock_Click(object sender, RoutedEventArgs e) => await ToggleLockAsync(FnKeyActions.VkNumLock);
    private async void ScrLock_Click(object sender, RoutedEventArgs e) => await ToggleLockAsync(FnKeyActions.VkScroll);

    private async Task ToggleLockAsync(int vk)
    {
        if (_updatingUi)
        {
            return;
        }

        FnKeyActions.ToggleLockKey(vk);
        await Task.Delay(120);
        EchoState();
    }

    // ------------------------------------------------------------- tray menu

    private async void PowerMode_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not ToggleButton pill || pill.Tag is not string tag || !int.TryParse(tag, out var profile))
        {
            EchoState();
            return;
        }

        if (_powerBusy)
        {
            EchoState();
            return;
        }

        _powerBusy = true;
        try
        {
            await FnKeyActions.ApplyPowerModeAsync(Shell, (FnKeyPowerMode)profile);
        }
        finally
        {
            _powerBusy = false;
            EchoState();
        }
    }

    private void OsdToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || _shell is null)
        {
            return;
        }

        State.OsdEnabled = OsdToggle.IsOn;
        _shell.SaveState(applyLighting: false);
        _shell.SyncPageState();
        _shell.OsdMasterToggled(State.OsdEnabled);
    }

    // ------------------------------------------------------------- dialog previews

    private async void PreviewRestart_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var confirmed = await FnKeyDialogs.ShowGpuSwitchRestartAsync(XamlRoot);
        if (confirmed)
        {
            ShowNotice(
                "Restart dialog confirmed",
                "Preview only — the GPU-switch write path is not implemented, so no restart was triggered. The Fn-event engine calls FnKeyDialogs.RestartComputer() after this explicit OK.");
        }
    }

    private async void PreviewPowerSaving_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var result = await FnKeyDialogs.ShowPowerSavingConfirmAsync(XamlRoot);
        if (result.Confirmed)
        {
            ShowNotice("Power Saving confirmation", DescribeDgpuResult(result));
        }
    }

    private async void PreviewQuietPlus_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var result = await FnKeyDialogs.ShowTurnOffNvAsync(XamlRoot);
        if (result.Confirmed)
        {
            ShowNotice("Quiet+ confirmation", DescribeDgpuResult(result));
        }
    }

    private static string DescribeDgpuResult(FnKeyDgpuDialogResult result)
    {
        var choice = result.CloseGpu ? "Close the NVIDIA GPU" : "Run the NVIDIA GPU";
        return $"Preview only — OK chosen ({choice}{(result.DontAsk ? ", don't remind me again" : "")}). Nothing was applied.";
    }

    private async void PreviewFlexiCharger_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var enable = await FnKeyDialogs.ShowFlexiChargerReminderAsync(XamlRoot);
        if (enable)
        {
            ShowNotice("FlexiCharger reminder", "Preview only — Enable chosen. The FlexiCharger charge thresholds live on the Power page.");
        }
    }

    private async void PreviewBatteryTemp_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        await FnKeyDialogs.ShowBatteryTempWarningAsync(XamlRoot);
    }

    private void NoticeBar_CloseButtonClick(InfoBar sender, object args)
    {
        NoticeBar.IsOpen = false;
        NoticeBar.Visibility = Visibility.Collapsed;
    }

    private void ShowNotice(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        NoticeBar.Title = title;
        NoticeBar.Message = message;
        NoticeBar.Severity = severity;
        NoticeBar.IsOpen = true;
        NoticeBar.Visibility = Visibility.Visible;
    }
}
