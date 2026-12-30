using System.Runtime.InteropServices;
using ClevoKbGui.Services;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Graphics;

namespace ClevoKbGui
{
    /// <summary>
    /// Compact Quick-Settings-style flyout anchored above the tray icon:
    /// Laptop / Keyboard tabs (SelectorBar + Frame with slide transitions,
    /// batch item 1), live helper status, a global keyboard-sync toggle,
    /// per-device brightness / speed / backlight controls with two-line Recent
    /// and Favorite Effects rows, and a "..." menu for helper actions. Lives
    /// in the GUI process, so killing the helper never takes it down; the
    /// window hides instead of closing and is reused for every show.
    /// </summary>
    public sealed partial class TrayFlyoutWindow : Window
    {
        // Matches the Windows 11 Quick Settings panel width (reference ~360dp;
        // the live Win+A measurement could not be automated on this machine).
        private const int FlyoutWidth = 360;
        // 360 - 2x16 page padding - 2x12 layer padding - 2x16 card padding
        // - 2x1 card border - fudge.
        private const double ChipAreaWidth = 266;
        private const double ChipGap = 6.0;   // app chip-gap token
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
        private const int OpenAnimMs = 180;
        private const int CloseAnimMs = 140;
        private const int ResizeAnimMs = 180;
        private const double OpenSlideDp = 14.0;
        private const double CloseSlideDp = 10.0;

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
        private readonly DispatcherQueueTimer _laptopFanDebounce;

        // Flyout anchor (batch item 3): the tray icon's screen rect, captured
        // ONCE per open from Shell_NotifyIconGetRect. Every later resize
        // repositions from THIS rect — never from the cursor — so refreshes,
        // sync toggles and tab switches cannot drag the flyout around.
        private bool _anchorValid;
        private int _iconLeft, _iconTop, _iconRight, _iconBottom;
        private TrayEdge _anchorEdge = TrayEdge.Bottom;

        // Open/close and size-change animations run on 16 ms dispatcher timers
        // (WinUI storyboards cannot drive AppWindow position/size, and timers
        // keep all three effects on one easing model).
        private DispatcherQueueTimer? _openAnim;
        private DispatcherQueueTimer? _closeAnim;
        private DispatcherQueueTimer? _sizeAnim;
        private DateTime _animStart;
        private bool _closing;
        private bool _animatingSize;
        private int _sizeFrom, _sizeTo, _sizeX, _sizeAnchorBottom;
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

            SystemBackdrop = new DesktopAcrylicBackdrop();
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

        // ---------------------------------------------------------------- tabs (item 1)

        private void TabSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            // XAML IsSelected="True" can fire before TabFrame exists (parse order).
            if (TabFrame is null || sender.SelectedItem is null)
            {
                return;
            }

            if (_suppressTabSelection)
            {
                return;
            }

            var index = sender.Items.IndexOf(sender.SelectedItem);
            if (index < 0)
            {
                index = 1;
            }

            // Disabled pages cannot be selected even if the bar is visible.
            if ((index == 0 && !State.TrayShowLaptopPage) || (index == 1 && !State.TrayShowKeyboardPage))
            {
                ApplyPageEnablement();
                return;
            }

            State.TrayLastPage = index == 0 ? "laptop" : "keyboard";
            _shell.SaveState(applyLighting: false);
            NavigateToTabIndex(index);
        }

        /// <summary>Shows/hides the tabs from Settings and keeps the current page valid.</summary>
        private void ApplyPageEnablement()
        {
            var laptop = State.TrayShowLaptopPage;
            var keyboard = State.TrayShowKeyboardPage;

            TabSelector.Visibility = laptop && keyboard ? Visibility.Visible : Visibility.Collapsed;
            TabFrame.Visibility = laptop || keyboard ? Visibility.Visible : Visibility.Collapsed;
            EmptyState.Visibility = laptop || keyboard ? Visibility.Collapsed : Visibility.Visible;

            if (!laptop && !keyboard)
            {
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
                TabSelector.SelectedItem = index == 0 ? SelectorBarItemLaptop : SelectorBarItemKeyboard;
            }
            finally
            {
                _suppressTabSelection = false;
            }

            NavigateToTabIndex(index);
        }

