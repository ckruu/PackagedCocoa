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
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Graphics;

namespace ClevoKbGui
{
    /// <summary>
    /// Windows 11 Action Center style flyout anchored above the tray icon:
    /// header row (mug icon + app name + Laptop / Keyboards text tabs with the
    /// accent underline), Laptop page (Profile tiles, Fan Mode tiles + fan
    /// slider, Built-in Keyboard card, FlexiCharge tiles, OSD row) and
    /// Keyboards page (per-device cards with brightness / backlight sliders and
    /// two-line Recent Effects chips), plus a 48 px footer with the "..." menu,
    /// refresh and power buttons. Acrylic backdrop is always input-active so
    /// the first open paints the material without a click; open/close grow and
    /// shrink the window from the taskbar edge like Win+A. Lives in the GUI
    /// process, so killing the helper never takes it down; the window hides
    /// instead of closing and is reused for every show.
    /// </summary>
    public sealed partial class TrayFlyoutWindow : Window
    {
        // Windows 11 Quick Settings shell width. Heights are content-driven and
        // match the mockups: Laptop 360x608 DIP, Keyboards 360x566 DIP.
        private const int FlyoutWidth = 360;
        private const double ChipGap = 4.0;
        private const int ChipMaxLines = 2;
        // Vertical gap the flyout floats above the taskbar with (Quick
        // Settings does not touch the bar).
        private const int TrayGap = 12;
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

        // Motion (Win11 Control Center feel). The panel is shown at its final
        // size on the first frame; the content slides up OpenSlideDp while
        // fading in over 180 ms on the WinUI flyout decelerate curve
        // cubic-bezier(0.1,0.9,0.2,1), and the acrylic tint fades in with it.
        // Close slides down and fades out over 130 ms on the accelerate curve
        // cubic-bezier(0.7,0,1,0.5). Tab-switch / content height changes keep
        // the bottom-pinned window resize: 200 ms decelerate grow (0,0,0,1),
        // 150 ms accelerate shrink (1,0,1,1).
        private const int OpenSlideMs = 180;
        private const int OpenFadeMs = 160;
        private const int CloseSlideMs = 130;
        private const int CloseFadeMs = 110;
        private const int ResizeGrowMs = 200;
        private const int ResizeShrinkMs = 150;
        private const double OpenSlideDp = 14.0;

        private static readonly (double X1, double Y1, double X2, double Y2) EaseEnter = (0.1, 0.9, 0.2, 1);
        private static readonly (double X1, double Y1, double X2, double Y2) EaseExit = (0.7, 0, 1, 0.5);
        private static readonly (double X1, double Y1, double X2, double Y2) EaseResizeIn = (0, 0, 0, 1);
        private static readonly (double X1, double Y1, double X2, double Y2) EaseResizeOut = (1, 0, 1, 1);

        /// <summary>
        /// Per-page metrics measured from the mockups at their true scales:
        /// Laptop mockup (790x1334 px = 360x608 DIP at 2.194x): 11 px text,
        /// 13 px icons, 36.5x18 toggle, 20 px slider thumb, 24.5 px chips,
        /// 164.9 px card, 43 px footer. Keyboards mockup (1:1, 360x566 DIP):
        /// 12 px text, 14 px icons, 40x20 toggle, 22 px slider thumb, 27 px
        /// chips, 182 px card, 46 px footer.
        /// </summary>
        private sealed class FlyoutMetrics
        {
            public double HeaderLeft, HeaderRight, MugTop, MugSize, NameTop, NameGap, TabTop, TabGap, TabUnderlineGap;
            public double AppFont, ContentTop;
            public string TabStyle = "";
            public double PagePad, PageBottomPad, SectionGap, HeaderRowH, ToggleRowH, HeaderGap, PillsToCardGap;
            public double TitleFont, StatusFont, LabelFont, ChipFont;
            public double SectionIconFont, SliderIconFont, SunIconFont, TileIconFont, FooterIconFont;
            public double HeaderIconGap, HeaderSunGap;
            public double CardPadX, CardPadTop, CardPadBottom, CardRadius;
            public double SliderRowH, SliderGap, SliderIconGap, SliderRightMargin, SliderToLabel, LabelRowH, LabelToChips;
            public string SliderStyle = "";
            public double ChipHeight, ChipPadH, ChipRadius, ChipRowGap, FavSectionGap;
            public string ToggleStyle = "";
            public double ToggleW, ToggleH;
            public double FooterH, FooterBtn, FooterRightPad;
            public double TileH, PillH;
        }

