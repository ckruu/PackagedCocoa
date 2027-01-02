using System.Globalization;
using System.Runtime.InteropServices;
using ClevoKbGui.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using Windows.UI;

namespace ClevoKbGui;

/// <summary>
/// Home dashboard per the Jan 1 1002x840 redesign mockup: overview card (chassis
/// with the wallpaper composited into the hollow screen, wordmark + spec
/// badges), System Usage cards with accent metric bars, Profiles row, nine
/// vector Keyboard Functions tiles and the fan-mode expander card (increment
/// level + chart-card custom curve).
/// </summary>
public sealed partial class HomePage : Page
{
    // Hollow screen rectangle of Assets/chassis.png (624x482), measured from the
    // PNG's alpha channel; normalized so any render size keeps the fit exact.
    // Used by the WIDE overview card only — the compact thumb uses the flat
    // drawn frame (user: the laptop-mockup replacement is for smaller sizes).
    private const double ScreenLeft = 66.0 / 624.0;
    private const double ScreenTop = 28.0 / 482.0;
    private const double ScreenWidth = 492.0 / 624.0;
    private const double ScreenHeight = 280.0 / 482.0;

    private MainWindow? _shell;
    // GPU telemetry runs in the GpuWorker child process (nvml.dll must never
    // load here): RequestSample asks, Sample reads the last answer. Shared with
    // the tray flyout through SystemTelemetry (one worker process).
    private static GpuTelemetryClient Gpu => SystemTelemetry.Gpu;
    private static CpuPerfMonitor Cpu => SystemTelemetry.Cpu;
    private DispatcherQueueTimer? _timer;
    private bool _updatingUi;
    private bool _monitorsStarted;
    private bool _profileAdopted;
    private bool _fanOffsetAdopted;
    private bool _badgesFilled;
    private DispatcherQueueTimer? _curveDebounce;
    private DispatcherQueueTimer? _offsetDebounce;
    private HardwareBridge.HardwareSnapshot? _lastHw;
    private bool _kbBusy;
    private ToggleButton[]? _kbTiles;
    private Dictionary<int, int>? _curveDuties;
    private bool _curveStacked;
    private bool _kbOneRow;
    private bool _kbLayoutApplied;

    private KbState State => _shell?.State ?? new KbState();
    private MainWindow Shell => _shell ?? App.Window!;

    private enum KbFunction { WinKeyLock, SwapWinFn, FnLock, Touchpad, Camera, Airplane }

    // CC40's nine home functions, in CC40's row order.
    private ToggleButton[] KbTiles => _kbTiles ??= new[]
    {
        KbWinKeyLock, KbSwapWinFn, KbFnLock, KbTouchpad, KbCamera, KbAirplane, KbCapsLock, KbNumLock, KbScrLock,
    };

    public HomePage()
    {
        InitializeComponent();
        // Wide card uses the chassis photo with the wallpaper composited into
        // the hollow screen, so the fill tracks the rendered chassis size.
        // The compact thumb uses the flat drawn frame — static geometry, no
        // hook (batch 4 item 4: photo replacement is for smaller sizes only).
        ChassisHost.SizeChanged += (_, _) => LayoutScreen();
        ActualThemeChanged += (_, _) => ApplyThemeAssets();
        OverviewCard.SizeChanged += (_, _) => LayoutOverviewChassis();
        KbCard.SizeChanged += (_, e) => LayoutKbTiles(e.NewSize.Width);
        FanExpander.SizeChanged += (_, e) => ApplyFanLayout(e.NewSize.Width);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _shell = e.Parameter as MainWindow ?? App.Window;

        HookAdaptiveEvaluation();

        if (!_monitorsStarted)
        {
            _monitorsStarted = true;
            WallpaperService.StartPolling(Shell.UiDispatcher);
            WallpaperService.Changed += OnWallpaperChanged;
            RenderWallpaper();
            FillStaticInfo();
        }

        EchoState();
        UpdateLive();

        _timer ??= Shell.UiDispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        // The page is cached, so OnNavigatedTo re-runs on every visit — a
        // lambda subscription here would stack one handler per visit and
        // multiply UpdateLive (and the banner tick counter). One named
        // handler, removed symmetrically on OnNavigatedFrom.
        _timer.Tick -= OnLiveTick;
        _timer.Tick += OnLiveTick;
        _timer.Start();
    }

    private void OnLiveTick(object? sender, object e) => UpdateLive();

    /// <summary>True once the first live CPU sample (and GPU sample when the dGPU is enabled) is in.</summary>
    public bool IsLiveReady
    {
        get
        {
            if (Cpu.Sample() is null)
            {
                return false;
            }
            return !State.DgpuEnabled || Gpu.Sample(DateTime.UtcNow) is not null;
        }
    }