        /// <summary>
        /// WinUI-Gallery SelectorBarPage pattern (SelectorBarPage.xaml.cs:
        /// Navigate with SlideNavigationTransitionInfo, direction from the
        /// index delta; IsNavigationStackEnabled="False" keeps no journal).
        /// </summary>
        private void NavigateToTabIndex(int index)
        {
            var target = index == 0 ? typeof(TrayLaptopTabPage) : typeof(TrayKeyboardTabPage);
            if (TabFrame.Content?.GetType() == target)
            {
                _previousTabIndex = index;
                return;
            }

            TabFrame.Navigate(
                target,
                this,
                new SlideNavigationTransitionInfo
                {
                    Effect = index >= _previousTabIndex
                        ? SlideNavigationTransitionEffect.FromRight
                        : SlideNavigationTransitionEffect.FromLeft,
                });
            _previousTabIndex = index;

            // Tab content has a different height: the "*" content row keeps the
            // window's arranged size stable, so RootGrid.SizeChanged never
            // fires — resize explicitly once the new page has laid out.
            _dispatcher.TryEnqueue(() =>
            {
                if (!_shown || !AppWindow.IsVisible || _animatingSize)
                {
                    return;
                }
                FitToContent();
                AnimateFlyoutHeight(MeasureContentHeightPx());
                PositionAtTray();
            });
        }

