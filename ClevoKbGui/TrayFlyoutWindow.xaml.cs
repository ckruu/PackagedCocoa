using System.Numerics;
using System.Runtime.InteropServices;
using ClevoKbGui.Services;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Graphics;

namespace ClevoKbGui
{
    /// <summary>
    /// Windows 11 Action Center style flyout anchored above the tray icon:
    /// header row (mug icon + app name + Laptop / Keyboards text tabs with the
    /// animated accent pill), Laptop page (Profile tiles, Fan Mode tiles + fan
    /// slider, Built-in Keyboard card, FlexiCharge tiles, OSD row) and
    /// Keyboards page (per-device cards with brightness / backlight sliders and
    /// two-line Recent Effects chips), plus a footer with the "..." menu,
    /// refresh and power buttons. Both pages share the Laptop mockup's 395 DIP
    /// width with Win11 Action Center type/icon metrics measured live at 1:1
    /// (12 px switch-name text, 16 px section/tile/footer icon glyphs, compact
    /// pre-f5dca25 slider rows: 14.26 px slider icons in 21.94 px rows on
    /// Laptop, 14 px in 22 px rows on Keyboards, brightness glyph E706, stock
    /// WinUI ToggleSwitch 40x20, 22 px thumb ring / 10 px dot / 4 px track,
    /// 47 px footer band + 1 px top separator with 16 px footer icons in
    /// 40x40 buttons).
    /// The panel material is the window's real desktop acrylic
    /// (AlwaysActiveAcrylicBackdrop), clipped to the panel's visible rect by
    /// the window region so the 12 DIP gap stays desktop and the whole panel +
    /// material slide up from behind the taskbar edge (clipped at the
    /// work-area bottom) with a Composition animation timed/curved from the
    /// Win+A frame extracts: 215 ms cubic-bezier(0.13,0.76,0.19,0.88) open,
    /// 155 ms cubic-bezier(0.6,0,0.9,0.5) close. Lives in the GUI process, so
    /// killing the helper never takes it down; the window hides instead of
    /// closing and is reused for every show.
    /// </summary>
    public sealed partial class TrayFlyoutWindow : Window
    {
        private const double ChipGap = 4.0;
        private const int ChipMaxLines = 2;
        // Vertical gap the flyout floats above the taskbar with (Quick
        // Settings does not touch the bar). On the bottom anchor the window
        // extends this far below the panel (transparent) so the panel can slide
        // in/out clipped at the taskbar edge, exactly like Win+A.
        private const int TrayGap = 12;
        // Panel corner radius in DIP (PanelBorder CornerRadius=8; the window
        // region that clips the acrylic uses the same radius).
        private const int PanelCornerRadius = 8;
        // DIP -> physical px for the flyout's monitor (AppWindow sizes/positions,
        // DisplayArea work areas and tray-icon rects are physical pixels).
        private double Scale
        {
            get
            {
                var s = RootGrid.XamlRoot?.RasterizationScale ?? 0;
                return s > 0 ? s : WindowDpiScale();
            }
        }
        private int TrayGapPx => (int)Math.Round(TrayGap * Scale);
        private int ExtraBottomPx => _anchorEdge == TrayEdge.Bottom ? TrayGapPx : 0;
        // True while the window is extended down to the taskbar top for the
        // open/close slide (height = panel + TrayGapPx, region clips the
        // acrylic to the moving panel). At rest the window is the panel rect
        // itself (no region) so DWM rounds and shadows the real window
        // corners anti-aliased instead of a hard 1-bit region edge.
        private bool _slideExpanded;
        private int GapInWindowPx => _slideExpanded ? ExtraBottomPx : 0;
        private double WindowDpiScale()
        {
            try
            {
                var dpi = GetDpiForWindow(_hwnd);
                if (dpi > 0)
                {
                    return dpi / 96.0;
                }
            }
            catch
            {
                // Fall through to 1.0.
            }
            return 1.0;
        }

        // Motion, measured from the user's 60 fps Win+A frame extracts
        // (Frames\Open 19 frames, Frames\Close 13 frames): the whole panel
        // slides up from fully below the bottom clip edge (distance = panel
        // height + gap, 588 px in the extract) with a fast-start decelerating
        // curve over ~215 ms (fit: cubic-bezier(0.13,0.76,0.19,0.88),
        // rms 3 px), opacity stays 1; close slides down the same distance with
        // an accelerating curve over ~155 ms (cubic-bezier(0.6,0,0.9,0.5)).
        // The slide is driven per frame from CompositionTarget.Rendering on
        // PanelBorder's hand-off Visual.Offset.Y (same frame clock as the
        // size animation, and the clock starts on the first presented frame
        // so the first open does not lose its start while the window commits).
        private const int OpenSlideMs = 215;
        private const int CloseSlideMs = 155;
        private const int ResizeGrowMs = 200;
        private const int ResizeShrinkMs = 150;

        private static readonly (double X1, double Y1, double X2, double Y2) EaseOpen = (0.13, 0.76, 0.19, 0.88);
        private static readonly (double X1, double Y1, double X2, double Y2) EaseClose = (0.6, 0, 0.9, 0.5);
        private static readonly (double X1, double Y1, double X2, double Y2) EaseResizeIn = (0, 0, 0, 1);
        private static readonly (double X1, double Y1, double X2, double Y2) EaseResizeOut = (1, 0, 1, 1);

        /// <summary>
        /// Per-page layout metrics with typography/icon sizes copied from the
        /// Win11 Action Center reference measured live at 1:1 (100% DPI):
        /// switch-name labels 12 px Regular (cap 8 px, ascender 9 px, "Bluetooth"
        /// 52 px wide); section/tile/footer icon glyphs 16 px (captions E18F
        /// 16x12, gear E713 15x16, bluetooth E702); slider rows keep the
        /// compact pre-f5dca25 mockup metrics instead of the 40x40 Action
        /// Center hover boxes: Laptop slider icons 14.26 px in 21.94 px rows,
        /// Keyboards 14 px in 22 px rows, brightness glyph E706, icon button
        /// width = slider icon size (height = row height); footer 47 px band +
        /// 1 px separator = 48 px, footer glyphs 16 px (gear ink 14x16) in
        /// 40x40 buttons, right pad 9.5 px so the last icon centre sits
        /// 29.5 px from the panel edge like the Action Center gear. Laptop
        /// page geometry stays on the 395x667 mockup scale (26.9 px chips,
        /// 60 px tiles, 29 px pills); Keyboards page shares the 395 DIP width
        /// and its cards stretch to fill it.
        /// </summary>
        private sealed class FlyoutMetrics
        {
            public double Width;
            public double HeaderLeft, HeaderRight, MugTop, MugSize, NameTop, NameGap, TabTop, TabGap, TabUnderlineGap;
            public double AppFont, ContentTop;
            public string TabStyle = "";
            public double UnderlineWidth, UnderlineHeight;
            public double PagePad, PageBottomPad, SectionGap, HeaderRowH, ToggleRowH, HeaderGap, PillsToCardGap;
            public double TitleFont, StatusFont, LabelFont, ChipFont;
            public double SectionIconFont, SliderIconFont, SunIconFont, TileIconFont, FooterIconFont;
            public double HeaderIconGap, HeaderSunGap;
            public double CardPadX, CardPadTop, CardPadBottom, CardRadius;
            public double SliderRowH, SliderGap, SliderIconGap, SliderRightMargin, SliderToLabel, LabelRowH, LabelToChips;
            public string SliderStyle = "";
            public double ChipHeight, ChipPadH, ChipRadius, ChipRowGap, FavSectionGap;
            public string ToggleStyle = "";
            public double FooterH, FooterBtn, FooterRightPad;
            public double TileH, PillH;

            public FlyoutMetrics Clone() => (FlyoutMetrics)MemberwiseClone();
        }

        // Laptop mockup (790x1334 px) at 2x = 395x667 DIP. Values are the
        // CLEV-13 360-DIP calibration scaled by 395/360 = 1.097222 (the whole
        // layout, including fonts and icons, was ~9 % too small at 360).
        private static readonly FlyoutMetrics Lap = new()
        {
            Width = 395,
            HeaderLeft = 15.80, HeaderRight = 15.53, MugTop = 18.98, MugSize = 19.20, NameTop = 20.0, NameGap = 6.91,
            TabTop = 18.35, TabGap = 4.89, TabUnderlineGap = 7.79,
            AppFont = 12, ContentTop = 22.48,
            TabStyle = "FlyoutTabButtonCompactStyle",
            UnderlineWidth = 24.14, UnderlineHeight = 3,
            PagePad = 18.0, PageBottomPad = 14.85, SectionGap = 15.0, HeaderRowH = 17.56, ToggleRowH = 21.94, HeaderGap = 8.78, PillsToCardGap = 4.39,
            TitleFont = 12, StatusFont = 12, LabelFont = 12, ChipFont = 12,
            SectionIconFont = 16, SliderIconFont = 14.26, SunIconFont = 14.26, TileIconFont = 16, FooterIconFont = 16,
            HeaderIconGap = 9.88, HeaderSunGap = 8.78,
            CardPadX = 9.88, CardPadTop = 9.88, CardPadBottom = 15.07, CardRadius = 7.68,
            SliderRowH = 21.94, SliderGap = 12.07, SliderIconGap = 12.07, SliderRightMargin = 4.39, SliderToLabel = 14.26, LabelRowH = 19.75, LabelToChips = 8.23,
            SliderStyle = "FlyoutSliderStyle",
            ChipHeight = 26.88, ChipPadH = 12.07, ChipRadius = 13.44, ChipRowGap = 4.39, FavSectionGap = 12.07,
            ToggleStyle = "FlyoutToggleStyle",
            FooterH = 48, FooterBtn = 40, FooterRightPad = 9.5,
            TileH = 60.02, PillH = 28.97,
        };

        // Keyboards mockup (361x567 px) at 1x; width raised to the Laptop's
        // 395 DIP so both tabs keep the same window width (no horizontal
        // resize when switching tabs). The rest of the metrics are the 1x
        // mockup values.
        private static readonly FlyoutMetrics Kb = new()
        {
            Width = 395,
            HeaderLeft = 16.2, HeaderRight = 15.5, MugTop = 18.0, MugSize = 19, NameTop = 19.5, NameGap = 7.0,
            TabTop = 19, TabGap = 4, TabUnderlineGap = 7,
            AppFont = 12, ContentTop = 24,
            TabStyle = "FlyoutTabButtonStyle",
            UnderlineWidth = 23, UnderlineHeight = 3,
            PagePad = 18, PageBottomPad = 17, SectionGap = 16, HeaderRowH = 20, ToggleRowH = 20, HeaderGap = 10, PillsToCardGap = 4,
            TitleFont = 12, StatusFont = 12, LabelFont = 12, ChipFont = 12,
            SectionIconFont = 16, SliderIconFont = 14, SunIconFont = 14, TileIconFont = 16, FooterIconFont = 16,
            HeaderIconGap = 10, HeaderSunGap = 10,
            CardPadX = 10, CardPadTop = 10, CardPadBottom = 13, CardRadius = 8,
            SliderRowH = 22, SliderGap = 12, SliderIconGap = 12, SliderRightMargin = 4, SliderToLabel = 14, LabelRowH = 20, LabelToChips = 9,
            SliderStyle = "FlyoutSliderStyle",
            ChipHeight = 27, ChipPadH = 12, ChipRadius = 13.5, ChipRowGap = 4, FavSectionGap = 12,
            ToggleStyle = "FlyoutToggleStyle",
            FooterH = 48, FooterBtn = 40, FooterRightPad = 9.5,
            TileH = 54.7, PillH = 26.4,
        };

        // Monitors mockup (786x990 px) at 2x = 393x495 DIP: same panel scale,
        // paddings and slider/toggle metrics as the System page (395 DIP wide
        // here so switching tabs never resizes the window), Mode tiles 63 DIP
        // tall (mockup y123..186), 18.5 DIP bottom padding so the 48 DIP
        // footer lands on the mockup's y447 band, Controls card 9 DIP bottom
        // padding (mockup card y228..428).
        private static readonly FlyoutMetrics Mon = CreateMonitorMetrics();

        private static FlyoutMetrics CreateMonitorMetrics()
        {
            var m = Lap.Clone();
            m.PageBottomPad = 15.5;
            m.SectionGap = 14.0;
            m.TileH = 63.0;
            m.TileIconFont = 14.0;
            m.CardPadBottom = 9.0;
            return m;
        }

        private FlyoutMetrics M => _onMonitorsTab ? Mon : (_onLaptopTab ? Lap : Kb);

        // Inner panel width (1 px border each side) minus page and card insets.
        private double ChipAreaWidth => M.Width - 2 - 2 * M.PagePad - 2 * (M.CardPadX + 1);

        private enum HelperAction { None, Starting, Restarting, Stopping }
        private enum BlockKind { Internal, External }
        private enum TrayEdge { Bottom, Top, Left, Right }

        private sealed class BlockRefs
        {
            public BlockKind Kind;
            public FrameworkElement Root = null!;
            public ToggleSwitch Backlight = null!;
            public Slider? Brightness;         // null when hidden via Settings (item 8)
            public Slider? Speed;
            public WrapPanel? ChipHost;        // null when Recent Effects is hidden
            public StackPanel? FavSection;     // null when Favorite Effects is hidden
            public WrapPanel? FavChipHost;
            public string? SelectedKey;
        }

        private readonly MainWindow _shell;
        private KbState State => _shell.State;
        private readonly DispatcherQueue _dispatcher;
        private readonly DispatcherQueueTimer _pollTimer;
        private readonly DispatcherQueueTimer _extApplyDebounce;
        private readonly List<BlockRefs> _blocks = new();
        private HelperAction _action = HelperAction.None;
        private DateTime _actionStarted;
        private bool _updatingUi;
        // Seeded from the PERSISTED last-known device value, never defaulted to
        // "on": the toggle renders from this cache the moment the flyout opens
        // and the background read-back only corrects it if it truly differs
        // (batch item 4d — no flash of wrong state).
        private bool _extBacklightOn;
        // Last non-zero external brightness: the device reads back 0 while the
        // backlight toggle is off, so switching back on restores this instead.
        private int _extLastBrightness = 255;
        private string _blockSignature = "";
        private IntPtr _hwnd;
        private IntPtr _mainHwnd;
        private uint _ourPid;
        private IntPtr _mouseHook;
        private HOOKPROC? _mouseHookProc;
        private bool _trayClickPending;
        private DateTime _trayClickAt;
        private DispatcherQueueTimer _dismissDelay = null!;
        // AppWindow.IsVisible does not reliably track AppWindow.Hide() on this
        // SDK build (observed: toggle thought the hidden flyout was open), so
        // visibility is tracked explicitly.
        private bool _shown;

        // Tabs (batch item 1). The Keyboard page instance is recreated by every
        // Frame navigation; AttachKeyboardTab re-binds the host's builders to
        // the new instance (the ExternalPage RegisterTab pattern).
        private TrayKeyboardTabPage? _keyboardTab;
        private TrayLaptopTabPage? _laptopTab;
        private TrayMonitorsTabPage? _monitorsTab;
        private const int TabSystem = 0;
        private const int TabKeyboards = 1;
        private const int TabMonitors = 2;
        private int _previousTabIndex = TabKeyboards; // Keyboard is the default tab
        private int _tabIndex = TabKeyboards;
        private bool _onLaptopTab => _tabIndex == TabSystem;
        private bool _onMonitorsTab => _tabIndex == TabMonitors;
        private bool _suppressTabSelection;

        // Monitors page (ported PowerToys PowerDisplay controls): link toggle,
        // Mode tiles and per-monitor sliders rebuilt only when the monitor
        // structure changes; values sync in place every poll tick.
        private ToggleSwitch? _monitorLinkToggle;
        private readonly List<ToggleButton> _monitorModeTiles = new();
        private readonly List<(string Id, MonitorControl Control, Slider Slider)> _monitorSliders = new();
        private string _monitorSignature = "";
        private DisplayMode? _pendingMode;
        private bool _monitorRefreshRequested;
        // A display modeset (Mode tile click) can briefly deactivate the
        // flyout while Windows rearranges the desktop; that must not dismiss
        // the page mid-switch (outside clicks still close it via the hook).
        private bool _modeSwitchInProgress;
        private DateTime _ignoreDeactivateUntil = DateTime.MinValue;
        private DateTime _lastMonitorRefreshUtc = DateTime.MinValue;
        private DateTime _lastMonitorSliderChangeUtc = DateTime.MinValue;
        private readonly List<ToggleButton> _laptopProfileTiles = new();
        private readonly List<ToggleButton> _laptopFanTiles = new();
        private readonly List<ToggleButton> _laptopChargeTiles = new();
        private ToggleSwitch? _laptopOsdToggle;
        private ToggleSwitch? _syncToggle;
        private Slider? _laptopFanOffsetSlider;
        private TextBlock? _laptopFanOffsetLabel;
        private TextBlock? _profileStatus;
        private TextBlock? _fanStatus;
        private TextBlock? _chargeStatus;
        private readonly DispatcherQueueTimer _laptopFanDebounce;

        // Flyout anchor (batch item 3): the tray icon's screen rect, captured
        // ONCE per open from Shell_NotifyIconGetRect. Every later resize
        // repositions from THIS rect — never from the cursor — so refreshes,
        // sync toggles and tab switches cannot drag the flyout around.
        private bool _anchorValid;
        private int _iconLeft, _iconTop, _iconRight, _iconBottom;
        private TrayEdge _anchorEdge = TrayEdge.Bottom;

        // Open/close slide: a Composition scalar animation on PanelBorder's
        // hand-off Visual.Offset.Y (GPU-composited at display refresh rate).
        // A one-shot timer only marks completion (self-heal height / hide).
        private DispatcherQueueTimer? _slideTimer;
        private bool _showing;
        private double _slideOffsetPx;
        private double _slideDistancePx;
        private double _contentHPx;
        private bool _slideOpen;

        // Tab-switch / rebuild height (and page width) animation: per-frame
        // window bounds via SetWindowPos, bottom-pinned to the tray anchor.
        private bool _animatingSize;
        private bool _closing;
        private int _sizeFromW, _sizeToW, _sizeFromH, _sizeToH, _sizeMs;
        private double _sizeX1, _sizeY1, _sizeX2, _sizeY2;
        private int _curW, _curH;
        private DateTime _animStart;
        private bool _renderingHooked;
        private int _lastAppliedW, _lastAppliedH;
        private int _animFrames;

        // Tab selection pill (NavigationView top-mode indicator animation on
        // TabPill's hand-off visual: Offset.X / Scale.X / CenterPoint.X).
        private double _pillX, _pillY, _pillW;
        private DispatcherQueueTimer? _pillTimer;

        private bool _refreshing;

        public TrayFlyoutWindow(MainWindow shell)
        {
            _shell = shell;
            InitializeComponent();
            _dispatcher = DispatcherQueue.GetForCurrentThread();

            // Tab transitions: NavigationThemeTransition runs the built-in
            // page-refresh entrance for the EntranceNavigationTransitionInfo
            // passed in NavigateToTabIndex (same as the main PageHost).
            TabFrame.ContentTransitions = new TransitionCollection
            {
                new NavigationThemeTransition(),
            };

            // Window-level desktop acrylic (DWM transient-window material,
            // same always-input-active controller as the tray menus): it is
            // the only backdrop that samples and blurs the desktop behind the
            // window — the in-app AcrylicBrush has no host backdrop to sample
            // and rendered as a flat tint. The material must cover the panel
            // and nothing else, so the window region is clipped to the panel's
            // visible rect (ApplyPanelRegion): the 12 DIP gap below the panel
            // stays plain desktop and the open/close slide clips at the
            // taskbar edge. PanelBorder paints no fill of its own.
            SystemBackdrop = new AlwaysActiveAcrylicBackdrop("flyout");
            ExtendsContentIntoTitleBar = true;

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
                // Must come LAST: presenter property setters re-apply window
                // styles and resurrect the caption (the stray white title bar).
                presenter.SetBorderAndTitleBar(false, false);
            }
            AppWindow.IsShownInSwitchers = false;

            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _mainHwnd = WinRT.Interop.WindowNative.GetWindowHandle(_shell);
            _ourPid = (uint)Environment.ProcessId;
            EnableRoundCorners(_hwnd);
            StripWindowChrome(_hwnd);
            SetToolWindow(_hwnd);
            EnableShadow(_hwnd);
            try
            {
                // No border line: the DWM glass frame that makes the surface
                // transparent otherwise paints a 1 px dark edge along the
                // window top, visible on the desktop while the panel slides.
                var none = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
                var hrb = DwmSetWindowAttribute(_hwnd, 34 /* DWMWA_BORDER_COLOR */, ref none, sizeof(int));
                App.Log($"flyout: border color none hr=0x{hrb:X8}");
            }
            catch
            {
            }
            // Deliberately NO owner (GWLP_HWNDPARENT): an owned window drags its
            // owner along in the Z-order, which surfaced the hidden main window
            // whenever the flyout opened. Two independent surfaces.

