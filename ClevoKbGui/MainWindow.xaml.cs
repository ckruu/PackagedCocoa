using ClevoKbGui.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.UI;

namespace ClevoKbGui
{
    /// <summary>
    /// Navigation shell (Windows 11 Settings style): hosts the Effects / Settings /
    /// About pages in a Frame with slide transitions, owns the shared KbState +
    /// save throttle, the realtime keyboard preview feed, the backdrop setting and
    /// the tray icon + close behavior (tray / keep helper / stop helper).
    /// </summary>
    public sealed partial class MainWindow : Window, INotifyPropertyChanged
    {
        private KbState _state;
        private Throttle _saveThrottle = null!;

        // ---- splash screen -------------------------------------------------
        // Startup is split in two: the constructor only builds the lightweight
        // splash XAML (+ state, backdrop, tray, close handler) so Window.Activate
        // puts the window on screen within the first frames; the shell, services
        // and Home page are built after the first splash frame is presented
        // (RunSplashSequenceAsync), then StartReveal crossfades the shell in.
        // Timings/curves: see DESIGN_SYSTEM.md "Splash screen" (Fluent 2 motion
        // tokens + Microsoft Learn Windows motion guidance).
        private const double SplashMinVisibleMs = 1000;
        private const double SplashLiveWaitMs = 1800;
        private const double SplashRevealMs = 600;
        private const double SplashExitMs = 300;
        private const double ShellRevealOffset = 24;
        private bool _splashActive = true;
        private bool _splashSequenceStarted;
        private DateTime _splashPaintedAt;
        private DateTime _windowShownAt;
        private readonly TaskCompletionSource<bool> _splashIconLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private const int DwmwaCloak = 13;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        private string _currentPage = "";
        private readonly List<string> _navHistory = new();

        private readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

        /// <summary>UI-thread DispatcherQueue for pages that own timers.</summary>
        public DispatcherQueue UiDispatcher => _dispatcherQueue;

        private DispatcherQueueTimer? _statusTimer;
        private DispatcherQueueTimer? _previewTimer;
        private TrayIcon? _tray;
        private TrayFlyoutWindow? _flyout;
        private DateTime _lastTrayLeftClickUtc;
        private OsdWindow? _osd;
        private Services.HotkeyOsdService? _osdService;
        private Services.LockKeyMonitor? _lockKeys;
        private Services.RawHidMonitor? _rawHid;
        private bool _reallyExiting;
        private XamlRoot? _scaleRoot;

        /// <summary>The native hotkey OSD (null until the first pill shows).</summary>
        public Services.HotkeyOsdService? OsdService => _osdService;

        /// <summary>Standalone Fn engine client (helper pipe + log fallback + engine state).</summary>
        public Services.FnEventClient? FnEvents { get; private set; }

        /// <summary>Maps helper Fn-event values to actions + OSD pills.</summary>
        public Services.FnActionDispatcher? FnDispatcher { get; private set; }

        // Manual sidebar choice, applied across window resizes. null = follow the
        // width-driven default (expanded at >= ShellExpandedWidth). Set when the
        // user flips the pane; cleared when the sidebar crosses into the hidden
        // (Minimal) state so a later wide layout auto-expands again.
        private bool? _paneUserOverride;
        private bool _syncingPaneOpen;

        // When the app runs from the tray only (window hidden) and the helper
        // stays stopped past this grace period, exit instead of leaving an
        // orphaned, non-functional tray icon around.
        private static readonly TimeSpan TrayAutoCloseGrace = TimeSpan.FromMinutes(2);
        private DateTime? _helperStoppedSince;

        /// <summary>External VIA keyboard transport + sync (created with the shell).</summary>
        public ViaHidService ViaHid { get; private set; } = null!;
        public ViaSyncService? SyncService { get; private set; }

        public MainWindow()
        {
            InitializeComponent();

            this.ExtendsContentIntoTitleBar = true;
            this.SetTitleBar(AppTitleBar);
            this.AppWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Tall;
            this.AppWindow.Title = "PackagedCocoa";
            SetMinimumSize();
            FitInitialBounds();

            _state = StateStore.Load();
            ApplyBackdrop();
            LoadSplashIcon();

            // Tray-mode close is intercepted (window hides instead of closing).
            // Wired here, and the tray is created before the window is shown, so
            // closing during the splash behaves like closing the loaded app.
            this.AppWindow.Closing += OnAppWindowClosing;
            this.Closed += (_, _) => OnWindowClosed();
            CreateTray();

            // Adaptive shell: NavigationView PaneDisplayMode="Auto" performs
            // the WinUI-guide adaptive switching natively (>=1008 sidebar
            // expanded, 641-1007 compact rail with the pane's own toggle,
            // <=640 sidebar hidden — hamburger in the TitleBar). This shell
            // only mirrors the resolved display mode into the TitleBar flag.
            this.SizeChanged += OnWindowSizeChanged;

            // Window.SizeChanged does NOT fire for the initial (restored) window
            // size — gui.log proved it ("HomePage adaptive: width=0 -> small"
            // pre-activation on every session, correct state only after the
            // first manual resize). Evaluate the shell + page states once
            // against the real size as soon as the first layout exists
            // (batch 4 item 1), then start the deferred startup sequence.
            // Loaded lives on FrameworkElement (Content is typed UIElement).
            ((FrameworkElement)Content).Loaded += OnRootLoaded;

            // Batch 4 item 3 (corrected after user review): the title-bar
            // hamburger exists ONLY while the sidebar is hidden. NavView
            // PaneDisplayMode="Auto" performs the WinUI-guide adaptive
            // switching (>=1008 expanded / 641-1007 compact rail / <=640
            // minimal); DisplayModeChanged keeps the TitleBar flag in sync.
            Nav.DisplayModeChanged += (_, _) =>
            {
                if (!_splashActive)
                {
                    ApplyShellAdaptivity(ClientWidth);
                }
            };

            // Remember a manual pane collapse/expand so resizes don't undo it.
            // WinUI-Gallery MainWindow.xaml.cs:325 registers this same
            // IsPaneOpen callback (there for accessibility announcements).
            Nav.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, OnPaneOpenChanged);

            // Alt+Left goes back WITHOUT a XAML KeyboardAccelerator: WinUI
            // auto-shows the accelerator chord as a tooltip on the owning
            // control, and the NavView fills the window, so the floating
            // "Alt+Left" tooltip appeared everywhere (batch 4 item 8).
            Content.KeyDown += OnContentKeyDown;
            Content.KeyUp += OnContentKeyUp;

            CloakUntilFirstFrame();
            _windowShownAt = DateTime.UtcNow;
            App.Log($"splash: window constructed +{App.StartupClock.ElapsedMilliseconds}ms");
        }