        /// <summary>Called by TrayKeyboardTabPage.OnNavigatedTo on every show.</summary>
        internal void AttachKeyboardTab(TrayKeyboardTabPage page)
        {
            _keyboardTab = page;
            _onLaptopTab = false;
            RenderBlocks();
            UpdateHeader();
            UpdateMenuStates();
            // The attach already rendered exactly this layout; reset the
            // signature so the next poll tick does not rebuild again.
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));
        }

        /// <summary>Called by TrayLaptopTabPage.OnNavigatedTo on every show.</summary>
        internal void AttachLaptopTab(TrayLaptopTabPage page)
        {
            _laptopTab = page;
            _onLaptopTab = true;
            RenderLaptop();
            UpdateHeader();
            UpdateMenuStates();
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));
        }

        /// <summary>Re-applies the tray layout after Settings changed pages/order/visibility.</summary>
        public void ReloadLayout()
        {
            ApplyPageEnablement();
            RenderActiveTab();
            UpdateHeader();
            UpdateMenuStates();
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));

            if (_shown && AppWindow.IsVisible && !_animatingSize)
            {
                FitToContent();
                AnimateFlyoutHeight(MeasureContentHeightPx());
                PositionAtTray();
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

        public void Hide()
        {
            _shown = false;
            _pollTimer.Stop();
            _dismissDelay.Stop();
            UninstallDismissHook();

            if (!_closing && AppWindow.IsVisible && RootGrid.Opacity > 0.05)
            {
                // Quick-Settings-style exit: fade out while sliding down, then
                // the real hide. Any Hide request during the animation falls
                // through to an immediate HideNow below.
                _closing = true;
                _openAnim?.Stop();
                _animStart = DateTime.UtcNow;
                if (_closeAnim is null)
                {
                    _closeAnim = _dispatcher.CreateTimer();
                    _closeAnim.Interval = TimeSpan.FromMilliseconds(16);
                    _closeAnim.IsRepeating = true;
                    _closeAnim.Tick += (_, _) =>
                    {
                        var p = Math.Min(1.0, (DateTime.UtcNow - _animStart).TotalMilliseconds / CloseAnimMs);
                        var eased = p * p; // ease-in
                        RootGrid.Opacity = 1 - eased;
                        RootShift.Y = CloseSlideDp * eased;
                        if (p >= 1)
                        {
                            HideNow();
                        }
                    };
                }
                _closeAnim.Start();
            }
            else
            {
                HideNow();
            }
        }

        private void HideNow()
        {
            _closeAnim?.Stop();
            _closing = false;
            RootGrid.Opacity = 1;
            RootShift.Y = 0;
            AppWindow.Hide();
        }

        /// <summary>Re-renders, then anchors the flyout to the tray icon.</summary>
        public void ShowAtTray()
        {
            // Batch item 3: the anchor is derived ONCE per open — from the tray
            // icon's actual screen rect (taskbar position + orientation aware),
            // never from the cursor. Later content resizes reuse this anchor.
            ComputeTrayAnchor();
            ApplyPageEnablement();
            RenderActiveTab();
            UpdateHeader();
            UpdateMenuStates();
            // The show path already rendered exactly this layout; without this
            // the first poll tick would rebuild again and fire a bottom-pinned
            // resize animation off the stale pre-content position (observed:
            // the flyout grew upward off the top of the screen).
            _blockSignature = ComputeSignature(HelperProcess.IsRunning(out _));

            // Size and position BEFORE show so the window paints in its final
            // place, then force focus synchronously: a tray click leaves
            // explorer in the foreground, and without this the first Show+
            // Activate lands unfocused with no acrylic backdrop (the second
            // click "fixed" it by activating through the click itself).
            FitToContent();
            PositionAtTray();
            AppWindow.Show();
            Activate();
            ForceForeground();
            // First-ever open may have measured without a live XamlRoot scale;
            // one correction pass with the real scale is a no-op afterwards.
            FitToContent();
            PositionAtTray();
            // NOTE: nothing touches the main window here — the flyout must
            // open without dragging the main window (hidden, minimized or
            // visible) anywhere.
            PlayOpenAnimation();
            InstallDismissHook();
            _shown = true;
            App.Log("flyout: shown, foreground=" + (GetForegroundWindow() == _hwnd));

            _pollTimer.Start();
            _ = RefreshDataAsync();
        }

        /// <summary>Quick-Settings-style entrance: fade in while sliding up.</summary>
        private void PlayOpenAnimation()
        {
            _closeAnim?.Stop();
            _closing = false;
            _animStart = DateTime.UtcNow;
            if (_openAnim is null)
            {
                _openAnim = _dispatcher.CreateTimer();
                _openAnim.Interval = TimeSpan.FromMilliseconds(16);
                _openAnim.IsRepeating = true;
                _openAnim.Tick += (_, _) =>
                {
                    var p = Math.Min(1.0, (DateTime.UtcNow - _animStart).TotalMilliseconds / OpenAnimMs);
                    var eased = 1 - Math.Pow(1 - p, 3); // ease-out cubic
                    RootGrid.Opacity = eased;
                    RootShift.Y = OpenSlideDp * (1 - eased);
                    if (p >= 1)
                    {
                        _openAnim?.Stop();
                        RootGrid.Opacity = 1;
                        RootShift.Y = 0;
                    }
                };
            }
            RootGrid.Opacity = 0;
            RootShift.Y = OpenSlideDp;
            _openAnim.Start();
        }

        /// <summary>
        /// Animates the window height to <paramref name="targetPx"/> with the
        /// bottom edge pinned (flyouts grow/shrink upward off the taskbar).
        /// Retarget-safe: a call while an animation is running continues from
        /// the last animated height (AppWindow.Size can lag the in-flight
        /// Resize calls, which would make a quick shrink-then-grow look like
        /// a no-op and strand the old animation's target).
        /// No-op while hidden - ShowAtTray sizes instantly instead.
        /// </summary>
        private void AnimateFlyoutHeight(int targetPx)
        {
            if (!_shown || !AppWindow.IsVisible)
            {
                App.Log($"flyout: animate skipped to {targetPx} (shown={_shown} vis={AppWindow.IsVisible})");
                return;
            }

            var current = _animatingSize ? _curH : AppWindow.Size.Height;
            if (Math.Abs(targetPx - current) < 2)
            {
                App.Log($"flyout: animate no-op to {targetPx} (cur {current})");
                return;
            }

            if (_lastWidthPx <= 0)
            {
                _lastWidthPx = current > 0 ? AppWindow.Size.Width : (int)Math.Round(FlyoutWidth * Scale);
            }

            _sizeFrom = current;
            _sizeTo = targetPx;
            _sizeX = AppWindow.Position.X;
            // Pin the bottom edge, but never above/below the monitor's work
            // area minus the taskbar gap (a stale pre-content position must
            // not push the grown window off-screen).
            var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var workBottom = work.Y + work.Height;
            var minBottom = TrayGapPx + targetPx;
            var maxBottom = Math.Max(minBottom, workBottom - TrayGapPx);
            _sizeAnchorBottom = Math.Clamp(AppWindow.Position.Y + current, minBottom, maxBottom);
            App.Log($"flyout: animate {_sizeFrom}->{_sizeTo} anchor={_sizeAnchorBottom}");
            _animStart = DateTime.UtcNow;
            _animatingSize = true;
            if (_sizeAnim is null)
            {
                _sizeAnim = _dispatcher.CreateTimer();
                _sizeAnim.Interval = TimeSpan.FromMilliseconds(16);
                _sizeAnim.IsRepeating = true;
                _sizeAnim.Tick += (_, _) => SizeAnimTick();
            }
            _sizeAnim.Start();
        }

        private void SizeAnimTick()
        {
            var p = Math.Min(1.0, (DateTime.UtcNow - _animStart).TotalMilliseconds / ResizeAnimMs);
            var eased = 1 - Math.Pow(1 - p, 3); // ease-out cubic
            var h = (int)Math.Round(_sizeFrom + (_sizeTo - _sizeFrom) * eased);
            _curH = h;
            AppWindow.Resize(new SizeInt32(_lastWidthPx, h));
            AppWindow.Move(new PointInt32(_sizeX, _sizeAnchorBottom - h));
            if (p >= 1)
            {
                _sizeAnim?.Stop();
                _animatingSize = false;
                App.Log($"flyout: animate done h={h} (target {_sizeTo})");
            }
        }

        /// <summary>Height in physical pixels for the current content, clamped to the monitor.</summary>
        private int MeasureContentHeightPx()
        {
            try
            {
                // Measure UNCONSTRAINED: DesiredSize after a window arrange is
                // capped by the current client rect, which would compound the
                // window smaller on every open (observed as a shrink loop).
                RootGrid.Measure(new Size(FlyoutWidth, double.PositiveInfinity));
                var scale = Scale;
                var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
                return (int)Math.Round(Math.Min(RootGrid.DesiredSize.Height * scale, work.Height - 40 * scale));
            }
            catch (Exception ex)
            {
                App.Log("flyout: measure height failed: " + ex.Message);
                return AppWindow.Size.Height;
            }
        }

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

        /// <summary>Positions the window from the STORED tray-icon anchor.</summary>
        private void PositionAtTray()
        {
            try
            {
                var size = AppWindow.Size;
                int x, y;
                var centerX = (_iconLeft + _iconRight) / 2;
                var centerY = (_iconTop + _iconBottom) / 2;

                if (!_anchorValid)
                {
                    // No anchor yet (first layout before ComputeTrayAnchor):
                    // leave the window where it is; ShowAtTray corrects it.
                    return;
                }

                var gap = TrayGapPx;
                switch (_anchorEdge)
                {
                    case TrayEdge.Top:
                        x = Math.Clamp(centerX - size.Width / 2, 0, short.MaxValue);
                        y = _iconBottom + gap;
                        break;
                    case TrayEdge.Left:
                        x = _iconRight + gap;
                        y = Math.Clamp(centerY - size.Height / 2, 0, short.MaxValue);
                        break;
                    case TrayEdge.Right:
                        x = _iconLeft - gap - size.Width;
                        y = Math.Clamp(centerY - size.Height / 2, 0, short.MaxValue);
                        break;
                    default: // Bottom (the standard taskbar)
                        x = Math.Clamp(centerX - size.Width / 2, 0, short.MaxValue);
                        y = _iconTop - gap - size.Height;
                        break;
                }

                // Clamp into the monitor's work area so nothing lands off-screen.
                var center = new PointInt32(x + size.Width / 2, y + size.Height / 2);
                var work = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Nearest).WorkArea;
                x = Math.Clamp(x, work.X, work.X + work.Width - size.Width);
                y = Math.Clamp(y, work.Y, work.Y + work.Height - size.Height);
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
        /// Batch item 9: the "Run at startup" checkmark renders in the ICON
        /// slot itself (MenuFlyoutItem with an E73E CheckMark icon when on, no
        /// icon at all when off) — the stock ToggleMenuFlyoutItem template
        /// reserved a separate check column leaving stray whitespace.
        /// </summary>
        private void UpdateMenuStates()
        {
            var helperRunning = HelperProcess.IsRunning(out _);
            StartHelperItem.IsEnabled = !helperRunning;
            TerminateHelperItem.IsEnabled = helperRunning;
            var checkedNow = State.RestoreOnBoot;
            if (checkedNow != _lastStartupCheck)
            {
                _lastStartupCheck = checkedNow;
                RunAtStartupItem.Icon = checkedNow
                    ? new FontIcon { Glyph = "\uE73E" } // CheckMark
                    : null;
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
                            var block = BuildBlock(BlockKind.Internal, "Built-in Keyboard", helperRunning);
                            block.Root.Margin = new Thickness(0, 0, 0, 4);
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
        }

        private FrameworkElement BuildProfileSection()
        {
            var section = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 4) };
            section.Children.Add(SectionLabel("\uE9E9", "Profile"));

            var grid = new Grid { ColumnSpacing = 8 };
            for (var i = 0; i < 4; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            var tiles = new (string Name, string Glyph, int Tag)[]
            {
                ("Balanced", "\uE9E9", 3),
                ("Turbo", "\uEC4A", 2),
                ("Battery", "\uE8BE", 1),
                ("Quiet", "\uE708", 0),
            };

            for (var i = 0; i < tiles.Length; i++)
            {
                var (name, glyph, tag) = tiles[i];
                var tile = new ToggleButton
                {
                    Style = (Style)Application.Current.Resources["TileToggleStyle"],
                    Tag = tag,
                    Content = new StackPanel
                    {
                        Spacing = 8,
                        Children =
                        {
                            new FontIcon { Glyph = glyph, FontSize = 20 },
                            new TextBlock { Text = name, FontSize = 12 },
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
            var section = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 4) };
            section.Children.Add(SectionLabel("\uE9CA", "Fan Mode"));

            // 2x2: four pills do not fit the ~304px laptop-tab slot in one row
            // (four columns would be ~70px each, narrower than "Automatic").
            var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            for (var i = 0; i < 2; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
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
                    Style = (Style)Application.Current.Resources["SegmentToggleStyle"],
                    MinWidth = 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Content = label,
                    Tag = mode,
                };
                pill.Click += LaptopFan_Click;
                Grid.SetColumn(pill, i % 2);
                Grid.SetRow(pill, i / 2);
                grid.Children.Add(pill);
                _laptopFanTiles.Add(pill);
            }

            section.Children.Add(grid);

            var sliderRow = new Grid { ColumnSpacing = 10 };
            sliderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            sliderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            sliderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });

            var caption = new TextBlock
            {
                Text = "Fan increment",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["TraySecondaryTextStyle"],
            };

            var slider = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                StepFrequency = 1,
                Value = State.FanOffset,
                VerticalAlignment = VerticalAlignment.Center,
            };
            slider.ValueChanged += LaptopFanOffset_ValueChanged;

            var value = new TextBlock
            {
                Text = $"{State.FanOffset}%",
                FontSize = 12,
                MinWidth = 34,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["TraySecondaryTextStyle"],
            };

            Grid.SetColumn(caption, 0);
            Grid.SetColumn(slider, 1);
            Grid.SetColumn(value, 2);
            sliderRow.Children.Add(caption);
            sliderRow.Children.Add(slider);
            sliderRow.Children.Add(value);
            section.Children.Add(sliderRow);

            _laptopFanOffsetSlider = slider;
            _laptopFanOffsetLabel = value;
            return section;
        }

        private FrameworkElement BuildChargeSection()
        {
            var section = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 4) };
            section.Children.Add(SectionLabel("\uE945", "FlexiCharge"));

            var grid = new Grid { ColumnSpacing = 8 };
            for (var i = 0; i < 3; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            var modes = new (string Label, string Key)[]
            {
                ("Maximum", "maximum"),
                ("Optimal", "recommended"),
                ("Custom", "custom"),
            };

            for (var i = 0; i < modes.Length; i++)
            {
                var (label, mode) = modes[i];
                var pill = new ToggleButton
                {
                    Style = (Style)Application.Current.Resources["SegmentToggleStyle"],
                    MinWidth = 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Content = label,
                    Tag = mode,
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
            var grid = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 4, 0, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });

            var icon = new FontIcon { Glyph = "\uE7F4", FontSize = 14, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center };
            var label = new TextBlock
            {
                Text = "On-screen display",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var toggle = new ToggleSwitch
            {
                OnContent = string.Empty,
                OffContent = string.Empty,
                Margin = new Thickness(0),
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
                IsOn = State.OsdEnabled,
            };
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

        private async void LaptopProfile_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not ToggleButton tile || tile.Tag is not int profile)
            {
                SyncLaptopProfile();
                return;
            }

            int? dgpuAction = null;
            if (profile == 1 && State.DgpuEnabled)
            {
                if (State.DgpuAskBeforeSwitch)
                {
                    var confirmed = await ConfirmLaptopPowerSavingAsync();
                    if (confirmed is null)
                    {
                        SyncLaptopProfile();
                        return;
                    }

                    if (confirmed.Value.DontAsk)
                    {
                        State.DgpuAskBeforeSwitch = false;
                    }
                }

                State.DgpuEnabled = false;
                dgpuAction = 0;
            }
            else if (profile != 1 && !State.DgpuEnabled)
            {
                State.DgpuEnabled = true;
                dgpuAction = 1;
            }

            State.PowerProfile = profile;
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
        /// controls" toggles. The five keyboard controls are shared by both
        /// boards (one switch each in the redesign).
        /// </summary>
        private (bool Brightness, bool Speed, bool Recent, bool Favorite) BlockVisibility() =>
            (State.TrayShowBrightness, State.TrayShowSpeed, State.TrayShowRecent, State.TrayShowFavorite);

        private BlockRefs BuildBlock(BlockKind kind, string title, bool controlsEnabled, bool unified = false)
        {
            var b = new BlockRefs { Kind = kind };
            var host = new StackPanel { Spacing = 8 };
            host.Children.Add(BuildBlockHeader(b, kind, title, controlsEnabled, unified));
            host.Children.Add(BuildControlsCard(b, kind, controlsEnabled, unified));
            b.Root = host;
            RenderChips(b);
            return b;
        }

        /// <summary>
        /// Header row: keyboard icon + name ... sun icon + backlight toggle.
        /// The name row sits with NO card/background of its own — only the
        /// controls below live in the card.
        /// </summary>
        private FrameworkElement BuildBlockHeader(BlockRefs b, BlockKind kind, string title, bool controlsEnabled, bool unified)
        {
            var header = new Grid { ColumnSpacing = 10 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });

            var kbIcon = new FontIcon { Glyph = "\uE765", FontSize = 16 }; // KeyboardStandard
            var name = new TextBlock
            {
                Text = title,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var sun = new FontIcon
            {
                Glyph = "\uE706",
                FontSize = 14,
                Opacity = 0.75,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var toggle = new ToggleSwitch
            {
                OnContent = string.Empty,
                OffContent = string.Empty,
                Margin = new Thickness(0),
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = controlsEnabled,
            };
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

        /// <summary>Controls card: brightness, speed, recent + favorite effects.</summary>
        private FrameworkElement BuildControlsCard(BlockRefs b, BlockKind kind, bool controlsEnabled, bool unified)
        {
            var (showBrightness, showSpeed, showRecent, showFavorite) = BlockVisibility();

            // Card: brightness, speed, recent + favorite effects — ONE card,
            // nothing nested inside it.
            var card = new Border { Style = (Style)Application.Current.Resources["FlyoutCard"] };
            var cardStack = new StackPanel { Spacing = 8 };
            card.Child = cardStack;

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
                cardStack.Children.Add(ClickableIconRow("\uE706", brightness));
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
                        IsEnabled = controlsEnabled,
                    }
                    : new Slider
                    {
                        Minimum = 0.25,
                        Maximum = 4.0,
                        StepFrequency = 0.05,
                        Value = State.Speed,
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
                cardStack.Children.Add(ClickableIconRow("\uEC4A", speed)); // SpeedHigh gauge
            }

            if (showRecent)
            {
                // Batch item 7: U+E81C History (Segoe Fluent Icons list) replaces
                // the old E816 Recent clock glyph.
                cardStack.Children.Add(SectionLabel("\uE81C", "Recent Effects"));

                b.ChipHost = new WrapPanel { HorizontalSpacing = ChipGap, VerticalSpacing = ChipGap };
                cardStack.Children.Add(b.ChipHost);
            }

            if (showFavorite)
            {
                // Favorite Effects: this device's pinned effects, same chip
                // behaviour as Recent; the whole section hides when empty.
                b.FavSection = new StackPanel { Spacing = 8 };
                b.FavSection.Children.Add(SectionLabel("\uE734", "Favorite Effects")); // FavoriteStar
                b.FavChipHost = new WrapPanel { HorizontalSpacing = ChipGap, VerticalSpacing = ChipGap };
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
        private static FrameworkElement ClickableIconRow(string glyph, Slider slider)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var iconButton = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 14 },
                // Transparent (NOT null): a null background disables hit-testing
                // over the whole button face, so clicks in the padding would miss.
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(4),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(iconButton, "Left click: minimum / right click: maximum");
            iconButton.Click += (_, _) => slider.Value = slider.Minimum;
            iconButton.RightTapped += (_, _) => slider.Value = slider.Maximum;

            slider.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(iconButton, 0);
            Grid.SetColumn(slider, 1);
            row.Children.Add(iconButton);
            row.Children.Add(slider);
            return row;
        }

        /// <summary>Section header: icon + bold label, dimensions matching the slider rows.</summary>
        private static StackPanel SectionLabel(string glyph, string text) => new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                new FontIcon { Glyph = glyph, FontSize = 14, Opacity = 0.85 },
                new TextBlock
                {
                    Text = text,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };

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

        private static double MeasureChip(string label)
        {
            // MUST match FlyoutChipStyle's FontSize (13): measuring at 12 made
            // the two-line cap admit more chips than the WrapPanel could fit
            // per line, wrapping a third line (observed 2026-11-28).
            var tb = new TextBlock { Text = label, FontSize = 13 };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return Math.Ceiling(tb.DesiredSize.Width) + 24; // 2x chip horizontal padding
        }

        private Button MakeChip(BlockRefs b, string key, string label, bool selected)
        {
            var chip = new Button
            {
                Content = label,
                Style = (Style)Application.Current.Resources[selected ? "FlyoutChipSelectedStyle" : "FlyoutChipStyle"],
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
            if (_keyboardTab is null)
            {
                return;
            }

            _keyboardTab.DeviceHost.Children.Clear();

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(new ProgressRing { Width = 28, Height = 28, IsActive = true });
            row.Children.Add(new TextBlock
            {
                Text = "Refreshing",
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
            });

            _keyboardTab.DeviceHost.Children.Add(new Border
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
                    App.Log("flyout: dismiss hook installed");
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
                App.Log("flyout: hook alive (first invocation)");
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