            // Focus loss (Alt+Tab etc.) dismisses too; outside clicks are caught
            // by the low-level mouse hook below, which does not need focus.
            Activated += (_, e) =>
            {
                if (e.WindowActivationState == WindowActivationState.Deactivated)
                {
                    // A click on our own tray icon deactivates the flyout before
                    // the tray callback runs on mouse-up. That click is a toggle
                    // owned by TrayIcon, so the deactivation must not start a
                    // close slide (it would race the toggle and reopen).
                    if (_trayClickPending && (DateTime.UtcNow - _trayClickAt).TotalMilliseconds < 600)
                    {
                        App.Log("flyout: deactivated by tray click; tray toggle owns it");
                        return;
                    }

                    if (_modeSwitchInProgress || DateTime.UtcNow < _ignoreDeactivateUntil)
                    {
                        App.Log("flyout: deactivation ignored during display mode switch");
                        return;
                    }

                    Hide();
                }
            };
            RootGrid.KeyDown += (_, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Escape)
                {
                    Hide();
                }
            };
            RootGrid.SizeChanged += (_, _) =>
            {
                // While a height animation drives the window bounds directly,
                // or while ShowAtTray is still setting the window up, layout
                // changes must not snap the window to its measured size.
                if (_animatingSize || _showing || _closing)
                {
                    return;
                }
                if (AppWindow.IsVisible && _shown)
                {
                    FitToContent();
                    PositionAtTray();
                }
            };

            // The "..." menu and its submenu are popups that extend outside this
            // window's bounds; presses on them must not dismiss the flyout (see
            // DismissHookProc). The dismiss itself is delayed 300 ms so a
            // tray-icon click while open resolves as a clean toggle: the tray
            // callback hides the flyout on the click (well inside the delay) and
            // the scheduled dismiss then no-ops.
            _dismissDelay = _dispatcher.CreateTimer();
            _dismissDelay.Interval = TimeSpan.FromMilliseconds(300);
            _dismissDelay.IsRepeating = false;
            _dismissDelay.Tick += (_, _) => Hide();

            _pollTimer = _dispatcher.CreateTimer();
            _pollTimer.Interval = TimeSpan.FromSeconds(1);
            _pollTimer.Tick += (_, _) => PollTick();

            _extApplyDebounce = _dispatcher.CreateTimer();
            _extApplyDebounce.Interval = TimeSpan.FromMilliseconds(400);
            _extApplyDebounce.IsRepeating = false;
            _extApplyDebounce.Tick += async (_, _) => await ApplyExternalNow();

            _laptopFanDebounce = _dispatcher.CreateTimer();
            _laptopFanDebounce.Interval = TimeSpan.FromMilliseconds(400);
            _laptopFanDebounce.IsRepeating = false;
            _laptopFanDebounce.Tick += (_, _) => ApplyLaptopFanOffset();

            // Restore the last page the user viewed, honouring page enablement.
            ApplyPageEnablement();

            // Batch item 4d: render the backlight toggle from the persisted
            // last-known value immediately (brightness 0 == the off state, the
            // Nov 15 no-firmware-toggle finding).
            _extBacklightOn = State.ExternalBrightness > 0;
            if (State.ExternalBrightness > 0)
            {
                _extLastBrightness = State.ExternalBrightness;
            }

            // The flyout is its own device-list consumer: swap the external
            // keyboard card between live controls and the empty state the
            // moment the transport reports a connect/disconnect (no refresh
            // or navigation needed).
            _shell.ViaHid.Connected += OnViaHidStateChanged;
            _shell.ViaHid.Disconnected += OnViaHidStateChanged;

