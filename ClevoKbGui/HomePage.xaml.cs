using System.Globalization;
using System.Runtime.InteropServices;
using ClevoKbGui.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using Windows.UI;

namespace ClevoKbGui;

/// <summary>
/// Home dashboard per the UI-overhaul mockup: chassis overview card with the
/// wallpaper composited into the hollow screen, System Usage tiles (GPU / CPU /
/// Fan / Memory &amp; Storage), power-profile tiles, keyboard-function keycap
/// tiles and the fan-mode expander (increment level + custom curve).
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
    // load here): RequestSample asks, Sample reads the last answer.
    private readonly GpuTelemetryClient _gpu = new();
    private readonly CpuPerfMonitor _cpu = new();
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
    private Image[]? _kbIcons;

    private KbState State => _shell?.State ?? new KbState();
    private MainWindow Shell => _shell ?? App.Window!;

    private enum KbFunction { WinKeyLock, SwapWinFn, FnLock, Touchpad, Camera, Airplane }

    // CC40's nine home functions, in CC40's row order.
    private ToggleButton[] KbTiles => _kbTiles ??= new[]
    {
        KbWinKeyLock, KbSwapWinFn, KbFnLock, KbTouchpad, KbCamera, KbAirplane, KbCapsLock, KbNumLock, KbScrLock,
    };

    private Image[] KbIcons => _kbIcons ??= new[]
    {
        KbWinIcon, KbSwapIcon, KbFnIcon, KbTouchpadIcon, KbCameraIcon, KbAirplaneIcon, KbCapsIcon, KbNumIcon, KbScrIcon,
    };

    private static readonly string[] KbIconNames =
    {
        "kb-winlock", "kb-swap", "kb-fnlock", "kb-touchpad", "kb-camera", "kb-airplane", "kb-capslock", "kb-numlock", "kb-scrlock",
    };

    public HomePage()
    {
        InitializeComponent();
        // Wide card uses the chassis photo with the wallpaper composited into
        // the hollow screen, so the fill tracks the rendered chassis size.
        // The compact thumb uses the flat drawn frame — static geometry, no
        // hook (batch 4 item 4: photo replacement is for smaller sizes only).
        ChassisHost.SizeChanged += (_, _) => LayoutScreen();

        // The keycap glyphs are raster masks (white PNGs). Unchecked tiles in
        // the light theme need the black copy; checked tiles keep the white
        // one on the accent fill.
        foreach (var tile in KbTiles)
        {
            tile.Checked += KbTile_StateChanged;
            tile.Unchecked += KbTile_StateChanged;
        }
        ActualThemeChanged += (_, _) => UpdateKbIcons();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _shell = e.Parameter as MainWindow ?? App.Window;

        HookAdaptiveEvaluation();

        if (!_monitorsStarted)
        {
            _monitorsStarted = true;
            _gpu.Start();
            _cpu.Start();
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
            if (_cpu.Sample() is null)
            {
                return false;
            }
            return !State.DgpuEnabled || _gpu.Sample(DateTime.UtcNow) is not null;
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

    // Breakpoints mirror the shell (MainWindow.ApplyShellAdaptivity) and the
    // mockups in WINUI\MOCKUP\Sizes (measured window widths 1002 / 819 / 624).
    private const double WideMinWidth = 910;
    private const double MediumMinWidth = 720;
    // 9 tiles in one row need ~88px each for "Swap Win-Fn" at 12px; below
    // this window width the row wraps 5 + 4.
    private const double KbOneRowMinWidth = 920;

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

        // Batch 4 item 1: ClientWidth is 0 until the first resize event, so on
        // the launch-time first navigation fall back to the live window bounds
        // instead of evaluating "small" against width 0.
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
    /// Applies the adaptive layout by setting the layout properties directly.
    /// Both framework paths failed live: AdaptiveTrigger never fired for the
    /// hosted content (WinUI 3 multi-window quirk) and VisualStateManager.
    /// GoToState could not see groups attached to the shell UserControl, so
    /// the states live here as explicit, testable property sets instead.
    /// Wide (base XAML) needs no sets — the medium/small branches restore
    /// every property they touch.
    /// </summary>
    private void ApplyAdaptiveState(double windowWidth)
    {
        var small = windowWidth < MediumMinWidth;
        var medium = !small && windowWidth < WideMinWidth;
        App.Log($"HomePage adaptive: width={windowWidth:0} -> {(small ? "small" : medium ? "medium" : "wide")} inst={GetHashCode():X}");

        // ---- Overview + System Usage root: medium/small collapse the big
        // overview card into the compact thumb row (moved up to row 0, full
        // width) and widen System Usage across rows 1 (label) + 2 (grid).
        var compact = small || medium;
        var labelGap = (double)Application.Current.Resources["SectionLabelGap"];
        var sectionGap = (double)Application.Current.Resources["SectionSpacing"];
        UsageOverviewHeader.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(UsageHeader, compact ? 1 : 0);
        Grid.SetColumn(UsageHeader, compact ? 0 : 1);
        Grid.SetColumnSpan(UsageHeader, compact ? 2 : 1);
        Grid.SetRow(UsageGrid, compact ? 2 : 1);
        Grid.SetColumn(UsageGrid, compact ? 0 : 1);
        Grid.SetColumnSpan(UsageGrid, compact ? 2 : 1);
        Grid.SetRow(OverviewCompactCard, compact ? 0 : 2);
        OverviewCard.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        OverviewCompactCard.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;

        // Grid.RowSpacing applies even between a populated row and an empty
        // one, so the wide layout paid 8px under UsageRoot (row 2 is the
        // collapsed compact overview) and 16px under TilesRoot (rows 2/3 are
        // the small-mode stack). Express the gaps with explicit header
        // margins instead: 8px label gap, 20px section gap, nothing trailing.
        UsageRoot.RowSpacing = 0;
        if (compact)
        {
            OverviewCompactCard.Margin = new Thickness(0, 0, 0, sectionGap);
            UsageHeader.Margin = new Thickness(0, 0, 0, labelGap);
            UsageOverviewHeader.Margin = new Thickness(0);
        }
        else
        {
            OverviewCompactCard.Margin = new Thickness(0);
            UsageOverviewHeader.Margin = new Thickness(0, 0, 0, labelGap);
            UsageHeader.Margin = new Thickness(0, 0, 0, labelGap);
        }

        // ---- Profiles + Keyboard Functions: two full-width rows. The nine
        // CC40 home functions sit in one row when the column can hold their
        // labels (>= KbOneRowMinWidth, the CC40 home-row layout) and wrap
        // 5 + 4 below that.
        TilesRoot.RowSpacing = 0;
        ProfilesHeader.Margin = new Thickness(0, 0, 0, labelGap);
        KbHeader.Margin = new Thickness(0, sectionGap, 0, labelGap);
        var oneRow = windowWidth >= KbOneRowMinWidth;
        KbGrid.RowSpacing = oneRow ? 0 : (double)Application.Current.Resources["CardGap"];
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

        if (small)
        {
            FanExpander.Description = null;

            // Four 100px-min segments (Automatic / Maximum / Custom / IQST)
            // overflow the ~520px expander header at the 600 DIP minimum, so
            // the small state lets them hug their labels instead.
            foreach (var pill in new[] { FanAuto, FanMax, FanCustom, FanIqst })
            {
                pill.MinWidth = 0;
            }

            // The curve card's content (5×76 NumberBoxes ≈ 640px + a 520px
            // canvas) cannot fit the ~500px wrapped slot at this width; the
            // overflow pushed the toolkit SettingsCard into its wrapped
            // template state, whose header measure balloons the card (~637px
            // for ~160px of content). Shrink the content to fit AND drop the
            // description so the wrapped header stays one line.
            CurveCard.Description = null;
            CurveCard.VerticalAlignment = VerticalAlignment.Top;
            foreach (var box in new[] { Curve40, Curve55, Curve70, Curve85, Curve95 })
            {
                box.MinWidth = 44;
                box.Width = 54;
            }

            CurveRow.Spacing = 6;
            CurveCanvas.Width = 480;
        }
        else
        {
            FanExpander.Description = "Switch and modify the fan speed";
            foreach (var pill in new[] { FanAuto, FanMax, FanCustom, FanIqst })
            {
                pill.MinWidth = 100;
            }
            CurveCard.Description = "Fan speed % at each temperature";
            CurveCard.VerticalAlignment = VerticalAlignment.Stretch;

            foreach (var box in new[] { Curve40, Curve55, Curve70, Curve85, Curve95 })
            {
                box.MinWidth = 76;
                box.Width = double.NaN;
            }

            CurveRow.Spacing = 10;
            CurveCanvas.Width = 520;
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

        TryLoadAsset(AcerLogo, "acer.png");
        TryLoadAsset(AcerLogoCompact, "acer.png");
        TryLoadAsset(NvidiaLogo, "nvidia.png");
        TryLoadAsset(NvidiaLogoC, "nvidia.png");
        TryLoadAsset(IntelLogo, "intel.png");
        TryLoadAsset(IntelLogoC, "intel.png");
        TryLoadAsset(ChassisImage, "chassis.png");
        UpdateKbIcons();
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

    private static void TryLoadAsset(Image target, string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (File.Exists(path))
        {
            target.Source = new BitmapImage(new Uri(path));
        }
    }

    private void KbTile_StateChanged(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tile)
        {
            var index = Array.IndexOf(KbTiles, tile);
            if (index >= 0)
            {
                LoadKbIcon(index);
            }
        }
    }

    private void UpdateKbIcons()
    {
        for (var i = 0; i < KbTiles.Length; i++)
        {
            LoadKbIcon(i);
        }
    }

    private void LoadKbIcon(int index)
    {
        var light = ActualTheme == ElementTheme.Light && KbTiles[index].IsChecked != true;
        var fileName = KbIconNames[index] + (light ? "-light.png" : ".png");
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (!File.Exists(path))
        {
            return;
        }

        var uri = new Uri(path);
        var target = KbIcons[index];
        if (target.Source is BitmapImage current && current.UriSource == uri)
        {
            return;
        }
        target.Source = new BitmapImage(uri);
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
            // Disable, never hide: the expander computed its content geometry at
            // expand time and does not re-measure when an item resizes, so a
            // Visibility flip would leave a stale empty strip below the card.
            CurveCard.IsEnabled = State.FanMode == "custom";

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
        }
        else
        {
            _badHardwareTicks++;
            if (!HardwareHintBar.IsOpen && _badHardwareTicks >= 5)
            {
                App.Log($"Hardware banner OPEN: device={hw.Device} after {_badHardwareTicks} consecutive bad ticks");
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
            _gpu.RequestSample();
            if (_gpu.Sample(DateTime.UtcNow) is { } gpuSample)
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

        // CPU: temperature from the EC fan sensor, speed/load from PDH.
        if (_cpu.Sample() is { } cpu)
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

        // Fans: duty is the live EC level (the raw tach words are not RPM).
        var fan1Pct = Math.Round(hw.Fan1Duty * 100.0 / 255.0);
        var fan2Pct = Math.Round(hw.Fan2Duty * 100.0 / 255.0);
        Fan1Bar.Value = hw.Fan1Duty >= 0 ? fan1Pct : 0;
        Fan2Bar.Value = hw.Fan2Duty >= 0 ? fan2Pct : 0;
        Fan1Text.Text = hw.Fan1Duty >= 0 ? $"{fan1Pct:0}%" : "-";
        Fan2Text.Text = hw.Fan2Duty >= 0 ? $"{fan2Pct:0}%" : "-";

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

    private string BuildCurveCsv()
    {
        return string.Join(';',
            $"40:{(int)Curve40.Value}",
            $"55:{(int)Curve55.Value}",
            $"70:{(int)Curve70.Value}",
            $"85:{(int)Curve85.Value}",
            $"95:{(int)Curve95.Value}");
    }

    private void RenderCurvePreview(Dictionary<int, int> duties)
    {
        const int temps = 5;
        var points = new[] { 40, 55, 70, 85, 95 };
        var values = new[]
        {
            Get(duties, 40, 30), Get(duties, 55, 40), Get(duties, 70, 65),
            Get(duties, 85, 85), Get(duties, 95, 100),
        };

        CurveLine.Points.Clear();
        // Plot inside CurveCanvas with 10px side margins and 6px vertical
        // margins — the plot width follows the canvas so the narrow adaptive
        // layout (480px canvas) never draws past its edge.
        var width = CurveCanvas.Width - 20;
        var height = 60;
        for (var i = 0; i < temps; i++)
        {
            var x = width * i / (temps - 1) + 10;
            var y = 6 + (1 - values[i] / 100.0) * height;
            CurveLine.Points.Add(new Point(x, y));
        }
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