    /// <summary>Immediate live refresh for the splash screen while it waits for the first samples.</summary>
    public void RefreshLiveNow() => UpdateLive();

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        if (_timer is not null)
        {
            _timer.Tick -= OnLiveTick;
            _timer.Stop();
        }
        UnhookAdaptiveEvaluation();
    }

    // ------------------------------------------------------------- adaptive states

    // Breakpoints mirror the shell (MainWindow.ApplyShellAdaptivity).
    private const double WideMinWidth = 910;
    private const double MediumMinWidth = 720;

    private XamlRoot? _hookedRoot;

    /// <summary>
    /// Hooks the window-width source for <see cref="ApplyAdaptiveState"/>. The
    /// shell's Window.SizeChanged is the proven source (XamlRoot.Changed never
    /// fired on resize here; the shell's own hamburger switching uses it).
    /// </summary>
    private void HookAdaptiveEvaluation()
    {
        if (_shell is not null)
        {
            _shell.ShellWidthChanged -= OnShellWidthChanged;
            _shell.ShellWidthChanged += OnShellWidthChanged;
        }

        if (XamlRoot is not null)
        {
            if (!ReferenceEquals(_hookedRoot, XamlRoot))
            {
                UnhookAdaptiveEvaluation();
                XamlRoot.Changed += OnXamlRootChanged;
                _hookedRoot = XamlRoot;
            }
        }

        // ClientWidth is 0 until the first resize event, so on the launch-time
        // first navigation fall back to the live window bounds instead of
        // evaluating "small" against width 0.
        var width = _shell?.ClientWidth ?? 0;
        if (width <= 0 && _shell is not null)
        {
            width = _shell.Bounds.Width;
        }
        ApplyAdaptiveState(width);
    }

    private void UnhookAdaptiveEvaluation()
    {
        if (_shell is not null)
        {
            _shell.ShellWidthChanged -= OnShellWidthChanged;
        }

        if (_hookedRoot is not null)
        {
            _hookedRoot.Changed -= OnXamlRootChanged;
            _hookedRoot = null;
        }
    }

    private void OnShellWidthChanged(double width) => ApplyAdaptiveState(width);

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) =>
        ApplyAdaptiveState(sender.Size.Width);

    /// <summary>
    /// Applies the Wide / Medium / Small layout by setting layout properties
    /// directly (AdaptiveTrigger and VisualStateManager.GoToState both failed
    /// live on this shell).
    ///   Wide:    row0 headers · row1 overview (span 2 rows) + System Usage ·
    ///            row2 Profiles under the usage grid.
    ///   Compact: row0 compact overview row · row1 System Usage header ·
    ///            row2 System Usage 2x2 full width · row3 Profiles full width.
    /// The Keyboard Functions wrap and the fan header / curve inputs follow the
    /// card's own width (LayoutKbTiles / ApplyFanLayout) so a manually opened
    /// nav pane cannot overflow them.
    /// </summary>
    private void ApplyAdaptiveState(double windowWidth)
    {
        var small = windowWidth < MediumMinWidth;
        var medium = !small && windowWidth < WideMinWidth;
        var compact = small || medium;
        App.Log($"HomePage adaptive: width={windowWidth:0} -> {(small ? "small" : medium ? "medium" : "wide")} inst={GetHashCode():X}");

        UsageOverviewHeader.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        OverviewCard.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        OverviewCompactCard.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;

        if (compact)
        {
            Grid.SetRow(OverviewCompactCard, 0);
            Grid.SetColumn(OverviewCompactCard, 0);
            Grid.SetColumnSpan(OverviewCompactCard, 2);
            OverviewCompactCard.Margin = new Thickness(0, 0, 0, 20);

            Grid.SetRow(UsageHeader, 1);
            Grid.SetColumn(UsageHeader, 0);
            Grid.SetColumnSpan(UsageHeader, 2);
            // 5px bottom margin keeps the 16 SemiBold header row the same
            // height as the old 14px/8px one so the usage grid stays put.
            UsageHeader.Margin = new Thickness(0, 0, 0, 5);

            Grid.SetRow(UsageGrid, 2);
            Grid.SetColumn(UsageGrid, 0);
            Grid.SetColumnSpan(UsageGrid, 2);
            UsageGrid.Margin = new Thickness(0, 0, 0, 6);

            Grid.SetRow(ProfilesCard, 3);
            Grid.SetColumn(ProfilesCard, 0);
            Grid.SetColumnSpan(ProfilesCard, 2);
            ProfilesCard.Margin = new Thickness(0);
        }
        else
        {
            // Headers use the shared 16 SemiBold style (pre-redesign look); the
            // 3px pull-up and 6px bottom margin keep the header row at the same
            // height as the 14px/9px version so the cards stay at y157 (85 ->
            // header ink -> card top at the 1002x840 client size).
            UsageOverviewHeader.Margin = new Thickness(0, -3, 0, 6);
            Grid.SetRow(UsageHeader, 0);
            Grid.SetColumn(UsageHeader, 1);
            Grid.SetColumnSpan(UsageHeader, 1);
            UsageHeader.Margin = new Thickness(0, -3, 0, 6);

            Grid.SetRow(OverviewCard, 1);
            Grid.SetColumn(OverviewCard, 0);
            Grid.SetRowSpan(OverviewCard, 2);

            Grid.SetRow(UsageGrid, 1);
            Grid.SetColumn(UsageGrid, 1);
            Grid.SetColumnSpan(UsageGrid, 1);
            UsageGrid.Margin = new Thickness(0, 0, 0, 6);

            Grid.SetRow(ProfilesCard, 2);
            Grid.SetColumn(ProfilesCard, 1);
            Grid.SetColumnSpan(ProfilesCard, 1);
            ProfilesCard.Margin = new Thickness(0);
        }
    }

    /// <summary>
    /// Nine tiles in one row need 80px per tile ("Swap Win-Fn" is 70px at 12px
    /// plus 4px padding each side and the 1px hairline): card inner width
    /// 9*80 + 8*6 = 768, i.e. card >= 800. Below that the row wraps 5 + 4.
    /// </summary>
    private const double KbOneRowCardMinWidth = 800;

    private void LayoutKbTiles(double cardWidth)
    {
        if (cardWidth <= 0)
        {
            return;
        }

        var oneRow = cardWidth >= KbOneRowCardMinWidth;
        if (_kbLayoutApplied && oneRow == _kbOneRow)
        {
            return;
        }

        _kbLayoutApplied = true;
        _kbOneRow = oneRow;
        KbGrid.RowSpacing = oneRow ? 0 : 6;
        for (var i = 0; i < KbGrid.ColumnDefinitions.Count; i++)
        {
            KbGrid.ColumnDefinitions[i].Width = (oneRow || i < 5)
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
        }

        var tiles = KbTiles;
        for (var i = 0; i < tiles.Length; i++)
        {
            Grid.SetRow(tiles[i], oneRow || i < 5 ? 0 : 1);
            Grid.SetColumn(tiles[i], oneRow ? i : i < 5 ? i : i - 5);
        }
    }

    /// <summary>
    /// Fan card widths: the header holds the fan icon (45px incl. margin), the
    /// title/description block (~172px) and four mode segments; the chevron
    /// column takes 40px and the header padding 24px. Segment padding 28,0
    /// needs ~673px of header content (card >= 738); the description needs
    /// ~561px (card >= 630); the five curve inputs fit side by side from
    /// card >= 754.
    /// </summary>
    private void ApplyFanLayout(double cardWidth)
    {
        if (cardWidth <= 0)
        {
            return;
        }

        var pad = cardWidth >= 738 ? 28.0 : 14.0;
        if (Math.Abs(FanAuto.Padding.Left - pad) > 0.01)
        {
            foreach (var pill in new[] { FanAuto, FanMax, FanCustom, FanIqst })
            {
                pill.Padding = new Thickness(pad, 0, pad, 0);
            }
        }

        var descVisibility = cardWidth >= 630 ? Visibility.Visible : Visibility.Collapsed;
        if (FanDescText.Visibility != descVisibility)
        {
            FanDescText.Visibility = descVisibility;
        }

        var stack = cardWidth < 760;
        if (stack != _curveStacked)
        {
            _curveStacked = stack;
            var cells = new[] { CurveCell40, CurveCell55, CurveCell70, CurveCell85, CurveCell95 };
            var boxes = new[] { Curve40, Curve55, Curve70, Curve85, Curve95 };
            for (var i = 0; i < cells.Length; i++)
            {
                cells[i].Orientation = stack ? Orientation.Vertical : Orientation.Horizontal;
                cells[i].HorizontalAlignment = stack ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
                cells[i].Spacing = stack ? 4 : 8;
                boxes[i].Width = stack ? double.NaN : 92;
                boxes[i].HorizontalAlignment = stack ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            }
        }
    }

    // ------------------------------------------------------------- static info

    /// <summary>One-time fill: host name, spec badges, asset logos.</summary>
    private void FillStaticInfo()
    {
        // Display-only sentence case (mockup Home.png shows "Cocoa", not the
        // raw NetBIOS "COCOA"); the raw value stays untouched for anything
        // functional. Both the big overview card and the compact adaptive row
        // carry it.
        var host = Environment.MachineName;
        var hostDisplay = host.Length <= 1
            ? host
            : char.ToUpperInvariant(host[0]) + host[1..].ToLowerInvariant();
        HostNameText.Text = hostDisplay;
        HostNameCompactText.Text = hostDisplay;

        var cpu = SystemInfo.GetCpu();
        var cpuTitle = cpu.Brand.Length > 0 ? cpu.Brand : "CPU";
        var cpuSub = string.Join(" - ",
            cpu.Model.Length > 0 ? cpu.Model : "unknown model",
            cpu.BaseGHz > 0 ? $"{cpu.BaseGHz:0.00}GHz" : "");
        CpuBadgeTitle.Text = cpuTitle;
        CpuBadgeSub.Text = cpuSub;
        CpuBadgeTitleC.Text = cpuTitle;
        CpuBadgeSubC.Text = cpuSub;

        // The GPU badge (name + VRAM) fills from the first telemetry sample on
        // a live tick (see UpdateLive).

        ApplyThemeAssets();
        TryLoadAsset(NvidiaLogo, "nvidia.png");
        TryLoadAsset(NvidiaLogoC, "nvidia.png");
        TryLoadAsset(IntelLogo, "intel.png");
        TryLoadAsset(IntelLogoC, "intel.png");
        TryLoadAsset(ChassisImage, "chassis.png");
        if (ChassisImage.Source is null)
        {
            // No chassis asset: keep the plain wallpaper screen instead.
            ChassisImage.Visibility = Visibility.Collapsed;
        }

        LayoutScreen();
    }

    private void FillGpuBadge(string gpuName, ulong memTotalMb)
    {
        // "NVIDIA GeForce RTX 3050 6GB Laptop GPU" becomes "NVIDIA RTX 3050".
        var title = System.Text.RegularExpressions.Regex.Replace(
            gpuName, @"^NVIDIA\s+GeForce\s+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var model = System.Text.RegularExpressions.Regex.Match(title, @"(RTX|GTX|MX)\s*\d+\w*");
        var badgeTitle = model.Success ? "NVIDIA " + model.Value : gpuName;
        var badgeSub = memTotalMb > 0 ? $"{memTotalMb / 1024.0:0}GB (Laptop)" : "Laptop GPU";
        // Both overview variants (big card + compact adaptive row) carry the badge.
        GpuBadgeTitle.Text = badgeTitle;
        GpuBadgeSub.Text = badgeSub;
        GpuBadgeTitleC.Text = badgeTitle;
        GpuBadgeSubC.Text = badgeSub;
        _badgesFilled = true;
    }

    /// <summary>The acer wordmark is white art; light surfaces get the dark copy.</summary>
    private void ApplyThemeAssets()
    {
        var file = ActualTheme == ElementTheme.Light ? "acer-light.png" : "acer.png";
        TryLoadAsset(AcerLogo, file);
        TryLoadAsset(AcerLogoCompact, file);
    }

    private static void TryLoadAsset(Image target, string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (File.Exists(path))
        {
            target.Source = new BitmapImage(new Uri(path));
        }
    }

    // ------------------------------------------------------------- state echo

    /// <summary>Re-reads the shared state after the tray flyout changed it.</summary>
    internal void RefreshFromState() => EchoState();

    private void EchoState()
    {
        _updatingUi = true;
        try
        {
            SetChecked(ProfileBalanced, State.PowerProfile == 3);
            SetChecked(ProfileTurbo, State.PowerProfile == 2);
            SetChecked(ProfileBattery, State.PowerProfile == 1);
            SetChecked(ProfileQuiet, State.PowerProfile == 0);

            SetChecked(FanAuto, State.FanMode == "auto");
            SetChecked(FanMax, State.FanMode == "max");
            SetChecked(FanCustom, State.FanMode == "custom");
            SetChecked(FanIqst, State.FanMode == "iqst");
            // The chart card only exists in Custom mode (the mockup's Automatic
            // card shows just the Increment Level row); the native Expander
            // re-measures its content when the section toggles Visibility.
            var custom = State.FanMode == "custom";
            CurveDivider.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            CurveSection.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;

            if (double.IsNaN(FanOffsetSlider.Value) || Math.Abs(FanOffsetSlider.Value - State.FanOffset) > 0.01)
            {
                FanOffsetSlider.Value = State.FanOffset;
            }

            FanOffsetLabel.Text = $"{State.FanOffset}%";

            var duties = ParseCurve(State.FanCurve);
            SetNumber(Curve40, Get(duties, 40, 30));
            SetNumber(Curve55, Get(duties, 55, 40));
            SetNumber(Curve70, Get(duties, 70, 65));
            SetNumber(Curve85, Get(duties, 85, 85));
            SetNumber(Curve95, Get(duties, 95, 100));
            RenderCurvePreview(duties);

            RefreshLockTiles();
            RefreshFunctionTiles();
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

    private static void SetNumber(NumberBox box, double value)
    {
        // An empty NumberBox reports NaN, and NaN comparisons are always false,
        // so the delta guard alone would never fill it in.
        if (double.IsNaN(box.Value) || Math.Abs(box.Value - value) > 0.01)
        {
            box.Value = value;
        }
    }

    // ------------------------------------------------------------- handlers

    private async void Profile_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not ToggleButton pill || pill.Tag is not string tag
            || !int.TryParse(tag, out var profile))
        {
            EchoState();
            return;
        }

        // Mirror CCC: entering Power Saving powers the dGPU down (with the
        // mockup's confirmation); leaving it brings the dGPU back. Profile and
        // dGPU travel as ONE command - separate sends overwrite each other.
        var (applied, dgpuAction) = await HardwareActions.ApplyProfileAsync(State, profile, ConfirmPowerSavingAsync);
        if (!applied)
        {
            EchoState();
            return; // cancelled
        }

        Shell.SaveState(applyLighting: false);
        HardwareBridge.SendProfile(profile, dgpuAction);
        EchoState();
    }

    /// <summary>The mockup's confirm modal; null = cancelled.</summary>
    private async Task<(bool Confirmed, bool DontAsk)?> ConfirmPowerSavingAsync()
    {
        var checkBox = new CheckBox
        {
            Content = "Don't remind me again",
            Margin = new Thickness(0, 12, 0, 0),
        };

        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(new TextBlock
        {
            Text = "Switching to Power Saving mode disables your NVIDIA GPU. Apps currently using it will lose access immediately. Save your work before continuing.",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(checkBox);

        var dialog = new ContentDialog
        {
            Title = "Switch to Power Saving mode?",
            Content = body,
            PrimaryButtonText = "Switch",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary
            ? (true, checkBox.IsChecked == true)
            : null;
    }

    private void FanMode_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not ToggleButton pill || pill.Tag is not string mode)
        {
            EchoState();
            return;
        }

        State.FanMode = mode;
        Shell.SaveState(applyLighting: false);
        HardwareBridge.SendConfigure(mode, BuildCurveCsv(), mode == "custom", State.FanOffset);
        EchoState();
    }

    /// <summary>
    /// The mode segments sit inside the expander header's ToggleButton; mark
    /// their pointer presses handled so a segment click never toggles the
    /// expander.
    /// </summary>
    private void FanSegments_PointerPressed(object sender, PointerRoutedEventArgs e) => e.Handled = true;

    private void FanOffsetSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_updatingUi)
        {
            return;
        }

        FanOffsetLabel.Text = $"{(int)args.NewValue}%";

        // Debounced: one command 400 ms after the slider settles.
        if (_offsetDebounce is null)
        {
            _offsetDebounce = Shell.UiDispatcher.CreateTimer();
            _offsetDebounce.Interval = TimeSpan.FromMilliseconds(400);
            _offsetDebounce.IsRepeating = false;
            _offsetDebounce.Tick += (_, _) =>
            {
                State.FanOffset = (int)FanOffsetSlider.Value;
                Shell.SaveState(applyLighting: false);
                HardwareBridge.SendConfigure(State.FanMode, BuildCurveCsv(), State.FanMode == "custom", State.FanOffset);
            };
        }

        _offsetDebounce.Stop();
        _offsetDebounce.Start();
    }

    // The six CC40 functions whose state lives in the EC / Windows (the helper
    // reads it every second into hardware.ini): Win key lock, Swap Win-Fn,
    // Fn-key Lock, Touch Pad, Camera, Airplane. CC40's own state reads and
    // toggle calls are reproduced by the helper (HardwareMonitor.cpp).
    private async void KbWinKeyLock_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.WinKeyLock);
    private async void KbSwapWinFn_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.SwapWinFn);
    private async void KbFnLock_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.FnLock);
    private async void KbTouchpad_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.Touchpad);
    private async void KbCamera_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.Camera);
    private async void KbAirplane_Click(object sender, RoutedEventArgs e) => await ToggleFunctionAsync(KbFunction.Airplane);

    private async Task ToggleFunctionAsync(KbFunction kind)
    {
        if (_updatingUi)
        {
            return;
        }

        if (_kbBusy)
        {
            RefreshFunctionTiles();
            return;
        }

        var target = FunctionState(kind) != 1;
        _kbBusy = true;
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

            await HardwareBridge.WaitForAckAsync(generation, 2500);
            if (kind == KbFunction.Airplane)
            {
                // The EC notification that flips SystemRadioState lands ~0.5 s
                // after the 121/26 write, then the helper's 1 Hz poll picks it
                // up: wait one full poll so the tile shows the real state.
                await Task.Delay(1400);
            }

            UpdateLive();
        }
        finally
        {
            _kbBusy = false;
            RefreshFunctionTiles();
        }
    }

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

    private void RefreshFunctionTiles()
    {
        if (_kbBusy)
        {
            return;
        }

        var hw = _lastHw;
        SetChecked(KbWinKeyLock, hw?.WinKeyLock == 1);
        SetChecked(KbSwapWinFn, hw?.SwapWinFn == 1);
        SetChecked(KbFnLock, hw?.FnLock == 1);
        SetChecked(KbTouchpad, hw?.Touchpad == 1);
        SetChecked(KbCamera, hw?.Camera == 1);
        SetChecked(KbAirplane, hw?.Airplane == 1);
    }

    private async void KbCapsLock_Click(object sender, RoutedEventArgs e) => await ToggleLockAsync(VK_CAPITAL);
    private async void KbNumLock_Click(object sender, RoutedEventArgs e) => await ToggleLockAsync(VK_NUMLOCK);
    private async void KbScrLock_Click(object sender, RoutedEventArgs e) => await ToggleLockAsync(VK_SCROLL);

    /// <summary>
    /// The three OS lock states: read the live keyboard state, flip it with the
    /// exact keybd_event pair CC40 uses (scan 69, extended flag), then let the
    /// tile echo the real result.
    /// </summary>
    private async Task ToggleLockAsync(int vk)
    {
        _updatingUi = true;
        try
        {
            keybd_event((byte)vk, 69, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
            keybd_event((byte)vk, 69, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
            await Task.Delay(120);
            RefreshLockTiles();
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void RefreshLockTiles()
    {
        // The tiles mirror the real OS lock states, whatever changed them.
        SetChecked(KbCapsLock, (GetKeyState(VK_CAPITAL) & 1) != 0);
        SetChecked(KbNumLock, (GetKeyState(VK_NUMLOCK) & 1) != 0);
        SetChecked(KbScrLock, (GetKeyState(VK_SCROLL) & 1) != 0);
    }

    private void Curve_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_updatingUi)
        {
            return;
        }

        // The chart tracks the boxes immediately; the save / EC write below is
        // debounced: one write 600 ms after the last adjustment.
        RenderCurvePreview(CurrentCurveDuties());

        // Debounced save: one write 600 ms after the last adjustment.
        if (_curveDebounce is null)
        {
            _curveDebounce = Shell.UiDispatcher.CreateTimer();
            _curveDebounce.Interval = TimeSpan.FromMilliseconds(600);
            _curveDebounce.IsRepeating = false;
            _curveDebounce.Tick += (_, _) =>
            {
                var csv = BuildCurveCsv();
                State.FanCurve = csv;
                Shell.SaveState(applyLighting: false);
                HardwareBridge.SendConfigure(State.FanMode, csv, State.FanMode == "custom", State.FanOffset);
                RenderCurvePreview(ParseCurve(csv));
            };
        }

        _curveDebounce.Stop();
        _curveDebounce.Start();
    }

    private void OnWallpaperChanged() => RenderWallpaper();

    // ------------------------------------------------------------- live data

    // Batch 4 item 13: one missed poll must not flash a user-facing error.
    // The helper now retains its last good snapshot for ~10 s; this GUI-side
    // debounce additionally requires 5 consecutive bad ticks (~5 s) before
    // the banner opens, and logs the transition so transient failures are
    // visible in gui.log instead of silently flickering.
    private int _badHardwareTicks;

    private void UpdateLive()
    {
        var hw = HardwareBridge.Read();
        _lastHw = hw;
        // Banner debouncing only — the live-value fills below run on every
        // tick regardless (the first cut of this edit early-returned on the
        // good path and blanked the whole dashboard).
        if (hw.Device == "wmi")
        {
            _badHardwareTicks = 0;
            if (HardwareHintBar.IsOpen)
            {
                App.Log("Hardware banner cleared: device=wmi again");
            }
            HardwareHintBar.IsOpen = false;
            HardwareHintBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            _badHardwareTicks++;
            if (!HardwareHintBar.IsOpen && _badHardwareTicks >= 5)
            {
                App.Log($"Hardware banner OPEN: device={hw.Device} after {_badHardwareTicks} consecutive bad ticks");
                HardwareHintBar.Visibility = Visibility.Visible;
                HardwareHintBar.IsOpen = true;
            }
        }

        if (hw.Valid && !_profileAdopted && hw.Profile >= 0)
        {
            // Adopt the EC's persisted profile exactly once per session (CCC may
            // have set a different one than our saved state). Mark adopted even
            // when it already matches so a later tray/Home change in this same
            // session is never mistaken for a stale EC value and reverted.
            _profileAdopted = true;
            if (hw.Profile != State.PowerProfile)
            {
                State.PowerProfile = hw.Profile;
                Shell.SaveState(applyLighting: false);
                EchoState();
            }
        }

        if (hw.Valid && !_fanOffsetAdopted && hw.FanOffset >= 0)
        {
            // Same adopt-once rule for the EC fan offset.
            _fanOffsetAdopted = true;
            if (hw.FanOffset != State.FanOffset)
            {
                State.FanOffset = hw.FanOffset;
                Shell.SaveState(applyLighting: false);
                EchoState();
            }
        }

        // GPU: NVML runs in the GpuWorker child process; no request is made
        // while the dGPU is powered off, so telemetry would not keep the GPU
        // awake and defeat the power gate.
        if (!State.DgpuEnabled)
        {
            GpuLivePanel.Visibility = Visibility.Collapsed;
            GpuOffIcon.Visibility = Visibility.Visible;
            GpuOffText.Visibility = Visibility.Visible;
        }
        else
        {
            GpuLivePanel.Visibility = Visibility.Visible;
            GpuOffIcon.Visibility = Visibility.Collapsed;
            GpuOffText.Visibility = Visibility.Collapsed;

            // Ask for a fresh sample and show the previous answer (one tick
            // behind) - never a block, and "-" whenever no answer is fresh.
            Gpu.RequestSample();
            if (Gpu.Sample(DateTime.UtcNow) is { } gpuSample)
            {
                if (!_badgesFilled)
                {
                    FillGpuBadge(gpuSample.Name, gpuSample.MemTotalMb);
                }

                GpuFreqText.Text = $"{gpuSample.CoreClockMhz:0} MHz";
                // Frequency bar scale: % of the 2500 MHz boost reference
                // (mockup Home.png shows a bar under Frequency; its exact scale
                // is not derivable from a static image - documented deviation).
                GpuFreqBar.Value = Math.Clamp(gpuSample.CoreClockMhz / 25.0, 0, 100);
                GpuUsageBar.Value = gpuSample.UtilGpu;
                GpuUsageText.Text = $"{gpuSample.UtilGpu}%";
                GpuMemFreqText.Text = $"{gpuSample.MemClockMhz:0} MHz";
                GpuTempText.Text = $"{(gpuSample.JunctionC ?? gpuSample.TempC):0}°C";
            }
            else
            {
                GpuFreqText.Text = "-";
                GpuFreqBar.Value = 0;
                GpuUsageBar.Value = 0;
                GpuUsageText.Text = "-";
                GpuMemFreqText.Text = "-";
                GpuTempText.Text = hw.Fan2Temp > 0 ? $"{hw.Fan2Temp}°C" : "-";
            }
        }

        // CPU: temperature from the EC fan sensor, speed/load from CC40's sources.
        if (Cpu.Sample() is { } cpu)
        {
            CpuFreqText.Text = $"{cpu.AvgClockMhz:0} MHz";
            // % of the 5000 MHz reference (see the GPU note above).
            CpuFreqBar.Value = Math.Clamp(cpu.AvgClockMhz / 50.0, 0, 100);
            CpuUsageBar.Value = cpu.LoadPct;
            CpuUsageText.Text = $"{cpu.LoadPct:0}%";
        }
        else
        {
            CpuFreqText.Text = "-";
            CpuFreqBar.Value = 0;
            CpuUsageBar.Value = 0;
            CpuUsageText.Text = "-";
        }

        CpuTempText.Text = hw.Fan1Temp > 0 ? $"{hw.Fan1Temp}°C" : "-";

        // Fans: duty is the live EC level; RPM is the calibrated DCHU 12 value
        // scaled with CC40's formula (the WMI tach words were not RPM).
        var fan1Pct = Math.Round(hw.Fan1Duty * 100.0 / 255.0);
        var fan2Pct = Math.Round(hw.Fan2Duty * 100.0 / 255.0);
        Fan1Bar.Value = hw.Fan1Duty >= 0 ? fan1Pct : 0;
        Fan2Bar.Value = hw.Fan2Duty >= 0 ? fan2Pct : 0;
        Fan1Text.Text = hw.Fan1Duty >= 0 ? FormatFanValue(fan1Pct, hw.Rpm1) : "-";
        Fan2Text.Text = hw.Fan2Duty >= 0 ? FormatFanValue(fan2Pct, hw.Rpm2) : "-";

        var offsetPct = hw.FanOffset >= 0 ? hw.FanOffset : State.FanOffset;
        FanOffsetText.Text = $"{offsetPct}%";
        // Mockup_Size 1: "Fan Profile" tracks the fan MODE (Automatic / Maximum
        // / Custom), not the system power profile the old row displayed.
        FanProfileText.Text = DescribeFanMode(State.FanMode);

        // Memory (load % straight from GlobalMemoryStatusEx).
        var mem = new MEMORY_STATUS { dwLength = (uint)Marshal.SizeOf<MEMORY_STATUS>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            MemoryBar.Value = mem.dwMemoryLoad;
            MemoryText.Text = $"{mem.dwMemoryLoad}%";
        }

        // Storage: the disk Windows lives on.
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            if (drive.IsReady)
            {
                var totalGb = drive.TotalSize / 1073741824.0;
                var freeGb = drive.AvailableFreeSpace / 1073741824.0;
                var usedPct = 100.0 * (totalGb - freeGb) / totalGb;
                StorageBar.Value = usedPct;
                StorageText.Text = $"{usedPct:0}%";
            }
        }
        catch
        {
            // Missing drive letters must not break the tick.
        }

        // Static identity rows (WMI-backed; retry every tick until the first
        // successful query, then SystemInfo caches the values).
        if (SystemInfo.GetOsDisk() is { } disk)
        {
            // Size leads so CharacterEllipsis can only ever eat the model identifier
            // (batch 4 item 5: "477 GB" must always stay visible).
            StorageModelText.Text = $"{disk.TotalBytes / 1073741824.0:0} GB - {disk.Model}";
        }

        if (SystemInfo.GetRam() is { } ram)
        {
            // "32 GB 3200 MT/s" (Mockup_Size 1): the DDR type and the separate
            // Memory Speed row are gone; the speed merges into this value.
            InstalledRamText.Text = ram.SpeedMTs > 0
                ? $"{ram.TotalBytes / 1073741824.0:0} GB {ram.SpeedMTs} MT/s"
                : $"{ram.TotalBytes / 1073741824.0:0} GB";
        }

        RefreshLockTiles();
        RefreshFunctionTiles();
    }

    private static string DescribeFanMode(string mode) => mode switch
    {
        "auto" => "Automatic",
        "max" => "Maximum",
        "custom" => "Custom",
        "iqst" => "IQST",
        _ => mode,
    };

    // Duty % plus CC40's calibrated fan RPM; RPM is omitted while the DCHU 12
    // read is unavailable (0).
    private static string FormatFanValue(double percent, int rpm) =>
        rpm > 0 ? $"{percent:0}% \u00b7 {rpm} RPM" : $"{percent:0}%";

    // ------------------------------------------------------------- fan curve

    private static Dictionary<int, int> ParseCurve(string csv)
    {
        var result = new Dictionary<int, int>();
        foreach (var entry in csv.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = entry.Split(':');
            if (pair.Length == 2 && int.TryParse(pair[0], out var temp) && int.TryParse(pair[1], out var duty))
            {
                result[temp] = Math.Clamp(duty, 0, 100);
            }
        }

        return result;
    }

    private static double Get(Dictionary<int, int> duties, int temp, int fallback) =>
        duties.TryGetValue(temp, out var value) ? value : fallback;

    private static readonly int[] CurveTemps = { 40, 55, 70, 85, 95 };
    private static readonly int[] CurveFallbacks = { 30, 40, 65, 85, 100 };

    // Chart plot insets inside CurveCanvas: 42px left for the "%" labels, 8px
    // right, 10px top, 30px bottom for the temperature labels.
    private const double CurvePlotLeft = 42;
    private const double CurvePlotRight = 8;
    private const double CurvePlotTop = 10;
    private const double CurvePlotBottom = 30;

    private static int CurveValue(NumberBox box, double fallback) =>
        double.IsNaN(box.Value) ? (int)Math.Round(fallback) : (int)Math.Round(Math.Clamp(box.Value, 0, 100));

    private Dictionary<int, int> CurrentCurveDuties()
    {
        var boxes = new[] { Curve40, Curve55, Curve70, Curve85, Curve95 };
        var result = new Dictionary<int, int>();
        for (var i = 0; i < CurveTemps.Length; i++)
        {
            result[CurveTemps[i]] = CurveValue(boxes[i], CurveFallbacks[i]);
        }
        return result;
    }

    private string BuildCurveCsv()
    {
        var duties = CurrentCurveDuties();
        return string.Join(';', CurveTemps.Select(t => $"{t}:{duties[t]}"));
    }

    private void CurveCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_curveDuties is not null)
        {
            RenderCurvePreview(_curveDuties);
        }
    }

    /// <summary>
    /// Draws the custom-curve chart card: 5x5 grid, accent area + polyline,
    /// 10px ringed markers at the five control points and the axis labels.
    /// X is linear in temperature 40..95, Y linear in duty 0..100.
    /// </summary>
    private void RenderCurvePreview(Dictionary<int, int> duties)
    {
        _curveDuties = duties;
        var w = CurveCanvas.ActualWidth;
        var h = CurveCanvas.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var plotL = CurvePlotLeft;
        var plotR = Math.Max(plotL + 1, w - CurvePlotRight);
        var plotT = CurvePlotTop;
        var plotB = Math.Max(plotT + 1, h - CurvePlotBottom);
        var plotW = plotR - plotL;
        var plotH = plotB - plotT;

        var hLines = new[] { CurveGridH0, CurveGridH1, CurveGridH2, CurveGridH3, CurveGridH4 };
        var yLabels = new[] { CurveY0, CurveY25, CurveY50, CurveY75, CurveY100 };
        for (var i = 0; i < 5; i++)
        {
            var y = plotB - i * 25.0 / 100.0 * plotH;
            hLines[i].X1 = plotL;
            hLines[i].X2 = plotR;
            hLines[i].Y1 = y;
            hLines[i].Y2 = y;
            Canvas.SetLeft(yLabels[i], 0);
            Canvas.SetTop(yLabels[i], y - 8);
        }

        var vLines = new[] { CurveGridV0, CurveGridV1, CurveGridV2, CurveGridV3, CurveGridV4 };
        var xLabels = new[] { CurveX40, CurveX55, CurveX70, CurveX85, CurveX95 };
        var dots = new[] { CurveDot0, CurveDot1, CurveDot2, CurveDot3, CurveDot4 };
        var xs = new double[5];
        for (var i = 0; i < 5; i++)
        {
            var x = plotL + (CurveTemps[i] - 40) / 55.0 * plotW;
            xs[i] = x;
            vLines[i].X1 = x;
            vLines[i].X2 = x;
            vLines[i].Y1 = plotT;
            vLines[i].Y2 = plotB;
            Canvas.SetLeft(xLabels[i], Math.Min(Math.Max(x - 20, 0), Math.Max(0, w - 40)));
            Canvas.SetTop(xLabels[i], plotB + 6);
        }

        var linePoints = new PointCollection();
        var areaPoints = new PointCollection();
        areaPoints.Add(new Point(xs[0], plotB));
        for (var i = 0; i < 5; i++)
        {
            var duty = Math.Clamp(Get(duties, CurveTemps[i], CurveFallbacks[i]), 0, 100);
            var y = plotB - duty / 100.0 * plotH;
            linePoints.Add(new Point(xs[i], y));
            areaPoints.Add(new Point(xs[i], y));
            Canvas.SetLeft(dots[i], xs[i] - 5);
            Canvas.SetTop(dots[i], y - 5);
        }
        areaPoints.Add(new Point(xs[4], plotB));
        CurveLine.Points = linePoints;
        CurveArea.Points = areaPoints;
    }

    // ------------------------------------------------------------- wallpaper

    private void RenderWallpaper()
    {
        try
        {
            var path = WallpaperService.GetPath();
            if (path is null)
            {
                return;
            }

            // Batch 4 item 12: a full-resolution desktop wallpaper (often 4K)
            // sampled straight to render size by plain bilinear filtering is
            // what rendered jagged. Each fill gets its OWN decode at
            // near-native size so the GPU only downsamples ~1.5x (bilinear
            // stays smooth at that ratio; a single decode feeding both a 452px
            // screen and a 95px thumb cannot).
            ScreenFill.Background = MakeWallpaperBrush(480);
            CompactScreenFill.Background = MakeWallpaperBrush(128);
            LayoutScreen();
        }
        catch
        {
            // A bad wallpaper file must never break the dashboard.
        }
    }

    /// <summary>
    /// Wallpaper brush decoded at <paramref name="decodeWidth"/> logical px
    /// (near the target render size) with a CENTERED UniformToFill crop
    /// (TileBrush anchors top-left by default — that anchoring was the "only
    /// the top strip of the wallpaper shows" bug, batch 4 item 4).
    /// </summary>
    private static ImageBrush MakeWallpaperBrush(int decodeWidth)
    {
        var bitmap = new BitmapImage
        {
            UriSource = new Uri(WallpaperService.GetPath()!),
            DecodePixelWidth = decodeWidth,
            DecodePixelType = DecodePixelType.Logical,
        };
        return new ImageBrush
        {
            ImageSource = bitmap,
            Stretch = Stretch.UniformToFill,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center,
        };
    }

    /// <summary>
    /// Positions the wallpaper border inside the big chassis render's hollow
    /// screen (uniform-fit box centered in the host, scaled by the measured rect).
    /// </summary>
    private void LayoutScreen() =>
        LayoutScreenCore(ChassisHost, ScreenFill, uniformFill: false);

    /// <summary>
    /// Overview card chassis art: spans the card width minus the 28px side
    /// padding at the 624x482 asset aspect (height follows the card width).
    /// </summary>
    private void LayoutOverviewChassis()
    {
        var cardWidth = OverviewCard.ActualWidth;
        if (cardWidth <= 0)
        {
            return;
        }

        ChassisHost.Height = Math.Max(0, cardWidth - 56) * 482.0 / 624.0;
    }

    private static void LayoutScreenCore(Grid host, Border fill, bool uniformFill)
    {
        const double chassisW = 624;
        const double chassisH = 482;
        var cellW = host.ActualWidth;
        var cellH = host.ActualHeight;
        if (cellW <= 0 || cellH <= 0)
        {
            return;
        }

        var scale = uniformFill
            ? Math.Max(cellW / chassisW, cellH / chassisH)     // cover
            : Math.Min(cellW / chassisW, cellH / chassisH);    // contain
        var bmpW = chassisW * scale;
        var bmpH = chassisH * scale;
        var offsetX = (cellW - bmpW) / 2;
        var offsetY = (cellH - bmpH) / 2;

        fill.Width = ScreenWidth * bmpW;
        fill.Height = ScreenHeight * bmpH;
        fill.Margin = new Thickness(
            offsetX + ScreenLeft * bmpW,
            offsetY + ScreenTop * bmpH,
            0, 0);
        fill.HorizontalAlignment = HorizontalAlignment.Left;
        fill.VerticalAlignment = VerticalAlignment.Top;

        host.Clip = null;
    }


    // ------------------------------------------------------------- Win32

    private const int VK_CAPITAL = 0x14;
    private const int VK_NUMLOCK = 0x90;
    private const int VK_SCROLL = 0x91;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int vk);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_STATUS
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORY_STATUS buffer);
}