        private static readonly FlyoutMetrics Lap = new()
        {
            HeaderLeft = 14.4, HeaderRight = 13.7, MugTop = 17.3, MugSize = 17.5, NameTop = 18.6, NameGap = 6.3,
            TabTop = 19, TabGap = 4, TabUnderlineGap = 5,
            AppFont = 10.5, ContentTop = 14,
            TabStyle = "FlyoutTabButtonCompactStyle",
            PagePad = 16, PageBottomPad = 14.5, SectionGap = 14, HeaderRowH = 16, ToggleRowH = 20, HeaderGap = 8, PillsToCardGap = 4,
            TitleFont = 10.5, StatusFont = 10.5, LabelFont = 10.5, ChipFont = 10.5,
            SectionIconFont = 13, SliderIconFont = 13, SunIconFont = 13, TileIconFont = 13, FooterIconFont = 13,
            HeaderIconGap = 9, HeaderSunGap = 8,
            CardPadX = 9, CardPadTop = 9, CardPadBottom = 11, CardRadius = 7,
            SliderRowH = 20, SliderGap = 11, SliderIconGap = 11, SliderRightMargin = 4, SliderToLabel = 13, LabelRowH = 18, LabelToChips = 7.5,
            SliderStyle = "FlyoutSliderCompactStyle",
            ChipHeight = 24.5, ChipPadH = 11, ChipRadius = 12.25, ChipRowGap = 4, FavSectionGap = 11,
            ToggleStyle = "FlyoutToggleCompactStyle", ToggleW = 36.5, ToggleH = 18,
            FooterH = 43, FooterBtn = 30.5, FooterRightPad = 8,
            TileH = 54.7, PillH = 26.4,
        };

        private static readonly FlyoutMetrics Kb = new()
        {
            HeaderLeft = 15.2, HeaderRight = 15.5, MugTop = 18.0, MugSize = 19, NameTop = 18.5, NameGap = 7.0,
            TabTop = 19, TabGap = 4, TabUnderlineGap = 6,
            AppFont = 12, ContentTop = 16,
            TabStyle = "FlyoutTabButtonStyle",
            PagePad = 18, PageBottomPad = 17, SectionGap = 16, HeaderRowH = 20, ToggleRowH = 20, HeaderGap = 10, PillsToCardGap = 4,
            TitleFont = 12, StatusFont = 12, LabelFont = 12, ChipFont = 12,
            SectionIconFont = 14, SliderIconFont = 14, SunIconFont = 14, TileIconFont = 14, FooterIconFont = 14,
            HeaderIconGap = 10, HeaderSunGap = 10,
            CardPadX = 10, CardPadTop = 10, CardPadBottom = 13, CardRadius = 8,
            SliderRowH = 22, SliderGap = 12, SliderIconGap = 12, SliderRightMargin = 4, SliderToLabel = 14, LabelRowH = 20, LabelToChips = 9,
            SliderStyle = "FlyoutSliderStyle",
            ChipHeight = 27, ChipPadH = 12, ChipRadius = 13.5, ChipRowGap = 4, FavSectionGap = 12,
            ToggleStyle = "FlyoutToggleStyle", ToggleW = 40, ToggleH = 20,
            FooterH = 47, FooterBtn = 34, FooterRightPad = 8,
            TileH = 54.7, PillH = 26.4,
        };

        private FlyoutMetrics M => _onLaptopTab ? Lap : Kb;

        // Inner panel width (1 px border each side) minus page and card insets.
        private double ChipAreaWidth => FlyoutWidth - 2 - 2 * M.PagePad - 2 * (M.CardPadX + 1);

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
        private string _blockSignature = "";
        private IntPtr _hwnd;
        private IntPtr _mainHwnd;
        private uint _ourPid;
        private IntPtr _mouseHook;
        private HOOKPROC? _mouseHookProc;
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
        private int _previousTabIndex = 1; // Keyboard is the default tab
        private bool _onLaptopTab;
        private bool _suppressTabSelection;
        private readonly List<ToggleButton> _laptopProfileTiles = new();
        private readonly List<ToggleButton> _laptopFanTiles = new();
        private readonly List<ToggleButton> _laptopChargeTiles = new();
        private ToggleSwitch? _laptopOsdToggle;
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

        // One dispatcher timer drives every animation: the open/close slide +
        // fade (window stays at full size; content translate/opacity + acrylic
        // tint) and the bottom-pinned height changes for tab switches and
        // content rebuilds. Storyboards cannot drive AppWindow position/size,
        // so the window work runs here; the height animation keeps the bottom
        // edge anchored to the tray icon.
        private enum AnimMode { None, Height, Slide }