        /// <summary>
        /// WinUI 3 shows an empty black (dark theme) / white (light theme) client
        /// area for ~100 ms between Window.Activate() and the first presented XAML
        /// frame. Cloak the window with DWMWA_CLOAK before it is shown and uncloak
        /// it once the first frame rendered for the visible window has been
        /// committed to the compositor (public-API technique from the
        /// scjv/wpf-window-white-flash WinUI first-frame cloak measurements;
        /// microsoft-ui-xaml#11677 tracks the framework-side fix).
        /// </summary>
        private void CloakUntilFirstFrame()
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                var cloaked = 1;
                DwmSetWindowAttribute(hwnd, DwmwaCloak, ref cloaked, sizeof(int));
                ((FrameworkElement)Content).Loaded += (_, _) => CompositionTarget.Rendered += OnFirstFrameRendered;
            }
            catch (Exception ex)
            {
                App.Log("splash: first-frame cloak failed: " + ex.Message);
            }
        }

        private async void OnFirstFrameRendered(object? sender, RenderedEventArgs e)
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (!IsWindowVisible(hwnd))
                {
                    return;
                }

                // Keep the window cloaked until the splash icon has decoded
                // (bounded) so the first visible frame is the complete splash.
                if (!_splashIconLoaded.Task.IsCompleted && (DateTime.UtcNow - _windowShownAt).TotalMilliseconds < 500)
                {
                    return;
                }

                CompositionTarget.Rendered -= OnFirstFrameRendered;
                try
                {
                    await Compositor.RequestCommitAsync();
                }
                catch (COMException)
                {
                    // Commit is best-effort; still uncloak rather than stay hidden.
                }

                var uncloaked = 0;
                DwmSetWindowAttribute(hwnd, DwmwaCloak, ref uncloaked, sizeof(int));
                _splashPaintedAt = DateTime.UtcNow;
                App.Log($"splash: window uncloaked +{App.StartupClock.ElapsedMilliseconds}ms");
            }
            catch (Exception ex)
            {
                App.Log("splash: uncloak failed: " + ex.Message);
            }
        }

        private async void OnRootLoaded(object sender, RoutedEventArgs e)
        {
            FitInitialBounds();
            ClientWidth = Bounds.Width;
            ShellWidthChanged?.Invoke(ClientWidth);
            ApplyShellAdaptivity(ClientWidth);
            SetMinimumSize();
            if (Content.XamlRoot is { } root && !ReferenceEquals(root, _scaleRoot))
            {
                _scaleRoot = root;
                root.Changed += (_, _) => SetMinimumSize();
            }
            var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            App.Log($"main window: pos={AppWindow.Position.X},{AppWindow.Position.Y} size={AppWindow.Size.Width}x{AppWindow.Size.Height} work={work.X},{work.Y} {work.Width}x{work.Height} scale={WindowScale():F2} clientDip={ClientWidth:0}");

            if (_splashSequenceStarted)
            {
                return;
            }
            _splashSequenceStarted = true;
            await RunSplashSequenceAsync();
        }

        private void LoadSplashIcon()
        {
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, "Assets", "splash-icon.png");
                if (File.Exists(path))
                {
                    var bitmap = new BitmapImage(new Uri(path));
                    bitmap.ImageOpened += (_, _) =>
                    {
                        _splashIconLoaded.TrySetResult(true);
                        App.Log($"splash: icon decoded +{App.StartupClock.ElapsedMilliseconds}ms");
                    };
                    bitmap.ImageFailed += (_, _) =>
                    {
                        _splashIconLoaded.TrySetResult(false);
                        App.Log("splash: icon decode failed");
                    };
                    SplashIcon.Source = bitmap;
                }
                else
                {
                    App.Log("splash: Assets\\splash-icon.png missing");
                    _splashIconLoaded.TrySetResult(false);
                }
            }
            catch (Exception ex)
            {
                App.Log("splash: icon load failed: " + ex.Message);
                _splashIconLoaded.TrySetResult(false);
            }
        }

        /// <summary>
        /// Deferred startup (splash visible): wait for the first presented splash
        /// frame, build the services + Home page in short chunks (so the ring keeps
        /// animating), hold the splash for a minimum time and until the dashboard's
        /// first live samples are in (bounded), then run the reveal transition.
        /// </summary>
        private async Task RunSplashSequenceAsync()
        {
            try
            {
                // Let the splash icon decode first (bounded), then two Rendering
                // ticks: the first submits the complete splash frame, the second
                // proves it reached the compositor — only then may the UI thread
                // go busy with the heavy startup work (the ProgressRing keeps
                // animating on the compositor while the UI thread works).
                await Task.WhenAny(_splashIconLoaded.Task, Task.Delay(400));
                await WaitForFrameAsync();
                await WaitForFrameAsync();
                App.Log($"splash: first frame rendered +{App.StartupClock.ElapsedMilliseconds}ms");

                InitializeServices();
                App.Log($"splash: services ready +{App.StartupClock.ElapsedMilliseconds}ms");
                await WaitForFrameAsync();

                InitializeHomePage();
                App.Log($"splash: home page ready +{App.StartupClock.ElapsedMilliseconds}ms");
                await WaitForFrameAsync();
                await WaitForFrameAsync();

                var liveDeadline = DateTime.UtcNow.AddMilliseconds(SplashLiveWaitMs);
                var liveReady = false;
                while (true)
                {
                    if (PageHost.Content is HomePage home)
                    {
                        home.RefreshLiveNow();
                        liveReady = home.IsLiveReady;
                    }
                    else
                    {
                        liveReady = true;
                    }

                    // The splash is "visible" from the moment the cloaked window
                    // is uncloaked (OnFirstFrameRendered), not from when the frame
                    // was first rendered off-screen.
                    var visibleMs = _splashPaintedAt == default
                        ? 0
                        : (DateTime.UtcNow - _splashPaintedAt).TotalMilliseconds;
                    if (_splashPaintedAt != default && visibleMs >= SplashMinVisibleMs && (liveReady || DateTime.UtcNow >= liveDeadline))
                    {
                        break;
                    }

                    await Task.Delay(50);
                }

                App.Log($"splash: content ready +{App.StartupClock.ElapsedMilliseconds}ms (live={liveReady}, splashVisible={(_splashPaintedAt == default ? 0 : (DateTime.UtcNow - _splashPaintedAt).TotalMilliseconds):0}ms)");
            }
            catch (Exception ex)
            {
                App.Log("splash: startup sequence FAILED: " + ex);
            }

            StartReveal();
        }

        /// <summary>Heavy shell services (was the body of the old constructor).</summary>
        private void InitializeServices()
        {
            _saveThrottle = new Throttle(_dispatcherQueue, TimeSpan.FromMilliseconds(60), apply => SaveNow(apply));

            // Native hotkey OSD: the listener polls the CCDCHUService OutLog
            // (stock stack alive) and the helper's fan duty feed (under Stash),
            // and drives the pill window. Created lazily here on the UI thread;
            // the OSD window itself is created on first pill display.
            try
            {
                _osdService = new Services.HotkeyOsdService(
                    () => { _osd ??= new OsdWindow(); return _osd; }, () => State);
            }
            catch (Exception ex)
            {
                App.Log("osd service init FAILED: " + ex);
            }

            // Lock keys (Caps / Num / Scroll Lock, Insert): a keyboard hook that
            // reads Windows itself - no OEM service, log or helper involved, so
            // it works the same whether the stock stack runs or is stashed.
            // Same service, same pill window as the Fn-key sources.
            try
            {
                _lockKeys = new Services.LockKeyMonitor();
                _lockKeys.Pressed += (vk, toggled, timing) => _osdService?.ShowLockKey(vk, toggled, timing);
                // Raised only when Windows ended up in another toggle state
                // than the pill announced: the pill is corrected.
                _lockKeys.Settled += (vk, toggled) => _osdService?.ConfirmLockKey(vk, toggled);
                // Insert only (diagnostic line).
                _lockKeys.Released += (vk, toggled) => _osdService?.ConfirmLockKey(vk, toggled);
                // F1 touchpad: the firmware's Ctrl+Win+F24 chord (also under Stash).
                _lockKeys.ChordPressed += () => _osdService?.ShowTrackpadSignal();
                _lockKeys.Start();
            }
            catch (Exception ex)
            {
                App.Log("lock-key monitor init FAILED: " + ex);
            }

            // Fn+F11 airplane: the Intel HID event filter's [08 01] report
            // (HID\INTC816), a passive RawInput sink that also works under
            // Stash. The state comes from Windows' radio state.
            try
            {
                _rawHid = new Services.RawHidMonitor();
                _rawHid.AirplaneReport += () => _osdService?.ShowAirplaneReport();
                _rawHid.Start();
            }
            catch (Exception ex)
            {
                App.Log("raw-hid monitor init FAILED: " + ex);
            }

            // Flexikey engine: load PackagedCocoa's own profile store, subscribe
            // the read-only OutLog watcher (Fn+Backspace clevofnkey^205) and sync
            // the DCHU enable bits. Runs at startup so Fn+Backspace stays in sync
            // even before the Flexikey page is opened; when DCHU is 0/0 the
            // driver is not touched.
            try
            {
                Services.FlexikeyService.Instance.Initialize();
            }
            catch (Exception ex)
            {
                App.Log("flexikey service init FAILED: " + ex);
            }

            // Standalone Fn engine (CLEV-44): helper-owned AcpiBridge notify
            // events arrive on the pipe (log fallback); the dispatcher applies
            // actions + OSD pills only while the helper reports Owned.
            try
            {
                FnEvents = new Services.FnEventClient();
                FnDispatcher = new Services.FnActionDispatcher(this, FnEvents);
                FnEvents.Start();
            }
            catch (Exception ex)
            {
                App.Log("fn event client init FAILED: " + ex);
            }

            // Page transitions: every top-level navigation (forward and back)
            // plays WinUI's built-in page-refresh entrance
            // (EntranceNavigationTransitionInfo, the Windows 11 Settings page
            // transition): the outgoing body fades out over 150 ms, the
            // incoming body waits 150 ms at +140 DIP then slides to 0 over
            // 300 ms. PageShell marks its ContentHost with
            // EntranceNavigationTransitionInfo.IsTargetElement so the title
            // switches immediately instead of sliding with the body.
            PageHost.ContentTransitions = new TransitionCollection
            {
                new NavigationThemeTransition(),
            };

            // The external nav item is titled from the LIVE connection: until a
            // board is actually enumerated/opened it must not claim the last
            // persisted device is connected (OnViaHidConnected sets the real
            // name; OnViaHidDisconnected falls back to the generic title).
            ApplyExternalNavTitle(ExternalKeyboardTitle(null));

            ViaHid = new ViaHidService();
            ViaHid.Connected += OnViaHidConnected;
            ViaHid.Disconnected += OnViaHidDisconnected;
            SyncService = new ViaSyncService(
                ViaHid, _dispatcherQueue, () => _state,
                // The sync service only saves when it mirrors a LIGHTING change
                // (device-side effect/brightness edits, Fn-key EC brightness),
                // so those always re-apply.
                () => SaveNow(applyLighting: true));
            SyncService.DeviceStateMirrored += () => UpdateStatusText();

            // Warm the external keyboard's HID connection at launch so the tray
            // flyout's Keyboards page already has the external board block when
            // it opens the first time (otherwise the first open grew a second
            // time when the connect landed after the initial measure).
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    if (!ViaHid.IsConnected)
                    {
                        await ViaHid.ConnectAsync();
                    }
                }
                catch
                {
                    // No external board present / HID busy: the flyout re-tries
                    // on every open via RefreshDataAsync.
                }
            });

            // The charge watcher must exist before the first page load: setting
            // the nav selection below navigates synchronously and Home reads it.
            StartChargeWatcher();

            StartStatusTimer();
            StartPreviewTimer();

            StateStore.Save(_state);
            _ = System.Threading.Tasks.Task.Run(HelperProcess.EnsureRunning);
            StartMonitorStartupRestore();

            // The scheduled task points at the exe path; after the PackagedCocoa
            // rename (or any move) re-register it so boot keeps working.
            if (_state.RestoreOnBoot)
            {
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        BootTaskService.Create();
                        App.Log("Boot task re-registered for current exe path");
                    }
                    catch (Exception ex)
                    {
                        App.Log("Boot task re-registration failed: " + ex.Message);
                    }
                });
            }
        }

        /// <summary>
        /// Boot-time monitor restore (PowerDisplay's RestoreSettingsOnStartup):
        /// every launch — including the logon "--background" instance created
        /// by the Run-at-startup task — enumerates displays, re-applies the
        /// remembered brightness of each monitor (DDC/CI for external panels,
        /// WMI WmiSetBrightness for the built-in one) and remembers monitors
        /// seen for the first time. Runs off the UI thread.
        /// </summary>
        private void StartMonitorStartupRestore()
        {
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var service = MonitorService.Instance;
                    var memories = new List<MonitorMemory>();
                    bool restore;
                    lock (_state)
                    {
                        service.SeedInternalHardwareId(_state.MonitorInternalHardwareId);
                        restore = _state.MonitorRestoreOnStartup;
                        memories.AddRange(_state.MonitorMemory.Select(m => m.Clone()));
                    }

                    var armed = restore ? service.ArmStartupRestore(memories) : 0;
                    service.RefreshAsync().GetAwaiter().GetResult();
                    App.Log("monitors: startup refresh " + service.Describe());

                    // DDC/CI on external monitors can lag behind boot (the
                    // monitor is still powering up): retry while a remembered
                    // display is present but has not answered yet. Anything
                    // still pending stays armed and is applied by a later
                    // refresh when the display shows up (power-on / hot-plug).
                    var retries = 0;
                    while (armed > 0 && service.PendingRestoreCount > 0
                        && service.HasPendingRestoreForPresentMonitor() && retries < 5)
                    {
                        retries++;
                        Thread.Sleep(retries <= 2 ? 2000 : 4000);
                        service.RefreshAsync().GetAwaiter().GetResult();
                    }

                    if (restore && memories.Count > 0)
                    {
                        App.Log($"monitors: startup restore armed={armed} pending={service.PendingRestoreCount} retries={retries}");
                    }

                    // First sight of a monitor: remember its live levels so the
                    // next boot restores them even if no slider was ever moved.
                    var snap = service.GetSnapshot();
                    var changed = false;
                    lock (_state)
                    {
                        var internalId = service.KnownInternalHardwareId;
                        if (internalId.Length > 0 && !string.Equals(internalId, _state.MonitorInternalHardwareId, StringComparison.OrdinalIgnoreCase))
                        {
                            _state.MonitorInternalHardwareId = internalId;
                            changed = true;
                        }

                        foreach (var monitor in snap.Monitors)
                        {
                            if (_state.MonitorMemory.Any(m => string.Equals(m.Id, monitor.Id, StringComparison.OrdinalIgnoreCase)))
                            {
                                continue;
                            }

                            _state.MonitorMemory.Add(new MonitorMemory
                            {
                                Id = monitor.Id,
                                Name = monitor.Name,
                                Brightness = monitor.HasBrightness ? monitor.Brightness : -1,
                                Contrast = monitor.HasContrast ? monitor.Contrast : -1,
                                Volume = monitor.HasVolume ? monitor.Volume : -1,
                            });
                            changed = true;
                            App.Log($"monitors: remembered new monitor '{monitor.Name}' bright={monitor.Brightness} contrast={monitor.Contrast} volume={monitor.Volume}");
                        }
                    }

                    if (changed)
                    {
                        _dispatcherQueue.TryEnqueue(() => SaveState(applyLighting: false));
                    }
                }
                catch (Exception ex)
                {
                    App.Log("monitors: startup restore failed: " + ex);
                }
            });
        }

        /// <summary>Builds the Home page behind the splash (nav selection navigates synchronously).</summary>
        private void InitializeHomePage()
        {
            Nav.SelectedItem = Nav.MenuItems[0];
        }

        /// <summary>
        /// Two-phase reveal (Fluent motion), sequential so the splash and the
        /// shell are never visible at the same time:
        /// 1) splash fades + scales 1 -> 1.02 over 300 ms on Fluent curveEasyEase
        ///    cubic-bezier(0.33, 0, 0.67, 1); when it finishes the ring stops and
        ///    the splash layer is collapsed;
        /// 2) the shell then fades and rises 24 DIP over 600 ms on the same
        ///    curveEasyEase, so both phases ease in and out gently.
        /// Both storyboards live in MainWindow.xaml.
        /// </summary>
        private void StartReveal()
        {
            if (!_splashActive)
            {
                return;
            }
            _splashActive = false;

            try
            {
                var exit = (Storyboard)RootGrid.Resources["SplashExitStoryboard"];
                exit.Completed -= OnSplashExitCompleted;
                exit.Completed += OnSplashExitCompleted;
                exit.Begin();
                var splashVisible = _splashPaintedAt == default ? 0 : (DateTime.UtcNow - _splashPaintedAt).TotalMilliseconds;
                App.Log($"splash: reveal started +{App.StartupClock.ElapsedMilliseconds}ms (splash visible {splashVisible:0}ms)");
            }
            catch (Exception ex)
            {
                App.Log("splash: reveal animation failed: " + ex);
                FinishReveal();
            }
        }

        private void OnSplashExitCompleted(object? sender, object e)
        {
            // The splash has fully faded out: stop the loading animation and
            // remove the layer before the shell starts appearing.
            SplashRing.IsActive = false;
            SplashHost.Visibility = Visibility.Collapsed;

            // Hand the shell over: interactive, adaptive layout applied, back
            // button visible (greyed via CanGoBack, as in the loaded app).
            Nav.IsEnabled = true;
            Nav.IsHitTestVisible = true;
            AppTitleBar.IsBackButtonVisible = true;
            ApplyShellAdaptivity(ClientWidth);
            Nav.Opacity = 0;
            ShellTranslate.Y = ShellRevealOffset;

            try
            {
                var reveal = (Storyboard)RootGrid.Resources["SplashRevealStoryboard"];
                reveal.Completed -= OnRevealCompleted;
                reveal.Completed += OnRevealCompleted;
                reveal.Begin();
                App.Log($"splash: shell reveal started +{App.StartupClock.ElapsedMilliseconds}ms");
            }
            catch (Exception ex)
            {
                App.Log("splash: reveal animation failed: " + ex);
                FinishReveal();
            }
        }

        private void OnRevealCompleted(object? sender, object e) => FinishReveal();

        private bool _flyoutWarmupScheduled;

        private void FinishReveal()
        {
            SplashRing.IsActive = false;
            SplashHost.Visibility = Visibility.Collapsed;
            Nav.IsEnabled = true;
            Nav.IsHitTestVisible = true;
            AppTitleBar.IsBackButtonVisible = true;
            Nav.Opacity = 1;
            Nav.RenderTransform = null;
            App.Log($"splash: reveal complete +{App.StartupClock.ElapsedMilliseconds}ms");
            ScheduleFlyoutWarmup();
            ScheduleOsdWarmup();
        }

        private bool _osdWarmupScheduled;

        /// <summary>
        /// Pre-warms the OSD surface shortly after the shell is up: creates the
        /// configured material's window, lets the backdrop attach and measures
        /// a sample pill while parked off-screen, so the first key press after
        /// launch does not pay the 150-460 ms window + backdrop cost (the
        /// surface is kept for the app's lifetime after a first pill anyway).
        /// </summary>
        private void ScheduleOsdWarmup()
        {
            if (_osdWarmupScheduled || _osdService is null)
            {
                return;
            }
            _osdWarmupScheduled = true;
            try
            {
                var t = DispatcherQueue.CreateTimer();
                t.Interval = TimeSpan.FromMilliseconds(250);
                t.IsRepeating = false;
                t.Tick += (_, _) =>
                {
                    try
                    {
                        var state = State;
                        if (!state.OsdEnabled)
                        {
                            App.Log("osd: warmup skipped (OSD disabled)");
                            return;
                        }
                        _osd ??= new OsdWindow();
                        _ = _osd.Warm(state.OsdStyle, state.OsdBackdrop, state.OsdPosition, state.OsdAnimation);
                    }
                    catch (Exception ex)
                    {
                        App.Log("osd warmup FAILED: " + ex);
                    }
                };
                t.Start();
            }
            catch (Exception ex)
            {
                App.Log("osd warmup schedule failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Realizes the tray flyout once, shortly after the shell is up, so the
        /// first tray click opens instantly instead of paying the fresh window's
        /// first layout/render pass (previously ~300-400 ms before the slide).
        /// </summary>
        private void ScheduleFlyoutWarmup()
        {
            if (_flyoutWarmupScheduled)
            {
                return;
            }
            _flyoutWarmupScheduled = true;
            try
            {
                var t = DispatcherQueue.CreateTimer();
                t.Interval = TimeSpan.FromMilliseconds(700);
                t.IsRepeating = false;
                t.Tick += (_, _) =>
                {
                    try
                    {
                        _flyout ??= new TrayFlyoutWindow(this);
                        _flyout.WarmUp();
                    }
                    catch (Exception ex)
                    {
                        App.Log("tray flyout warmup FAILED: " + ex);
                    }
                };
                t.Start();
            }
            catch (Exception ex)
            {
                App.Log("tray flyout warmup schedule failed: " + ex.Message);
            }
        }

        /// <summary>One CompositionTarget.Rendering tick (bounded so a missing frame never stalls startup).</summary>
        private static async Task WaitForFrameAsync(int timeoutMs = 250)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRendering(object? sender, object e)
            {
                CompositionTarget.Rendering -= OnRendering;
                tcs.TrySetResult(true);
            }

            CompositionTarget.Rendering += OnRendering;
            using var cts = new CancellationTokenSource();
            var delay = Task.Delay(timeoutMs, cts.Token);
            var winner = await Task.WhenAny(tcs.Task, delay);
            cts.Cancel();
            if (winner != tcs.Task)
            {
                CompositionTarget.Rendering -= OnRendering;
            }
        }

        public KbState State => _state;

        /// <summary>
        /// Charge-state watcher (toasts + shared live battery snapshot for the
        /// dashboard pages). Polls on a 2 s UI timer - Windows has no push event
        /// for charging transitions.
        /// </summary>
        public ChargeNotifier ChargeNotifier { get; private set; } = null!;

        private void StartChargeWatcher()
        {
            ChargeNotifier = new ChargeNotifier(() => _state);
            var timer = _dispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(2);
            timer.Tick += (_, _) => ChargeNotifier.Poll();
            timer.Start();
        }

        /// <summary>
        /// Throttled save: leading edge immediate, single trailing run.
        /// <paramref name="applyLighting"/> only routes lighting UI changes
        /// (see StateStore.Save) — fan/charge/profile/app settings persist
        /// without re-sending the keyboard colour state.
        /// </summary>
        public void SaveState(bool applyLighting = true) => _saveThrottle.Notify(applyLighting);

        public void SaveStateNow() => SaveNow(applyLighting: true);

        private void SaveNow(bool applyLighting)
        {
            StateStore.Save(_state, applyLighting);
            SyncService?.NotifyInternalStateChanged();
        }

        // ---------------------------------------------------------------- adaptive shell

    private void OnWindowSizeChanged(object sender, WindowSizeChangedEventArgs args)
    {
        ClientWidth = args.Size.Width;
        ApplyShellAdaptivity(args.Size.Width);
        ShellWidthChanged?.Invoke(args.Size.Width);
    }

    /// <summary>
    /// Fired on every window resize with the client width (DIP). Pages derive
    /// their adaptive layouts from this — XamlRoot.Changed proved unreliable
    /// for resize notifications in this shell, while Window.SizeChanged drives
    /// the shell states correctly.
    /// </summary>
    public event Action<double>? ShellWidthChanged;

    /// <summary>Last known window client width (DIP); 0 before the first layout.</summary>
    public double ClientWidth { get; private set; }

    /// <summary>
    /// Small shell: the NavView rail collapses entirely (PaneDisplayMode
    /// Minimal — the pane opens as an overlay) and the hamburger moves into
    /// the TitleBar right of the back button, left of the title. Wide shell:
    /// the compact icon rail returns and the TitleBar toggle disappears.
    /// </summary>
    // WinUI design guidance: expand the nav pane once the window is wide
    // enough (learn.microsoft.com NavigationView adaptive behaviour). The
    // Auto display mode only alternates LeftMinimal/LeftCompact — the
    // >=1008 expansion is ours to drive (measured: at 1426 Auto reported
    // LeftCompact, PaneRoot 48px).
    private const double ShellExpandedWidth = 1008;

    private void ApplyShellAdaptivity(double width)
    {
        if (_splashActive)
        {
            // The shell is hidden behind the splash; its adaptive state is
            // applied once in StartReveal.
            return;
        }

        // PaneDisplayMode="Auto" (see MainWindow.xaml) switches natively
        // between LeftCompact (rail + the pane's own toggle) and LeftMinimal
        // (sidebar hidden — hamburger moves into the TitleBar).
        // PaneDisplayMode stays the assigned "Auto"; the RESOLVED mode is
        // Nav.DisplayMode (Minimal/Compact/Open) — measured: PaneDisplayMode
        // reported "Auto" while the framework had already resolved Minimal,
        // so the TitleBar flag must read DisplayMode.
        var resolved = Nav.DisplayMode;
        var minimal = resolved == NavigationViewDisplayMode.Minimal;
        AppTitleBar.IsPaneToggleButtonVisible = minimal;
        // The pane's own toggle belongs to the VISIBLE sidebar states (rail /
        // expanded pane). In Minimal the overlay is opened and closed by the
        // TitleBar hamburger alone — NavView's corner toggle would duplicate
        // it (Windows 11 Settings shows one hamburger in the minimal state).
        Nav.IsPaneToggleButtonVisible = !minimal;

        if (minimal)
        {
            // Crossing into the hidden state forgets the manual choice, so a
            // later wide layout auto-expands again (user-requested behaviour).
            _paneUserOverride = null;
        }
        else
        {
            // Default: expanded only at the guidance width. A manual collapse or
            // expand wins until a Minimal crossing clears it — otherwise every
            // resize re-expanded the pane the user had just collapsed.
            var desired = _paneUserOverride ?? (width >= ShellExpandedWidth);
            if (Nav.IsPaneOpen != desired)
            {
                _syncingPaneOpen = true;
                Nav.IsPaneOpen = desired;
                _syncingPaneOpen = false;
            }
        }

        App.Log($"shell adaptive: width={width:0} mode={resolved} titleHamburger={AppTitleBar.IsPaneToggleButtonVisible} paneOpen={Nav.IsPaneOpen} override={(_paneUserOverride.HasValue ? _paneUserOverride.Value.ToString() : "auto")}");
    }

    /// <summary>
    /// Records the user's manual pane choice. Our own programmatic opens/closes
    /// are ignored (<see cref="_syncingPaneOpen"/>); the Minimal overlay is
    /// opened/closed by the TitleBar hamburger, which is not a collapse
    /// preference (and is reset on the next breakpoint anyway).
    /// </summary>
    private void OnPaneOpenChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (_syncingPaneOpen || _splashActive)
        {
            return;
        }

        // Pre-layout (ClientWidth == 0) the framework may still settle the pane;
        // that is not a user choice.
        if (ClientWidth <= 0 || Nav.DisplayMode == NavigationViewDisplayMode.Minimal)
        {
            return;
        }

        _paneUserOverride = Nav.IsPaneOpen;
        App.Log($"pane manual override: open={Nav.IsPaneOpen} width={ClientWidth:0} mode={Nav.DisplayMode}");
    }

    // ---------------------------------------------------------------- backdrop

    private void SetMinimumSize()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                // 600 lets the smallest mockup size (624 DIP, Mockup_Size 3.png)
                // stay reachable; the previous 640 clamp swallowed it.
                // PreferredMinimum* are PHYSICAL pixels and not DPI-aware, so
                // the DIP minimum must be scaled by the window's DPI (175% ->
                // 1050x875 px) or the clamp shrinks to ~343x286 DIP.
                var scale = WindowScale();
                var w = (int)Math.Round(600 * scale);
                var h = (int)Math.Round(500 * scale);
                if (presenter.PreferredMinimumWidth != w || presenter.PreferredMinimumHeight != h)
                {
                    presenter.PreferredMinimumWidth = w;
                    presenter.PreferredMinimumHeight = h;
                    App.Log($"main window: min size {w}x{h} px ({600}x{500} DIP at scale {scale:F2})");
                }
            }
        }
        catch
        {
            // Preferred minimum size is cosmetic on this build; ignore failures.
        }
    }

    /// <summary>
    /// The WinUI default window (823x500 DIP on this box) can sit partly under
    /// the taskbar on a short work area (1920x1080 @ 175% = 1097x569 DIP).
    /// When the default rect is not fully inside the monitor work area, open at
    /// the wide mockup width (1002 DIP, compact rail) and the available height
    /// instead, centered in the work area.
    /// </summary>
    private void FitInitialBounds()
    {
        try
        {
            var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var pos = AppWindow.Position;
            var size = AppWindow.Size;
            var scale = WindowScale();
            var margin = (int)Math.Round(16 * scale);
            var maxW = Math.Max(600, (int)Math.Floor((work.Width - 2 * margin) / scale));
            var maxH = Math.Max(500, (int)Math.Floor((work.Height - 2 * margin) / scale));
            // Fit when the default rect falls outside the work area (WinUI's
            // cascade offset put it 55 px under the taskbar on one launch) or
            // when the work area cannot hold the preferred 1002x760 DIP window
            // at all (this 1097x569 DIP desktop).
            var measured = size.Width > 0 && size.Height > 0;
            var outside = measured && (pos.X < work.X || pos.Y < work.Y
                || pos.X + size.Width > work.X + work.Width
                || pos.Y + size.Height > work.Y + work.Height);
            var cramped = maxW < 1002 || maxH < 760;
            if (measured && !outside && !cramped)
            {
                return;
            }
            if (!measured && !cramped)
            {
                return; // not measured yet; the Loaded pass decides
            }

            var w = (int)Math.Round(Math.Min(1002, maxW) * scale);
            var h = (int)Math.Round(Math.Min(760, maxH) * scale);
            var x = work.X + (work.Width - w) / 2;
            var y = work.Y + (work.Height - h) / 2;
            if (measured && pos.X == x && pos.Y == y && size.Width == w && size.Height == h)
            {
                return;
            }
            AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
            App.Log($"main window: default {size.Width}x{size.Height} at {pos.X},{pos.Y} (outside={outside} cramped={cramped}, work {work.X},{work.Y} {work.Width}x{work.Height}); fitted to {w}x{h} at {x},{y} (scale {scale:F2})");
        }
        catch (Exception ex)
        {
            App.Log("main window: initial fit failed: " + ex.Message);
        }
    }

    /// <summary>Monitor scale for this window (1.75 at 175%): DPI from the HWND, XamlRoot as fallback.</summary>
    private double WindowScale()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var dpi = GetDpiForWindow(hwnd);
            if (dpi > 0)
            {
                return dpi / 96.0;
            }
        }
        catch
        {
            // Fall through to the XamlRoot scale.
        }
        return Content?.XamlRoot?.RasterizationScale ?? 1.0;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

        /// <summary>Applies the persisted window backdrop (Mica / Mica Alt / Acrylic / None).</summary>
        public void ApplyBackdrop()
        {
            try
            {
                this.SystemBackdrop = _state.Backdrop switch
                {
                    "micaalt" => new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt },
                    "acrylic" => new DesktopAcrylicBackdrop(),
                    "none" => null,
                    _ => new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base },
                };
            }
            catch
            {
                // A missing backdrop must never take the app down.
                this.SystemBackdrop = null;
            }
        }

        // ---------------------------------------------------------------- tray

        private void CreateTray()
        {
            _tray = new TrayIcon();
            _tray.LeftClickRequested += ToggleTrayFlyout;
            _tray.RightClickRequested += ShowTrayContextMenu;
            _tray.Create();
        }

        /// <summary>The tray icon handle holder (flyout reads the icon's screen
        /// rect from here to anchor itself — batch item 3).</summary>
        internal TrayIcon? TrayIconService => _tray;

        public void ShowFromTray()
        {
            // The flyout is topmost; opening the main window must dismiss it.
            _flyout?.Hide();
            _trayMenu?.Hide();
            this.AppWindow.Show();
            this.Activate();
        }

        /// <summary>Numpad Fn+/ (Arg001 131): open the main window, or hide it
        /// back to the tray when it is already showing.</summary>
        public void ToggleFromTray()
        {
            if (this.AppWindow.IsVisible)
            {
                _flyout?.Hide();
                _trayMenu?.Hide();
                this.AppWindow.Hide();
            }
            else
            {
                ShowFromTray();
            }
        }

        /// <summary>Re-applies the tray layout after the customization dialog
        /// changed page enablement, section order or control visibility.</summary>
        public void RefreshTrayLayout()
        {
            try
            {
                _flyout?.ReloadLayout();
            }
            catch (Exception ex)
            {
                App.Log("tray layout refresh FAILED: " + ex.Message);
            }
        }

        /// <summary>Re-reads shared state into the cached page after the tray
        /// flyout changed a profile, fan mode, charge mode or OSD setting.</summary>
        public void SyncPageState()
        {
            switch (PageHost.Content)
            {
                case HomePage home:
                    home.RefreshFromState();
                    break;
                case BatteryPage battery:
                    battery.RefreshFromState();
                    break;
            }

            UpdateStatusText();
        }

        /// <summary>
        /// Settings → On-screen display → Preview: ONE sample pill (the OSD's
        /// only display mode), alternating lit/dim underline states per click
        /// so both states are demoable with the current style/position/backdrop.
        /// </summary>
        public void OsdPreviewSample()
        {
            try
            {
                _osd ??= new OsdWindow();
                _osdPreviewOn = !_osdPreviewOn;
                var pill = _osdPreviewOn
                    ? new OsdWindow.Pill("preview_on", "\uEC4A", "Fan Maximum", "Fan Max", true)
                    : new OsdWindow.Pill("preview_off", "\uE706", "Backlight Off", "Backlight", false);
                _osd.ShowPill(pill, State.OsdStyle, State.OsdBackdrop, State.OsdPosition, State.OsdAnimation);
                App.Log($"osd preview shown (style={State.OsdStyle} pos={State.OsdPosition} backdrop={State.OsdBackdrop} anim={State.OsdAnimation} accent={pill.Accent})");
            }
            catch (Exception ex)
            {
                App.Log("osd preview FAILED: " + ex);
            }
        }

        /// <summary>
        /// The OSD on/off switch (Settings page or tray flyout) answers with
        /// its own "OSD On" / "OSD Off" pill.
        /// </summary>
        public void OsdMasterToggled(bool on)
        {
            try
            {
                _osdService?.ShowMasterState(on);
            }
            catch (Exception ex)
            {
                App.Log("osd master pill FAILED: " + ex);
            }
        }

        private bool _osdPreviewOn;

        /// <summary>Shows or hides the tray flyout (tray icon left click).</summary>
        private void ToggleTrayFlyout()
        {
            try
            {
                // TrayIcon already collapses a double-click into one toggle
                // (it swallows the DBLCLK/UP pair of the second click); this is
                // only a safety net against a duplicate UP.
                var now = DateTime.UtcNow;
                if ((now - _lastTrayLeftClickUtc).TotalMilliseconds < 150)
                {
                    return;
                }
                _lastTrayLeftClickUtc = now;

                _flyout ??= new TrayFlyoutWindow(this);
                _flyout.ClearTrayClickPending();
                _trayMenu?.Hide();
                if (_flyout.IsOpen)
                {
                    _flyout.Hide();
                }
                else if (!_flyout.IsClosing)
                {
                    // While the close slide is still running (e.g. the
                    // deactivation close started on mouse-down of this very
                    // click) let it finish instead of flickering back open.
                    _flyout.ShowAtTray();
                }
            }
            catch (Exception ex)
            {
                // A flyout failure must never take the shell down.
                App.Log("tray flyout toggle FAILED: " + ex);
            }
        }

        /// <summary>
        /// Tray icon RIGHT click opens a real WinUI <see cref="MenuFlyout"/> at
        /// the cursor: the user's mockup (power profiles, OSD, Helper actions,
        /// Run at startup, Open, Close) at the Windows 11 taskbar context-menu
        /// metrics. A MenuFlyout needs a *visible* XamlRoot owner (a hidden
        /// main window renders nothing), so a tiny transparent
        /// <see cref="TrayMenuHost"/> is shown at the cursor purely as the
        /// anchor, then hidden when the menu closes.
        /// </summary>
        private async void ShowTrayContextMenu(int x, int y)
        {
            try
            {
                // Right-clicking the tray icon while its menu is open toggles
                // it closed (the click-outside hook leaves tray-icon presses to
                // this callback).
                if (_trayMenuOpen)
                {
                    _trayMenu?.Hide();
                    return;
                }

                _flyout?.Hide();
                EnsureTrayMenuHost();
                var menu = _trayMenu!;
                var host = _menuHost!;

                var anchor = await host.ShowAtAsync(x, y);
                // The host must stay the foreground window while the popup is
                // open: the flyout's acrylic backdrop only renders for the
                // active window (otherwise the popup falls back to the solid
                // #2C2C2C fill) and an inactive host never sees the outside
                // click that light-dismisses the menu. Re-assert after ShowAt
                // in case the popup grabbed foreground while opening.
                host.EnsureForeground();
                menu.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
                {
                    Position = new Windows.Foundation.Point(-TrayMenuHost.HostOffset, -TrayMenuHost.HostOffset),
                });
                host.EnsureForeground();
                _trayMenuOpen = true;
                App.Log($"tray menu: shown at {x},{y}");
            }
            catch (Exception ex)
            {
                // A context-menu failure must never take the shell down.
                _trayMenuOpen = false;
                _menuHost?.HideHost();
                App.Log("tray context menu FAILED: " + ex);
            }
        }

        private MenuFlyout? _trayMenu;
        private TrayMenuHost? _menuHost;
        private bool _trayMenuOpen;

        private void EnsureTrayMenuHost()
        {
            _trayMenu ??= BuildTrayMenu();
            if (_menuHost is null)
            {
                var host = new TrayMenuHost();
                host.DismissRequested = () => _trayMenu?.Hide();
                host.IsOwnTrayIcon = (px, py) =>
                    _tray is { } tray
                    && tray.TryGetScreenRect(out var left, out var top, out var right, out var bottom)
                    && px >= left && px < right && py >= top && py < bottom;
                _menuHost = host;
            }
        }

        private ToggleMenuFlyoutItem? _trayOsdItem;
        private ToggleMenuFlyoutItem? _trayStartupItem;
        private MenuFlyoutItem? _trayStartHelperItem;
        private MenuFlyoutItem? _trayTerminateHelperItem;
        private readonly List<(int Profile, ToggleMenuFlyoutItem Item)> _trayProfileItems = new();

        private static Style TrayStyle(string key) => (Style)Application.Current.Resources[key];

        private static FontIcon TrayMenuIcon(string glyph) => new()
        {
            Glyph = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 16,
        };

        private static MenuFlyoutSeparator TrayMenuSeparator() => new()
        {
            Style = TrayStyle("TrayMenuSeparatorStyle"),
        };

        private static MenuFlyoutItem TrayMenuAction(
            string text,
            string glyph,
            Action onClick)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Icon = TrayMenuIcon(glyph),
                Style = TrayStyle("TrayMenuItemStyle"),
            };
            item.Click += (_, _) => onClick();
            return item;
        }

        /// <summary>
        /// Tray right-click menu (built once, re-synced from live state on
        /// every open). Order/icons/checks follow the user's mockup; metrics
        /// match the Windows 11 taskbar right-click menu (28px rows, 16px
        /// icons at 16px, labels at 44px, 7px separators, 8px radius,
        /// content-driven width; toggles show the check in the icon slot).
        /// </summary>
        private MenuFlyout BuildTrayMenu()
        {
            var menu = new MenuFlyout
            {
                MenuFlyoutPresenterStyle = TrayStyle("TrayMenuPresenterStyle"),
                SystemBackdrop = new AlwaysActiveAcrylicBackdrop("tray menu"),
            };

            // Power profiles: Balanced = 3, Turbo = 2, Battery = 1, Quiet = 0.
            _trayProfileItems.Clear();
            foreach (var (profile, label, glyph) in new[]
                     {
                         (3, "Balanced", "\uEC49"),
                         (2, "Turbo", "\uEC4A"),
                         (1, "Battery", "\uF432"),
                         (0, "Quiet", "\uE708"),
                     })
            {
                var item = new ToggleMenuFlyoutItem
                {
                    Text = label,
                    Icon = TrayMenuIcon(glyph),
                    Style = TrayStyle("TrayToggleItemStyle"),
                    Tag = profile,
                };
                item.Click += TrayProfile_Click;
                _trayProfileItems.Add((profile, item));
                menu.Items.Add(item);
            }

            menu.Items.Add(TrayMenuSeparator());

            _trayOsdItem = new ToggleMenuFlyoutItem
            {
                Text = "OSD",
                Icon = TrayMenuIcon("\uE706"),
                Style = TrayStyle("TrayToggleItemStyle"),
            };
            _trayOsdItem.Click += TrayOsd_Click;
            menu.Items.Add(_trayOsdItem);

            menu.Items.Add(TrayMenuSeparator());

            var helperMenu = new MenuFlyoutSubItem
            {
                Text = "Helper actions",
                Icon = TrayMenuIcon("\uE713"),
                Style = TrayStyle("TraySubItemStyle"),
            };
            _trayStartHelperItem = TrayMenuAction(
                "Start", "\uE768", () => _ = System.Threading.Tasks.Task.Run(HelperProcess.EnsureRunning));
            var restartItem = TrayMenuAction(
                "Restart", "\uE72C", () => _ = System.Threading.Tasks.Task.Run(HelperProcess.Restart));
            _trayTerminateHelperItem = TrayMenuAction(
                "Terminate", "\uE711", () => _ = System.Threading.Tasks.Task.Run(HelperProcess.Stop));
            helperMenu.Items.Add(_trayStartHelperItem);
            helperMenu.Items.Add(restartItem);
            helperMenu.Items.Add(_trayTerminateHelperItem);
            menu.Items.Add(helperMenu);

            menu.Items.Add(TrayMenuSeparator());

            // Unchecked shows the PowerButton glyph; checked overrides it with
            // the check glyph in the same slot (TrayToggleItemTemplate).
            _trayStartupItem = new ToggleMenuFlyoutItem
            {
                Text = "Run at startup",
                Icon = TrayMenuIcon("\uE7E8"),
                Style = TrayStyle("TrayToggleItemStyle"),
            };
            // ToggleMenuFlyoutItem flips IsChecked before Click fires.
            _trayStartupItem.Click += (_, _) => SetRunAtStartup(_trayStartupItem.IsChecked);
            menu.Items.Add(_trayStartupItem);

            menu.Items.Add(TrayMenuAction("Open PackagedCocoa", "\uE8A7", ShowFromTray));
            menu.Items.Add(TrayMenuAction("Close", "\uE711", () => ExitApplication(stopHelper: true)));

            // Checks + helper-dependent enablement are re-read on every open.
            menu.Opening += (_, _) => SyncTrayMenuState();

            // The host window exists only to own the popup; hide it with the menu.
            menu.Closed += (_, _) =>
            {
                _trayMenuOpen = false;
                _menuHost?.HideHost();
            };

            return menu;
        }

        /// <summary>Re-reads live state into the tray right-click menu.</summary>
        private void SyncTrayMenuState()
        {
            foreach (var (profile, item) in _trayProfileItems)
            {
                item.IsChecked = profile == State.PowerProfile;
            }

            if (_trayOsdItem is not null)
            {
                _trayOsdItem.IsChecked = State.OsdEnabled;
            }

            if (_trayStartupItem is not null)
            {
                _trayStartupItem.IsChecked = State.RestoreOnBoot;
            }

            var helperRunning = HelperProcess.IsRunning(out _);
            if (_trayStartHelperItem is not null)
            {
                _trayStartHelperItem.IsEnabled = !helperRunning;
            }

            if (_trayTerminateHelperItem is not null)
            {
                _trayTerminateHelperItem.IsEnabled = helperRunning;
            }
        }

        /// <summary>
        /// Power profile row in the tray right-click menu. ToggleMenuFlyoutItem
        /// flips its own IsChecked before Click fires, so SyncTrayMenuState
        /// re-asserts the single selected profile afterwards (and when the
        /// Battery confirmation is cancelled).
        /// </summary>
        private async void TrayProfile_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleMenuFlyoutItem item || item.Tag is not int profile)
            {
                return;
            }

            var (applied, dgpuAction) = await HardwareActions.ApplyProfileAsync(State, profile, ConfirmTrayPowerSavingAsync);
            if (!applied)
            {
                SyncTrayMenuState();
                return;
            }

            SaveState(applyLighting: false);
            HardwareBridge.SendProfile(profile, dgpuAction);
            SyncPageState();
            SyncTrayMenuState();
        }

        /// <summary>OSD row in the tray right-click menu (same contract as the Settings switch).</summary>
        private void TrayOsd_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleMenuFlyoutItem item)
            {
                return;
            }

            State.OsdEnabled = item.IsChecked;
            SaveState(applyLighting: false);
            SyncPageState();
            // The OSD answers with its own "OSD On" / "OSD Off" pill.
            OsdMasterToggled(State.OsdEnabled);
        }

        /// <summary>
        /// Battery-mode confirmation for the tray right-click menu (Home's
        /// "Switch to Power Saving mode?" dialog). A ContentDialog needs a
        /// visible XamlRoot, so the main window is shown first when the app is
        /// sitting in the tray.
        /// </summary>
        private async Task<(bool Confirmed, bool DontAsk)?> ConfirmTrayPowerSavingAsync()
        {
            if (!AppWindow.IsVisible)
            {
                ShowFromTray();
            }

            if (Content?.XamlRoot is not { } root)
            {
                return null;
            }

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
                XamlRoot = root,
            };
            var result = await dialog.ShowAsync();
            return result == ContentDialogResult.Primary
                ? (true, checkBox.IsChecked == true)
                : null;
        }

        /// <summary>
        /// Shared "Run at startup" toggle (flyout "..." menu + tray
        /// right-click context menu): persists the flag, applies the scheduled
        /// task, reverts on failure. Both menus re-render from the flag.
        /// </summary>
        public void SetRunAtStartup(bool wanted)
        {
            State.RestoreOnBoot = wanted;
            SaveState(applyLighting: false);
            if (_trayStartupItem is not null)
            {
                _trayStartupItem.IsChecked = wanted;
            }

            _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        return wanted ? BootTaskService.Create() : BootTaskService.Delete();
                    }
                    catch
                    {
                        return false;
                    }
                })
                .ContinueWith(t =>
                {
                    if (!t.Result)
                    {
                        _dispatcherQueue.TryEnqueue(() =>
                        {
                            // UAC denied or the schtasks op failed: revert.
                            State.RestoreOnBoot = !wanted;
                            StateStore.Save(State, applyLighting: false);
                            if (_trayStartupItem is not null)
                            {
                                _trayStartupItem.IsChecked = !wanted;
                            }
                            App.Log("Run-at-startup toggle failed; reverted");
                        });
                    }
                });
        }

        /// <summary>
        /// Full shutdown. <paramref name="stopHelper"/> also terminates the helper:
        /// it writes Command=exit immediately, so the helper self-terminates on its
        /// next poll even if the GUI exits first; Stop's kill fallback runs on a
        /// worker in case the process is wedged.
        /// </summary>
        public void ExitApplication(bool stopHelper)
        {
            _reallyExiting = true;
            _flyout?.Close();
            if (stopHelper)
            {
                System.Threading.Tasks.Task.Run(HelperProcess.Stop);
            }
            Close();
        }

        // ---------------------------------------------------------------- close behavior

        private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            // Batch 4 item 11 (measured: a real window close EXITED the GUI
            // process, killing the tray with it, while the helper survived).
            // Closing the main window must only close the window: while the
            // tray is alive the request is cancelled and the window hides —
            // the same contract as "minimise to tray". The helper and tray
            // keep running; the app is reopened from the tray.
            if (!_reallyExiting && _tray is { Ready: true })
            {
                args.Cancel = true;
                sender.Hide();
            }
        }

        private void OnWindowClosed()
        {
            HelperProcess.StatusChanged -= OnHelperStatusChanged;
            _statusTimer?.Stop();
            _previewTimer?.Stop();
            _tray?.Dispose();
            _osdService?.Dispose();
            FnEvents?.Dispose();
            _lockKeys?.Dispose();
            _rawHid?.Dispose();
            SyncService?.Dispose();
            ViaHid?.Dispose();
            _flyout?.Close();
            _menuHost?.Close();
            _osd?.CloseAll();

            // Batch 4 item 11: the helper teardown coupling is REMOVED. This
            // handler only runs on a real exit now (tray Exit, or the
            // tray-not-ready fallback) — and an explicit tray "Exit" already
            // stops the helper itself via ExitApplication(stopHelper: true).
        }

        // ---------------------------------------------------------------- navigation

        private static int PageIndex(string tag) => tag switch
        {
            "home" => 0,
            "effects" => 1,
            "battery" => 2,
            "flexikey" => 3,
            "fnkey" => 4,
            "external" => 5,
            "settings" => 6,
            _ => 0,
        };

        private static Type PageType(string tag) => tag switch
        {
            "home" => typeof(HomePage),
            "external" => typeof(ExternalPage),
            "battery" => typeof(BatteryPage),
            "flexikey" => typeof(FlexikeyPage),
            "fnkey" => typeof(FnKeyPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(EffectsPage),
        };

        /// <summary>Title for the external keyboard tab and page: the connected
        /// board's name (VIA KB mockups: "Essential75", "Aula F75", ...), or
        /// "Built-in &amp; &lt;board&gt;" while Sync keyboards is on because the
        /// two boards then act as one combined keyboard. Falls back to
        /// "VIA Keyboard" when nothing sensible is reported.</summary>
        public string ExternalKeyboardTitle(string? deviceName)
        {
            var clean = string.IsNullOrWhiteSpace(deviceName)
                ? null
                : deviceName.Split(" (")[0].Trim();
            if (string.IsNullOrWhiteSpace(clean) || clean == "Keyboard")
            {
                return "VIA Keyboard";
            }
            return State.ExternalSync ? $"Built-in & {clean}" : clean;
        }

        /// <summary>The nav pane is 196 px wide, so a long combined title is
        /// ellipsized in place and the full name stays available on hover.</summary>
        private void ApplyExternalNavTitle(string title)
        {
            ExternalNavItem.Content = new TextBlock
            {
                Text = title,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            ToolTipService.SetToolTip(ExternalNavItem, title);
        }

        /// <summary>Sets the external-device nav item (and the External page
        /// title when it is the open page) and returns the applied title.</summary>
        public string SetExternalNavTitle(string? deviceName)
        {
            var title = ExternalKeyboardTitle(deviceName);
            ApplyExternalNavTitle(title);
            if (_currentPage == "external" && PageHost.Content is Page page && page.Content is Controls.PageShell shell)
            {
                shell.Title = title;
            }
            return title;
        }

        /// <summary>Re-applies the combined "Built-in &amp; ..." title after the
        /// Sync keyboards switch changes (flyout or External page).</summary>
        public void RefreshExternalNavTitle() =>
            SetExternalNavTitle(ViaHid is { IsConnected: true } ? State.ExternalDeviceName : null);

        /// <summary>Live VIA connection came up (startup, replug, manual
        /// refresh): title the nav item with the board's actual name.</summary>
        private void OnViaHidConnected()
        {
            var name = ViaHid.DeviceSummary.Split(" (")[0];
            if (string.IsNullOrWhiteSpace(name))
            {
                name = "VIA Keyboard";
            }

            _dispatcherQueue.TryEnqueue(() =>
            {
                State.ExternalDeviceName = name;
                SaveState(applyLighting: false);
                SetExternalNavTitle(name);
            });
        }

        /// <summary>Live VIA connection dropped (unplug / dead handle): the nav
        /// item falls back to the generic title instead of the last board.</summary>
        private void OnViaHidDisconnected()
        {
            _dispatcherQueue.TryEnqueue(() => SetExternalNavTitle(null));
        }

        /// <summary>Programmatic navigation from pages (dashboard cross-links).</summary>
        public void NavigateTo(string tag) => NavigateToPage(tag, backward: false);

        private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string tag)
            {
                return;
            }

            if (tag == _currentPage)
            {
                return; // initial selection echo or re-click
            }

            NavigateToPage(tag, backward: PageIndex(tag) < PageIndex(_currentPage));

            if (tag == "settings")
            {
                SpinGear();
            }
        }

        /// <summary>
        /// Top-level page change. Forward and backward moves play the same
        /// built-in WinUI page-refresh entrance (EntranceNavigationTransitionInfo,
        /// the Windows 11 Settings page transition): the outgoing body fades out
        /// over 150 ms while the title switches immediately, then the incoming
        /// body slides from +140 DIP to 0 over 300 ms. PageShell marks its
        /// ContentHost as the entrance target element, so the outgoing page's
        /// title is hidden the instant navigation starts (otherwise it would
        /// linger for the 150 ms exit fade behind the new title).
        /// </summary>
        private void NavigateToPage(string tag, bool backward)
        {
            if (tag == _currentPage)
            {
                return;
            }
            App.Log($"nav: {tag} (backward={backward})");

            if (backward)
            {
                // Returning to a shallower page: drop history entries above it.
                var index = _navHistory.LastIndexOf(tag);
                if (index >= 0)
                {
                    _navHistory.RemoveRange(index, _navHistory.Count - index);
                }
                else if (_navHistory.Count > 0)
                {
                    _navHistory.RemoveAt(_navHistory.Count - 1);
                }
            }
            else
            {
                if (_currentPage.Length > 0)
                {
                    _navHistory.Add(_currentPage);
                }
            }

            _currentPage = tag;

            // The Frame journal is never used for state (it retained every visited
            // page - visible memory growth); history lives in _navHistory instead.
            try
            {
                if (PageHost.Content is Page leaving && leaving.Content is Controls.PageShell leavingShell)
                {
                    leavingShell.SetTitleVisible(false);
                }

                PageHost.Navigate(PageType(tag), this, new EntranceNavigationTransitionInfo());

                if (backward)
                {
                    PageHost.BackStack.Clear();
                }

                if (PageHost.Content is Page arrived && arrived.Content is Controls.PageShell arrivedShell)
                {
                    arrivedShell.SetTitleVisible(true);
                }
            }
            catch (Exception ex)
            {
                if (PageHost.Content is Page stillThere && stillThere.Content is Controls.PageShell stillShell)
                {
                    stillShell.SetTitleVisible(true);
                }
                var scan = ex;
                var depth = 0;
                while (scan is not null && depth < 8)
                {
                    App.Log($"NAV FAILED[{depth}] hresult=0x{scan.HResult:X8} {scan.GetType().Name}: {scan.Message}");
                    scan = scan.InnerException;
                    depth++;
                }
            }

            Nav.IsBackEnabled = _navHistory.Count > 0;
            RaiseCanGoBackChanged();

            // Cached pages keep their scroll offset; every top-level navigation
            // starts at the top (the page's PageShell owns its ScrollViewer).
            if (PageHost.Content is Page page && page.Content is Controls.PageShell shell)
            {
                shell.ScrollToTop();
            }

            // Keep the sidebar selection in sync after back-button navigation.
            var item = FindNavItem(tag);
            if (item is not null && !ReferenceEquals(Nav.SelectedItem, item))
            {
                Nav.SelectedItem = item; // handler no-ops: tag == _currentPage already
            }
        }

        private NavigationViewItem? FindNavItem(string tag)
        {
            return Nav.MenuItems.OfType<NavigationViewItem>()
                .Concat(Nav.FooterMenuItems.OfType<NavigationViewItem>())
                .FirstOrDefault(i => i.Tag as string == tag);
        }

        // ---------------------------------------------------------------- back
        // The back affordance lives in the title bar (WinUI-Gallery pattern).
        // IsBackButtonVisible binds to this property, not PageHost.CanGoBack:
        // the Frame journal is deliberately cleared on every navigate (below),
        // so the frame's own CanGoBack is permanently false — _navHistory IS
        // the app's real back state, and the title bar mirrors it.

        /// <summary>INPC source for the TitleBar back-button visibility.</summary>
        public bool CanGoBack => _navHistory.Count > 0;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void RaiseCanGoBackChanged()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanGoBack)));
        }

        // Title bar back button (WinUI-Gallery TitleBar.BackRequested pattern).
        private void TitleBar_BackRequested(TitleBar sender, object args)
        {
            GoBack();
        }

        // Title bar hamburger (WinUI-Gallery TitleBarWindow.xaml.cs pattern:
        // PaneToggleRequested flips the NavigationView pane). At the smallest
        // window size the NavView rail is gone (Minimal) and this opens the
        // overlay pane instead.
        private void TitleBar_PaneToggleRequested(TitleBar sender, object args)
        {
            Nav.IsPaneOpen = !Nav.IsPaneOpen;
        }

        // Mouse back button (WinUI-Gallery RootGrid_PointerPressed pattern).
        private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var props = e.GetCurrentPoint(null).Properties;
            if (props.IsXButton1Pressed && GoBack())
            {
                e.Handled = true;
            }
        }

        /// <summary>
        /// Alt+Left back navigation via raw key handling. A XAML
        /// KeyboardAccelerator made WinUI surface its chord as a floating
        /// tooltip over the whole NavView (batch 4 item 8) — a plain KeyDown
        /// handler keeps the shortcut without any tooltip machinery. Alt is
        /// tracked explicitly (CorePhysicalKeyStatus's modifier field names
        /// are ambiguous; this is deterministic).
        /// </summary>
        private bool _altHeld;

        private void OnContentKeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (args.Key == Windows.System.VirtualKey.Menu)
            {
                _altHeld = true;
                return;
            }

            if (_altHeld && args.Key == Windows.System.VirtualKey.Left && GoBack())
            {
                args.Handled = true;
            }
        }

        private void OnContentKeyUp(object sender, KeyRoutedEventArgs args)
        {
            if (args.Key == Windows.System.VirtualKey.Menu)
            {
                _altHeld = false;
            }
        }

        private bool GoBack()
        {
            if (_navHistory.Count == 0 || PageHost.Content is null)
            {
                return false;
            }

            NavigateToPage(_navHistory[^1], backward: true);
            return true;
        }

        private void SpinGear()
        {
            try
            {
                var storyboard = new Storyboard();
                var animation = new DoubleAnimation
                {
                    To = GearRotate.Angle + 360,
                    Duration = new Duration(TimeSpan.FromMilliseconds(700)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(animation, GearRotate);
                Storyboard.SetTargetProperty(animation, "Angle");
                storyboard.Children.Add(animation);
                storyboard.Begin();
            }
            catch
            {
                // The spin is decorative; never let it break navigation.
            }
        }

        // ---------------------------------------------------------------- realtime preview

        private void StartPreviewTimer()
        {
            _previewTimer = _dispatcherQueue.CreateTimer();
            _previewTimer.Interval = TimeSpan.FromMilliseconds(33);
            _previewTimer.Tick += (_, _) => PushPreviewState(false);
            _previewTimer.Start();
        }

        /// <summary>
        /// Pushes the current preview state to the Effects page. When
        /// <paramref name="localOnly"/> is set (a GUI-side change), the shared state
        /// is used directly so the preview reacts with zero lag; otherwise the
        /// helper's runtime feed wins when it is fresh.
        /// </summary>
        public void UpdatePreviewState(bool localOnly)
        {
            // Only the Built-in page hosts this preview. Skip the runtime.ini
            // read (and all per-frame work) entirely when it is not the visible
            // page — the 33 ms timer used to hit the disk even on Home/Power/etc.
            if (PageHost.Content is not EffectsPage page)
            {
                return;
            }

            var lit = _state.Mode != "off";
            var percent = (int)Math.Round(_state.Brightness * 100.0 / 255.0);
            var glow = _state.Color;

            if (!localOnly)
            {
                (glow, percent, lit) = ReadRuntimePreview(glow, percent, lit);
            }

            page.UpdatePreviewState(glow, percent, lit);
        }

        // Last values the helper actually pushed; static sync sources only rewrite
        // runtime.ini when the colour changes, so the tick goes stale on idle.
        private (Color Glow, int Percent, bool Lit)? _lastRuntimeState;

        /// <summary>One runtime-feed sample (the helper's actual current output).</summary>
        public readonly record struct RuntimeSnapshot(
            Color Color, int Brightness, int Level, int EcBrightness, bool Fresh);

        // Last runtime snapshot; static sync modes only rewrite the feed when the
        // colour changes, so consumers keep the cached look while the helper runs.
        private static RuntimeSnapshot? _lastSnapshot;

        // Cached raw parse of runtime.ini, keyed on the file's write stamp + length.
        // Both the 30 fps preview and the 20 ms sync tick read this file, so without
        // the cache they re-read + re-split it dozens of times a second even while
        // the helper is idle (static colour). Nullable so each caller keeps its own
        // historical defaults.
        private static DateTime _rtStamp;
        private static long _rtLen = -1;
        private static bool _rtLoaded;
        private static string? _rtColour;
        private static int? _rtBrightness;
        private static int? _rtLevel;
        private static int? _rtEc;
        private static int? _rtEnabled;
        private static long? _rtTick;

        private static void RefreshRuntimeFile()
        {
            var path = Path.Combine(StateStore.Directory, "runtime.ini");
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    _rtLoaded = false;
                    _rtStamp = default;
                    _rtLen = -1;
                    return;
                }

                var stamp = info.LastWriteTimeUtc;
                var len = info.Length;
                if (_rtLoaded && stamp == _rtStamp && len == _rtLen)
                {
                    return; // unchanged since the last parse
                }

                var text = File.ReadAllText(path);
                string? colour = null;
                int? brightness = null;
                int? level = null;
                int? ec = null;
                int? enabled = null;
                long? tick = null;

                foreach (var rawLine in text.Split('\n'))
                {
                    var line = rawLine.Trim();
                    var eq = line.IndexOf('=');
                    if (eq <= 0)
                    {
                        continue;
                    }

                    var key = line[..eq].Trim();
                    var value = line[(eq + 1)..].Trim();
                    switch (key)
                    {
                        case "Color": colour = value; break;
                        case "Brightness" when int.TryParse(value, out var b): brightness = b; break;
                        case "Level" when int.TryParse(value, out var l): level = l; break;
                        case "EcBrightness" when int.TryParse(value, out var e): ec = e; break;
                        case "Enabled" when int.TryParse(value, out var en): enabled = en; break;
                        case "Tick" when long.TryParse(value, out var t): tick = t; break;
                    }
                }

                _rtColour = colour;
                _rtBrightness = brightness;
                _rtLevel = level;
                _rtEc = ec;
                _rtEnabled = enabled;
                _rtTick = tick;
                _rtStamp = stamp;
                _rtLen = len;
                _rtLoaded = true;
            }
            catch
            {
                _rtLoaded = false;
            }
        }

        /// <summary>
        /// The helper's actual current output (runtime feed): colour, brightness,
        /// music level, device-side EC brightness and freshness. While the helper
        /// is alive but idle the cached look is reported as fresh (static sync
        /// sources rewrite the feed only when their colour changes). Used by the
        /// preview and by the external-keyboard sync service (base-state target +
        /// music streaming + built-in Fn brightness mirroring).
        /// </summary>
        public static RuntimeSnapshot ReadRuntimeSnapshot()
        {
            RefreshRuntimeFile();

            if (_rtLoaded && _rtTick is { } tick && tick >= 0 && Environment.TickCount64 - tick < 3000)
            {
                var glow = StateStore.ParseColorSafe(_rtColour ?? "") ?? StateStore.FromRgb(0, 0, 0);
                var snapshot = new RuntimeSnapshot(glow, _rtBrightness ?? 255, _rtLevel ?? 255, _rtEc ?? -1, true);
                _lastSnapshot = snapshot;
                return snapshot;
            }

            // Helper alive but idle: its last applied look is still the truth.
            if (_lastSnapshot is { } cached && HelperProcess.IsRunning(out _))
            {
                return cached;
            }

            return new RuntimeSnapshot(StateStore.FromRgb(0, 0, 0), 255, 255, -1, false);
        }

        private (Color Glow, int Percent, bool Lit) ReadRuntimePreview(Color fallbackGlow, int fallbackPercent, bool fallbackLit)
        {
            RefreshRuntimeFile();

            // Only trust the feed while the helper is actively writing it.
            if (_rtLoaded && _rtTick is { } tick && tick >= 0 && Environment.TickCount64 - tick < 3000)
            {
                var glow = StateStore.ParseColorSafe(_rtColour ?? "") ?? fallbackGlow;
                var percent = _rtBrightness is { } b && b >= 0 ? (int)Math.Round(b * 100.0 / 255.0) : fallbackPercent;
                var result = (glow, percent, (_rtEnabled ?? -1) == 1);
                _lastRuntimeState = result;
                return result;
            }

            // Helper alive but idle (static sync unchanged): keep its last applied
            // look instead of flashing the unrelated local state colour.
            if (_lastRuntimeState is not null && HelperProcess.IsRunning(out _))
            {
                return _lastRuntimeState.Value;
            }

            return (fallbackGlow, fallbackPercent, fallbackLit);
        }

        private void PushPreviewState(bool localOnly)
        {
            try
            {
                UpdatePreviewState(localOnly);
            }
            catch
            {
                // Preview must never destabilise the shell.
            }
        }

        // ---------------------------------------------------------------- status

        private void StartStatusTimer()
        {
            HelperProcess.StatusChanged += OnHelperStatusChanged;
            _statusTimer = _dispatcherQueue.CreateTimer();
            _statusTimer.Interval = TimeSpan.FromSeconds(2);
            _statusTimer.Tick += (_, _) =>
            {
                CheckTrayAutoClose(HelperProcess.IsRunning(out _));
                UpdateStatusText();
            };
            _statusTimer.Start();
            UpdateStatusText();
        }

        private void OnHelperStatusChanged()
        {
            _dispatcherQueue.TryEnqueue(UpdateStatusText);
        }

        /// <summary>
        /// While the app runs from the tray only (main window hidden) and the
        /// helper stays stopped past the grace period, shut everything down
        /// instead of leaving an orphaned, non-functional tray icon. Opening the
        /// main window cancels the countdown; the helper coming back clears it.
        /// </summary>
        private void CheckTrayAutoClose(bool helperRunning)
        {
            if (helperRunning || this.AppWindow.IsVisible)
            {
                _helperStoppedSince = null;
                return;
            }

            _helperStoppedSince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - _helperStoppedSince.Value >= TrayAutoCloseGrace)
            {
                ExitApplication(stopHelper: false);
            }
        }

        /// <summary>
        /// Tray hover tooltip (three lines, szTip max 127 chars):
        ///   PackagedCocoa is running (PID 11640)
        ///   Balanced, IQST, Recommended
        ///   CPU fan 100% 93°C / GPU fan 100% 68°C
        /// Helper state comes from HelperProcess (including the in-flight
        /// starting/restarting/stopping states), the mode line from the shared
        /// KbState and the fan line from the helper's hardware.ini telemetry —
        /// the same sources as the flyout's status lines. Runs on the 2 s status
        /// timer and on helper status changes; TrayIcon skips identical strings
        /// so Shell_NotifyIcon is only called when the text changes.
        /// </summary>
        public void UpdateStatusText()
        {
            var status = HelperProcess.GetStatus(out var pid);
            var hw = HardwareBridge.Read();
            var tooltip = BuildTrayTooltip(status, pid, _state, hw, IsTelemetryFresh(hw));
            _tray?.SetHelperState(status == HelperStatus.Running, pid);
            _tray?.SetTooltip(tooltip);
        }

        private static string BuildTrayTooltip(HelperStatus status, int pid, KbState state,
            HardwareBridge.HardwareSnapshot hw, bool telemetryFresh)
        {
            var helperLine = status switch
            {
                HelperStatus.Running => $"PackagedCocoa is running (PID {pid})",
                HelperStatus.Starting => "PackagedCocoa is starting...",
                HelperStatus.Restarting => "PackagedCocoa is restarting...",
                HelperStatus.Stopping => pid > 0
                    ? $"PackagedCocoa is stopping (PID {pid})"
                    : "PackagedCocoa is stopping...",
                _ => "PackagedCocoa is stopped",
            };

            var modeLine = $"{DescribePowerProfile(state.PowerProfile)}, {DescribeFanMode(state.FanMode)}, {DescribeChargeMode(state.ChargeMode)}";

            var fanLive = (status == HelperStatus.Running || status == HelperStatus.Stopping) && telemetryFresh;
            var fanLine = fanLive
                ? $"CPU fan {FormatFanDuty(hw.Fan1Duty)} {FormatFanTemp(hw.Fan1Temp)} / GPU fan {FormatFanDuty(hw.Fan2Duty)} {FormatFanTemp(hw.Fan2Temp)}"
                : "CPU fan \u2014 / GPU fan \u2014";

            return $"{helperLine}\n{modeLine}\n{fanLine}";
        }

        private static string DescribePowerProfile(int profile) => profile switch
        {
            3 => "Balanced",
            2 => "Turbo",
            1 => "Battery",
            0 => "Quiet",
            _ => $"Profile {profile}",
        };

        private static string DescribeFanMode(string mode) => mode switch
        {
            "max" => "Maximum",
            "custom" => "Custom",
            "iqst" => "IQST",
            _ => "Automatic",
        };

        private static string DescribeChargeMode(string mode) => mode switch
        {
            "recommended" => "Recommended",
            "custom" => "Custom",
            _ => "Maximum",
        };

        private static string FormatFanDuty(int duty) =>
            duty >= 0 ? $"{Math.Round(duty * 100.0 / 255.0):0}%" : "\u2014";

        private static string FormatFanTemp(int temp) => temp > 0 ? $"{temp}\u00b0C" : "\u2014";

        /// <summary>
        /// hardware.ini is rewritten every ~1 s by the running helper; the
        /// snapshot's Tick is the helper's poll time on the shared GetTickCount
        /// clock. Anything older than 5 s is stale (helper stopped/restarting).
        /// </summary>
        private static bool IsTelemetryFresh(HardwareBridge.HardwareSnapshot hw)
        {
            if (!hw.FileExists || !hw.Valid || hw.Tick <= 0)
            {
                return false;
            }

            var ageMs = Environment.TickCount64 - hw.Tick;
            return ageMs >= 0 && ageMs < 5000;
        }
    }
}