            // Display topology / brightness changes detected by the monitor
            // service (hot-plug, Win+P, external changes) refresh the open page.
            MonitorService.Instance.Changed += OnMonitorsChanged;
        }

        private void OnMonitorsChanged()
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (!_shown || _closing)
                {
                    _monitorSignature = "";
                    return;
                }

                if (_onMonitorsTab && _monitorsTab is not null)
                {
                    UpdateMonitorsUi(animate: true);
                }
            });
        }

        /// <summary>Rebuilds the Monitors page when its structure changed, else syncs values in place.</summary>
        private void UpdateMonitorsUi(bool animate)
        {
            if (!_onMonitorsTab || _monitorsTab is null)
            {
                return;
            }

            var signature = MonitorService.Instance.Signature() + "|" + State.MonitorLinked;
            if (signature != _monitorSignature)
            {
                RenderMonitors();
                if (animate && _shown && !_closing)
                {
                    AnimateFlyoutHeight(MeasureContentHeightPx());
                }
            }
            else
            {
                SyncMonitorValues();
            }
        }

        private void OnViaHidStateChanged()
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (_shown && !_closing)
                {
                    // PollTick compares the layout signature (which includes
                    // the live connection state + product name) and rebuilds
                    // with the height animation when it changed.
                    PollTick();
                }
                else
                {
                    _blockSignature = "";
                }
            });
        }

        // ---------------------------------------------------------------- tabs

        private void TabButton_Click(object sender, RoutedEventArgs e)
        {
            var index = ReferenceEquals(sender, LaptopTabButton) ? TabSystem
                : ReferenceEquals(sender, MonitorsTabButton) ? TabMonitors
                : TabKeyboards;
            SelectTab(index, userInitiated: true);
        }

        private bool IsPageEnabled(int index) => index switch
        {
            TabSystem => State.TrayShowLaptopPage,
            TabKeyboards => State.TrayShowKeyboardPage,
            TabMonitors => State.TrayShowMonitorsPage,
            _ => false,
        };

        private void SelectTab(int index, bool userInitiated)
        {
            if (_suppressTabSelection)
            {
                return;
            }

            // Disabled pages cannot be selected even if the tabs are visible.
            if (!IsPageEnabled(index))
            {
                ApplyPageEnablement();
                return;
            }

            if (userInitiated)
            {
                State.TrayLastPage = index switch
                {
                    TabSystem => "laptop",
                    TabMonitors => "monitors",
                    _ => "keyboard",
                };
                _shell.SaveState(applyLighting: false);
            }

            UpdateTabButtons(index);
            NavigateToTabIndex(index, userInitiated: true);
        }

        private void UpdateTabButtons(int index)
        {
            LaptopTabButton.IsChecked = index == TabSystem;
            KeyboardTabButton.IsChecked = index == TabKeyboards;
            MonitorsTabButton.IsChecked = index == TabMonitors;
        }

        /// <summary>Shows/hides the tabs from Settings and keeps the current page valid.</summary>
        private void ApplyPageEnablement()
        {
            var system = State.TrayShowLaptopPage;
            var keyboard = State.TrayShowKeyboardPage;
            var monitors = State.TrayShowMonitorsPage;
            var enabled = (system ? 1 : 0) + (keyboard ? 1 : 0) + (monitors ? 1 : 0);
            var any = enabled > 0;
            // Tabs only show when there is more than one page to switch between.
            var tabsVisible = enabled > 1 ? Visibility.Visible : Visibility.Collapsed;

            LaptopTabButton.Visibility = tabsVisible;
            KeyboardTabButton.Visibility = tabsVisible;
            MonitorsTabButton.Visibility = tabsVisible;
            TabFrame.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            EmptyState.Visibility = any ? Visibility.Collapsed : Visibility.Visible;

            if (!any)
            {
                UpdateFooter();
                return;
            }

            var index = State.TrayLastPage switch
            {
                "keyboard" => TabKeyboards,
                "monitors" => TabMonitors,
                _ => TabSystem,
            };
            if (!IsPageEnabled(index))
            {
                index = system ? TabSystem : keyboard ? TabKeyboards : TabMonitors;
            }

            _suppressTabSelection = true;
            try
            {
                UpdateTabButtons(index);
            }
            finally
            {
                _suppressTabSelection = false;
            }

            NavigateToTabIndex(index);
        }

        /// <summary>
        /// WinUI 3 page transition: Frame.Navigate with
        /// EntranceNavigationTransitionInfo (the built-in WinUI 3 page-refresh
        /// entrance, the Windows 11 Settings page transition: old tab fades out
        /// over 150 ms, new tab enters from +140 DIP over 300 ms;
        /// IsNavigationStackEnabled="False" keeps no journal). A live switch
        /// then animates the window width + height to the new page's size
        /// (bottom-pinned, centred on the tray anchor) so the panel and the
        /// page move together like a Win11 container transform; the selection
        /// pill runs its own 600 ms NavigationView stretch/contract animation
        /// in parallel.
        /// </summary>
        private void NavigateToTabIndex(int index, bool userInitiated = false)
        {
            var target = index switch
            {
                TabSystem => typeof(TrayLaptopTabPage),
                TabMonitors => typeof(TrayMonitorsTabPage),
                _ => typeof(TrayKeyboardTabPage),
            };
            if (TabFrame.Content?.GetType() == target)
            {
                _previousTabIndex = index;
                return;
            }

            // The entrance is for user tab switches while the flyout is up. The
            // navigation that runs during ShowAtTray happens before the window
            // is visible, where a page transition would never be composited.
            var liveSwitch = _shown && !_showing && !_closing;
            NavigationTransitionInfo transition = liveSwitch
                ? new EntranceNavigationTransitionInfo()
                : new SuppressNavigationTransitionInfo();
            TabFrame.Navigate(target, this, transition);
            _previousTabIndex = index;

            // The pages are bottom-anchored Auto-height content, so the window
            // keeps its arranged size until we resize it ourselves once the new
            // page has laid out.
            if (!liveSwitch)
            {
                return;
            }
            _dispatcher.TryEnqueue(() =>
            {
                if (!_shown || _closing || _showing)
                {
                    return;
                }
                AnimateFlyoutSize(MeasureContentWidthPx(), MeasureContentHeightPx());
            });
        }

        /// <summary>Called by TrayKeyboardTabPage.OnNavigatedTo on every show.</summary>
        internal void AttachKeyboardTab(TrayKeyboardTabPage page)
        {
            _keyboardTab = page;
            _tabIndex = TabKeyboards;
            ApplyChrome();
            RenderBlocks();
            UpdateHeader();
            UpdateMenuStates();
            UpdateFooter();
            // The attach already rendered exactly this layout; reset the
            // signature so the next poll tick does not rebuild again.
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));
            QueueTabPillUpdate();
        }

        /// <summary>Called by TrayLaptopTabPage.OnNavigatedTo on every show.</summary>
        internal void AttachLaptopTab(TrayLaptopTabPage page)
        {
            _laptopTab = page;
            _tabIndex = TabSystem;
            ApplyChrome();
            RenderLaptop();
            UpdateHeader();
            UpdateMenuStates();
            UpdateFooter();
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));
            QueueTabPillUpdate();
        }

        /// <summary>Called by TrayMonitorsTabPage.OnNavigatedTo on every show.</summary>
        internal void AttachMonitorsTab(TrayMonitorsTabPage page)
        {
            _monitorsTab = page;
            _tabIndex = TabMonitors;
            ApplyChrome();
            RenderMonitors();
            UpdateHeader();
            UpdateMenuStates();
            UpdateFooter();
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));
            QueueTabPillUpdate();
            RequestMonitorRefresh();
        }

        /// <summary>
        /// Re-reads live monitor values/capabilities in the background (DDC/CI
        /// + WMI); the service's Changed event re-renders the page when done.
        /// </summary>
        private void RequestMonitorRefresh()
        {
            if (_monitorRefreshRequested)
            {
                return;
            }

            _monitorRefreshRequested = true;
            _lastMonitorRefreshUtc = DateTime.UtcNow;
            _ = Task.Run(async () =>
            {
                try
                {
                    await MonitorService.Instance.RefreshAsync();
                }
                catch (Exception ex)
                {
                    App.Log("flyout: monitor refresh failed: " + ex.Message);
                }
                finally
                {
                    _monitorRefreshRequested = false;
                }
            });
        }

        /// <summary>
        /// Attach*Tab runs inside Frame.Navigate before the new page/chrome has
        /// been laid out, so the pill is placed once the layout pass has
        /// settled (still in the same dispatcher turn as the switch, before the
        /// next frame). Animated only for a live user tab switch.
        /// </summary>
        private void QueueTabPillUpdate()
        {
            var animate = _shown && !_showing && !_closing;
            _dispatcher.TryEnqueue(() => UpdateTabPill(animate));
        }

        /// <summary>
        /// Applies the active page's metrics to the shared shell (panel width,
        /// header typography/padding, tab style, selection pill size, content
        /// gap, footer height/buttons/icons) and the page hosts' margins.
        /// Both pages are 395 DIP wide (the Laptop mockup is the wider one).
        /// </summary>
        private void ApplyChrome()
        {
            var m = M;
            PanelBorder.Width = m.Width;
            HeaderGrid.Margin = new Thickness(m.HeaderLeft, 0, m.HeaderRight, 0);
            MugImage.Width = m.MugSize;
            MugImage.Height = m.MugSize;
            MugImage.Margin = new Thickness(0, m.MugTop, 0, 0);
            AppNamePanel.Margin = new Thickness(m.NameGap, m.NameTop, 0, 0);
            LaptopTabButton.Margin = new Thickness(0, m.TabTop, m.TabGap, 0);
            KeyboardTabButton.Margin = new Thickness(0, m.TabTop, m.TabGap, 0);
            MonitorsTabButton.Margin = new Thickness(0, m.TabTop, 0, 0);
            AppNameText.FontSize = m.AppFont;
            StatusText.FontSize = m.AppFont;
            var tabStyle = (Style)Application.Current.Resources[m.TabStyle];
            LaptopTabButton.Style = tabStyle;
            KeyboardTabButton.Style = tabStyle;
            MonitorsTabButton.Style = tabStyle;
            LaptopTabButton.ApplyTemplate();
            KeyboardTabButton.ApplyTemplate();
            MonitorsTabButton.ApplyTemplate();
            TabPill.Width = m.UnderlineWidth;
            TabPill.Height = m.UnderlineHeight;
            PillFill.CornerRadius = new CornerRadius(m.UnderlineHeight / 2);
            ContentHost.Margin = new Thickness(0, m.ContentTop, 0, 0);
            FooterBar.Height = m.FooterH;
            FooterBar.Padding = new Thickness(m.FooterRightPad, 0, m.FooterRightPad, 0);
            foreach (var button in new[] { MoreButton, RefreshButton, PowerButton })
            {
                button.Width = m.FooterBtn;
                button.Height = m.FooterBtn;
            }
            MoreIcon.FontSize = m.FooterIconFont;
            RefreshIcon.FontSize = m.FooterIconFont;
            PowerIcon.FontSize = m.FooterIconFont;
            if (_laptopTab is not null)
            {
                _laptopTab.LaptopHost.Margin = new Thickness(Lap.PagePad, 0, Lap.PagePad, Lap.PageBottomPad);
                _laptopTab.LaptopHost.Spacing = Lap.SectionGap;
            }
            if (_keyboardTab is not null)
            {
                _keyboardTab.DeviceHost.Margin = new Thickness(Kb.PagePad, 0, Kb.PagePad, Kb.PageBottomPad);
                _keyboardTab.DeviceHost.Spacing = Kb.SectionGap;
            }
            if (_monitorsTab is not null)
            {
                _monitorsTab.MonitorsHost.Margin = new Thickness(Mon.PagePad, 0, Mon.PagePad, Mon.PageBottomPad);
                _monitorsTab.MonitorsHost.Spacing = Mon.SectionGap;
            }
        }

        // ------------------------------------------------------- selection pill

        /// <summary>
        /// Positions the selection pill under the active tab. When
        /// <paramref name="animate"/> is true and the pill already has a
        /// position, runs the WinUI NavigationView top-mode selection-indicator
        /// animation on the pill's hand-off visual: 600 ms total, the leading
        /// edge stretches to bridge the two tabs over 200 ms (cubic-bezier
        /// (0.9,0.1,1,0.2), pivot jumps at 200 ms), then the trailing edge
        /// contracts onto the new tab over 400 ms (cubic-bezier(0.1,0.9,0.2,1)).
        /// </summary>
        private void UpdateTabPill(bool animate)
        {
            var m = M;
            var tab = ActiveTabButton();
            if (tab.Visibility != Visibility.Visible || (tab.Content is not string label) || string.IsNullOrEmpty(label))
            {
                TabPill.Visibility = Visibility.Collapsed;
                return;
            }
            TabPill.Visibility = Visibility.Visible;

            try
            {
                TabPillCanvas.UpdateLayout();
            }
            catch
            {
                // Cosmetic-only.
            }
            if (!TryGetTabUnderlineRect(tab, m, out var x, out var y, out var w))
            {
                return;
            }

            var oldX = _pillX;
            var oldW = _pillW;
            var hadPosition = _pillW > 0;
            _pillX = x;
            _pillY = y;
            _pillW = w;

            TabPill.Width = w;
            TabPill.Height = m.UnderlineHeight;
            PillFill.CornerRadius = new CornerRadius(m.UnderlineHeight / 2);
            Canvas.SetLeft(TabPill, x);
            Canvas.SetTop(TabPill, y);

            // The animation runs on PillFill's visual (its layout offset inside
            // the container is always 0,0), in container-relative coordinates
            // exactly like NavigationView's selection indicator: Offset.X from
            // (oldX - x) to 0 while Scale.X stretches the leading edge to bridge
            // the two tabs over 200 ms, then the trailing edge contracts.
            var visual = ElementCompositionPreview.GetElementVisual(PillFill);
            ResetPillVisual(visual);

            if (!animate || !hadPosition || (Math.Abs(oldX - x) < 0.5 && Math.Abs(oldW - w) < 0.5))
            {
                return;
            }

            try
            {
                TabPillCanvas.UpdateLayout();
                var comp = visual.Compositor;
                var from = (float)(oldX - x);
                var to = 0f;
                var dimension = (float)w;
                var beginScale = (float)(oldW / w);
                var endScale = 1f;

                var singleStep = comp.CreateStepEasingFunction();
                singleStep.IsFinalStepSingleFrame = true;

                var posAnim = comp.CreateScalarKeyFrameAnimation();
                posAnim.InsertKeyFrame(0f, from < to ? from : from + dimension * (beginScale - 1));
                posAnim.InsertKeyFrame(0.333f, from < to ? to + dimension * (endScale - 1) : to, singleStep);
                posAnim.Duration = TimeSpan.FromMilliseconds(600);

                var bezStretch = comp.CreateCubicBezierEasingFunction(new Vector2(0.9f, 0.1f), new Vector2(1.0f, 0.2f));
                var bezSettle = comp.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));
                var scaleAnim = comp.CreateScalarKeyFrameAnimation();
                scaleAnim.InsertKeyFrame(0f, beginScale);
                scaleAnim.InsertKeyFrame(0.333f, Math.Abs(to - from) / dimension + (from < to ? endScale : beginScale), bezStretch);
                scaleAnim.InsertKeyFrame(1.0f, endScale, bezSettle);
                scaleAnim.Duration = TimeSpan.FromMilliseconds(600);

                var centerAnim = comp.CreateScalarKeyFrameAnimation();
                centerAnim.InsertKeyFrame(0f, from < to ? 0f : dimension);
                centerAnim.InsertKeyFrame(1.0f, from < to ? dimension : 0f, singleStep);
                centerAnim.Duration = TimeSpan.FromMilliseconds(200);

                visual.StartAnimation("Offset.X", posAnim);
                visual.StartAnimation("Scale.X", scaleAnim);
                visual.StartAnimation("CenterPoint.X", centerAnim);

                if (_pillTimer is null)
                {
                    _pillTimer = _dispatcher.CreateTimer();
                    _pillTimer.IsRepeating = false;
                    _pillTimer.Tick += (_, _) =>
                    {
                        ResetPillVisual(ElementCompositionPreview.GetElementVisual(PillFill));
                    };
                }
                _pillTimer.Stop();
                _pillTimer.Interval = TimeSpan.FromMilliseconds(660);
                _pillTimer.Start();
                App.Log($"flyout: pill {oldX:0.#}->{x:0.#} w={w:0.#} from={from:0.#}");
            }
            catch (Exception ex)
            {
                App.Log("flyout: pill animation failed: " + ex.Message);
            }
        }

        private static void ResetPillVisual(Visual visual)
        {
            try
            {
                visual.StopAnimation("Offset.X");
                visual.StopAnimation("Scale.X");
                visual.StopAnimation("CenterPoint.X");
                visual.Scale = Vector3.One;
                visual.CenterPoint = Vector3.Zero;
            }
            catch
            {
                // Cosmetic-only.
            }
        }

        private bool TryGetTabUnderlineRect(ToggleButton tab, FlyoutMetrics m, out double x, out double y, out double w)
        {
            x = y = 0;
            w = m.UnderlineWidth;
            try
            {
                var text = FindTemplateChild<ContentPresenter>(tab, "TabText");
                if (text is null || text.ActualWidth <= 0 || tab.ActualWidth <= 0)
                {
                    return false;
                }
                var p = text.TransformToVisual(TabPillCanvas).TransformPoint(new Point(0, 0));
                var centerX = p.X + text.ActualWidth / 2.0;
                x = centerX - w / 2.0;
                y = p.Y + text.ActualHeight + m.TabUnderlineGap;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private ToggleButton ActiveTabButton() => _onLaptopTab ? LaptopTabButton
            : _onMonitorsTab ? MonitorsTabButton
            : KeyboardTabButton;

        private void PlaceTabPillStatic()
        {
            var m = M;
            var tab = ActiveTabButton();
            if (tab.Visibility != Visibility.Visible || !TryGetTabUnderlineRect(tab, m, out var x, out var y, out var w))
            {
                return;
            }
            _pillX = x;
            _pillY = y;
            _pillW = w;
            TabPill.Width = w;
            TabPill.Height = m.UnderlineHeight;
            PillFill.CornerRadius = new CornerRadius(m.UnderlineHeight / 2);
            Canvas.SetLeft(TabPill, x);
            Canvas.SetTop(TabPill, y);
            var visual = ElementCompositionPreview.GetElementVisual(PillFill);
            ResetPillVisual(visual);
        }

        /// <summary>First visual descendant with the given name (template parts).</summary>
        private static T? FindTemplateChild<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match && match.Name == name)
                {
                    return match;
                }
                var nested = FindTemplateChild<T>(child, name);
                if (nested is not null)
                {
                    return nested;
                }
            }
            return null;
        }

        /// <summary>Footer power button is available on both pages (it exits the app).</summary>
        private void UpdateFooter()
        {
            PowerButton.Visibility = Visibility.Visible;
        }

        /// <summary>Re-applies the tray layout after Settings changed pages/order/visibility.</summary>
        public void ReloadLayout()
        {
            ApplyPageEnablement();
            RenderActiveTab();
            UpdateHeader();
            UpdateMenuStates();
            UpdateFooter();
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));

            if (_shown && AppWindow.IsVisible && !_closing)
            {
                AnimateFlyoutHeight(MeasureContentHeightPx());
            }
        }

        private void RenderActiveTab()
        {
            if (_onLaptopTab)
            {
                RenderLaptop();
            }
            else if (_onMonitorsTab)
            {
                RenderMonitors();
            }
            else
            {
                RenderBlocks();
            }
        }

        // ---------------------------------------------------------------- show / hide

        /// <summary>Tracked explicitly; the AppWindow API is not reliable after Hide.</summary>
        public bool IsOpen => _shown;

        /// <summary>Clears the pending tray-click marker (called by the tray toggle).</summary>
        internal void ClearTrayClickPending() => _trayClickPending = false;

        private bool _warmed;

        /// <summary>
        /// Realizes the flyout's XAML tree once at startup: the very first show
        /// of a fresh window defers its layout/render pass to the next ticks
        /// (measured ~300-400 ms of UI-thread work), which left the first tray
        /// click staring at an empty desktop before the slide finally started.
        /// Shown transparent and off-screen without activation for a few frames,
        /// then hidden again; the first real open then lays out immediately.
        /// </summary>
        internal void WarmUp()
        {
            if (_warmed || _shown || _showing)
            {
                return;
            }
            _warmed = true;
            try
            {
                ComputeTrayAnchor();
                ApplyPageEnablement();
                RenderActiveTab();
                UpdateHeader();
                UpdateMenuStates();
                UpdateFooter();
                UpdateStatusTexts();
                _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));
                var scale = Scale;
                if (scale <= 0)
                {
                    return;
                }
                var widthDp = M.Width;
                var width = (int)Math.Round(widthDp * scale);
                PanelBorder.Width = widthDp;
                var fullH = MeasureContentHeightPx();
                if (fullH <= 0)
                {
                    return;
                }
                _contentHPx = fullH;
                _slideExpanded = true;
                var winH = fullH + GapInWindowPx;
                ResetPanelOffset();
                RootGrid.Opacity = 0;
                AppWindow.Resize(new SizeInt32(width, winH));
                AppWindow.Move(new PointInt32(-32000, -32000));
                ApplyPanelRegion(0);
                AppWindow.Show(false);
                RootGrid.UpdateLayout();
                var t = _dispatcher.CreateTimer();
                t.Interval = TimeSpan.FromMilliseconds(400);
                t.IsRepeating = false;
                t.Tick += (_, _) =>
                {
                    if (!_shown && !_showing)
                    {
                        // The first measure of a fresh tree over-reports (753
                        // vs the settled 667); once laid out it matches the
                        // real content height. Size the hidden window to that
                        // settled height so the island settles at the final
                        // client size before the first open.
                        var settled = MeasureContentHeightPx();
                        if (settled > 0 && Math.Abs(settled - _contentHPx) > 1)
                        {
                            _contentHPx = settled;
                            AppWindow.Resize(new SizeInt32(width, settled + GapInWindowPx));
                            ApplyPanelRegion(0);
                        }
                        HideNow();
                        App.Log($"flyout: warmup done h={settled} (first measure {fullH})");
                    }
                    RootGrid.Opacity = 1;
                };
                t.Start();
            }
            catch (Exception ex)
            {
                RootGrid.Opacity = 1;
                App.Log("flyout: warmup failed: " + ex);
            }
        }

        /// <summary>True while the Win+A close animation is running (the window
        /// is already logically hidden and hides for real when it finishes).</summary>
        public bool IsClosing => _closing;

        public void Hide()
        {
            _pollTimer.Stop();
            _dismissDelay.Stop();
            UninstallDismissHook();

            if (_closing || _showing)
            {
                // Close animation already in flight (it hides the window when it
                // lands), or the flyout is mid-show: ignore.
                return;
            }
            if (!_shown && !AppWindow.IsVisible)
            {
                return;
            }
            _shown = false;

            if (AppWindow.IsVisible)
            {
                // Win+A close: slide the panel down behind the taskbar edge
                // (clipped at the work-area bottom), then hide for real.
                StartCloseSlide();
            }
            else
            {
                HideNow();
            }
        }

        private void HideNow()
        {
            StopSizeAnimation();
            StopSlideAnimation();
            _slideTimer?.Stop();
            _closing = false;
            _slideOpen = false;
            AppWindow.Hide();
            // Leave the panel parked below the clip edge with the region
            // empty: the hide is applied asynchronously, and clearing the
            // region / resetting the offset while it was in flight flashed
            // the full acrylic panel for a frame on close. ShowAtTray resets
            // both before the next show.
            if (_slideExpanded)
            {
                _slideOffsetPx = Math.Max(_slideDistancePx, _slideOffsetPx);
                SetPanelOffsetY(_slideOffsetPx);
            }
            else
            {
                _slideOffsetPx = 0;
                ResetPanelOffset();
            }
        }

        private Visual PanelVisual => ElementCompositionPreview.GetElementVisual(PanelBorder);

        private void ResetPanelOffset()
        {
            try
            {
                var visual = PanelVisual;
                visual.StopAnimation("Offset.Y");
                visual.Offset = new Vector3(0, 0, 0);
            }
            catch
            {
                // Cosmetic-only.
            }
            ApplyPanelRegion(0);
        }

        private void SetPanelOffsetY(double y)
        {
            try
            {
                var visual = PanelVisual;
                visual.StopAnimation("Offset.Y");
                visual.Offset = new Vector3(0, (float)y, 0);
            }
            catch
            {
                // Cosmetic-only.
            }
            ApplyPanelRegion(y);
        }

        private void EnsureSlideTimer()
        {
            if (_slideTimer is null)
            {
                _slideTimer = _dispatcher.CreateTimer();
                _slideTimer.IsRepeating = false;
                _slideTimer.Tick += (_, _) => OnSlideTimer();
            }
        }

        private void OnSlideTimer()
        {
            if (_closing)
            {
                App.Log("flyout: close slide done");
                HideNow();
                return;
            }
            if (_slideOpen)
            {
                _slideOpen = false;
                _slideOffsetPx = 0;
                StopSlideAnimation();
                SetPanelOffsetY(0);
                CollapseToRest();
                App.Log("flyout: open slide done");
                // Self-heal: if the content height measured before/during Show
                // was wrong (e.g. a re-entrant layout pass), correct it now.
                if (_shown && !_closing && !_showing)
                {
                    var measured = MeasureContentHeightPx();
                    if (measured > 0 && Math.Abs(measured - _contentHPx) > 1)
                    {
                        App.Log($"flyout: self-heal height {_contentHPx}->{measured}");
                        AnimateFlyoutSize(MeasureContentWidthPx(), measured);
                    }
                }
            }
        }

        /// <summary>
        /// Open slide (Win+A frames): panel starts fully below the window's
        /// bottom clip edge (distance = panel height + transparent tray gap) and
        /// slides to 0 over 215 ms with the fitted decelerate curve.
        /// Driven per frame on the UI thread together with the window region:
        /// the transparent window carries a DWM glass frame (shadow + 1 px
        /// highlight) around its rectangle, so the region is clipped to the
        /// panel's moving top edge — otherwise the frame's top line floats at
        /// the final window top while the panel is still below it.
        /// </summary>
        private void StartOpenSlide(double distancePx)
        {
            _closing = false;
            _slideOpen = true;
            _slideDistancePx = distancePx;
            _slideOffsetPx = distancePx;
            SetPanelOffsetY(distancePx);
            StartSlideAnimation(distancePx, 0, EaseOpen, OpenSlideMs);
        }

        /// <summary>
        /// Close slide (Win+A frames): from the current offset to fully below
        /// the bottom edge over 155 ms with the fitted accelerate curve.
        /// </summary>
        private void StartCloseSlide()
        {
            _closing = true;
            _slideOpen = false;
            double cur = _slideOffsetPx;
            if (double.IsNaN(cur) || cur < 0)
            {
                cur = 0;
            }
            var distance = Math.Max(_slideDistancePx, _contentHPx + TrayGapPx);
            _slideDistancePx = distance;
            _slideOffsetPx = cur;
            ExpandForSlide();
            StartSlideAnimation(cur, distance, EaseClose, CloseSlideMs);
        }

        private System.Diagnostics.Stopwatch? _slideClock;
        private double _slideFromPx, _slideToPx;
        private int _slideDurMs;
        private (double X1, double Y1, double X2, double Y2) _slideCurve;
        private bool _slideHooked;

        private void StartSlideAnimation(double from, double to, (double X1, double Y1, double X2, double Y2) curve, int durationMs)
        {
            _slideFromPx = from;
            _slideToPx = to;
            _slideCurve = curve;
            _slideDurMs = durationMs;
            _slideClock = null; // started on the first presented frame
            if (!_slideHooked)
            {
                CompositionTarget.Rendering += OnSlideFrame;
                _slideHooked = true;
            }
        }

        private void StopSlideAnimation()
        {
            if (_slideHooked)
            {
                CompositionTarget.Rendering -= OnSlideFrame;
                _slideHooked = false;
            }
            _slideClock = null;
        }

        private void OnSlideFrame(object? sender, object e)
        {
            if (!_slideHooked)
            {
                return;
            }
            if (_slideClock is null)
            {
                // Start the clock on the first presented frame: on the first
                // open the window's show/layout commit can eat 40-60 ms before
                // the first frame, and counting that would make the panel pop
                // in part-way up instead of sliding from the taskbar edge.
                _slideClock = System.Diagnostics.Stopwatch.StartNew();
                EnsureSlideTimer();
                _slideTimer!.Stop();
                _slideTimer.Interval = TimeSpan.FromMilliseconds(_slideDurMs + 25);
                _slideTimer.Start();
            }
            var ms = _slideClock.Elapsed.TotalMilliseconds;
            var p = Math.Min(1.0, ms / Math.Max(1, _slideDurMs));
            var eased = CubicBezier(_slideCurve.X1, _slideCurve.Y1, _slideCurve.X2, _slideCurve.Y2, p);
            var off = _slideFromPx + (_slideToPx - _slideFromPx) * eased;
            if (p >= 1.0)
            {
                off = _slideToPx;
            }
            _slideOffsetPx = off;
            SetPanelOffsetY(off);
            if (p >= 1.0)
            {
                StopSlideAnimation();
                if (!_closing)
                {
                    CollapseToRest();
                }
            }
        }

        /// <summary>Re-renders, then anchors the flyout to the tray icon.</summary>
        public void ShowAtTray()
        {
            if (_showing)
            {
                return;
            }
            _showing = true;
            try
            {
                StopSizeAnimation();
                StopSlideAnimation();
                _slideTimer?.Stop();
                _closing = false;
                _slideOpen = false;

                // Batch item 3: the anchor is derived ONCE per open — from the tray
                // icon's actual screen rect (taskbar position + orientation aware),
                // never from the cursor. Later content resizes reuse this anchor.
                ComputeTrayAnchor();
                ApplyPageEnablement();
                RenderActiveTab();
                if (_onMonitorsTab)
                {
                    RequestMonitorRefresh();
                }
                UpdateHeader();
                UpdateMenuStates();
                UpdateFooter();
                UpdateStatusTexts();
                // The show path already rendered exactly this layout; without this
                // the first poll tick would rebuild again and fire a bottom-pinned
                // resize animation off the stale pre-content position.
                _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));

                var scale = Scale;
                if (scale <= 0)
                {
                    return;
                }
                var widthDp = M.Width;
                var width = (int)Math.Round(widthDp * scale);
                PanelBorder.Width = widthDp;

                // Measure the full content height BEFORE showing so the panel is
                // already at its final size on the first frame. A page navigated
                // in this call may not have applied its template until the window
                // is shown, so the height is re-measured right after Show() —
                // still inside this dispatcher turn, before any frame is presented.
                var fullH = MeasureContentHeightPx();
                if (fullH <= 0)
                {
                    fullH = 500;
                }
                var gapPx = TrayGapPx;
                _slideExpanded = true;
                var extraBottom = GapInWindowPx;
                var winH = fullH + extraBottom;
                var (fx, fy) = WindowPosition(width, fullH);
                var distance = fullH + gapPx;
                _contentHPx = fullH;
                _slideDistancePx = distance;
                _slideOffsetPx = distance;
                ResetPanelOffset();
                SetPanelOffsetY(distance);
                AppWindow.Resize(new SizeInt32(width, winH));
                AppWindow.Move(new PointInt32(fx, fy));
                ApplyPanelRegion(distance);
                RootGrid.Opacity = 1;
                AppWindow.Show();
                Activate();
                ForceForeground();

                try
                {
                    RootGrid.UpdateLayout();
                }
                catch
                {
                    // Cosmetic-only.
                }
                var remeasured = MeasureContentHeightPx();
                if (remeasured > 0 && Math.Abs(remeasured - fullH) > 1)
                {
                    fullH = remeasured;
                    winH = fullH + extraBottom;
                    (fx, fy) = WindowPosition(width, fullH);
                    AppWindow.Resize(new SizeInt32(width, winH));
                    AppWindow.Move(new PointInt32(fx, fy));
                    ApplyPanelRegion(distance);
                    distance = fullH + gapPx;
                    _contentHPx = fullH;
                    _slideDistancePx = distance;
                    _slideOffsetPx = distance;
                    SetPanelOffsetY(distance);
                }

                // NOTE: nothing touches the main window here — the flyout must
                // open without dragging the main window (hidden, minimized or
                // visible) anywhere.
                PlaceTabPillStatic();
                _shown = true;
                InstallDismissHook();
                _pollTimer.Start();
                StartOpenSlide(distance);
                App.Log($"flyout: shown, foreground={GetForegroundWindow() == _hwnd} h={fullH} w={width} winH={winH} slide={distance:0} tid={GetCurrentThreadId()}");

                _ = RefreshDataAsync();
            }
            finally
            {
                _showing = false;
            }
        }

        // --------------------------------------------------- height/size animation

        private void StopSizeAnimation()
        {
            _animatingSize = false;
            if (_renderingHooked)
            {
                CompositionTarget.Rendering -= OnSizeAnimFrame;
                _renderingHooked = false;
            }
        }

        /// <summary>
        /// Animates the window to the measured content height (and current
        /// page width) with the bottom edge pinned to the tray anchor. Used for
        /// tab switches, content rebuilds and the refresh state. No-op while
        /// hidden or during the open/close slide's own bookkeeping.
        /// </summary>
        private void AnimateFlyoutHeight(int targetPx)
        {
            if (!_shown || _closing || _showing)
            {
                App.Log($"flyout: animate skipped to {targetPx} (shown={_shown} closing={_closing})");
                return;
            }
            AnimateFlyoutSize(MeasureContentWidthPx(), targetPx);
        }

        private void AnimateFlyoutSize(int targetW, int targetH)
        {
            if (!_shown || _closing || _showing || targetW <= 0 || targetH <= 0)
            {
                return;
            }

            var curW = _animatingSize ? _curW : AppWindow.Size.Width;
            var curH = _animatingSize ? _curH : Math.Max(1, AppWindow.Size.Height - GapInWindowPx);
            if (_animatingSize && Math.Abs(targetH - _sizeToH) < 2 && Math.Abs(targetW - _sizeToW) < 2)
            {
                return; // already animating to this exact size
            }
            if (Math.Abs(targetH - curH) < 2 && Math.Abs(targetW - curW) < 2)
            {
                return;
            }

            var grow = targetH >= curH;
            App.Log($"flyout: animate {curW}x{curH}->{targetW}x{targetH} ({(grow ? "grow" : "shrink")})");
            _sizeFromW = curW;
            _sizeToW = targetW;
            _sizeFromH = curH;
            _sizeToH = targetH;
            _curW = curW;
            _curH = curH;
            _sizeMs = grow ? ResizeGrowMs : ResizeShrinkMs;
            (_sizeX1, _sizeY1, _sizeX2, _sizeY2) = grow ? EaseResizeIn : EaseResizeOut;
            _animStart = DateTime.UtcNow;
            _animatingSize = true;
            _animFrames = 0;
            _lastAppliedW = -1;
            _lastAppliedH = -1;
            if (!_renderingHooked)
            {
                CompositionTarget.Rendering += OnSizeAnimFrame;
                _renderingHooked = true;
            }
        }

        private void OnSizeAnimFrame(object? sender, object e)
        {
            if (!_animatingSize)
            {
                StopSizeAnimation();
                return;
            }
            var ms = (DateTime.UtcNow - _animStart).TotalMilliseconds;
            var p = Math.Min(1.0, ms / Math.Max(1, _sizeMs));
            var eased = CubicBezier(_sizeX1, _sizeY1, _sizeX2, _sizeY2, p);
            var w = Math.Max(1, (int)Math.Round(_sizeFromW + (_sizeToW - _sizeFromW) * eased));
            var h = Math.Max(1, (int)Math.Round(_sizeFromH + (_sizeToH - _sizeFromH) * eased));
            if (p >= 1.0)
            {
                w = _sizeToW;
                h = _sizeToH;
            }
            _curW = w;
            _curH = h;
            ApplyAnimatedSize(w, h);
            _animFrames++;
            if (p >= 1.0)
            {
                StopSizeAnimation();
                _contentHPx = _sizeToH;
                App.Log($"flyout: anim done {w}x{h} ms={(int)ms} frames={_animFrames}");
            }
        }

        private void ApplyAnimatedSize(int contentW, int contentH)
        {
            var winH = contentH + GapInWindowPx;
            if (_lastAppliedW == contentW && _lastAppliedH == winH)
            {
                return;
            }
            _lastAppliedW = contentW;
            _lastAppliedH = winH;
            try
            {
                if (_anchorValid)
                {
                    var (x, y) = WindowPosition(contentW, contentH);
                    SetWindowPos(_hwnd, IntPtr.Zero, x, y, contentW, winH, SWP_NOZORDER | SWP_NOACTIVATE);
                }
                else
                {
                    AppWindow.Resize(new SizeInt32(contentW, winH));
                }
                ApplyPanelRegion(_slideOffsetPx);
            }
            catch
            {
                // Cosmetic-only; never break the flyout over a frame.
            }
        }

        /// <summary>CSS-style cubic-bezier(x1,y1,x2,y2) evaluated at x = t (0..1).</summary>
        private static double CubicBezier(double x1, double y1, double x2, double y2, double t)
        {
            if (t <= 0)
            {
                return 0;
            }
            if (t >= 1)
            {
                return 1;
            }

            // P0 = (0,0), P3 = (1,1).
            double SampleX(double u) => ((1 - 3 * x2 + 3 * x1) * u + (3 * x2 - 6 * x1)) * u * u + 3 * x1 * u;
            double SampleY(double u) => ((1 - 3 * y2 + 3 * y1) * u + (3 * y2 - 6 * y1)) * u * u + 3 * y1 * u;
            double SampleDX(double u) => (3 * (1 - 3 * x2 + 3 * x1) * u + 2 * (3 * x2 - 6 * x1)) * u + 3 * x1;

            var lo = 0.0;
            var hi = 1.0;
            var u = t;
            for (var i = 0; i < 8; i++)
            {
                var x = SampleX(u);
                if (Math.Abs(x - t) < 1e-5)
                {
                    break;
                }
                if (x < t)
                {
                    lo = u;
                }
                else
                {
                    hi = u;
                }
                var dx = SampleDX(u);
                u = Math.Abs(dx) > 1e-6 ? u - (x - t) / dx : (lo + hi) / 2;
                if (u < lo || u > hi)
                {
                    u = (lo + hi) / 2;
                }
            }
            return SampleY(u);
        }

        private int MeasureContentWidthPx() => Math.Max(1, (int)Math.Round(M.Width * Scale));

        /// <summary>Height in physical pixels for the current content, clamped to the monitor.</summary>
        private int MeasureContentHeightPx()
        {
            try
            {
                if (RootGrid.XamlRoot is null)
                {
                    // Not connected to the visual tree yet (first open, before Show).
                    return _contentHPx > 0 ? (int)Math.Round(_contentHPx) : AppWindow.Size.Height;
                }
                var scale = Scale;
                var widthDp = M.Width;
                DisplayArea area;
                try
                {
                    area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
                }
                catch
                {
                    // Before the first Show the window id is not resolvable yet.
                    area = DisplayArea.Primary;
                }
                var work = area.WorkArea;
                var maxH = work.Height - (int)Math.Round(40 * scale);

                var pageScroll = CurrentPageScroll();
                if (pageScroll is not null)
                {
                    pageScroll.MaxHeight = double.PositiveInfinity;
                }

                // Measure UNCONSTRAINED: DesiredSize after a window arrange is
                // capped by the current client rect, which would compound the
                // window smaller on every open (observed as a shrink loop).
                RootGrid.Measure(new Size(widthDp, double.PositiveInfinity));
                var natural = RootGrid.DesiredSize.Height;

                if (pageScroll is not null && natural * scale > maxH)
                {
                    // Short work area (e.g. 175% scaling): let the page scroll
                    // instead of letting the bottom-anchored layout clip its
                    // header off-screen.
                    var overflowDp = natural - maxH / scale;
                    pageScroll.MaxHeight = Math.Max(120, pageScroll.DesiredSize.Height - overflowDp);
                    RootGrid.Measure(new Size(widthDp, double.PositiveInfinity));
                }

                var measured = (int)Math.Round(Math.Min(RootGrid.DesiredSize.Height * scale, maxH));
                if (measured >= maxH && _contentHPx > 0 && _contentHPx < maxH - 120)
                {
                    App.Log($"flyout: measure clamped natural={natural:0.#}dp maxH={maxH}px prev={_contentHPx:0}px");
                }
                return measured;
            }
            catch (Exception ex)
            {
                App.Log("flyout: measure height failed: " + ex.GetType().Name + ": " + ex.Message);
                return _contentHPx > 0 ? (int)Math.Round(_contentHPx) : AppWindow.Size.Height;
            }
        }

        private ScrollViewer? CurrentPageScroll() => TabFrame.Content switch
        {
            TrayLaptopTabPage laptop => laptop.PageScroll,
            TrayKeyboardTabPage keyboard => keyboard.PageScroll,
            TrayMonitorsTabPage monitors => monitors.PageScroll,
            _ => null,
        };

        /// <summary>Sizes the borderless window to its content and anchors it above the tray icon.</summary>
        private void FitToContent()
        {
            try
            {
                var height = MeasureContentHeightPx();
                var width = MeasureContentWidthPx();
                if (width <= 0 || height <= 0)
                {
                    return;
                }

                _contentHPx = height;
                AppWindow.Resize(new SizeInt32(width, height + GapInWindowPx));
                ApplyPanelRegion(_slideOffsetPx);
            }
            catch
            {
                // Cosmetic-only; never break the flyout over sizing.
            }
        }

        /// <summary>
        /// Batch item 3: derives the flyout anchor from the tray icon's screen
        /// rect — the way Windows' own Quick Settings anchors to the tray
        /// button, not to the cursor. Called once per open; every later
        /// reposition (content resize, tab switch, sync toggle) reuses the
        /// stored rect, so the flyout stays visually anchored in place.
        /// Falls back to the cursor position ONLY when the icon rect cannot be
        /// read (icon parked in the taskbar overflow) — still once per open.
        /// </summary>
        private void ComputeTrayAnchor()
        {
            _anchorValid = false;
            try
            {
                var tray = _shell.TrayIconService;
                if (tray is { } icon && icon.TryGetScreenRect(out var left, out var top, out var right, out var bottom))
                {
                    _iconLeft = left;
                    _iconTop = top;
                    _iconRight = right;
                    _iconBottom = bottom;
                }
                else if (GetCursorPos(out var pt))
                {
                    // Overflow-fallback: a ~24 px square around the cursor.
                    _iconLeft = pt.X - 12;
                    _iconTop = pt.Y - 12;
                    _iconRight = pt.X + 12;
                    _iconBottom = pt.Y + 12;
                }
                else
                {
                    return;
                }

                // Taskbar edge = whichever work-area border the icon sits on.
                var center = new PointInt32((_iconLeft + _iconRight) / 2, (_iconTop + _iconBottom) / 2);
                var work = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Nearest).WorkArea;
                const int edgeSlack = 8;
                if (_iconBottom >= work.Y + work.Height - edgeSlack)
                {
                    _anchorEdge = TrayEdge.Bottom;
                }
                else if (_iconTop <= work.Y + edgeSlack)
                {
                    _anchorEdge = TrayEdge.Top;
                }
                else if (_iconRight <= work.X + edgeSlack)
                {
                    _anchorEdge = TrayEdge.Left;
                }
                else if (_iconLeft >= work.X + work.Width - edgeSlack)
                {
                    _anchorEdge = TrayEdge.Right;
                }
                else
                {
                    _anchorEdge = TrayEdge.Bottom;
                }

                _anchorValid = true;
                App.Log($"flyout: anchor icon=({_iconLeft},{_iconTop})-({_iconRight},{_iconBottom}) edge={_anchorEdge}");
            }
            catch (Exception ex)
            {
                App.Log("flyout: anchor computation failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Window position for a given panel size, anchored to the stored tray-icon
        /// rect: on the standard bottom taskbar the window's bottom edge sits on
        /// the taskbar top (icon top) and carries a transparent TrayGapPx strip
        /// below the panel, so the panel floats TrayGapPx above the taskbar like
        /// the mockup and the open/close slide is clipped at the taskbar top.
        /// </summary>
        private (int X, int Y) WindowPosition(int panelW, int panelH)
        {
            var centerX = (_iconLeft + _iconRight) / 2;
            var centerY = (_iconTop + _iconBottom) / 2;
            var gap = TrayGapPx;
            var winH = panelH + ExtraBottomPx;
            int x, y;
            switch (_anchorEdge)
            {
                case TrayEdge.Top:
                    x = centerX - panelW / 2;
                    y = _iconBottom + gap;
                    break;
                case TrayEdge.Left:
                    x = _iconRight + gap;
                    y = centerY - panelH / 2;
                    break;
                case TrayEdge.Right:
                    x = _iconLeft - gap - panelW;
                    y = centerY - panelH / 2;
                    break;
                default: // Bottom (the standard taskbar)
                    x = centerX - panelW / 2;
                    y = _iconTop - winH;
                    break;
            }

            // Clamp into the monitor's work area so nothing lands off-screen.
            var center = new PointInt32(x + panelW / 2, y + winH / 2);
            var work = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Nearest).WorkArea;
            x = Math.Clamp(x, work.X, work.X + work.Width - panelW);
            y = Math.Clamp(y, work.Y, work.Y + work.Height - winH);
            return (x, y);
        }

        /// <summary>Positions the window from the STORED tray-icon anchor.</summary>
        private void PositionAtTray()
        {
            try
            {
                if (!_anchorValid)
                {
                    // No anchor yet (first layout before ComputeTrayAnchor):
                    // leave the window where it is; ShowAtTray corrects it.
                    return;
                }

                var size = AppWindow.Size;
                var panelH = Math.Max(1, size.Height - GapInWindowPx);
                var (x, y) = WindowPosition(size.Width, panelH);
                AppWindow.Move(new PointInt32(x, y));
            }
            catch
            {
                // Cosmetic-only.
            }
        }

        // ---------------------------------------------------------------- live status

        private void PollTick()
        {
            var helperRunning = HelperProcess.IsRunning(out _);

            // An in-flight start/stop/restart label clears once the poll sees the
            // expected result (or after a safety timeout).
            if (_action != HelperAction.None)
            {
                var done = _action switch
                {
                    HelperAction.Starting or HelperAction.Restarting => helperRunning,
                    HelperAction.Stopping => !helperRunning,
                    _ => true,
                };
                if (done || DateTime.UtcNow - _actionStarted > TimeSpan.FromSeconds(10))
                {
                    _action = HelperAction.None;
                }
            }

            UpdateHeader();
            UpdateMenuStates();
            UpdateStatusTexts();

            // Rebuild the blocks only when the device layout changed; otherwise
            // just sync values in place (a rebuild would kill a slider drag).
            // While the Laptop tab is up (Keyboard page detached) the signature
            // still updates; AttachKeyboardTab re-renders on return.
            var signature = ComputeSignature(helperRunning);
            if (signature != _blockSignature)
            {
                _blockSignature = signature;
                if (_onLaptopTab ? _laptopTab is not null : _onMonitorsTab ? _monitorsTab is not null : _keyboardTab is not null)
                {
                    RenderActiveTab();
                    var measured = MeasureContentHeightPx();
                    App.Log($"flyout: rebuild blocks, measured h={measured} (window {AppWindow.Size.Height})");
                    AnimateFlyoutHeight(measured);
                }
            }
            else
            {
                SyncBlockValues();
            }

            // Live display topology (Win+P, hot-plug) + monitor values.
            MonitorService.Instance.Poll();
            if (_onMonitorsTab && _monitorsTab is not null)
            {
                UpdateMonitorsUi(animate: true);
                // PowerDisplay re-reads monitor values every 5 s
                // (monitor_refresh_delay); skip while a slider is being moved
                // or a write is still in flight.
                if (!_monitorRefreshRequested
                    && !MonitorService.Instance.HasPendingWrites
                    && (DateTime.UtcNow - _lastMonitorRefreshUtc).TotalSeconds >= 5
                    && (DateTime.UtcNow - _lastMonitorSliderChangeUtc).TotalSeconds >= 1.5)
                {
                    RequestMonitorRefresh();
                }
            }
        }

        /// <summary>
        /// Section status lines (Laptop mockups): "CPU 75°C / GPU 50°C" on
        /// Profile, "CPU 100% / GPU 100%" on Fan Mode, "AC / Fully charged" on
        /// FlexiCharge. Values come from the helper telemetry (hardware.ini)
        /// and GetSystemPowerStatus — the same sources as Home / Battery.
        /// </summary>
        private void UpdateStatusTexts()
        {
            var hw = HardwareBridge.Read();
            if (_profileStatus is not null || _fanStatus is not null)
            {
                // CPU clock from CC40's GetCurrentCpuSpeed source; GPU clock from
                // the NVML graphics clock (same source as CC40's NVGPU DLL).
                var cpuClock = SystemTelemetry.Cpu.Sample()?.AvgClockMhz;
                double? gpuClock = null;
                if (State.DgpuEnabled)
                {
                    SystemTelemetry.Gpu.RequestSample();
                    gpuClock = SystemTelemetry.Gpu.Sample(DateTime.UtcNow)?.CoreClockMhz;
                }

                if (_profileStatus is not null)
                {
                    _profileStatus.Text = $"CPU {FormatTemp(hw.Fan1Temp)} {FormatClock(cpuClock)} / GPU {FormatTemp(hw.Fan2Temp)} {FormatClock(gpuClock)}";
                }
                if (_fanStatus is not null)
                {
                    _fanStatus.Text = $"CPU {FormatDuty(hw.Fan1Duty)} {FormatRpm(hw.Rpm1)} / GPU {FormatDuty(hw.Fan2Duty)} {FormatRpm(hw.Rpm2)}";
                }
            }
            if (_chargeStatus is not null)
            {
                _chargeStatus.Text = ChargeStatusText();
            }
        }

        private static string FormatTemp(int temp) => temp > 0 ? $"{temp}°C" : "—";

        private static string FormatDuty(int duty) =>
            duty >= 0 ? $"{Math.Round(duty * 100.0 / 255.0):0}%" : "—";

        private static string FormatRpm(int rpm) => rpm > 0 ? $"{rpm} RPM" : "—";

        private static string FormatClock(double? mhz) => mhz is > 0 ? $"{mhz.Value:0} MHz" : "—";

        private static string ChargeStatusText()
        {
            var live = BatteryMonitor.GetLive();
            if (!live.Valid)
            {
                return "";
            }
            if (live.AcOnline)
            {
                if (live.Percent >= 100 || (!live.Charging && live.Percent >= 99))
                {
                    return "AC / Fully charged";
                }
                return live.Charging ? $"AC / Charging {live.Percent}%" : $"AC / {live.Percent}%";
            }
            return $"Battery / {live.Percent}%";
        }

        private bool IsSynced() => State.ExternalSync && _shell.ViaHid.IsConnected;

        /// <summary>What RenderBlocks' output layout depends on (including the
        /// Settings "Tray flyout controls" visibility flags — batch item 8).</summary>
        private string ComputeSignature(bool helperRunning) =>
            $"{helperRunning}|{State.ExternalSync}|{_shell.ViaHid.IsConnected}|{ProductName()}"
            + $"|{State.PinnedEffects}|{State.ExternalPinnedEffects}"
            + $"|{State.TrayShowBacklightSwitch}|{State.TrayShowBrightness}|{State.TrayShowSpeed}"
            + $"|{State.TrayShowRecent}|{State.TrayShowFavorite}"
            + $"|{State.TrayShowLaptopPage}|{State.TrayShowKeyboardPage}|{State.TrayShowMonitorsPage}"
            + $"|{State.TrayLaptopOrder}|{State.TrayLaptopHidden}"
            + $"|{State.TrayKeyboardOrder}|{State.TrayKeyboardHidden}";

        private string ProductName()
        {
            var name = _shell.ViaHid.DeviceSummary;
            var cut = name.IndexOf(" (", StringComparison.Ordinal);
            return cut > 0 ? name[..cut] : name;
        }

        /// <summary>Block title for the external board; many VIA products already end with "Keyboard".</summary>
        private string ExternalBlockName()
        {
            var name = ProductName();
            return name.EndsWith("Keyboard", StringComparison.OrdinalIgnoreCase) ? name : name + " Keyboard";
        }

        /// <summary>Combined title while Sync keyboards is on: both boards act as one
        /// keyboard, so every keyboard heading reads "Built-in &amp; &lt;board&gt;".</summary>
        private string CombinedBlockName()
        {
            var name = ProductName();
            return string.IsNullOrWhiteSpace(name) ? "Built-in & External Keyboard" : $"Built-in & {name}";
        }

        /// <summary>
        /// Batch item 6: the ambient "Active" label is gone. The status text
        /// appears only for actionable helper states (Stopped / Starting /
        /// Restarting / Stopping) and collapses otherwise.
        /// </summary>
        private void UpdateHeader()
        {
            var status = _action switch
            {
                HelperAction.Starting => "Starting...",
                HelperAction.Restarting => "Restarting...",
                HelperAction.Stopping => "Stopping...",
                _ => HelperProcess.IsRunning(out _) ? null : "Stopped",
            };

            StatusText.Text = status ?? "";
            StatusText.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>
        /// The "Run at startup" row shows its PowerButton glyph (E7E8) when
        /// off and swaps to the E73E CheckMark in the same icon slot when on
        /// (no separate check column).
        /// </summary>
        private void RootMenu_Opening(object sender, object e) => UpdateMenuStates();

        private void UpdateMenuStates()
        {
            var helperRunning = HelperProcess.IsRunning(out _);
            StartHelperItem.IsEnabled = !helperRunning;
            TerminateHelperItem.IsEnabled = helperRunning;
            var checkedNow = State.RestoreOnBoot;
            if (checkedNow != _lastStartupCheck)
            {
                _lastStartupCheck = checkedNow;
                RunAtStartupItem.Icon = new FontIcon
                {
                    Glyph = checkedNow ? "\uE73E" : "\uE7E8",
                    FontSize = 16,
                };
            }
        }

        private bool _lastStartupCheck;

        // ---------------------------------------------------------------- monitors page

        /// <summary>
        /// Monitors page (mockup): Link brightness toggle row, Mode section
        /// with four topology tiles, Controls section with one card holding
        /// each monitor's name and its supported sliders (DDC/CI brightness /
        /// contrast / volume, WMI brightness for the built-in display).
        /// </summary>
        private void RenderMonitors()
        {
            if (_monitorsTab is null)
            {
                return;
            }

            _updatingUi = true;
            _monitorsTab.MonitorsHost.Children.Clear();
            _monitorSliders.Clear();
            _monitorModeTiles.Clear();
            _monitorLinkToggle = null;
            try
            {
                _monitorsTab.MonitorsHost.Children.Add(BuildLinkBrightnessRow());
                _monitorsTab.MonitorsHost.Children.Add(BuildModeSection());
                _monitorsTab.MonitorsHost.Children.Add(BuildMonitorControlsSection());
            }
            finally
            {
                _updatingUi = false;
            }

            _monitorSignature = MonitorService.Instance.Signature() + "|" + State.MonitorLinked;
            SyncMonitorValues();
        }

        private FrameworkElement BuildLinkBrightnessRow()
        {
            var m = M;
            var grid = ToggleRowGrid(m);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon
            {
                Glyph = "\uE71B", // Link
                FontSize = m.SectionIconFont,
                Style = (Style)Application.Current.Resources["FlyoutSectionIcon"],
            };
            var label = new TextBlock
            {
                Text = "Link brightness",
                FontSize = m.TitleFont,
                Style = (Style)Application.Current.Resources["FlyoutTitleTextStyle"],
            };
            var toggle = CreateToggle(State.MonitorLinked, controlsEnabled: true);
            toggle.Toggled += MonitorLink_Toggled;

            Grid.SetColumn(icon, 0);
            Grid.SetColumn(label, 1);
            Grid.SetColumn(toggle, 2);
            grid.Children.Add(icon);
            grid.Children.Add(label);
            grid.Children.Add(toggle);
            ToolTipService.SetToolTip(grid, "Move every display's brightness together");
            _monitorLinkToggle = toggle;
            return grid;
        }

        private FrameworkElement BuildModeSection()
        {
            var m = M;
            var section = new StackPanel { Spacing = m.HeaderGap };
            section.Children.Add(SectionHeader("\uE7F4", "Mode", out _));

            var grid = new Grid { ColumnSpacing = 4 };
            for (var i = 0; i < 4; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            // Composite E7F7 laptop + monitor glyph pairs, matching the mockup:
            // PC screen = laptop + dimmed blank monitor (E7FB), Duplicate =
            // laptop + E7F9, Extend = laptop + E7FA, 2nd screen = dimmed laptop
            // + E7F9. Dimming is opacity on the inactive screen.
            var modes = new (DisplayMode Mode, string Label, string Left, bool LeftDim, string Right, bool RightDim)[]
            {
                (DisplayMode.PcScreenOnly, "PC screen", "\uE7F7", false, "\uE7FB", true),
                (DisplayMode.Duplicate, "Duplicate", "\uE7F7", false, "\uE7F9", false),
                (DisplayMode.Extend, "Extend", "\uE7F7", false, "\uE7FA", false),
                (DisplayMode.SecondScreenOnly, "2nd screen", "\uE7F7", true, "\uE7F9", false),
            };

            for (var i = 0; i < modes.Length; i++)
            {
                var (mode, label, left, leftDim, right, rightDim) = modes[i];
                var icons = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 0,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                icons.Children.Add(new FontIcon
                {
                    Glyph = left,
                    FontSize = m.TileIconFont,
                    Opacity = leftDim ? 0.4 : 1.0,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                icons.Children.Add(new FontIcon
                {
                    Glyph = right,
                    FontSize = m.TileIconFont,
                    Opacity = rightDim ? 0.4 : 1.0,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, -2, 0, 0),
                });

                var tile = new ToggleButton
                {
                    Style = (Style)Application.Current.Resources["FlyoutTileStyle"],
                    Tag = mode,
                    Height = m.TileH,
                    Padding = new Thickness(4, 4, 4, 4),
                    Content = new StackPanel
                    {
                        Spacing = 4,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            icons,
                            new TextBlock
                            {
                                Text = label,
                                FontSize = m.LabelFont,
                                Style = (Style)Application.Current.Resources["FlyoutTileTextStyle"],
                            },
                        },
                    },
                };
                AutomationProperties.SetName(tile, label);
                tile.Click += MonitorMode_Click;
                Grid.SetColumn(tile, i);
                grid.Children.Add(tile);
                _monitorModeTiles.Add(tile);
            }

            section.Children.Add(grid);
            return section;
        }

        private FrameworkElement BuildMonitorControlsSection()
        {
            var m = M;
            var section = new StackPanel { Spacing = m.HeaderGap };
            section.Children.Add(SectionHeader("\uE713", "Controls", out _));

            var card = new Border
            {
                Style = (Style)Application.Current.Resources["FlyoutCard"],
                Padding = new Thickness(m.CardPadX, m.CardPadTop, m.CardPadX, m.CardPadBottom),
                CornerRadius = new CornerRadius(m.CardRadius),
            };
            var stack = new StackPanel { Spacing = m.SliderGap };
            card.Child = stack;

            var snap = MonitorService.Instance.GetSnapshot();
            if (!snap.Initialized)
            {
                stack.Children.Add(MonitorCardMessage("Reading displays..."));
            }
            else if (snap.Monitors.Count == 0)
            {
                stack.Children.Add(MonitorCardMessage("No displays detected"));
            }
            else
            {
                foreach (var monitor in snap.Monitors)
                {
                    stack.Children.Add(BuildMonitorGroup(monitor));
                }
            }

            section.Children.Add(card);
            return section;
        }

        private FrameworkElement MonitorCardMessage(string text) => new TextBlock
        {
            Text = text,
            FontSize = M.LabelFont,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 2),
            Style = (Style)Application.Current.Resources["TraySecondaryTextStyle"],
        };

        private FrameworkElement BuildMonitorGroup(MonitorEntry monitor)
        {
            var m = M;
            var group = new StackPanel { Spacing = m.HeaderGap };
            group.Children.Add(new TextBlock
            {
                Text = monitor.Name,
                FontSize = m.TitleFont,
                Height = m.LabelRowH,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Style = (Style)Application.Current.Resources["FlyoutMonitorNameTextStyle"],
            });

            var rows = new StackPanel { Spacing = m.SliderGap };
            if (monitor.HasBrightness)
            {
                rows.Children.Add(BuildMonitorSliderRow(monitor, MonitorControl.Brightness, "\uE706", "Brightness"));
            }

            if (monitor.HasContrast)
            {
                rows.Children.Add(BuildMonitorSliderRow(monitor, MonitorControl.Contrast, "\uE793", "Contrast"));
            }

            if (monitor.HasVolume)
            {
                rows.Children.Add(BuildMonitorSliderRow(monitor, MonitorControl.Volume, "\uE767", "Volume"));
            }

            if (rows.Children.Count == 0)
            {
                // PowerDisplay hides controls a monitor does not report; the
                // card stays with the name and says so instead of dead sliders.
                rows.Children.Add(MonitorCardMessage("This display reports no brightness, contrast or volume control."));
            }

            group.Children.Add(rows);
            return group;
        }

        private FrameworkElement BuildMonitorSliderRow(MonitorEntry monitor, MonitorControl control, string glyph, string name)
        {
            var m = M;
            var value = control switch
            {
                MonitorControl.Brightness => monitor.Brightness,
                MonitorControl.Contrast => monitor.Contrast,
                _ => monitor.Volume,
            };
            var slider = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                StepFrequency = 1,
                Value = value,
                Style = (Style)Application.Current.Resources[m.SliderStyle],
                Margin = new Thickness(0, 0, m.SliderRightMargin, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ThumbToolTipValueConverter = new TraySliderValueConverter { Format = "{0:0}%" },
            };
            slider.ValueChanged += (_, e) => MonitorSlider_ValueChanged(monitor.Id, control, e.NewValue);
            FlyoutSliderThumbStates.Attach(slider);
            _monitorSliders.Add((monitor.Id, control, slider));
            return ClickableIconRow(glyph, slider, $"{monitor.Name} {name}");
        }

        private void MonitorSlider_ValueChanged(string id, MonitorControl control, double newValue)
        {
            if (_updatingUi)
            {
                return;
            }

            var percent = (int)Math.Clamp(Math.Round(newValue), 0, 100);
            _lastMonitorSliderChangeUtc = DateTime.UtcNow;
            var snap = MonitorService.Instance.GetSnapshot();
            if (control == MonitorControl.Brightness && State.MonitorLinked)
            {
                // PowerDisplay linked levels: one brightness value broadcast
                // to every brightness-capable monitor.
                foreach (var monitor in snap.Monitors.Where(x => x.HasBrightness))
                {
                    MonitorService.Instance.SetValue(monitor.Id, MonitorControl.Brightness, percent);
                    RememberMonitorValue(monitor.Id, monitor.Name, MonitorControl.Brightness, percent);
                }

                SyncMonitorValues();
            }
            else
            {
                var monitor = snap.Monitors.FirstOrDefault(x => x.Id == id);
                if (monitor is null)
                {
                    return;
                }

                MonitorService.Instance.SetValue(id, control, percent);
                RememberMonitorValue(id, monitor.Name, control, percent);
            }

            _shell.SaveState(applyLighting: false);
        }

        private void RememberMonitorValue(string id, string name, MonitorControl control, int percent)
        {
            lock (State)
            {
                var memory = State.MonitorMemory.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
                if (memory is null)
                {
                    memory = new MonitorMemory { Id = id };
                    State.MonitorMemory.Add(memory);
                }

                memory.Name = name;
                switch (control)
                {
                    case MonitorControl.Brightness:
                        memory.Brightness = percent;
                        break;
                    case MonitorControl.Contrast:
                        memory.Contrast = percent;
                        break;
                    default:
                        memory.Volume = percent;
                        break;
                }
            }
        }

        private void MonitorLink_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not ToggleSwitch toggle)
            {
                return;
            }

            State.MonitorLinked = toggle.IsOn;
            _shell.SaveState(applyLighting: false);
            var seed = MonitorService.Instance.LinkedSeedPercent();
            App.Log($"monitors: link brightness -> {toggle.IsOn}" + (toggle.IsOn ? $" seed={seed}" : ""));
            SyncMonitorValues();
        }

        private async void MonitorMode_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not ToggleButton tile || tile.Tag is not DisplayMode mode || _pendingMode is not null)
            {
                SyncModeTiles();
                return;
            }

            var live = MonitorService.Instance.CurrentMode;
            if (mode == live)
            {
                SyncModeTiles();
                return;
            }

            _pendingMode = mode;
            _modeSwitchInProgress = true;
            SyncModeTiles();
            App.Log($"monitors: tile click {mode} (live {live})");
            try
            {
                await MonitorService.Instance.SwitchModeAsync(mode);
            }
            catch (Exception ex)
            {
                App.Log("monitors: mode switch failed: " + ex.Message);
            }
            finally
            {
                _pendingMode = null;
                _modeSwitchInProgress = false;
                _ignoreDeactivateUntil = DateTime.UtcNow.AddMilliseconds(800);
            }

            if (_shown)
            {
                // A modeset can drop the flyout's foreground activation; take
                // it back so the next tile click lands directly.
                try
                {
                    Activate();
                }
                catch
                {
                    // Cosmetic-only.
                }
            }

            if (_shown && _onMonitorsTab)
            {
                SyncMonitorValues();
            }
            else
            {
                _monitorSignature = "";
            }
        }

        private void SyncModeTiles()
        {
            var shown = _pendingMode ?? MonitorService.Instance.CurrentMode;
            foreach (var tile in _monitorModeTiles)
            {
                tile.IsChecked = tile.Tag is DisplayMode mode && mode == shown;
            }
        }

        /// <summary>Keeps the Monitors page sliders/tiles in step with live state.</summary>
        private void SyncMonitorValues()
        {
            _updatingUi = true;
            try
            {
                if (_monitorLinkToggle is { } link && link.IsOn != State.MonitorLinked)
                {
                    link.IsOn = State.MonitorLinked;
                }

                SyncModeTiles();
                if (_monitorSliders.Count == 0)
                {
                    return;
                }

                var snap = MonitorService.Instance.GetSnapshot();
                foreach (var (id, control, slider) in _monitorSliders)
                {
                    var monitor = snap.Monitors.FirstOrDefault(x => x.Id == id);
                    if (monitor is null)
                    {
                        continue;
                    }

                    var value = control switch
                    {
                        MonitorControl.Brightness => monitor.Brightness,
                        MonitorControl.Contrast => monitor.Contrast,
                        _ => monitor.Volume,
                    };
                    SetSlider(slider, value);
                }
            }
            finally
            {
                _updatingUi = false;
            }
        }

        // ---------------------------------------------------------------- device blocks

        private void RenderBlocks()
        {
            if (_keyboardTab is null)
            {
                return; // Keyboard tab not attached (user is on the Laptop tab)
            }

            _updatingUi = true;
            _keyboardTab.DeviceHost.Children.Clear();
            _blocks.Clear();
            _syncToggle = null;

            try
            {
                var helperRunning = HelperProcess.IsRunning(out _);
                var hid = _shell.ViaHid;
                var anyContent = false;
                // Sync keyboards row: only meaningful while an external VIA
                // board is connected (otherwise there is nothing to sync).
                if (hid.IsConnected)
                {
                    _keyboardTab.DeviceHost.Children.Add(BuildSyncRow());
                    anyContent = true;
                }
                var order = NormalizeOrder(State.TrayKeyboardOrder, KeyboardKeys);
                var hidden = new HashSet<string>(
                    StateStore.ParseKeys(State.TrayKeyboardHidden),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var key in order)
                {
                    if (hidden.Contains(key))
                    {
                        continue;
                    }

                    if (key == "builtinkb")
                    {
                        AddBlock(IsSynced()
                            ? BuildBlock(BlockKind.Internal, CombinedBlockName(), helperRunning, unified: true)
                            : BuildBlock(BlockKind.Internal, "Built-in Keyboard", helperRunning));
                        anyContent = true;
                    }
                    else if (key == "external")
                    {
                        if (!hid.IsConnected)
                        {
                            // No board present: explicit empty state instead of
                            // stale/greyed controls (swaps back automatically
                            // when the device-change watcher reconnects).
                            _keyboardTab.DeviceHost.Children.Add(BuildExternalEmptyState());
                            anyContent = true;
                        }
                        else if (!IsSynced())
                        {
                            // The external board is written directly over HID and keeps
                            // working even while the helper is stopped.
                            AddBlock(BuildBlock(BlockKind.External, ExternalBlockName(), true));
                            anyContent = true;
                        }
                    }
                }

                if (!anyContent)
                {
                    _keyboardTab.DeviceHost.Children.Add(new TextBlock
                    {
                        Text = "No keyboard sections shown. Enable them in Settings > Customization > Tray flyout controls.",
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(4, 16, 4, 16),
                        Style = (Style)Application.Current.Resources["TraySecondaryTextStyle"],
                    });
                }
            }
            finally
            {
                _updatingUi = false;
            }

            // Paint the live toggle / slider / chip selection on the first
            // frame instead of waiting for the next 1 s poll tick.
            SyncBlockValues();
        }

        private void AddBlock(BlockRefs b)
        {
            _blocks.Add(b);
            _keyboardTab?.DeviceHost.Children.Add(b.Root);
        }

        private static readonly string[] KeyboardKeys = { "builtinkb", "external" };
        private static readonly string[] LaptopKeys = { "profile", "fanmode", "builtinkb", "flexicharge", "osd" };

        /// <summary>Persisted order, pruned to known keys, then unknown/new keys appended.</summary>
        private static List<string> NormalizeOrder(string csv, IReadOnlyList<string> known)
        {
            var order = new List<string>();
            foreach (var key in StateStore.ParseKeys(csv))
            {
                if (known.Contains(key, StringComparer.OrdinalIgnoreCase) && !order.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    order.Add(key.ToLowerInvariant());
                }
            }
            foreach (var key in known)
            {
                if (!order.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    order.Add(key);
                }
            }
            return order;
        }

        // ---------------------------------------------------------------- laptop page

        private void RenderLaptop()
        {
            if (_laptopTab is null)
            {
                return;
            }

            _updatingUi = true;
            _laptopTab.LaptopHost.Children.Clear();
            _blocks.Clear();
            _laptopProfileTiles.Clear();
            _laptopFanTiles.Clear();
            _laptopChargeTiles.Clear();
            _laptopFanOffsetSlider = null;
            _laptopFanOffsetLabel = null;
            _laptopOsdToggle = null;
            _profileStatus = null;
            _fanStatus = null;
            _chargeStatus = null;

            try
            {
                var helperRunning = HelperProcess.IsRunning(out _);
                var order = NormalizeOrder(State.TrayLaptopOrder, LaptopKeys);
                var hidden = new HashSet<string>(
                    StateStore.ParseKeys(State.TrayLaptopHidden),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var key in order)
                {
                    if (hidden.Contains(key))
                    {
                        continue;
                    }

                    switch (key)
                    {
                        case "profile":
                            _laptopTab.LaptopHost.Children.Add(BuildProfileSection());
                            break;
                        case "fanmode":
                            _laptopTab.LaptopHost.Children.Add(BuildFanSection());
                            break;
                        case "builtinkb":
                            var block = BuildBlock(BlockKind.Internal, IsSynced() ? CombinedBlockName() : "Built-in Keyboard", helperRunning, recentGlyph: "\uE794");
                            _blocks.Add(block);
                            _laptopTab.LaptopHost.Children.Add(block.Root);
                            break;
                        case "flexicharge":
                            _laptopTab.LaptopHost.Children.Add(BuildChargeSection());
                            break;
                        case "osd":
                            _laptopTab.LaptopHost.Children.Add(BuildOsdSection());
                            break;
                    }
                }
            }
            finally
            {
                _updatingUi = false;
            }

            SyncLaptopProfile();
            SyncLaptopFan();
            SyncLaptopCharge();
            SyncBlockValues();
            UpdateStatusTexts();
        }

        /// <summary>
        /// Section header row (mockups): 13/14 px icon + 11/12 px SemiBold title
        /// on the left, right-aligned status on the right.
        /// </summary>
        private FrameworkElement SectionHeader(string glyph, string title, out TextBlock status)
        {
            var m = M;
            var grid = new Grid { ColumnSpacing = m.HeaderIconGap, Height = m.HeaderRowH };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon
            {
                Glyph = glyph,
                FontSize = m.SectionIconFont,
                Style = (Style)Application.Current.Resources["FlyoutSectionIcon"],
            };
            var text = new TextBlock
            {
                Text = title,
                FontSize = m.TitleFont,
                Style = (Style)Application.Current.Resources["FlyoutTitleTextStyle"],
            };
            status = new TextBlock
            {
                FontSize = m.StatusFont,
                Style = (Style)Application.Current.Resources["FlyoutStatusTextStyle"],
            };

            Grid.SetColumn(icon, 0);
            Grid.SetColumn(text, 1);
            Grid.SetColumn(status, 2);
            grid.Children.Add(icon);
            grid.Children.Add(text);
            grid.Children.Add(status);
            return grid;
        }

        private FrameworkElement BuildProfileSection()
        {
            var m = M;
            var section = new StackPanel { Spacing = m.HeaderGap };
            section.Children.Add(SectionHeader("\uE7F8", "Profile", out _profileStatus));

            var grid = new Grid { ColumnSpacing = 4 };
            for (var i = 0; i < 4; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            // Icons match the mockup tiles: EC49 SpeedMedium (gauge up) /
            // EC4A SpeedHigh (gauge right) / E864 BatterySaver (battery + leaf) /
            // E708 QuietHours (moon).
            var tiles = new (string Name, string Glyph, int Tag)[]
            {
                ("Balanced", "\uEC49", 3),
                ("Turbo", "\uEC4A", 2),
                ("Battery", "\uE864", 1),
                ("Quiet", "\uE708", 0),
            };

            for (var i = 0; i < tiles.Length; i++)
            {
                var (name, glyph, tag) = tiles[i];
                var tile = new ToggleButton
                {
                    Style = (Style)Application.Current.Resources["FlyoutTileStyle"],
                    Tag = tag,
                    Height = m.TileH,
                    Content = new StackPanel
                    {
                        Spacing = 3,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            new FontIcon { Glyph = glyph, FontSize = m.TileIconFont, HorizontalAlignment = HorizontalAlignment.Center },
                            new TextBlock { Text = name, FontSize = m.LabelFont, Style = (Style)Application.Current.Resources["FlyoutTileTextStyle"] },
                        },
                    },
                };
                tile.Click += LaptopProfile_Click;
                Grid.SetColumn(tile, i);
                grid.Children.Add(tile);
                _laptopProfileTiles.Add(tile);
            }

            section.Children.Add(grid);
            return section;
        }

        private FrameworkElement BuildFanSection()
        {
            var m = M;
            var section = new StackPanel { Spacing = m.HeaderGap };
            section.Children.Add(SectionHeader("\uF42F", "Fan Mode", out _fanStatus));

            var grid = new Grid { ColumnSpacing = 4 };
            for (var i = 0; i < 4; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            var modes = new (string Label, string Key)[]
            {
                ("Automatic", "auto"),
                ("Maximum", "max"),
                ("Custom", "custom"),
                ("IQST", "iqst"),
            };

            for (var i = 0; i < modes.Length; i++)
            {
                var (label, mode) = modes[i];
                var pill = new ToggleButton
                {
                    Style = (Style)Application.Current.Resources["FlyoutSegmentStyle"],
                    Content = label,
                    Tag = mode,
                    Height = m.PillH,
                    FontSize = m.LabelFont,
                };
                pill.Click += LaptopFan_Click;
                Grid.SetColumn(pill, i);
                grid.Children.Add(pill);
                _laptopFanTiles.Add(pill);
            }

            // Full-width fan offset slider card (mockup: EB9D FastForward icon
            // + slider, no caption/value row; the value stays on the tooltip
            // and in AutomationProperties).
            var card = new Border
            {
                Style = (Style)Application.Current.Resources["FlyoutCard"],
                Padding = new Thickness(m.CardPadX, m.CardPadX, m.CardPadX, m.CardPadX),
                CornerRadius = new CornerRadius(m.CardRadius),
            };
            var sliderRow = new Grid { ColumnSpacing = m.SliderIconGap, Height = m.SliderRowH };
            sliderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            sliderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = new FontIcon
            {
                Glyph = "\uEB9D",
                FontSize = m.SliderIconFont,
                Style = (Style)Application.Current.Resources["FlyoutSliderIcon"],
            };
            var slider = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                StepFrequency = 1,
                Value = State.FanOffset,
                Style = (Style)Application.Current.Resources[m.SliderStyle],
                Margin = new Thickness(0, 0, m.SliderRightMargin, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ThumbToolTipValueConverter = new TraySliderValueConverter { Format = "{0:0}%" },
            };
            AutomationProperties.SetName(slider, "Fan increment");
            slider.ValueChanged += LaptopFanOffset_ValueChanged;
            FlyoutSliderThumbStates.Attach(slider);

            Grid.SetColumn(icon, 0);
            Grid.SetColumn(slider, 1);
            sliderRow.Children.Add(icon);
            sliderRow.Children.Add(slider);
            card.Child = sliderRow;

            var inner = new StackPanel { Spacing = m.PillsToCardGap };
            inner.Children.Add(grid);
            inner.Children.Add(card);
            section.Children.Add(inner);

            _laptopFanOffsetSlider = slider;
            _laptopFanOffsetLabel = null;
            return section;
        }

        private FrameworkElement BuildChargeSection()
        {
            var m = M;
            var section = new StackPanel { Spacing = m.HeaderGap };
            section.Children.Add(SectionHeader("\uE945", "FlexiCharge", out _chargeStatus));

            var grid = new Grid { ColumnSpacing = 4 };
            for (var i = 0; i < 3; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            // Label "Recommended" per the mockup; the persisted key stays
            // "recommended" (State.ChargeMode values unchanged).
            var modes = new (string Label, string Key)[]
            {
                ("Maximum", "maximum"),
                ("Recommended", "recommended"),
                ("Custom", "custom"),
            };

            for (var i = 0; i < modes.Length; i++)
            {
                var (label, mode) = modes[i];
                var pill = new ToggleButton
                {
                    Style = (Style)Application.Current.Resources["FlyoutSegmentStyle"],
                    Content = label,
                    Tag = mode,
                    Height = m.PillH,
                    FontSize = m.LabelFont,
                };
                pill.Click += LaptopCharge_Click;
                Grid.SetColumn(pill, i);
                grid.Children.Add(pill);
                _laptopChargeTiles.Add(pill);
            }

            section.Children.Add(grid);
            return section;
        }

        private FrameworkElement BuildOsdSection()
        {
            var m = M;
            var grid = ToggleRowGrid(m);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // F210 KeyboardSettings (keyboard + gear) — the mockup's OSD icon.
            var icon = new FontIcon
            {
                Glyph = "\uF210",
                FontSize = m.SectionIconFont,
                Style = (Style)Application.Current.Resources["FlyoutSectionIcon"],
            };
            var label = new TextBlock
            {
                Text = "OSD",
                FontSize = m.TitleFont,
                Style = (Style)Application.Current.Resources["FlyoutTitleTextStyle"],
            };
            var toggle = CreateToggle(State.OsdEnabled, controlsEnabled: true);
            toggle.Toggled += LaptopOsd_Toggled;

            Grid.SetColumn(icon, 0);
            Grid.SetColumn(label, 1);
            Grid.SetColumn(toggle, 2);
            grid.Children.Add(icon);
            grid.Children.Add(label);
            grid.Children.Add(toggle);

            _laptopOsdToggle = toggle;
            return grid;
        }

        /// <summary>
        /// Row grid for a header with a stock ToggleSwitch. The stock control
        /// is 40 tall (10 px transparent margins above/below its 20 px track);
        /// the row is laid out at ToggleRowH with the extra height folded into
        /// negative top/bottom margins, so the control gets its full 40 px
        /// (never clipped to the row height) while the row still occupies
        /// exactly ToggleRowH in the section rhythm and the track stays
        /// centred on the mockup's row.
        /// </summary>
        private static Grid ToggleRowGrid(FlyoutMetrics m)
        {
            var extra = Math.Max(0, 40 - m.ToggleRowH);
            return new Grid
            {
                ColumnSpacing = m.HeaderIconGap,
                Height = m.ToggleRowH + extra,
                Margin = new Thickness(0, -extra / 2, 0, -extra / 2),
            };
        }

        /// <summary>
        /// Stock WinUI 3 ToggleSwitch (40x20 track, 12 px knob, built-in
        /// press/toggle/drag animations). The stock template reserves a 12 px
        /// gap before its On/Off content column; with empty content that gap is
        /// folded into a negative right margin so the track's right edge lands
        /// exactly on the row's right edge (the control's layout box is 52 px
        /// wide, 12 px of which sit in the panel padding).
        /// </summary>
        private ToggleSwitch CreateToggle(bool isOn, bool controlsEnabled)
        {
            return new ToggleSwitch
            {
                Style = (Style)Application.Current.Resources[M.ToggleStyle],
                OnContent = string.Empty,
                OffContent = string.Empty,
                Margin = new Thickness(0, 0, -12, 0),
                IsEnabled = controlsEnabled,
                IsOn = isOn,
            };
        }

        private async void LaptopProfile_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not ToggleButton tile || tile.Tag is not int profile)
            {
                SyncLaptopProfile();
                return;
            }

            var (applied, dgpuAction) = await HardwareActions.ApplyProfileAsync(State, profile, ConfirmLaptopPowerSavingAsync);
            if (!applied)
            {
                SyncLaptopProfile();
                return;
            }

            _shell.SaveState(applyLighting: false);
            HardwareBridge.SendProfile(profile, dgpuAction);
            _shell.SyncPageState();
            SyncLaptopProfile();
        }

        private async Task<(bool Confirmed, bool DontAsk)?> ConfirmLaptopPowerSavingAsync()
        {
            if (_laptopTab?.XamlRoot is null)
            {
                return (true, false);
            }

            var checkBox = new CheckBox
            {
                Content = "Don't remind me again",
                Margin = new Thickness(0, 12, 0, 0),
            };
            var body = new StackPanel { Spacing = 0 };
            body.Children.Add(new TextBlock
            {
                Text = "Switching to Battery mode disables your NVIDIA GPU. Apps currently using it will lose access immediately. Save your work before continuing.",
                TextWrapping = TextWrapping.Wrap,
            });
            body.Children.Add(checkBox);

            var dialog = new ContentDialog
            {
                Title = "Switch to Battery mode?",
                Content = body,
                PrimaryButtonText = "Switch",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = _laptopTab.XamlRoot,
            };
            var result = await dialog.ShowAsync();
            return result == ContentDialogResult.Primary
                ? (true, checkBox.IsChecked == true)
                : null;
        }

        private void SyncLaptopProfile()
        {
            _updatingUi = true;
            try
            {
                foreach (var tile in _laptopProfileTiles)
                {
                    tile.IsChecked = tile.Tag is int tag && tag == State.PowerProfile;
                }
            }
            finally
            {
                _updatingUi = false;
            }
        }

        private void LaptopFan_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not ToggleButton pill || pill.Tag is not string mode)
            {
                SyncLaptopFan();
                return;
            }

            State.FanMode = mode;
            _shell.SaveState(applyLighting: false);
            HardwareActions.ApplyFan(State);
            _shell.SyncPageState();
            SyncLaptopFan();
        }

        private void SyncLaptopFan()
        {
            _updatingUi = true;
            try
            {
                foreach (var pill in _laptopFanTiles)
                {
                    pill.IsChecked = pill.Tag is string mode && mode == State.FanMode;
                }
            }
            finally
            {
                _updatingUi = false;
            }
        }

        private void LaptopFanOffset_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            if (_laptopFanOffsetLabel is not null)
            {
                _laptopFanOffsetLabel.Text = $"{(int)e.NewValue}%";
            }

            _laptopFanDebounce.Stop();
            _laptopFanDebounce.Start();
        }

        private void ApplyLaptopFanOffset()
        {
            if (_laptopFanOffsetSlider is null)
            {
                return;
            }

            State.FanOffset = (int)Math.Clamp(Math.Round(_laptopFanOffsetSlider.Value), 0, 100);
            _shell.SaveState(applyLighting: false);
            HardwareActions.ApplyFan(State);
            _shell.SyncPageState();
        }

        private void LaptopCharge_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not ToggleButton pill || pill.Tag is not string mode)
            {
                SyncLaptopCharge();
                return;
            }

            State.ChargeMode = mode;
            if (mode == "recommended")
            {
                State.ChargeStart = 70;
                State.ChargeStop = 80;
            }

            _shell.SaveState(applyLighting: false);
            HardwareActions.ApplyCharge(State);
            _shell.SyncPageState();
            SyncLaptopCharge();
        }

        private void SyncLaptopCharge()
        {
            _updatingUi = true;
            try
            {
                foreach (var pill in _laptopChargeTiles)
                {
                    pill.IsChecked = pill.Tag is string mode && mode == State.ChargeMode;
                }
            }
            finally
            {
                _updatingUi = false;
            }
        }

        private void LaptopOsd_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            State.OsdEnabled = ((ToggleSwitch)sender).IsOn;
            _shell.SaveState(applyLighting: false);
            _shell.SyncPageState();
            // The switch answers with its own pill ("OSD On" / "OSD Off").
            _shell.OsdMasterToggled(State.OsdEnabled);
        }

        /// <summary>
        /// Which controls every block shows, from the Settings "Tray flyout
        /// controls" toggles (keyboard controls shared by both boards).
        /// </summary>
        private (bool Brightness, bool Speed, bool Recent, bool Favorite) BlockVisibility() =>
            (State.TrayShowBrightness, State.TrayShowSpeed, State.TrayShowRecent, State.TrayShowFavorite);

        /// <summary>
        /// "Sync keyboards" row at the top of the Keyboards page: flips the
        /// same ExternalSync setting as the main app's "Sync between
        /// keyboards" card (E895 Sync glyph). While on, RenderBlocks collapses
        /// both boards into one shared "Built-in &amp; [board]" block whose
        /// controls drive both; off brings the per-keyboard blocks back.
        /// </summary>
        private FrameworkElement BuildSyncRow()
        {
            var m = M;
            var grid = ToggleRowGrid(m);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon
            {
                Glyph = "\uE895", // Sync (same glyph as the main app's Sync card)
                FontSize = m.SectionIconFont,
                Style = (Style)Application.Current.Resources["FlyoutSectionIcon"],
            };
            var label = new TextBlock
            {
                Text = "Sync keyboards",
                FontSize = m.TitleFont,
                Style = (Style)Application.Current.Resources["FlyoutTitleTextStyle"],
            };
            var toggle = CreateToggle(State.ExternalSync, controlsEnabled: true);
            toggle.Toggled += SyncKeyboards_Toggled;

            Grid.SetColumn(icon, 0);
            Grid.SetColumn(label, 1);
            Grid.SetColumn(toggle, 2);
            grid.Children.Add(icon);
            grid.Children.Add(label);
            grid.Children.Add(toggle);
            ToolTipService.SetToolTip(grid, $"Sync backlight effects, brightness and speed between the Built-in Keyboard and {ProductName()}");
            _syncToggle = toggle;
            return grid;
        }

        private void SyncKeyboards_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not ToggleSwitch toggle)
            {
                return;
            }
            State.ExternalSync = toggle.IsOn;
            _shell.SaveState();
            _shell.RefreshExternalNavTitle();
            // The layout changes (one shared block <-> per-keyboard blocks):
            // rebuild now and animate the height like any other content change.
            RenderActiveTab();
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));
            AnimateFlyoutHeight(MeasureContentHeightPx());
            App.Log($"flyout: sync keyboards -> {State.ExternalSync}");
        }

        /// <summary>
        /// Disconnected external keyboard card: the same name row as a live
        /// device block followed by a card carrying an icon + "No external
        /// keyboard connected" message. Controls are removed, not greyed out;
        /// RenderBlocks swaps the live controls back on arrival.
        /// </summary>
        private FrameworkElement BuildExternalEmptyState()
        {
            var m = M;
            var host = new StackPanel { Spacing = m.HeaderGap };

            var header = ToggleRowGrid(m);
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var kbIcon = new FontIcon
            {
                Glyph = "\uE765", // KeyboardClassic
                FontSize = m.SectionIconFont,
                Style = (Style)Application.Current.Resources["FlyoutSectionIcon"],
            };
            var name = new TextBlock
            {
                Text = "External Keyboard",
                FontSize = m.TitleFont,
                Style = (Style)Application.Current.Resources["FlyoutTitleTextStyle"],
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(kbIcon, 0);
            Grid.SetColumn(name, 1);
            header.Children.Add(kbIcon);
            header.Children.Add(name);
            host.Children.Add(header);

            var stack = new StackPanel
            {
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 4),
            };
            stack.Children.Add(new FontIcon
            {
                Glyph = "\uE765", // KeyboardClassic
                FontSize = 24,
                HorizontalAlignment = HorizontalAlignment.Center,
                Style = (Style)Application.Current.Resources["FlyoutSectionIconSmall"],
            });
            stack.Children.Add(new TextBlock
            {
                Text = "No external keyboard connected",
                FontSize = m.TitleFont,
                HorizontalAlignment = HorizontalAlignment.Center,
                Style = (Style)Application.Current.Resources["FlyoutTitleTextStyle"],
            });
            stack.Children.Add(new TextBlock
            {
                Text = "Connect it over USB to control its lighting.",
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Style = (Style)Application.Current.Resources["TraySecondaryTextStyle"],
            });

            var card = new Border
            {
                Style = (Style)Application.Current.Resources["FlyoutCard"],
                Padding = new Thickness(m.CardPadX, 14, m.CardPadX, 14),
                CornerRadius = new CornerRadius(m.CardRadius),
                Child = stack,
            };
            host.Children.Add(card);
            return host;
        }

        private BlockRefs BuildBlock(BlockKind kind, string title, bool controlsEnabled, bool unified = false, string recentGlyph = "\uE81C")
        {
            var b = new BlockRefs { Kind = kind };
            var host = new StackPanel { Spacing = M.HeaderGap };
            host.Children.Add(BuildBlockHeader(b, kind, title, controlsEnabled, unified));
            host.Children.Add(BuildControlsCard(b, kind, controlsEnabled, unified, recentGlyph));
            b.Root = host;
            RenderChips(b);
            return b;
        }

        /// <summary>
        /// Header row (mockups): 13/14 px keyboard icon + 11/12 px SemiBold name
        /// on the left, ED39 KeyboardBrightness icon + backlight toggle on the
        /// right. The name row sits with NO card/background of its own — only
        /// the controls below live in the card.
        /// </summary>
        private FrameworkElement BuildBlockHeader(BlockRefs b, BlockKind kind, string title, bool controlsEnabled, bool unified)
        {
            var m = M;
            var header = ToggleRowGrid(m);
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var kbIcon = new FontIcon
            {
                Glyph = "\uE765", // KeyboardClassic
                FontSize = m.SectionIconFont,
                Style = (Style)Application.Current.Resources["FlyoutSectionIcon"],
            };
            var name = new TextBlock
            {
                Text = title,
                FontSize = m.TitleFont,
                Style = (Style)Application.Current.Resources["FlyoutTitleTextStyle"],
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var sun = new FontIcon
            {
                Glyph = "\uED39", // KeyboardBrightness (half sun over horizon)
                FontSize = m.SunIconFont,
                Style = (Style)Application.Current.Resources["FlyoutSectionIconSmall"],
            };
            var toggle = CreateToggle(false, controlsEnabled);
            toggle.Toggled += (_, _) =>
            {
                if (!_updatingUi)
                {
                    SetBacklight(kind, toggle.IsOn);
                }
            };

            Grid.SetColumn(kbIcon, 0);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(sun, 2);
            Grid.SetColumn(toggle, 3);
            header.Children.Add(kbIcon);
            header.Children.Add(name);
            header.Children.Add(sun);
            header.Children.Add(toggle);

            b.Backlight = toggle;
            if (!State.TrayShowBacklightSwitch)
            {
                sun.Visibility = Visibility.Collapsed;
                toggle.Visibility = Visibility.Collapsed;
            }

            return header;
        }

        /// <summary>Controls card (mockups): brightness + speed slider rows,
        /// then Recent Effects (label + two-line chips) and, when the device has
        /// pinned effects, Favorite Effects (same label + chip layout).</summary>
        private FrameworkElement BuildControlsCard(BlockRefs b, BlockKind kind, bool controlsEnabled, bool unified, string recentGlyph)
        {
            var m = M;
            var (showBrightness, showSpeed, showRecent, showFavorite) = BlockVisibility();

            // ONE card, nothing nested inside it: per-page padding (10/9 px
            // sides, 9/8 px top, 14/12.5 px bottom — mockups).
            var card = new Border
            {
                Style = (Style)Application.Current.Resources["FlyoutCard"],
                Padding = new Thickness(m.CardPadX, m.CardPadTop, m.CardPadX, m.CardPadBottom),
                CornerRadius = new CornerRadius(m.CardRadius),
            };
            var cardStack = new StackPanel { Spacing = 0 };
            card.Child = cardStack;

            var sliderStack = new StackPanel { Spacing = m.SliderGap };
            var hasSliders = showBrightness || showSpeed;

            Slider? brightness = null;
            if (showBrightness)
            {
                brightness = new Slider
                {
                    Minimum = 0,
                    Maximum = 100,
                    StepFrequency = 1,
                    Value = kind == BlockKind.External
                        ? State.ExternalBrightness * 100.0 / 255.0
                        : State.Brightness * 100.0 / 255.0,
                    Style = (Style)Application.Current.Resources[m.SliderStyle],
                    Margin = new Thickness(0, 0, m.SliderRightMargin, 0),
                    IsEnabled = controlsEnabled,
                    ThumbToolTipValueConverter = new TraySliderValueConverter { Format = "{0:0}%" },
                };
                brightness.ValueChanged += (_, _) =>
                {
                    if (_updatingUi)
                    {
                        return;
                    }
                    var raw = (int)Math.Clamp(Math.Round(brightness.Value * 255.0 / 100.0), 0, 255);
                    if (kind == BlockKind.External)
                    {
                        if (raw != State.ExternalBrightness)
                        {
                            State.ExternalBrightness = raw;
                            if (raw > 0)
                            {
                                _extLastBrightness = raw;
                                _extBacklightOn = true;
                            }
                            QueueExternalApply();
                        }
                    }
                    else if (raw != State.Brightness)
                    {
                        State.Brightness = raw;
                        SaveState();
                    }
                };
                FlyoutSliderThumbStates.Attach(brightness);
                // Batch item 5: the slider icon is clickable — left click sends
                // the slider to its MINIMUM, right click to its MAXIMUM.
                sliderStack.Children.Add(ClickableIconRow("\uE706", brightness, "Brightness"));
            }

            Slider? speed = null;
            if (showSpeed)
            {
                speed = kind == BlockKind.External
                    ? new Slider
                    {
                        Minimum = 0,
                        Maximum = 100,
                        StepFrequency = 1,
                        Value = State.ExternalSpeed * 100.0 / 255.0,
                        Style = (Style)Application.Current.Resources[m.SliderStyle],
                        Margin = new Thickness(0, 0, m.SliderRightMargin, 0),
                        IsEnabled = controlsEnabled,
                        ThumbToolTipValueConverter = new TraySliderValueConverter { Format = "{0:0}%" },
                    }
                    : new Slider
                    {
                        Minimum = 0.25,
                        Maximum = 4.0,
                        StepFrequency = 0.05,
                        Value = State.Speed,
                        Style = (Style)Application.Current.Resources[m.SliderStyle],
                        Margin = new Thickness(0, 0, m.SliderRightMargin, 0),
                        IsEnabled = controlsEnabled,
                        ThumbToolTipValueConverter = new TraySliderValueConverter { Format = "{0:0.##}×" },
                    };
                speed.ValueChanged += (_, _) =>
                {
                    if (_updatingUi)
                    {
                        return;
                    }
                    if (kind == BlockKind.External)
                    {
                        var raw = (int)Math.Clamp(Math.Round(speed.Value * 255.0 / 100.0), 0, 255);
                        if (raw != State.ExternalSpeed)
                        {
                            State.ExternalSpeed = raw;
                            QueueExternalApply();
                        }
                    }
                    else
                    {
                        var multiplier = Math.Clamp(speed.Value, 0.25, 4.0);
                        if (Math.Abs(multiplier - State.Speed) > 0.001)
                        {
                            State.Speed = multiplier;
                            SaveState();
                        }
                    }
                };
                FlyoutSliderThumbStates.Attach(speed);
                sliderStack.Children.Add(ClickableIconRow("\uEC4A", speed, "Effect speed")); // SpeedHigh gauge
            }

            if (hasSliders)
            {
                cardStack.Children.Add(sliderStack);
            }

            if (showRecent)
            {
                // Laptop page mockup uses E794 Sparkles, Keyboards page mockup
                // uses E81C History for the same Recent Effects label.
                var recentBlock = new StackPanel
                {
                    Spacing = m.LabelToChips,
                    Margin = new Thickness(0, hasSliders ? m.SliderToLabel : 0, 0, 0),
                };
                recentBlock.Children.Add(SectionLabel(recentGlyph, "Recent Effects"));
                b.ChipHost = new WrapPanel { HorizontalSpacing = ChipGap, VerticalSpacing = m.ChipRowGap };
                recentBlock.Children.Add(b.ChipHost);
                cardStack.Children.Add(recentBlock);
            }

            if (showFavorite)
            {
                // Favorite Effects: this device's pinned effects, same chip
                // behaviour as Recent; the whole section hides when empty.
                b.FavSection = new StackPanel
                {
                    Spacing = m.LabelToChips,
                    Margin = new Thickness(0, showRecent ? m.FavSectionGap : (hasSliders ? m.SliderToLabel : 0), 0, 0),
                };
                b.FavSection.Children.Add(SectionLabel("\uE734", "Favorite Effects")); // FavoriteStar
                b.FavChipHost = new WrapPanel { HorizontalSpacing = ChipGap, VerticalSpacing = m.ChipRowGap };
                b.FavSection.Children.Add(b.FavChipHost);
                cardStack.Children.Add(b.FavSection);
            }

            if (!showBrightness && !showSpeed && !showRecent && !showFavorite)
            {
                // Every control hidden via Settings: the empty card collapses
                // and only the name row remains.
                card.Visibility = Visibility.Collapsed;
            }

            if (!controlsEnabled)
            {
                // Panel has no IsEnabled (not a Control) - block hit testing instead.
                if (b.ChipHost is { } recent)
                {
                    recent.IsHitTestVisible = false;
                    recent.Opacity = 0.45;
                }
                if (b.FavChipHost is { } fav)
                {
                    fav.IsHitTestVisible = false;
                    fav.Opacity = 0.45;
                }
            }

            b.Brightness = brightness;
            b.Speed = speed;

            return card;
        }

        /// <summary>
        /// Batch item 5: the slider icon is a real button — LEFT click sends
        /// the slider to its minimum, RIGHT click to its maximum (both devices,
        /// both sliders). The click goes through the normal slider.Value
        /// assignment so the slider's own ValueChanged handler applies the
        /// change to the device; no extra write path.
        /// </summary>
        private FrameworkElement ClickableIconRow(string glyph, Slider slider, string name)
        {
            var m = M;
            var row = new Grid { ColumnSpacing = m.SliderIconGap, Height = m.SliderRowH };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var iconButton = new Button
            {
                Content = new FontIcon
                {
                    Glyph = glyph,
                    FontSize = m.SliderIconFont,
                    Style = (Style)Application.Current.Resources["FlyoutSliderIcon"],
                },
                // Transparent (NOT null): a null background disables hit-testing
                // over the whole button face, so clicks in the padding would miss.
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                Width = m.SliderIconFont,
                Height = m.SliderRowH,
                CornerRadius = new CornerRadius(4),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(iconButton, "Left click: minimum / right click: maximum");
            iconButton.Click += (_, _) => slider.Value = slider.Minimum;
            iconButton.RightTapped += (_, _) => slider.Value = slider.Maximum;

            AutomationProperties.SetName(slider, name);
            slider.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(iconButton, 0);
            Grid.SetColumn(slider, 1);
            row.Children.Add(iconButton);
            row.Children.Add(slider);
            return row;
        }

        /// <summary>Sub-section label inside a card: 13/14 px icon + 11/12 px SemiBold label.</summary>
        private StackPanel SectionLabel(string glyph, string text)
        {
            var m = M;
            return new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = m.HeaderIconGap,
                Height = m.LabelRowH,
                Children =
                {
                    new FontIcon
                    {
                        Glyph = glyph,
                        FontSize = m.SectionIconFont,
                        Style = (Style)Application.Current.Resources["FlyoutSectionIcon"],
                    },
                    new TextBlock
                    {
                        Text = text,
                        FontSize = m.TitleFont,
                        Style = (Style)Application.Current.Resources["FlyoutTitleTextStyle"],
                    },
                },
            };
        }

        // ---------------------------------------------------------------- recent effects

        private static List<string> ParseRecent(string csv) => csv
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        /// <summary>
        /// (Key, Label) pairs for a block's Recent Effects row, newest first.
        /// An empty persisted list renders the seeded defaults (all seven
        /// internal modes; the first seven enabled definition effects).
        /// </summary>
        private List<(string Key, string Label)> ChipData(BlockKind kind, out string? selected)
        {
            if (kind == BlockKind.External)
            {
                var hid = _shell.ViaHid;
                if (!hid.IsConnected)
                {
                    selected = null;
                    return new();
                }

                var def = ViaDefinitionStore.GetForDevice(hid.VendorId, hid.ProductId);
                var disabled = State.ExternalDisabledEffects;
                var recent = ParseRecent(State.ExternalRecentEffects)
                    .Where(k => def.Effects.Any(e => e.Key == k && !disabled.Contains(e.Id)))
                    .ToList();
                // Top up with the remaining enabled definition effects so the
                // row keeps a full two lines of chips; cap 7.
                recent.AddRange(def.Effects
                    .Where(e => e.Id >= 1 && !disabled.Contains(e.Id) && recent.All(k => k != e.Key))
                    .Select(e => e.Key));
                recent = recent.Take(7).ToList();

                selected = def.Effects.FirstOrDefault(e => e.Id == State.ExternalEffect)?.Key;
                return recent
                    .Select(k => (k, def.Effects.FirstOrDefault(e => e.Key == k)?.Label ?? ViaDefinitionStore.LabelFromKey(k)))
                    .ToList();
            }

            var labels = EffectsPage.EffectModes.ToDictionary(m => m.Key, m => m.Label);
            var modes = ParseRecent(State.RecentEffects).Where(labels.ContainsKey).ToList();
            // Top up with the remaining canonical effects (recency = order) so
            // the row never collapses after the first use; the two-line cap
            // still trims whatever spills past two rows.
            modes.AddRange(EffectsPage.EffectModes.Select(m => m.Key).Where(k => !modes.Contains(k)));
            modes = modes.Take(7).ToList();

            selected = State.Mode == "off" ? null : State.Mode;
            return modes.Select(k => (k, labels[k])).ToList();
        }

        /// <summary>
        /// (Key, Label) pairs a device has pinned, in pin order. Internal and
        /// external boards keep independent pin lists (their effect sets
        /// differ). Unresolvable keys are skipped.
        /// </summary>
        private List<(string Key, string Label)> FavoriteData(BlockKind kind)
        {
            if (kind == BlockKind.External)
            {
                var hid = _shell.ViaHid;
                if (!hid.IsConnected)
                {
                    return new();
                }

                var def = ViaDefinitionStore.GetForDevice(hid.VendorId, hid.ProductId);
                var disabled = State.ExternalDisabledEffects;
                return ParseRecent(State.ExternalPinnedEffects)
                    .Where(k => def.Effects.Any(e => e.Key == k && !disabled.Contains(e.Id)))
                    .Select(k => (k, def.Effects.FirstOrDefault(e => e.Key == k)?.Label ?? ViaDefinitionStore.LabelFromKey(k)))
                    .ToList();
            }

            var labels = EffectsPage.EffectModes.ToDictionary(m => m.Key, m => m.Label);
            return ParseRecent(State.PinnedEffects)
                .Where(labels.ContainsKey)
                .Select(k => (k, labels[k]))
                .ToList();
        }

        private void RenderChips(BlockRefs b)
        {
            // The selected key comes from ChipData regardless of section
            // visibility — Favorite chips highlight the same active effect.
            var items = ChipData(b.Kind, out var selected);
            b.SelectedKey = selected;

            // Sections hidden via Settings (item 8) have no chip hosts.
            if (b.ChipHost is { } recent)
            {
                recent.Children.Clear();
                AddCappedChips(b, recent, items, selected);
            }

            // Favorite Effects: this device's pinned effects in pin order,
            // same two-line cap and chip behaviour as Recent. No pins for the
            // device -> the whole section collapses (no empty header).
            if (b.FavSection is { } favSection && b.FavChipHost is { } favHost)
            {
                var favs = FavoriteData(b.Kind);
                favSection.Visibility = favs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                favHost.Children.Clear();
                AddCappedChips(b, favHost, favs, selected);
            }
        }

        /// <summary>
        /// Two-line cap: greedily wrap measured chip widths and simply stop
        /// rendering once the third line would start - no scroll, no clip, no
        /// resize (the overflow chips are never added).
        /// </summary>
        private void AddCappedChips(BlockRefs b, WrapPanel host, List<(string Key, string Label)> items, string? selected)
        {
            double rowWidth = 0;
            var lines = 1;
            foreach (var (key, label) in items)
            {
                var w = MeasureChip(label);
                var needed = rowWidth == 0 ? w : rowWidth + ChipGap + w;
                if (needed > ChipAreaWidth && rowWidth > 0)
                {
                    lines++;
                    if (lines > ChipMaxLines)
                    {
                        break;
                    }
                    rowWidth = w;
                }
                else
                {
                    rowWidth = needed;
                }

                host.Children.Add(MakeChip(b, key, label, selected == key));
            }
        }

        private double MeasureChip(string label)
        {
            // MUST match FlyoutChipStyle's FontSize and horizontal padding for
            // the active page so the two-line cap admits exactly what the
            // WrapPanel can fit per line.
            var m = M;
            var tb = new TextBlock { Text = label, FontSize = m.ChipFont };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return Math.Ceiling(tb.DesiredSize.Width) + 2 * m.ChipPadH;
        }

        private Button MakeChip(BlockRefs b, string key, string label, bool selected)
        {
            var m = M;
            var chip = new Button
            {
                Content = label,
                Style = (Style)Application.Current.Resources[selected ? "FlyoutChipSelectedStyle" : "FlyoutChipStyle"],
                FontSize = m.ChipFont,
                Padding = new Thickness(m.ChipPadH, 0, m.ChipPadH, 0),
                Height = m.ChipHeight,
                CornerRadius = new CornerRadius(m.ChipRadius),
                VerticalAlignment = VerticalAlignment.Center,
            };
            chip.Click += (_, _) => ChipClicked(b, key);
            return chip;
        }

        private void ChipClicked(BlockRefs b, string key)
        {
            if (key == b.SelectedKey)
            {
                return; // radio behaviour: re-selecting the active effect is a no-op
            }

            if (b.Kind == BlockKind.External)
            {
                var hid = _shell.ViaHid;
                if (!hid.IsConnected)
                {
                    return;
                }

                var def = ViaDefinitionStore.GetForDevice(hid.VendorId, hid.ProductId);
                var effect = def.Effects.FirstOrDefault(e => e.Key == key);
                if (effect is null)
                {
                    return;
                }

                State.ExternalEffect = effect.Id;
                State.ExternalRecentEffects = StateStore.PushRecentEffects(State.ExternalRecentEffects, key);
                QueueExternalApply();
            }
            else
            {
                State.Mode = key;
                State.LastEffectMode = key;
                State.RecentEffects = StateStore.PushRecentEffects(State.RecentEffects, key);
                SaveState();
            }

            RenderChips(b);
        }

        // ---------------------------------------------------------------- write paths

        private void SaveState() => _shell.SaveState();

        /// <summary>Built-in (and synced-mode shared) backlight toggle.</summary>
        private void SetBacklight(BlockKind kind, bool on)
        {
            if (kind == BlockKind.External)
            {
                var hid = _shell.ViaHid;
                if (!hid.IsConnected)
                {
                    return;
                }

                _extBacklightOn = on;
                // No firmware toggle id exists (Nov 15 finding): brightness 0 is
                // the off state. The device reads back 0 while off, so the last
                // lit brightness is remembered and restored when switched on.
                if (on)
                {
                    var restore = State.ExternalBrightness > 0 ? State.ExternalBrightness : _extLastBrightness;
                    _ = ApplyExternalBrightnessNow(Math.Clamp(restore, 1, 255));
                }
                else
                {
                    if (State.ExternalBrightness > 0)
                    {
                        _extLastBrightness = State.ExternalBrightness;
                    }
                    _ = ApplyExternalBrightnessNow(0);
                }
                return;
            }

            if (on)
            {
                State.Mode = string.IsNullOrWhiteSpace(State.LastEffectMode) ? "static" : State.LastEffectMode;
            }
            else
            {
                if (State.Mode != "off")
                {
                    State.LastEffectMode = State.Mode;
                }
                State.Mode = "off";
            }
            SaveState();
        }

        /// <summary>Immediate (not debounced) external brightness write for the toggle.</summary>
        private async Task ApplyExternalBrightnessNow(int brightness)
        {
            try
            {
                var hid = _shell.ViaHid;
                if (!hid.IsConnected)
                {
                    return;
                }

                await hid.SetBrightnessAsync((byte)brightness);
                if (!hid.IsConnected)
                {
                    return; // dead handle: transport flipped to disconnected
                }
                _shell.SyncService?.MarkExternalApplied(
                    State.ExternalEffect, State.ExternalHue, State.ExternalSat, brightness, State.ExternalSpeed);
                SaveState();
            }
            catch (Exception ex)
            {
                App.Log("flyout external backlight write failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Sync-off external writes: mutate State.External*, then a 400 ms
        /// debounced diff write against the sync service's last push, marking
        /// the applied values so the device poll does not echo them back.
        /// (Mirror of ExternalPage.QueueApply.)
        /// </summary>
        private void QueueExternalApply()
        {
            _extApplyDebounce.Stop();
            _extApplyDebounce.Start();
        }

        private async Task ApplyExternalNow()
        {
            try
            {
                var hid = _shell.ViaHid;
                if (!hid.IsConnected)
                {
                    return;
                }

                var effect = State.ExternalEffect;
                var brightness = Math.Clamp(State.ExternalBrightness, 0, 255);
                var speed = Math.Clamp(State.ExternalSpeed, 0, 255);
                var pushed = _shell.SyncService?.LastPushed ?? (-1, -1, -1, -1, -1);
                if (effect != pushed.Effect)
                {
                    await hid.SetEffectAsync((byte)effect);
                }
                if (brightness != pushed.Brightness)
                {
                    await hid.SetBrightnessAsync((byte)brightness);
                }
                if (speed != pushed.Speed)
                {
                    await hid.SetSpeedAsync((byte)speed);
                }
                if (!hid.IsConnected)
                {
                    return; // dead handle: transport flipped to disconnected
                }

                _shell.SyncService?.MarkExternalApplied(
                    effect, State.ExternalHue, State.ExternalSat, brightness, speed);
                SaveState();
            }
            catch (Exception ex)
            {
                App.Log("flyout external apply failed: " + ex.Message);
            }
        }

        // ---------------------------------------------------------------- refresh

        /// <summary>
        /// Passive UI-data refresh: re-scans the VIA HID layer and reads back the
        /// external device's own values (sync off). Never touches the helper
        /// process - helper liveness comes from the passive pid-file poll.
        /// </summary>
        private async Task RefreshDataAsync(bool rebuildAfter = true)
        {
            try
            {
                var hid = _shell.ViaHid;
                if (!hid.IsConnected)
                {
                    await hid.ConnectAsync();
                }

                if (hid.IsConnected)
                {
                    var bright = await hid.TryGetBrightnessAsync();
                    if (!hid.IsConnected)
                    {
                        // The open handle was stale (the board was replugged):
                        // the write failed fast and flipped the transport to
                        // disconnected. Re-enumerate fresh and reconnect once.
                        await hid.ConnectAsync();
                        if (hid.IsConnected)
                        {
                            bright = await hid.TryGetBrightnessAsync();
                        }
                    }

                    if (bright.HasValue)
                    {
                        _extBacklightOn = bright.Value > 0;
                        if (bright.Value > 0)
                        {
                            _extLastBrightness = bright.Value;
                        }
                    }

                    // While sync is on the tick owns the device values; read-back
                    // would only race it. Sync-off devices own their own state.
                    var syncOn = State.ExternalSync && (_shell.SyncService?.IsActive ?? false);
                    if (!syncOn && hid.IsConnected)
                    {
                        var effect = await hid.TryGetEffectAsync();
                        var speed = await hid.TryGetSpeedAsync();
                        if (bright.HasValue)
                        {
                            State.ExternalBrightness = bright.Value;
                        }
                        if (effect.HasValue)
                        {
                            State.ExternalEffect = effect.Value;
                        }
                        if (speed.HasValue)
                        {
                            State.ExternalSpeed = speed.Value;
                        }
                        SaveState();
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log("flyout refresh failed: " + ex.Message);
            }

            if (rebuildAfter)
            {
                // Do not force a rebuild here: on the show path this ran ~80 ms
                // into the open slide and re-rendered the whole page mid-motion.
                // PollTick syncs the fresh values in place when the layout
                // signature is unchanged and only rebuilds when it changed.
                _dispatcher.TryEnqueue(() => PollTick());
            }
        }

        /// <summary>
        /// Refresh with a Quick-Settings-style loading state: the content
        /// shrinks (animated) to a spinner + "Refreshing", then animates back
        /// to the full content once the re-query returns. A floor keeps the
        /// state on screen long enough to read - a plain HID re-query flashes
        /// past unreadably. The rebuild is held until the floor elapses so
        /// the shrink and the grow-back never overlap (they share one
        /// animation state).
        /// </summary>
        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (_refreshing || !_shown)
            {
                return;
            }

            _refreshing = true;
            RefreshButton.IsEnabled = false;
            try
            {
                ShowRefreshingState();
                await System.Threading.Tasks.Task.WhenAll(
                    RefreshDataAsync(rebuildAfter: false),
                    _onMonitorsTab ? MonitorService.Instance.RefreshAsync() : System.Threading.Tasks.Task.CompletedTask,
                    System.Threading.Tasks.Task.Delay(900));
                _blockSignature = ""; // force a rebuild with the fresh data
                _monitorSignature = "";
                PollTick();
            }
            finally
            {
                _refreshing = false;
                RefreshButton.IsEnabled = true;
            }
        }

        private void ShowRefreshingState()
        {
            // Works on whichever page is showing (the footer refresh button is
            // on both pages): clears the active host and shows the spinner row
            // until PollTick rebuilds the page after the re-query.
            var host = _onLaptopTab ? _laptopTab?.LaptopHost
                : _onMonitorsTab ? _monitorsTab?.MonitorsHost
                : _keyboardTab?.DeviceHost;
            if (host is null)
            {
                return;
            }

            host.Children.Clear();
            _blocks.Clear();
            if (_onMonitorsTab)
            {
                _monitorSliders.Clear();
                _monitorModeTiles.Clear();
                _monitorLinkToggle = null;
                _monitorSignature = "";
            }

            _laptopProfileTiles.Clear();
            _laptopFanTiles.Clear();
            _laptopChargeTiles.Clear();
            _profileStatus = null;
            _fanStatus = null;
            _chargeStatus = null;

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(new ProgressRing { Width = 24, Height = 24, IsActive = true });
            row.Children.Add(new TextBlock
            {
                Text = "Refreshing",
                FontSize = M.TitleFont,
                VerticalAlignment = VerticalAlignment.Center,
            });

            host.Children.Add(new Border
            {
                Padding = new Thickness(4, 8, 4, 8),
                Child = row,
            });
            AnimateFlyoutHeight(MeasureContentHeightPx());
        }

        /// <summary>Keeps sliders/toggles/chips in step with state changes made elsewhere.</summary>
        private void SyncBlockValues()
        {
            _updatingUi = true;
            try
            {
                if (_syncToggle is { } syncToggle && syncToggle.IsOn != State.ExternalSync)
                {
                    syncToggle.IsOn = State.ExternalSync;
                }
                foreach (var b in _blocks)
                {
                    if (b.Kind == BlockKind.External)
                    {
                        if (b.Brightness is { } eb)
                        {
                            SetSlider(eb, State.ExternalBrightness * 100.0 / 255.0);
                        }
                        if (b.Speed is { } es)
                        {
                            SetSlider(es, State.ExternalSpeed * 100.0 / 255.0);
                        }
                        if (b.Backlight.IsOn != _extBacklightOn)
                        {
                            b.Backlight.IsOn = _extBacklightOn;
                        }
                        SyncChipSelection(b);
                    }
                    else
                    {
                        if (b.Brightness is { } ib)
                        {
                            SetSlider(ib, State.Brightness * 100.0 / 255.0);
                        }
                        if (b.Speed is { } ispeed)
                        {
                            SetSlider(ispeed, State.Speed);
                        }
                        if (b.Backlight.IsOn != (State.Mode != "off"))
                        {
                            b.Backlight.IsOn = State.Mode != "off";
                        }
                        SyncChipSelection(b);
                    }
                }
            }
            finally
            {
                _updatingUi = false;
            }
        }

        private static void SetSlider(Slider slider, double value)
        {
            if (Math.Abs(slider.Value - value) > 0.01)
            {
                slider.Value = value;
            }
        }

        private void SyncChipSelection(BlockRefs b)
        {
            ChipData(b.Kind, out var selected);
            if (selected != b.SelectedKey)
            {
                RenderChips(b);
            }
        }

        // ---------------------------------------------------------------- menu

        private void OpenMain_Click(object sender, RoutedEventArgs e)
        {
            Hide();
            _shell.ShowFromTray();
        }

        private void StartHelper_Click(object sender, RoutedEventArgs e) =>
            RunHelperAction(HelperAction.Starting, () => HelperProcess.EnsureRunning());

        private void RestartHelper_Click(object sender, RoutedEventArgs e) =>
            RunHelperAction(HelperAction.Restarting, () => HelperProcess.Restart());

        private void TerminateHelper_Click(object sender, RoutedEventArgs e) =>
            RunHelperAction(HelperAction.Stopping, () => HelperProcess.Stop());

        private void RunHelperAction(HelperAction action, Action op)
        {
            _action = action;
            _actionStarted = DateTime.UtcNow;
            UpdateHeader();
            _ = System.Threading.Tasks.Task.Run(op)
                .ContinueWith(_ => _dispatcher.TryEnqueue(PollTick));
        }

        private void CloseApp_Click(object sender, RoutedEventArgs e)
        {
            _shell.ExitApplication(stopHelper: true);
        }

        private void RunAtStartup_Click(object sender, RoutedEventArgs e)
        {
            // MenuFlyoutItem (item 9): the item carries no IsChecked — toggle
            // the persisted state; UpdateMenuStates re-renders the icon.
            SetRunAtStartup(!State.RestoreOnBoot);
        }

        /// <summary>
        /// Shared "Run at startup" toggle (flyout menu + tray right-click
        /// context menu): persists the flag, applies the scheduled task, and
        /// reverts when the schtasks operation fails. The UI re-reads the flag
        /// through UpdateMenuStates / the Settings page's BootToggle.
        /// </summary>
        private void SetRunAtStartup(bool wanted)
        {
            State.RestoreOnBoot = wanted;
            SaveState();
            UpdateMenuStates();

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
                        _dispatcher.TryEnqueue(() =>
                        {
                            // UAC denied or the schtasks op failed: revert.
                            State.RestoreOnBoot = !wanted;
                            SaveState();
                            UpdateMenuStates();
                            App.Log("Run-at-startup toggle failed; reverted");
                        });
                    }
                });
        }

        // ---------------------------------------------------------------- interop

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    private static void EnableShadow(IntPtr hwnd)
    {
        try
        {
            var margins = new MARGINS { Left = 0, Right = 0, Top = 1, Bottom = 1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }
        catch
        {
            // Cosmetic-only.
        }
    }

    /// <summary>
    /// Extends the window down to the taskbar top (height + TrayGapPx) for the
    /// open/close slide, then clips it to the panel with ApplyPanelRegion.
    /// The top-left corner never moves, so the panel stays put on screen.
    /// </summary>
    private void ExpandForSlide()
    {
        if (_slideExpanded)
        {
            return;
        }
        _slideExpanded = true;
        try
        {
            var size = AppWindow.Size;
            if (ExtraBottomPx > 0)
            {
                // Clip to the panel before extending the window downward, so
                // the added gap strip never paints acrylic.
                var r = Math.Max(1, (int)Math.Round(PanelCornerRadius * Scale));
                var rgn = CreateRoundRectRgn(0, 0, size.Width, size.Height, 2 * r, 2 * r);
                if (rgn != IntPtr.Zero && SetWindowRgn(_hwnd, rgn, true) == 0)
                {
                    DeleteObject(rgn);
                }
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, size.Width, size.Height + ExtraBottomPx,
                    SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            ApplyPanelRegion(_slideOffsetPx);
        }
        catch
        {
            // Cosmetic-only; worst case the slide keeps the rest geometry.
        }
    }

    /// <summary>
    /// After the open slide lands, shrinks the window back to the panel rect
    /// and drops the region so DWM's own rounded corners and shadow apply to
    /// the real window (smooth anti-aliased edge at rest).
    /// </summary>
    private void CollapseToRest()
    {
        if (!_slideExpanded || _closing || _slideOffsetPx > 0.5)
        {
            return;
        }
        _slideExpanded = false;
        try
        {
            var size = AppWindow.Size;
            if (ExtraBottomPx > 0 && size.Height > ExtraBottomPx)
            {
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, size.Width, size.Height - ExtraBottomPx,
                    SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            SetWindowRgn(_hwnd, IntPtr.Zero, true);
        }
        catch
        {
            // Cosmetic-only.
        }
    }

    /// <summary>
    /// Clips the window to the panel's visible rect while the window is
    /// extended for the slide, so the window-level acrylic covers the panel
    /// and nothing else. The window is taller than the panel on the bottom
    /// taskbar anchor (TrayGapPx strip below it, the slide clip) and the
    /// panel slides inside it; the region follows the panel's top edge
    /// (Visual.Offset.Y) every slide frame:
    ///  - sliding up/down with the bottom still below the taskbar top: a
    ///    rect from the panel's top edge to the window bottom (square bottom
    ///    clipped at the taskbar, rounded top corners),
    ///  - panel fully visible above the gap: its rounded rect,
    ///  - fully below the clip edge: empty (nothing painted).
    /// At rest the window is collapsed to the panel rect and the region is
    /// cleared (DWM rounds and shadows the real window corners); see
    /// ExpandForSlide / CollapseToRest. SetWindowRgn takes ownership of the
    /// region on success.
    /// </summary>
    private void ApplyPanelRegion(double offsetPx)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }
        try
        {
            if (!_slideExpanded)
            {
                // Rest state: the window is the panel rect, no clip needed.
                SetWindowRgn(_hwnd, IntPtr.Zero, true);
                return;
            }
            var size = AppWindow.Size;
            var w = size.Width;
            var winH = size.Height;
            if (w <= 0 || winH <= 0)
            {
                return;
            }
            var panelH = Math.Max(1, winH - ExtraBottomPx);
            var top = (int)Math.Round(offsetPx);
            var bottom = Math.Min(top + panelH, winH);
            var r = Math.Max(1, (int)Math.Round(PanelCornerRadius * Scale));
            IntPtr rgn;
            if (top >= winH || bottom <= top)
            {
                rgn = CreateRectRgn(0, 0, 0, 0);
            }
            else if (top > 0 && bottom >= winH)
            {
                // Bottom cut off at the taskbar edge: round the top corners
                // only; the bottom rounding falls outside the window.
                rgn = CreateRoundRectRgn(0, top, w, winH + 2 * r, 2 * r, 2 * r);
            }
            else
            {
                rgn = CreateRoundRectRgn(0, top, w, bottom, 2 * r, 2 * r);
            }
            if (rgn == IntPtr.Zero)
            {
                return;
            }
            if (SetWindowRgn(_hwnd, rgn, true) == 0)
            {
                DeleteObject(rgn);
            }
        }
        catch
        {
            // Cosmetic-only; never break the flyout over a frame.
        }
    }

    private static void EnableRoundCorners(IntPtr hwnd)
        {
            try
            {
                var preference = 2; // DWMWA_WINDOW_CORNER_PREFERENCE: DWMWCP_ROUND
                DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int));
            }
            catch
            {
                // Pre-Win11: square corners are fine.
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        private static void SetToolWindow(IntPtr hwnd)
        {
            try
            {
                const int GWL_EXSTYLE = -20;
                const long WS_EX_TOOLWINDOW = 0x00000080;
                var ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE).ToInt64();
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TOOLWINDOW));
            }
            catch
            {
                // Tool-window styling is cosmetic.
            }
        }

        /// <summary>
        /// Belt-and-suspenders chrome removal: the presenter's
        /// SetBorderAndTitleBar leaves a resize-frame remnant on this SDK build
        /// that paints as a white strip along the window's top edge.
        /// </summary>
        private static void StripWindowChrome(IntPtr hwnd)
        {
            try
            {
                const int GWL_STYLE = -16;
                const long WS_CAPTION = 0x00C00000;
                const long WS_THICKFRAME = 0x00040000;
                var style = GetWindowLongPtrW(hwnd, GWL_STYLE).ToInt64();
                SetWindowLongPtrW(hwnd, GWL_STYLE, new IntPtr(style & ~(WS_CAPTION | WS_THICKFRAME)));
            }
            catch
            {
                // Cosmetic-only.
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    /// <summary>
    /// Takes foreground synchronously. A tray click leaves explorer in the
    /// foreground, and the shell does not hand foreground rights over from a
    /// passive tray callback - the first Show+Activate then lands unfocused
    /// (and the acrylic backdrop, which follows activation, stays blank until
    /// the next click). Attaching to the foreground thread makes the z-order
    /// change allowed so focus and backdrop land on the FIRST click.
    /// </summary>
    private void ForceForeground()
    {
        try
        {
            if (GetForegroundWindow() == _hwnd)
            {
                return;
            }

            var fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            var me = GetCurrentThreadId();
            var attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
            BringWindowToTop(_hwnd);
            SetForegroundWindow(_hwnd);
            if (attached)
            {
                AttachThreadInput(me, fgThread, false);
            }
            SetFocus(_hwnd);
        }
        catch
        {
            // Cosmetic-only; worst case the previous behaviour remains.
        }
    }

        // ------------------------------------------------------ click-outside hook

        // Windows-flyout dismissal: a global low-level mouse hook closes the
        // flyout on any press outside its bounds, unless the press lands on one
        // of this process's own popups (the "..." menu, its submenu, tooltips)
        // which legitimately extend past the window rect. Unlike focus or
        // foreground tricks this needs no activation state and works after a
        // tray click. The hide is delayed 150 ms so a click on the tray icon
        // while the flyout is open resolves as a clean toggle (the tray callback
        // hides it on the button-up before the delayed dismiss runs).
        private const int WH_MOUSE_LL = 14;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_MBUTTONDOWN = 0x0205;
        private const int WM_XBUTTONDOWN = 0x020B;
        private const uint GA_ROOT = 2;

        private delegate IntPtr HOOKPROC(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public int X;
            public int Y;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public UIntPtr ExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookExW(int idHook, HOOKPROC lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT point);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hwnd, IntPtr hRgn, bool redraw);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        private void InstallDismissHook()
        {
            if (_mouseHook != IntPtr.Zero)
            {
                return;
            }

            try
            {
                _mouseHookProc = DismissHookProc;
                _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseHookProc, GetModuleHandleW(null), 0);
                if (_mouseHook == IntPtr.Zero)
                {
                    App.Log("flyout: dismiss hook FAILED, err=" + Marshal.GetLastWin32Error());
                }
                else
                {
                    App.Log($"flyout: dismiss hook installed tid={GetCurrentThreadId()} hook=0x{_mouseHook.ToInt64():X}");
                }
            }
            catch (Exception ex)
            {
                App.Log("flyout: dismiss hook install failed: " + ex.Message);
            }
        }

        private void UninstallDismissHook()
        {
            if (_mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
                _mouseHookProc = null;
            }
        }

        private bool _hookAliveLogged;

        private IntPtr DismissHookProc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (!_hookAliveLogged)
            {
                _hookAliveLogged = true;
                App.Log($"flyout: hook alive (first invocation) tid={GetCurrentThreadId()}");
            }

            if (code >= 0)
            {
                var msg = wParam.ToInt64();
                if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN)
                {
                    var click = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    var pos = AppWindow.Position;
                    var size = AppWindow.Size;
                    // The bottom-anchored window carries a transparent TrayGapPx
                    // strip below the panel (window bottom = taskbar top); clicks
                    // there are outside the visible panel.
                    var panelBottom = pos.Y + size.Height - ExtraBottomPx;
                    var inside = click.X >= pos.X && click.X < pos.X + size.Width
                              && click.Y >= pos.Y && click.Y < panelBottom;
                    var onTrayIcon = _anchorValid
                                  && click.X >= _iconLeft - 2 && click.X <= _iconRight + 2
                                  && click.Y >= _iconTop - 2 && click.Y <= _iconBottom + 2;
                    if (onTrayIcon)
                    {
                        // Our own tray icon: TrayIcon raises LeftClickRequested on
                        // mouse-up and toggles the flyout; neither the dismiss
                        // timer nor the deactivation may close it first.
                        _trayClickPending = true;
                        _trayClickAt = DateTime.UtcNow;
                    }
                    else if (!inside && !IsOurPopupAt(click.X, click.Y))
                    {
                        App.Log("flyout: dismissed (outside click)");
                        _dismissDelay.Stop();
                        _dismissDelay.Start();
                    }
                }
            }

            return CallNextHookEx(_mouseHook, code, wParam, lParam);
        }

        /// <summary>True when the press landed on one of this process's popups.</summary>
        private bool IsOurPopupAt(int x, int y)
        {
            try
            {
                var hwnd = WindowFromPoint(new POINT { X = x, Y = y });
                if (hwnd == IntPtr.Zero)
                {
                    return false;
                }

                GetWindowThreadProcessId(hwnd, out var pid);
                if (pid != _ourPid)
                {
                    return false;
                }

                var root = GetAncestor(hwnd, GA_ROOT);
                return root != _hwnd && root != _mainHwnd;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Drives the flyout slider's ThumbStates visual state group (dot scale:
    /// 10 px rest, 14 px while the pointer is over the 22 px thumb ring,
    /// 8.5 px while the thumb is pressed/dragged, 14 px disabled), matching the
    /// stock WinUI Slider measured live in Windows 11 Action Center. The Slider
    /// control itself drives CommonStates (fill colors); this helper only
    /// tracks pointer-over-thumb and thumb-press because the compact 10 px
    /// thumb hit box is smaller than the ring.
    /// </summary>
    internal sealed class FlyoutSliderThumbStates
    {
        private const double ThumbWidth = 10.0;
        private const double ThumbRingRadius = 11.0;
        private const string ThumbNormal = "ThumbNormal";
        private const string ThumbOver = "ThumbOver";
        private const string ThumbPressed = "ThumbPressed";
        private const string ThumbDisabled = "ThumbDisabled";

        private readonly Slider _slider;
        private bool _pointerOver;
        private bool _pressed;
        private bool _pressedOnThumb;
        private bool _overThumb;
        private Point _pointer;
        private string _state = "";

        private FlyoutSliderThumbStates(Slider slider)
        {
            _slider = slider;
            slider.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(OnPointerEntered), true);
            slider.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(OnPointerExited), true);
            slider.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
            slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
            slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
            slider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnPointerCaptureLost), true);
            slider.IsEnabledChanged += (_, _) => Update();
            slider.ValueChanged += (_, _) =>
            {
                if (_pointerOver && !_pressed)
                {
                    _overThumb = IsOverThumb(_pointer);
                    Update();
                }
            };
        }

        public static void Attach(Slider slider) => new FlyoutSliderThumbStates(slider);

        private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _pointer = e.GetCurrentPoint(_slider).Position;
            _pointerOver = true;
            _overThumb = IsOverThumb(_pointer);
            Update();
        }

        private void OnPointerExited(object sender, PointerRoutedEventArgs e)
        {
            // Fires when the pointer leaves the slider or any child; PointerMoved /
            // PointerEntered re-assert the hover state as the pointer moves on.
            _pointerOver = false;
            _overThumb = false;
            Update();
        }

        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            _pointer = e.GetCurrentPoint(_slider).Position;
            _pointerOver = _pointer.X >= 0 && _pointer.Y >= 0 && _pointer.X < _slider.ActualWidth && _pointer.Y < _slider.ActualHeight;
            if (!_pressed)
            {
                _overThumb = _pointerOver && IsOverThumb(_pointer);
                Update();
            }
        }

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _pointer = e.GetCurrentPoint(_slider).Position;
            _pointerOver = true;
            _pressed = true;
            _pressedOnThumb = IsThumbSource(e.OriginalSource);
            _overThumb = _pressedOnThumb;
            Update();
        }

        private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            _pointer = e.GetCurrentPoint(_slider).Position;
            var wasThumb = _pressedOnThumb;
            _pressed = false;
            _pressedOnThumb = false;
            _overThumb = wasThumb || IsOverThumb(_pointer);
            Update();
        }

        private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            _pressed = false;
            _pressedOnThumb = false;
            Update();
        }

        private bool IsThumbSource(object? originalSource)
        {
            var node = originalSource as DependencyObject;
            while (node is not null && !ReferenceEquals(node, _slider))
            {
                if (node is Thumb thumb && thumb.Name == "HorizontalThumb")
                {
                    return true;
                }
                node = VisualTreeHelper.GetParent(node);
            }
            return false;
        }

        private bool IsOverThumb(Point p)
        {
            var width = _slider.ActualWidth;
            var height = _slider.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return false;
            }
            var range = _slider.Maximum - _slider.Minimum;
            var fraction = range > 0 ? (_slider.Value - _slider.Minimum) / range : 0;
            fraction = Math.Clamp(fraction, 0, 1);
            var cx = ThumbWidth / 2 + fraction * Math.Max(0, width - ThumbWidth);
            var cy = height / 2;
            var dx = p.X - cx;
            var dy = p.Y - cy;
            return dx * dx + dy * dy <= ThumbRingRadius * ThumbRingRadius;
        }

        private void Update()
        {
            string state;
            if (!_slider.IsEnabled)
            {
                state = ThumbDisabled;
            }
            else if (_pressed)
            {
                state = _pressedOnThumb ? ThumbPressed : ThumbNormal;
            }
            else if (_pointerOver && _overThumb)
            {
                state = ThumbOver;
            }
            else
            {
                state = ThumbNormal;
            }
            if (state != _state)
            {
                _state = state;
                VisualStateManager.GoToState(_slider, state, true);
            }
        }
    }
}