        private DispatcherQueueTimer? _sizeAnim;
        private AnimMode _animMode = AnimMode.None;
        private DateTime _animStart;
        private bool _animatingSize;
        private bool _closing;
        private bool _hideAfterAnim;
        private int _sizeFrom, _sizeTo, _sizeMs;
        private double _sizeX1, _sizeY1, _sizeX2, _sizeY2;
        // Content fade runs on its own clock, decoupled from the height
        // animation: a height retarget (e.g. the first poll rebuild arriving
        // mid-open) restarts _animStart but must not cancel a fade in flight
        // or zero its targets (which left the panel stuck at Opacity 0).
        private double _fadeFrom, _fadeTo;
        private int _fadeMs;
        private DateTime _fadeStart;
        // Open/close slide: window stays full size, the panel content is
        // translated down by _slideOffsetPx at the start (clipped at the bottom
        // edge) and slides to 0 while fading in; close is the reverse.
        private double _slideFromPx, _slideToPx;
        private int _slideCurPx;
        private TranslateTransform? _panelSlide;
        private AlwaysActiveAcrylicBackdrop? _backdrop;
        private int _lastWidthPx;
        private bool _refreshing;
        // Height the running animation last wrote (AppWindow.Size lags the
        // in-flight Resize calls during an animation).
        private int _curH;

        public TrayFlyoutWindow(MainWindow shell)
        {
            _shell = shell;
            InitializeComponent();
            _dispatcher = DispatcherQueue.GetForCurrentThread();

            // Always input-active acrylic: the framework DesktopAcrylicBackdrop
            // follows window activation, and a tray-click open is not foreground
            // when the backdrop connects, so the first open fell back to the
            // solid inactive fill until the user clicked the flyout.
            _backdrop = new AlwaysActiveAcrylicBackdrop("flyout");
            SystemBackdrop = _backdrop;
            ExtendsContentIntoTitleBar = true;

            // Content slide transform for the open/close animation (the window
            // itself stays at full size; the panel slides + fades inside it).
            _panelSlide = new TranslateTransform();
            PanelLayout.RenderTransform = _panelSlide;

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
            // Deliberately NO owner (GWLP_HWNDPARENT): an owned window drags its
            // owner along in the Z-order, which surfaced the hidden main window
            // whenever the flyout opened. Two independent surfaces.

            // Focus loss (Alt+Tab etc.) dismisses too; outside clicks are caught
            // by the low-level mouse hook below, which does not need focus.
            Activated += (_, e) =>
            {
                if (e.WindowActivationState == WindowActivationState.Deactivated)
                {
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
                // While a height animation drives AppWindow directly, layout
                // changes must not snap the window to its measured size.
                if (_animatingSize)
                {
                    return;
                }
                if (AppWindow.IsVisible)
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
        }

        // ---------------------------------------------------------------- tabs

        private void TabButton_Click(object sender, RoutedEventArgs e)
        {
            var index = ReferenceEquals(sender, LaptopTabButton) ? 0 : 1;
            SelectTab(index, userInitiated: true);
        }

        private void SelectTab(int index, bool userInitiated)
        {
            if (_suppressTabSelection)
            {
                return;
            }

            // Disabled pages cannot be selected even if the tabs are visible.
            if ((index == 0 && !State.TrayShowLaptopPage) || (index == 1 && !State.TrayShowKeyboardPage))
            {
                ApplyPageEnablement();
                return;
            }

            if (userInitiated)
            {
                State.TrayLastPage = index == 0 ? "laptop" : "keyboard";
                _shell.SaveState(applyLighting: false);
            }

            UpdateTabButtons(index);
            NavigateToTabIndex(index);
        }

        private void UpdateTabButtons(int index)
        {
            LaptopTabButton.IsChecked = index == 0;
            KeyboardTabButton.IsChecked = index == 1;
        }

        /// <summary>Shows/hides the tabs from Settings and keeps the current page valid.</summary>
        private void ApplyPageEnablement()
        {
            var laptop = State.TrayShowLaptopPage;
            var keyboard = State.TrayShowKeyboardPage;
            var both = laptop && keyboard;

            LaptopTabButton.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
            KeyboardTabButton.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
            TabFrame.Visibility = laptop || keyboard ? Visibility.Visible : Visibility.Collapsed;
            EmptyState.Visibility = laptop || keyboard ? Visibility.Collapsed : Visibility.Visible;

            if (!laptop && !keyboard)
            {
                UpdateFooter();
                return;
            }

            var index = State.TrayLastPage == "laptop" ? 0 : 1;
            if (laptop && !keyboard)
            {
                index = 0;
            }
            else if (!laptop && keyboard)
            {
                index = 1;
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
        /// SlideNavigationTransitionInfo (the built-in WinUI 3 slide + fade,
        /// direction from the index delta; IsNavigationStackEnabled="False"
        /// keeps no journal). The flyout height then animates to the new page's
        /// height with the bottom edge pinned to the taskbar, so the panel and
        /// the page move together like a Win11 container transform.
        /// </summary>
        private void NavigateToTabIndex(int index)
        {
            var target = index == 0 ? typeof(TrayLaptopTabPage) : typeof(TrayKeyboardTabPage);
            if (TabFrame.Content?.GetType() == target)
            {
                _previousTabIndex = index;
                return;
            }

            // The slide is for user tab switches while the flyout is up. The
            // navigation that runs during ShowAtTray happens before the window
            // is visible, where a page transition would never be composited.
            var liveSwitch = _shown && AppWindow.IsVisible;
            NavigationTransitionInfo transition = liveSwitch
                ? new SlideNavigationTransitionInfo
                {
                    Effect = index >= _previousTabIndex
                        ? SlideNavigationTransitionEffect.FromRight
                        : SlideNavigationTransitionEffect.FromLeft,
                }
                : new SuppressNavigationTransitionInfo();
            TabFrame.Navigate(target, this, transition);
            _previousTabIndex = index;

            // The pages are bottom-anchored Auto-height content, so the window
            // keeps its arranged size until we resize it ourselves once the new
            // page has laid out. Only a user tab switch animates here; the
            // initial navigation is animated by ShowAtTray's own open grow.
            if (!liveSwitch)
            {
                return;
            }
            _dispatcher.TryEnqueue(() =>
            {
                if (!_shown || !AppWindow.IsVisible || _closing)
                {
                    return;
                }
                AnimateFlyoutHeight(MeasureContentHeightPx());
            });
        }

        /// <summary>Called by TrayKeyboardTabPage.OnNavigatedTo on every show.</summary>
        internal void AttachKeyboardTab(TrayKeyboardTabPage page)
        {
            _keyboardTab = page;
            _onLaptopTab = false;
            ApplyChrome();
            RenderBlocks();
            UpdateHeader();
            UpdateMenuStates();
            UpdateFooter();
            // The attach already rendered exactly this layout; reset the
            // signature so the next poll tick does not rebuild again.
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));
        }

        /// <summary>Called by TrayLaptopTabPage.OnNavigatedTo on every show.</summary>
        internal void AttachLaptopTab(TrayLaptopTabPage page)
        {
            _laptopTab = page;
            _onLaptopTab = true;
            ApplyChrome();
            RenderLaptop();
            UpdateHeader();
            UpdateMenuStates();
            UpdateFooter();
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));
        }

        /// <summary>
        /// Applies the active page's mockup metrics to the shared shell (header
        /// typography/padding, tab style, content gap, footer height/buttons/
        /// icons) and the page hosts' margins. Laptop mockup = compact (11 px,
        /// 43 px footer); Keyboards mockup = 12 px, 46 px footer.
        /// </summary>
        private void ApplyChrome()
        {
            var m = M;
            HeaderGrid.Margin = new Thickness(m.HeaderLeft, 0, m.HeaderRight, 0);
            MugImage.Width = m.MugSize;
            MugImage.Height = m.MugSize;
            MugImage.Margin = new Thickness(0, m.MugTop, 0, 0);
            AppNamePanel.Margin = new Thickness(m.NameGap, m.NameTop, 0, 0);
            LaptopTabButton.Margin = new Thickness(0, m.TabTop, m.TabGap, 0);
            KeyboardTabButton.Margin = new Thickness(0, m.TabTop, 0, 0);
            AppNameText.FontSize = m.AppFont;
            StatusText.FontSize = m.AppFont;
            var tabStyle = (Style)Application.Current.Resources[m.TabStyle];
            LaptopTabButton.Style = tabStyle;
            KeyboardTabButton.Style = tabStyle;
            foreach (var tab in new[] { LaptopTabButton, KeyboardTabButton })
            {
                tab.ApplyTemplate();
                if (FindTemplateChild<Border>(tab, "Underline") is { } underline)
                {
                    underline.Margin = new Thickness(0, m.TabUnderlineGap, 0, 0);
                }
            }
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
            }
            if (_keyboardTab is not null)
            {
                _keyboardTab.DeviceHost.Margin = new Thickness(Kb.PagePad, 0, Kb.PagePad, Kb.PageBottomPad);
            }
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

        /// <summary>Footer power button shows on the Laptop page only (mockups).</summary>
        private void UpdateFooter()
        {
            PowerButton.Visibility = _onLaptopTab && State.TrayShowLaptopPage
                ? Visibility.Visible
                : Visibility.Collapsed;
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
            else
            {
                RenderBlocks();
            }
        }

        // ---------------------------------------------------------------- show / hide

        /// <summary>Tracked explicitly; the AppWindow API is not reliable after Hide.</summary>
        public bool IsOpen => _shown && AppWindow.IsVisible;

        /// <summary>True while the Win+A close animation is running (the window
        /// is already logically hidden and hides for real when it finishes).</summary>
        public bool IsClosing => _closing;

        public void Hide()
        {
            _pollTimer.Stop();
            _dismissDelay.Stop();
            UninstallDismissHook();

            if (_closing)
            {
                // Close animation already in flight: it hides the window when
                // it lands. A second Hide must not cut it short (a tray-icon
                // click while open deactivates the flyout first, which starts
                // this animation, and then calls Hide again from the toggle).
                return;
            }
            if (!_shown && !AppWindow.IsVisible)
            {
                return;
            }
            _shown = false;

            if (AppWindow.IsVisible && PanelLayout.Opacity > 0.05)
            {
                // Win+A close: slide the panel down toward the taskbar edge
                // while fading out, then hide for real.
                StartSlideAnimation(opening: false);
            }
            else
            {
                HideNow();
            }
        }

        private void HideNow()
        {
            _sizeAnim?.Stop();
            _animMode = AnimMode.None;
            _animatingSize = false;
            _hideAfterAnim = false;
            _closing = false;
            _fadeMs = 0;
            PanelLayout.Opacity = 1;
            if (_panelSlide is not null)
            {
                _panelSlide.Y = 0;
            }
            _backdrop?.SetOpacity(1);
            AppWindow.Hide();
        }

        /// <summary>Re-renders, then anchors the flyout to the tray icon.</summary>
        public void ShowAtTray()
        {
            _sizeAnim?.Stop();
            _animMode = AnimMode.None;
            _animatingSize = false;
            _hideAfterAnim = false;
            _closing = false;

            // Batch item 3: the anchor is derived ONCE per open — from the tray
            // icon's actual screen rect (taskbar position + orientation aware),
            // never from the cursor. Later content resizes reuse this anchor.
            ComputeTrayAnchor();
            ApplyPageEnablement();
            RenderActiveTab();
            UpdateHeader();
            UpdateMenuStates();
            UpdateFooter();
            UpdateStatusTexts();
            // The show path already rendered exactly this layout; without this
            // the first poll tick would rebuild again and fire a bottom-pinned
            // resize animation off the stale pre-content position (observed:
            // the flyout grew upward off the top of the screen).
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));

            var width = (int)Math.Round(FlyoutWidth * Scale);
            if (width <= 0)
            {
                return;
            }
            _lastWidthPx = width;

            // Measure the full content height BEFORE showing so the panel is
            // already at its final size on the first frame (Win+A: no
            // grow-from-sliver). A page navigated in this call may not have
            // applied its template until the window is shown, so the height is
            // re-measured right after Show() — still inside this dispatcher
            // turn, before any frame is presented.
            var fullH = MeasureContentHeightPx();
            if (fullH <= 0)
            {
                fullH = 500;
            }
            var slidePx = (int)Math.Round(OpenSlideDp * Scale);
            var (fx, fy) = AnchoredPosition(width, fullH);
            PanelLayout.Opacity = 0;
            if (_panelSlide is not null)
            {
                _panelSlide.Y = slidePx;
            }
            _backdrop?.SetOpacity(0);
            AppWindow.Resize(new SizeInt32(width, fullH));
            AppWindow.Move(new PointInt32(fx, fy));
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
                (fx, fy) = AnchoredPosition(width, fullH);
                AppWindow.Resize(new SizeInt32(width, fullH));
                AppWindow.Move(new PointInt32(fx, fy));
            }

            // NOTE: nothing touches the main window here — the flyout must
            // open without dragging the main window (hidden, minimized or
            // visible) anywhere.
            _shown = true;
            InstallDismissHook();
            _pollTimer.Start();

            StartSlideAnimation(opening: true);
            App.Log($"flyout: shown, foreground={GetForegroundWindow() == _hwnd} h={fullH} w={width} slide={slidePx} tid={GetCurrentThreadId()}");

            _ = RefreshDataAsync();
        }

        /// <summary>
        /// Open/close slide + fade: the window stays at its final size, the
        /// panel content starts OpenSlideDp below its resting place (clipped at
        /// the window's bottom edge) and eases to 0 while the content and the
        /// acrylic tint fade in (open) or out (close). Close hides the window
        /// when the animation lands.
        /// </summary>
        private void StartSlideAnimation(bool opening)
        {
            _animMode = AnimMode.Slide;
            _animStart = DateTime.UtcNow;
            _sizeMs = opening ? OpenSlideMs : CloseSlideMs;
            (_sizeX1, _sizeY1, _sizeX2, _sizeY2) = opening ? EaseEnter : EaseExit;
            var slidePx = (int)Math.Round(OpenSlideDp * Scale);
            _slideFromPx = opening ? slidePx : _slideCurPx;
            _slideToPx = opening ? 0 : slidePx;
            _slideCurPx = (int)_slideFromPx;
            _fadeFrom = opening ? 0 : PanelLayout.Opacity;
            _fadeTo = opening ? 1 : 0;
            _fadeMs = opening ? OpenFadeMs : CloseFadeMs;
            _fadeStart = _animStart;
            _closing = !opening;
            _hideAfterAnim = !opening;
            _animatingSize = true;
            EnsureAnimTimer();
            _sizeAnim!.Start();
        }

        private void EnsureAnimTimer()
        {
            if (_sizeAnim is null)
            {
                _sizeAnim = _dispatcher.CreateTimer();
                _sizeAnim.Interval = TimeSpan.FromMilliseconds(15);
                _sizeAnim.IsRepeating = true;
                _sizeAnim.Tick += (_, _) => AnimTick();
            }
        }

        /// <summary>
        /// Animates the window height to <paramref name="targetPx"/> with the
        /// bottom edge pinned to the taskbar (grow: 200 ms decelerate; shrink:
        /// 150 ms accelerate — Fluent expand/contract). Retarget-safe: a call
        /// while an animation is running continues from the last animated
        /// height (AppWindow.Size can lag the in-flight Resize calls).
        /// No-op while hidden - ShowAtTray animates the entrance itself.
        /// </summary>
        private void AnimateFlyoutHeight(int targetPx)
        {
            if (!_shown || !AppWindow.IsVisible || _closing)
            {
                App.Log($"flyout: animate skipped to {targetPx} (shown={_shown} vis={AppWindow.IsVisible} closing={_closing})");
                return;
            }

            if (_animMode == AnimMode.Slide)
            {
                return; // entrance/exit owns the panel right now
            }

            var current = _animatingSize ? _curH : AppWindow.Size.Height;
            if (_animatingSize && Math.Abs(targetPx - _sizeTo) < 2)
            {
                return; // already growing/shrinking to this exact height
            }
            if (Math.Abs(targetPx - current) < 2)
            {
                return;
            }

            if (_lastWidthPx <= 0)
            {
                _lastWidthPx = (int)Math.Round(FlyoutWidth * Scale);
            }

            var grow = targetPx > current;
            App.Log($"flyout: animate {current}->{targetPx} ({(grow ? "grow" : "shrink")}) op={PanelLayout.Opacity:0.00}");
            if (_fadeMs == 0)
            {
                PanelLayout.Opacity = 1;
            }
            StartHeightAnimation(
                current, targetPx,
                grow ? ResizeGrowMs : ResizeShrinkMs,
                grow ? EaseResizeIn : EaseResizeOut,
                0, 0, 0, hideAfter: false);
        }

        /// <summary>
        /// Starts the height animation: window height eases from
        /// <paramref name="fromH"/> to <paramref name="toH"/> with the bottom
        /// edge anchored.
        /// </summary>
        private void StartHeightAnimation(
            int fromH, int toH, int durationMs,
            (double X1, double Y1, double X2, double Y2) curve,
            double fadeFrom, double fadeTo, int fadeMs, bool hideAfter)
        {
            _animMode = AnimMode.Height;
            _sizeFrom = fromH;
            _sizeTo = toH;
            _sizeMs = Math.Max(1, durationMs);
            (_sizeX1, _sizeY1, _sizeX2, _sizeY2) = curve;
            _hideAfterAnim = hideAfter;
            _animStart = DateTime.UtcNow;
            if (fadeMs > 0)
            {
                // A fade is only replaced by another explicit fade; a plain
                // height retarget keeps the in-flight fade on its own clock.
                _fadeFrom = fadeFrom;
                _fadeTo = fadeTo;
                _fadeMs = fadeMs;
                _fadeStart = _animStart;
            }
            _animatingSize = true;
            _curH = fromH;
            EnsureAnimTimer();
            _sizeAnim!.Start();
        }

        private void AnimTick()
        {
            var now = DateTime.UtcNow;
            var ms = (now - _animStart).TotalMilliseconds;
            var p = Math.Min(1.0, ms / _sizeMs);
            var eased = CubicBezier(_sizeX1, _sizeY1, _sizeX2, _sizeY2, p);

            if (_animMode == AnimMode.Slide)
            {
                var offset = (int)Math.Round(_slideFromPx + (_slideToPx - _slideFromPx) * eased);
                _slideCurPx = offset;
                if (_panelSlide is not null)
                {
                    _panelSlide.Y = offset;
                }
                UpdateFade(now);
                if (p >= 1)
                {
                    _sizeAnim?.Stop();
                    _animatingSize = false;
                    _animMode = AnimMode.None;
                    if (_panelSlide is not null)
                    {
                        _panelSlide.Y = _slideToPx;
                    }
                    if (_fadeMs > 0)
                    {
                        PanelLayout.Opacity = _fadeTo;
                        _backdrop?.SetOpacity(_fadeTo);
                        _fadeMs = 0;
                    }
                    App.Log($"flyout: slide done offset={(int)_slideToPx} ms={(int)ms} op={PanelLayout.Opacity:0.00}");
                    if (_hideAfterAnim)
                    {
                        _hideAfterAnim = false;
                        HideNow();
                    }
                }
                return;
            }

            var h = Math.Max(1, (int)Math.Round(_sizeFrom + (_sizeTo - _sizeFrom) * eased));
            _curH = h;
            ApplyAnimatedHeight(_lastWidthPx, h);
            UpdateFade(now);

            if (p >= 1)
            {
                _sizeAnim?.Stop();
                _animatingSize = false;
                _animMode = AnimMode.None;
                _curH = _sizeTo;
                if (_fadeMs > 0)
                {
                    // Height finished before the fade: land it on the target
                    // so the panel is never left partially transparent.
                    PanelLayout.Opacity = _fadeTo;
                    _backdrop?.SetOpacity(_fadeTo);
                    _fadeMs = 0;
                }
                ApplyAnimatedHeight(_lastWidthPx, _sizeTo);
                App.Log($"flyout: anim done h={_sizeTo} ms={(int)ms} op={PanelLayout.Opacity:0.00}");
                if (_hideAfterAnim)
                {
                    _hideAfterAnim = false;
                    HideNow();
                }
            }
        }

        private void UpdateFade(DateTime now)
        {
            if (_fadeMs <= 0)
            {
                return;
            }
            var fp = Math.Min(1.0, (now - _fadeStart).TotalMilliseconds / _fadeMs);
            var op = _fadeFrom + (_fadeTo - _fadeFrom) * fp;
            PanelLayout.Opacity = op;
            _backdrop?.SetOpacity(op);
            if (fp >= 1)
            {
                _fadeMs = 0;
            }
        }

        private void ApplyAnimatedHeight(int width, int height)
        {
            try
            {
                AppWindow.Resize(new SizeInt32(width, height));
                if (_anchorValid)
                {
                    var (x, y) = AnchoredPosition(width, height);
                    AppWindow.Move(new PointInt32(x, y));
                }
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

        /// <summary>Height in physical pixels for the current content, clamped to the monitor.</summary>
        private int MeasureContentHeightPx()
        {
            try
            {
                if (RootGrid.XamlRoot is null)
                {
                    // Not connected to the visual tree yet (first open, before Show).
                    return AppWindow.Size.Height;
                }
                var scale = Scale;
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
                RootGrid.Measure(new Size(FlyoutWidth, double.PositiveInfinity));
                var natural = RootGrid.DesiredSize.Height;

                if (pageScroll is not null && natural * scale > maxH)
                {
                    // Short work area (e.g. 175% scaling): let the page scroll
                    // instead of letting the bottom-anchored layout clip its
                    // header off-screen.
                    var overflowDp = natural - maxH / scale;
                    pageScroll.MaxHeight = Math.Max(120, pageScroll.DesiredSize.Height - overflowDp);
                    RootGrid.Measure(new Size(FlyoutWidth, double.PositiveInfinity));
                }

                return (int)Math.Round(Math.Min(RootGrid.DesiredSize.Height * scale, maxH));
            }
            catch (Exception ex)
            {
                App.Log("flyout: measure height failed: " + ex.GetType().Name + ": " + ex.Message);
                return AppWindow.Size.Height;
            }
        }

        private ScrollViewer? CurrentPageScroll() => TabFrame.Content switch
        {
            TrayLaptopTabPage laptop => laptop.PageScroll,
            TrayKeyboardTabPage keyboard => keyboard.PageScroll,
            _ => null,
        };

        /// <summary>Sizes the borderless window to its content and anchors it above the tray icon.</summary>
        private void FitToContent()
        {
            try
            {
                var height = MeasureContentHeightPx();
                var scale = Scale;
                var width = (int)Math.Round(FlyoutWidth * scale);
                if (width <= 0 || height <= 0)
                {
                    return;
                }

                _lastWidthPx = width;
                AppWindow.Resize(new SizeInt32(width, height));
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
        /// Window position for a given size, anchored to the stored tray-icon
        /// rect: the bottom edge stays pinned above the icon on the standard
        /// bottom taskbar, which is what lets the flyout grow up from and
        /// shrink back into the taskbar while the content stays put.
        /// </summary>
        private (int X, int Y) AnchoredPosition(int width, int height)
        {
            var centerX = (_iconLeft + _iconRight) / 2;
            var centerY = (_iconTop + _iconBottom) / 2;
            var gap = TrayGapPx;
            int x, y;
            switch (_anchorEdge)
            {
                case TrayEdge.Top:
                    x = centerX - width / 2;
                    y = _iconBottom + gap;
                    break;
                case TrayEdge.Left:
                    x = _iconRight + gap;
                    y = centerY - height / 2;
                    break;
                case TrayEdge.Right:
                    x = _iconLeft - gap - width;
                    y = centerY - height / 2;
                    break;
                default: // Bottom (the standard taskbar)
                    x = centerX - width / 2;
                    y = _iconTop - gap - height;
                    break;
            }

            // Clamp into the monitor's work area so nothing lands off-screen.
            var center = new PointInt32(x + width / 2, y + height / 2);
            var work = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Nearest).WorkArea;
            x = Math.Clamp(x, work.X, work.X + work.Width - width);
            y = Math.Clamp(y, work.Y, work.Y + work.Height - height);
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
                var (x, y) = AnchoredPosition(size.Width, size.Height);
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
                if (_onLaptopTab ? _laptopTab is not null : _keyboardTab is not null)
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
            if (_profileStatus is not null)
            {
                _profileStatus.Text = $"CPU {FormatTemp(hw.Fan1Temp)} / GPU {FormatTemp(hw.Fan2Temp)}";
            }
            if (_fanStatus is not null)
            {
                _fanStatus.Text = $"CPU {FormatDuty(hw.Fan1Duty)} / GPU {FormatDuty(hw.Fan2Duty)}";
            }
            if (_chargeStatus is not null)
            {
                _chargeStatus.Text = ChargeStatusText();
            }
        }

        private static string FormatTemp(int temp) => temp > 0 ? $"{temp}°C" : "—";

        private static string FormatDuty(int duty) =>
            duty >= 0 ? $"{Math.Round(duty * 100.0 / 255.0):0}%" : "—";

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
            + $"|{State.TrayShowLaptopPage}|{State.TrayShowKeyboardPage}"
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

            try
            {
                var helperRunning = HelperProcess.IsRunning(out _);
                var hid = _shell.ViaHid;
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
                            ? BuildBlock(BlockKind.Internal, $"Built-in & {ProductName()}", helperRunning, unified: true)
                            : BuildBlock(BlockKind.Internal, "Built-in Keyboard", helperRunning));
                    }
                    else if (key == "external" && !IsSynced() && hid.IsConnected)
                    {
                        // The external board is written directly over HID and keeps
                        // working even while the helper is stopped.
                        AddBlock(BuildBlock(BlockKind.External, ExternalBlockName(), true));
                    }
                }

                if (_blocks.Count == 0)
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
                            var block = BuildBlock(BlockKind.Internal, "Built-in Keyboard", helperRunning, recentGlyph: "\uE794");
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
            };
            AutomationProperties.SetName(slider, "Fan increment");
            ToolTipService.SetToolTip(slider, "Fan increment");
            slider.ValueChanged += LaptopFanOffset_ValueChanged;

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
            var grid = new Grid { ColumnSpacing = m.HeaderIconGap, Height = m.ToggleRowH };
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

        /// <summary>Mockup toggle switch: styled per page (40x20 / 36.5x18).</summary>
        private ToggleSwitch CreateToggle(bool isOn, bool controlsEnabled)
        {
            return new ToggleSwitch
            {
                Style = (Style)Application.Current.Resources[M.ToggleStyle],
                OnContent = string.Empty,
                OffContent = string.Empty,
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
            var header = new Grid { ColumnSpacing = m.HeaderIconGap, Height = m.ToggleRowH };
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
                            QueueExternalApply();
                        }
                    }
                    else if (raw != State.Brightness)
                    {
                        State.Brightness = raw;
                        SaveState();
                    }
                };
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
                // the off state; the slider value is preserved for restore.
                var brightness = on ? Math.Clamp(State.ExternalBrightness, 0, 255) : 0;
                _ = ApplyExternalBrightnessNow(brightness);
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
                    if (bright.HasValue)
                    {
                        _extBacklightOn = bright.Value > 0;
                    }

                    // While sync is on the tick owns the device values; read-back
                    // would only race it. Sync-off devices own their own state.
                    var syncOn = State.ExternalSync && (_shell.SyncService?.IsActive ?? false);
                    if (!syncOn)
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
                _dispatcher.TryEnqueue(() =>
                {
                    _blockSignature = ""; // force a rebuild with the fresh data
                    PollTick();
                });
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
                    RefreshDataAsync(rebuildAfter: false), System.Threading.Tasks.Task.Delay(900));
                _blockSignature = ""; // force a rebuild with the fresh data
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
            var host = _onLaptopTab ? _laptopTab?.LaptopHost : _keyboardTab?.DeviceHost;
            if (host is null)
            {
                return;
            }

            host.Children.Clear();
            _blocks.Clear();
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

    /// <summary>
    /// A frameless window loses the standard drop shadow; a sliver of extended
    /// frame brings it back so the flyout visibly floats over the taskbar
    /// instead of looking pasted on. The 1px margins sit behind the acrylic
    /// and should not paint any line (verified on-screen).
    /// </summary>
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
                    var inside = click.X >= pos.X && click.X < pos.X + size.Width
                              && click.Y >= pos.Y && click.Y < pos.Y + size.Height;
                    if (!inside && !IsOurPopupAt(click.X, click.Y))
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
}
