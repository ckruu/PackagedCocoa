using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using Pill = ClevoKbGui.OsdWindow.Pill;

namespace ClevoKbGui
{
    /// <summary>
    /// One OSD surface: a window bound to ONE backdrop material, fixed at
    /// construction. OsdWindow routes each pill to the surface of the
    /// selected material. A material is never switched on a window that has
    /// already been used: on this SDK build that assignment crashed the app
    /// (access violation inside the framework's SystemBackdrop setter, which
    /// dereferenced a null sub-object of the OSD window) once the window had
    /// shown pills and sat parked off-screen for a few minutes. A window's
    /// single, construction-time assignment has never failed.
    ///
    /// A "none" surface never shows its XAML window. The window only renders
    /// the pill into a bitmap, which a transparent host window presents.
    ///
    /// One pill at a time. A rapid second press REPLACES the pill in place
    /// (content swap, resize, re-anchor), never stacks.
    ///
    /// Construction follows the real Windows 11 transient OSD and
    /// FluentFlyout's LockWindow: 8px system corner radius, a 15px clear gap
    /// above the taskbar, a 1px light border with the standard DWM shadow,
    /// a 20px icon with a 14px Medium label, and an accent underline.
    ///
    /// Motion ("Windows 11" style): the pill never fades or scales and is
    /// opaque from its first visible frame. A fresh show keeps the window
    /// parked off-screen while the new content is laid out and committed,
    /// then moves it straight to the rest position (with a subtle 12 px,
    /// 120 ms rise, cubic-bezier 0, 0.46, 0.39, 1) - the stock OSD has no
    /// entrance animation, and the old hidden-behind-the-taskbar arm hold +
    /// 305 ms slide delayed every fresh show by 100-150 ms to first visible
    /// pixel. It holds, then sinks back behind the taskbar (140 ms,
    /// cubic-bezier 0.70, 0.20, 0.85, 0.25) unchanged; the window sits
    /// directly below the taskbar in z-order during the exit. The "Fade"
    /// style is a plain 200 ms alpha fade in and out of the whole window.
    ///
    /// The window hugs its content (the system's 136px minimum track width
    /// is lifted), and grows and shrinks from its anchor: a left anchor
    /// keeps the left edge, a right anchor keeps the right edge, a center
    /// anchor keeps the center point.
    ///
    /// The window is topmost, click-through and never activates: a heads-up
    /// display that must not steal focus or swallow clicks.
    /// </summary>
    internal sealed partial class OsdSurface : Window
    {
        /// <summary>This surface's material: acrylic, mica, micaAlt or none.</summary>
        private readonly string _material;

        /// <summary>
        /// Keeps this surface's SystemBackdrop alive for as long as the
        /// window. The framework does not keep an assigned backdrop alive:
        /// in the 2026-12-06 crash dump the main window's stock MicaBackdrop
        /// (assigned inline, never stored in a field) had been collected.
        /// </summary>
        private Microsoft.UI.Xaml.Media.SystemBackdrop? _systemBackdrop;

        private const double SlideInMs = 120;     // subtle rise from the rest position
        private const double SlideOutMs = 140;    // exit: sink behind the taskbar (unchanged)
        private const double FadeMs = 200;
        private const int HoldMs = 2000;
        private const int IndicatorMs = 200;      // state-change width/opacity sweep
        private const double EdgeMarginDp = 16;   // FluentFlyout GetFinalPosition inset
        private const double BottomGapDp = 15;    // real OSD: pill bottom to taskbar top
        private const double EntranceRiseDp = 12; // fresh show starts fully visible, 12 px low
        private const double IndicatorOnWidth = 64;
        private const double IndicatorOffWidth = 40;

        // Fresh-show content commit: the window stays parked off-screen for
        // 2 compositor frames (the old Arm hold protected the same 1-2 frame
        // WinUI commit latency, but at the cost of showing the window half
        // hidden for ~66 ms first). Bounded so a stalled compositor can never
        // hold the pill back indefinitely.
        private const int ContentFrames = 2;
        private const int ContentMaxMs = 64;

        private static readonly Ease SlideInEase = new(0.0, 0.459, 0.387, 1.0);
        private static readonly Ease SlideOutEase = new(0.70, 0.20, 0.85, 0.25);

        private readonly DispatcherQueue _dispatcher;
        private readonly Border _chrome;          // 1px border stroke, fills the window
        private readonly Grid _root;              // unpadded outer grid (indicator anchor)
        private readonly Grid _content;           // padded content grid
        private readonly StackPanel _row;         // icon + label, the measured unit
        private readonly FontIcon _icon;
        private readonly TextBlock _label;
        private readonly Border _indicator;
        private readonly IntPtr _hwnd;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private static SUBCLASSPROC? s_subclass;

        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hideTimer;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _indTimer;
        private double _indWFrom, _indWTo, _indOFrom, _indOTo;
        private DateTime _indStart;

        // Geometry (screen px) and motion state.
        private string _anchor = "bottom-center";
        private string _animation = "win11";
        private int _w, _h, _x, _yRest, _yEnter, _yHidden;
        private bool _visible;        // a pill is on screen (entering or holding)
        private bool _moving;         // an entrance or exit animation is in flight
        private bool _goingOut;
        private bool _everShown;      // the XAML window has been shown at least once
        private bool _warmed;         // pre-warmed at startup (Warm)
        private double _motionStart, _motionDuration;
        private bool _layered;        // XAML window carries WS_EX_LAYERED (fade style)
        private int _version;         // invalidates in-flight async shows

        public OsdSurface(string material)
        {
            _material = material;
            IsHostMode = material == "none";
            _dispatcher = DispatcherQueue.GetForCurrentThread();

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
                // Must come LAST among presenter calls: property setters
                // re-apply window styles and resurrect the caption.
                presenter.SetBorderAndTitleBar(false, false);
            }
            AppWindow.IsShownInSwitchers = false;

            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            StripWindowChrome(_hwnd);
            SetToolWindow(_hwnd);
            SetHeadsUpStyles(_hwnd); // click-through + never-activate
            // Let the window shrink below the system minimum track width
            // (136px here), so short labels hug their content.
            s_subclass ??= SubclassProc;
            SetWindowSubclass(_hwnd, s_subclass, UIntPtr.Zero, UIntPtr.Zero);
            ApplyCorners(true);
            ApplyShadow(true);

            _icon = new FontIcon
            {
                FontSize = 20,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 246, 240, 240)),
            };
            _label = new TextBlock
            {
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 248, 243, 243)),
            };
            _row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _row.Children.Add(_icon);
            _row.Children.Add(_label);
            _content = new Grid
            {
                Padding = new Thickness(16, 10, 16, 16), // clears the indicator zone
            };
            _content.Children.Add(_row);

            var accent = (Color)Application.Current.Resources["SystemAccentColor"];
            _indicator = new Border
            {
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Width = IndicatorOnWidth,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 7),
                Background = new SolidColorBrush(accent),
            };

            _root = new Grid();
            _root.Children.Add(_content);
            _root.Children.Add(_indicator);

            _chrome = new Border
            {
                Child = _root,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
            };
            Content = _chrome;
            ApplyMaterial();
            // Outside input must never close this window: the surface would
            // be left with its XAML side alive on a dead window. Only the
            // app's own shutdown closes it (CloseForGood).
            AppWindow.Closing += OnAppWindowClosing;
            Closed += (_, _) => DestroyHost();
        }

        private bool _closingForGood;

        private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (!_closingForGood)
            {
                args.Cancel = true;
                App.Log($"osd: close request ignored for the {_material} window");
            }
        }

        internal void CloseForGood()
        {
            _closingForGood = true;
            Close();
        }

        /// <summary>
        /// Shows ONE pill. If a pill is already on screen it is replaced in
        /// place (content swap, resize to the new content, re-anchor, indicator
        /// sweep, timer reset); otherwise the fresh-show path runs: the window
        /// stays parked off-screen while the new content is laid out and
        /// committed (2 compositor frames, bounded), then appears directly at
        /// the rest position (12 px rise over 120 ms) instead of being held
        /// hidden behind the taskbar. Safe to call without awaiting; faults are
        /// logged, never thrown.
        /// </summary>
        public async Task ShowPill(Pill pill, string style, string position, string animation)
        {
            int version = ++_version;
            try
            {
                _anchor = position;
                _animation = animation == "fade" ? "fade" : "win11";
                bool host = IsHostMode;
                SetContent(pill, style);

                if (_visible && !_goingOut)
                {
                    // Replace in place. An entrance that is still in flight
                    // simply continues; only the size and the anchor-relative
                    // x may change.
                    if (host)
                    {
                        var rendered = await GetRenderedPillAsync(pill, style);
                        if (version != _version)
                        {
                            return;
                        }
                        SetHostPixels(rendered.W, rendered.H, rendered.Pixels);
                        FitGeometry(rendered.W, rendered.H);
                        PresentHost(_x, ViewY());
                    }
                    else
                    {
                        FitToContent();
                        MoveView(ViewY());
                    }
                    PlayIndicator(pill.Accent);
                    StartHideTimer();
                    return;
                }

                // Fresh show.
                StopMotion();
                HideView();

                // A fade-in starts invisible; the slide starts 12 px below the
                // rest position, fully visible from the first frame.
                _viewAlpha = _animation == "fade" ? 0 : 1;

                if (host)
                {
                    await EnsureXamlRootAsync();
                    if (version != _version)
                    {
                        return;
                    }
                    PlayIndicator(pill.Accent);
                    var rendered = await GetRenderedPillAsync(pill, style);
                    if (version != _version)
                    {
                        return;
                    }
                    SetHostPixels(rendered.W, rendered.H, rendered.Pixels);
                    FitGeometry(rendered.W, rendered.H);
                    ShowHost();
                    App.Log($"osd: show mode=none size={_w}x{_h} at {_x},{_yRest} start={_yEnter} anim={_animation}");
                }
                else
                {
                    if (_animation == "fade")
                    {
                        EnableWindowFade();
                    }
                    else
                    {
                        DisableWindowFade();
                    }

                    // Lay out / resize while the window is still parked
                    // off-screen, so a resize is invisible.
                    FitToContent();

                    if (!_everShown)
                    {
                        // First show without pre-warm: XamlRoot only comes
                        // alive after AppWindow.Show(), and its RasterizationScale
                        // can trail the move onto the monitor by a frame, so
                        // wait for it instead of reading the stale 1.0.
                        ShowParked();
                        for (var i = 0; i < 8 && _chrome.XamlRoot is null; i++)
                        {
                            await Task.Delay(16);
                            if (version != _version)
                            {
                                return;
                            }
                        }
                        var scale = Scale;
                        var (w, h) = MeasureNatural();
                        if ((w, h) != (_w, _h))
                        {
                            App.Log($"osd: fit corrected {_w}x{_h} -> {w}x{h} (scale {scale:F2})");
                            FitToContent();
                        }
                    }

                    // Wait for the new content to reach the compositor while
                    // the window is still off-screen: a WinUI window commits
                    // new content 1-2 frames after it changes, and showing the
                    // old pill for even one frame is what the old arm hold
                    // protected against. Bounded so a stalled compositor can
                    // never hold the pill back indefinitely.
                    var waited = _clock.Elapsed.TotalMilliseconds;
                    if (!await WaitForContentAsync(version, ContentFrames, ContentMaxMs))
                    {
                        return;
                    }
                    var waitMs = _clock.Elapsed.TotalMilliseconds - waited;

                    ShowXamlWindow();
                    App.Log($"osd: show vis={AppWindow.IsVisible} mode={_material} size={AppWindow.Size.Width}x{AppWindow.Size.Height} at {_x},{_yRest} start={_yEnter} anim={_animation} scale={Scale:F2} wait={waitMs:0}ms");
                }

                _visible = true;
                BeginMotion(goingOut: false);
                StartHideTimer();
            }
            catch (Exception ex)
            {
                App.Log("osd: show FAILED: " + ex);
            }
        }

        /// <summary>
        /// Startup pre-warm: creates the window at the park point, lets its
        /// backdrop attach and measures a sample pill, then leaves the window
        /// parked off-screen. Removes the 150-460 ms first-pill outlier (window
        /// creation + acrylic attach + first layout). Bails out if a real pill
        /// starts showing while the warm-up is still waiting.
        /// </summary>
        internal async Task Warm(string style, string position, string animation)
        {
            if (_warmed || _visible || _closingForGood)
            {
                return;
            }
            _warmed = true;
            int version = _version;
            var sw = Stopwatch.StartNew();
            try
            {
                _anchor = position;
                _animation = animation == "fade" ? "fade" : "win11";
                SetContent(WarmPill, style);

                if (IsHostMode)
                {
                    await EnsureXamlRootAsync();
                    if (version != _version || _visible)
                    {
                        return;
                    }
                    EnsureHost();
                    PlayIndicator(WarmPill.Accent);
                    var rendered = await GetRenderedPillAsync(WarmPill, style);
                    if (version != _version || _visible)
                    {
                        return;
                    }
                    SetHostPixels(rendered.W, rendered.H, rendered.Pixels);
                    FitGeometry(rendered.W, rendered.H);
                    HideHost();
                }
                else
                {
                    FitToContent();
                    ShowParked();
                    for (var i = 0; i < 16 && _chrome.XamlRoot is null; i++)
                    {
                        await Task.Delay(16);
                        if (version != _version || _visible)
                        {
                            return;
                        }
                    }
                    // Give the system backdrop time to attach and the first
                    // layout pass time to settle before measuring.
                    await Task.Delay(120);
                    if (version != _version || _visible)
                    {
                        return;
                    }
                    await WaitFramesAsync(2, 200);
                    if (version != _version || _visible)
                    {
                        return;
                    }
                    var (w, h) = MeasureNatural();
                    if ((w, h) != (_w, _h))
                    {
                        FitToContent();
                    }
                    HideView();
                }

                App.Log($"osd: warmed {_material} in {sw.ElapsedMilliseconds} ms (size {_w}x{_h} at {_x},{_yRest}, scale {Scale:F2})");
            }
            catch (Exception ex)
            {
                App.Log("osd: warm FAILED: " + ex);
                try
                {
                    if (version == _version && !_visible)
                    {
                        HideView();
                    }
                }
                catch
                {
                    // Best effort only.
                }
            }
        }

        private static readonly Pill WarmPill = new("preview_on", "\uEC4A", "Fan Maximum", "Fan Max", true);

        /// <summary>
        /// Takes a pill off this surface at once, with no exit motion. Used
        /// when the next pill belongs to another surface (the material
        /// setting changed between pills).
        /// </summary>
        internal void DismissNow()
        {
            _version++;
            _hideTimer?.Stop();
            _indTimer?.Stop();
            StopMotion();
            HideView();
        }

        private void SetContent(Pill pill, string style)
        {
            bool icon = !string.IsNullOrEmpty(pill.Icon);
            _icon.Visibility = icon ? Visibility.Visible : Visibility.Collapsed;
            if (icon)
            {
                _icon.Glyph = pill.Icon;
            }
            _label.Text = style == "compact" ? pill.CompactLabel : pill.FullLabel;

            bool indicator = pill.Accent.HasValue;
            _indicator.Visibility = indicator ? Visibility.Visible : Visibility.Collapsed;
            // Without the underline the extra bottom padding would be dead space.
            _content.Padding = indicator
                ? new Thickness(16, 10, 16, 16)
                : new Thickness(16, 10, 16, 10);
        }

        // ---------------------------------------------------------------- surface

        /// <summary>
        /// Acrylic, Mica and Mica Alt are the real system materials, driven
        /// with IsInputActive FORCED true: this window never activates, and
        /// the stock backdrop facades render their inactive flat tint (and,
        /// for Mica, the fallback color) on such a window. None removes the
        /// material entirely and shows the content through a transparent
        /// host window (see OsdSurface.LayeredHost.cs).
        ///
        /// Called exactly once, from the constructor. This is the window's
        /// only SystemBackdrop assignment (see the class comment).
        /// </summary>
        private void ApplyMaterial()
        {
            bool none = IsHostMode;

            _chrome.BorderThickness = none ? new Thickness(0) : new Thickness(1);
            _chrome.BorderBrush = none ? null : new SolidColorBrush(Color.FromArgb(0x22, 255, 255, 255));
            _chrome.Background = none ? new SolidColorBrush(Colors.Transparent) : null;
            ApplyCorners(!none);
            ApplyShadow(!none);

            if (none)
            {
                SystemBackdrop = null;
                _root.Background = new SolidColorBrush(Colors.Transparent);
                return;
            }

            // Identity tint laid over this surface's material.
            _root.Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(0x50, 46, 24, 31), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(0x50, 27, 15, 19), Offset = 1 },
                },
            };
            _systemBackdrop = _material switch
            {
                "mica" => new ForcedActiveMicaBackdrop(Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base),
                "micaAlt" => new ForcedActiveMicaBackdrop(Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt),
                _ => new ForcedActiveAcrylicBackdrop(),
            };
            SystemBackdrop = _systemBackdrop;
        }

        /// <summary>
        /// Base class for the forced-active materials. Each controller is
        /// created once and stays referenced for the window's lifetime, and
        /// it releases its targets when disconnected: a controller that is
        /// released while its brush is still in the window's visual tree
        /// crashes the process in the composition effects module.
        /// </summary>
        private abstract class ForcedActiveBackdrop : SystemBackdrop
        {
            protected abstract Microsoft.UI.Composition.SystemBackdrops.ISystemBackdropControllerWithTargets Create();
            private Microsoft.UI.Composition.SystemBackdrops.ISystemBackdropControllerWithTargets? _controller;

            protected override void OnTargetConnected(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
            {
                try
                {
                    var controller = _controller ??= Create();
                    controller.RemoveAllSystemBackdropTargets();
                    controller.AddSystemBackdropTarget(connectedTarget);
                    controller.SetSystemBackdropConfiguration(new Microsoft.UI.Composition.SystemBackdrops.SystemBackdropConfiguration
                    {
                        IsInputActive = true,
                        Theme = Microsoft.UI.Composition.SystemBackdrops.SystemBackdropTheme.Dark,
                    });
                    App.Log($"osd: {GetType().Name} attached (state {controller.State})");
                }
                catch (Exception ex)
                {
                    App.Log($"osd: {GetType().Name} FAILED: {ex.Message}");
                }
            }

            protected override void OnTargetDisconnected(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop disconnectedTarget)
            {
                try
                {
                    _controller?.RemoveAllSystemBackdropTargets();
                }
                catch (Exception ex)
                {
                    App.Log($"osd: {GetType().Name} disconnect FAILED: {ex.Message}");
                }
            }
        }

        /// <summary>DesktopAcrylicController with full active blur on a window that never takes focus.</summary>
        private sealed class ForcedActiveAcrylicBackdrop : ForcedActiveBackdrop
        {
            protected override Microsoft.UI.Composition.SystemBackdrops.ISystemBackdropControllerWithTargets Create() =>
                new Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController
                {
                    Kind = Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicKind.Base,
                    // Warm maroon identity tint, dialed for the real OSD's
                    // clear blur-through (wallpaper shapes must read).
                    TintColor = Color.FromArgb(255, 46, 24, 31),
                    TintOpacity = 0.40f,
                    LuminosityOpacity = 0.75f,
                    FallbackColor = Color.FromArgb(255, 30, 17, 22),
                };
        }

        /// <summary>
        /// MicaController (Base = Mica, BaseAlt = Mica Alt). The dark tint is
        /// explicit: a forced-active Mica controller left untinted renders
        /// its light variant on this SDK build even with Theme = Dark.
        /// </summary>
        private sealed class ForcedActiveMicaBackdrop : ForcedActiveBackdrop
        {
            private readonly Microsoft.UI.Composition.SystemBackdrops.MicaKind _kind;
            public ForcedActiveMicaBackdrop(Microsoft.UI.Composition.SystemBackdrops.MicaKind kind) { _kind = kind; }

            protected override Microsoft.UI.Composition.SystemBackdrops.ISystemBackdropControllerWithTargets Create() =>
                new Microsoft.UI.Composition.SystemBackdrops.MicaController
                {
                    Kind = _kind,
                    TintColor = Color.FromArgb(255, 32, 32, 32),
                    TintOpacity = 0.15f,
                    FallbackColor = Color.FromArgb(255, 30, 17, 22),
                };
        }

        // ---------------------------------------------------------------- layout

        /// <summary>
        /// DIP -> physical px for the pill: the live XamlRoot scale, falling back
        /// to the window's monitor DPI while the root is not attached yet (the
        /// first show measures before AppWindow.Show()). The old 1.0 fallback
        /// rendered the first pill at 57% size on a 175% display.
        /// </summary>
        private double Scale
        {
            get
            {
                var s = _chrome.XamlRoot?.RasterizationScale ?? 0;
                if (s > 0)
                {
                    return s;
                }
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
        }

        /// <summary>Natural pill size in screen px, measured from the icon + label row.</summary>
        private (int W, int H) MeasureNatural()
        {
            var scale = Scale;
            _sizeTolerance = Math.Max(1, (int)Math.Round(SizeToleranceDp * scale));
            _row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var d = _row.DesiredSize;
            var pad = _content.Padding;
            var border = _chrome.BorderThickness;
            double w = (d.Width + pad.Left + pad.Right + border.Left + border.Right) * scale;
            double h = (d.Height + pad.Top + pad.Bottom + border.Top + border.Bottom) * scale;
            return ((int)Math.Ceiling(w), (int)Math.Ceiling(h));
        }

        /// <summary>
        /// Labels that differ by a pixel or two ("Caps Lock On" / "Off" are
        /// one pixel apart) keep the window they have: the pill's padding
        /// hides the difference, and a resize is the most expensive step of
        /// an in-place update.
        /// </summary>
        private const double SizeToleranceDp = 2;
        private int _sizeTolerance = 2;

        private void FitToContent()
        {
            var (w, h) = MeasureNatural();
            int oldW = _w, oldH = _h;
            if (oldW > 0 && oldH > 0 && h == oldH && Math.Abs(w - oldW) <= _sizeTolerance)
            {
                w = oldW;
            }
            FitGeometry(w, h);
            if (_w != oldW || _h != oldH)
            {
                AppWindow.Resize(new SizeInt32(_w, _h));
            }
        }

        /// <summary>Anchor-aware geometry: x from the anchor rule, rest y, and the hidden start y.</summary>
        private void FitGeometry(int w, int h)
        {
            _w = Math.Max(1, w);
            _h = Math.Max(1, h);
            var work = DisplayArea.Primary.WorkArea;
            var scale = Scale;
            var margin = (int)Math.Round(EdgeMarginDp * scale);
            var bottomGap = (int)Math.Round(BottomGapDp * scale);
            bool top = _anchor.StartsWith("top", StringComparison.Ordinal);

            _x = _anchor switch
            {
                "bottom-left" or "top-left" => work.X + margin,
                "bottom-right" or "top-right" => work.X + work.Width - margin - _w,
                _ => work.X + (work.Width - _w) / 2, // *-center
            };
            _yRest = top
                ? work.Y + margin
                : work.Y + work.Height - bottomGap - _h;
            // Entrance starts 12 px low, fully visible above the taskbar
            // (never hidden); the exit still sinks all the way behind the
            // taskbar (top anchors: off the top edge).
            var rise = (int)Math.Round(EntranceRiseDp * scale);
            _yEnter = _yRest + rise;
            _yHidden = top ? work.Y - _h : work.Y + work.Height;

            _x = Math.Clamp(_x, work.X, work.X + Math.Max(0, work.Width - _w));
            _yRest = Math.Clamp(_yRest, work.Y, work.Y + Math.Max(0, work.Height - _h));
            _yEnter = Math.Clamp(_yEnter, work.Y, work.Y + Math.Max(0, work.Height - _h));
        }

        // ---------------------------------------------------------------- motion

        /// <summary>Where the top edge is right now, for re-anchoring mid-flight.</summary>
        private int CurrentY()
        {
            if (_animation != "win11" || !_moving)
            {
                return _yRest;
            }
            double p = MotionProgress();
            double eased = _goingOut ? SlideOutEase[p] : SlideInEase[p];
            return (int)Math.Round(_goingOut
                ? _yRest + (_yHidden - _yRest) * eased
                : _yEnter + (_yRest - _yEnter) * eased);
        }

        /// <summary>
        /// Where an in-place update leaves the view. While an entrance is in
        /// flight that is the animated position; once the entrance is over it
        /// is the rest position. An update must never send a pill that is on
        /// screen back to the start: CurrentY alone reports the start point
        /// whenever nothing is moving, which hid the Windows 11 style pill for
        /// the rest of a burst of key presses (the first update after the
        /// entrance finished tucked it back behind the taskbar).
        /// </summary>
        private int ViewY() => _moving ? CurrentY() : _yRest;

        private double MotionProgress() =>
            Math.Clamp((_clock.Elapsed.TotalMilliseconds - _motionStart) / _motionDuration, 0, 1);

        /// <summary>
        /// Test seam for the OSD harness only: when greater than 1, the
        /// surface reacts to every n-th frame callback, which simulates a
        /// loaded compositor. Always 1 in the app.
        /// </summary>
        internal static int RenderingTickStride = 1;
        private int _frame;

        private void BeginMotion(bool goingOut)
        {
            _goingOut = goingOut;
            _motionStart = _clock.Elapsed.TotalMilliseconds;
            _motionDuration = _animation == "win11"
                ? (goingOut ? SlideOutMs : SlideInMs)
                : FadeMs;
            _moving = true;
            CompositionTarget.Rendering -= OnRendering;
            CompositionTarget.Rendering += OnRendering;
        }

        private void StopMotion()
        {
            _moving = false;
            CompositionTarget.Rendering -= OnRendering;
        }

        private void OnRendering(object? sender, object e)
        {
            if (!_moving)
            {
                return;
            }

            if (RenderingTickStride > 1 && (++_frame % RenderingTickStride) != 0)
            {
                return;
            }

            double p = MotionProgress();
            if (_animation == "win11")
            {
                MoveView(CurrentY());
            }
            else
            {
                _viewAlpha = _goingOut ? 1 - p : p;
                ApplyViewAlpha();
            }

            if (p >= 1)
            {
                StopMotion();
                if (_goingOut)
                {
                    HideView();
                }
            }
        }

        /// <summary>
        /// Waits for the new content to reach the compositor (a few
        /// CompositionTarget.Rendering ticks, bounded) while the window is
        /// still parked off-screen. Returns false when a newer show replaced
        /// this one in the meantime.
        /// </summary>
        private async Task<bool> WaitForContentAsync(int version, int ticks, int timeoutMs)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int seen = 0;
            void OnTick(object? sender, object e)
            {
                if (++seen >= ticks)
                {
                    CompositionTarget.Rendering -= OnTick;
                    tcs.TrySetResult(true);
                }
            }

            CompositionTarget.Rendering += OnTick;
            using var cts = new CancellationTokenSource();
            var delay = Task.Delay(timeoutMs, cts.Token);
            var winner = await Task.WhenAny(tcs.Task, delay);
            cts.Cancel();
            if (winner != tcs.Task)
            {
                CompositionTarget.Rendering -= OnTick;
            }
            return version == _version;
        }

        private static async Task WaitFramesAsync(int ticks, int timeoutMs)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int seen = 0;
            void OnTick(object? sender, object e)
            {
                if (++seen >= ticks)
                {
                    CompositionTarget.Rendering -= OnTick;
                    tcs.TrySetResult(true);
                }
            }

            CompositionTarget.Rendering += OnTick;
            using var cts = new CancellationTokenSource();
            var delay = Task.Delay(timeoutMs, cts.Token);
            var winner = await Task.WhenAny(tcs.Task, delay);
            cts.Cancel();
            if (winner != tcs.Task)
            {
                CompositionTarget.Rendering -= OnTick;
            }
        }

        /// <summary>Moves whichever view is on screen (XAML window or transparent host).</summary>
        private void MoveView(int y)
        {
            if (IsHostMode)
            {
                PresentHost(_x, y);
            }
            else
            {
                SetWindowPos(_hwnd, IntPtr.Zero, _x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        private double _viewAlpha = 1;

        private void ApplyViewAlpha()
        {
            if (IsHostMode)
            {
                PresentHost(_x, _yRest);
            }
            else if (_layered)
            {
                SetLayeredWindowAttributes(_hwnd, 0, (byte)Math.Round(255 * _viewAlpha), LWA_ALPHA);
            }
        }

        /// <summary>
        /// Brings the XAML window on screen at the entrance position (12 px
        /// below rest, fully visible) or the rest position for a fade, directly
        /// below the taskbar in the topmost band, without activating. Between
        /// pills the window stays alive far off-screen (see HideView): a window
        /// that is hidden and shown again keeps its stale last frame on screen
        /// for about 100 ms, long enough for the previous pill to show first.
        /// </summary>
        private void ShowXamlWindow()
        {
            if (!_everShown)
            {
                ShowParked();
            }
            int y = _animation == "win11" ? _yEnter : _yRest;
            var taskbar = FindWindowW("Shell_TrayWnd", null);
            if (taskbar != IntPtr.Zero)
            {
                SetWindowPos(_hwnd, taskbar, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            SetWindowPos(_hwnd, IntPtr.Zero, _x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            if (_animation == "fade")
            {
                SetLayeredWindowAttributes(_hwnd, 0, 0, LWA_ALPHA);
            }
        }

        /// <summary>
        /// Shows the XAML window far off-screen (visible, so its content keeps
        /// rendering and the first frame does not carry a stale surface). Used
        /// by the first show before the XamlRoot wait and by the startup
        /// warm-up.
        /// </summary>
        private void ShowParked()
        {
            var (parkX, parkY) = ParkPoint();
            SetWindowPos(_hwnd, HWND_TOPMOST, parkX, parkY, Math.Max(1, _w), Math.Max(1, _h),
                SWP_NOACTIVATE | (_everShown ? 0 : SWP_SHOWWINDOW));
            if (!AppWindow.IsVisible)
            {
                AppWindow.Show();
            }
            _everShown = true;
        }

        /// <summary>
        /// A point no monitor covers: the window stays visible there (so its
        /// content keeps rendering) without ever being seen. The virtual
        /// screen origin comes from Win32; enumerating DisplayArea.FindAll()
        /// throws on this SDK build.
        /// </summary>
        private static (int X, int Y) ParkPoint() =>
            (GetSystemMetrics(SM_XVIRTUALSCREEN) - 4000, GetSystemMetrics(SM_YVIRTUALSCREEN) - 4000);

        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        /// <summary>
        /// A "none" surface never presents its XAML window, but measuring
        /// needs a live XamlRoot for the monitor's scale. The window is
        /// shown once, parked off-screen, and stays there for good.
        /// </summary>
        private async Task EnsureXamlRootAsync()
        {
            if (_everShown)
            {
                return;
            }
            var (parkX, parkY) = ParkPoint();
            SetWindowPos(_hwnd, HWND_TOPMOST, parkX, parkY, Math.Max(1, _w), Math.Max(1, _h), SWP_NOACTIVATE | SWP_SHOWWINDOW);
            if (!AppWindow.IsVisible)
            {
                AppWindow.Show();
            }
            _everShown = true;
            await Task.Delay(RenderSettleMs);
            App.Log($"osd: render-only window parked (scale {Scale:F2})");
        }

        /// <summary>Parks whichever view is on screen; the XAML window is never hidden between pills.</summary>
        private void HideView()
        {
            _visible = false;
            if (IsHostMode)
            {
                HideHost();
                return;
            }
            var (parkX, parkY) = ParkPoint();
            SetWindowPos(_hwnd, IntPtr.Zero, parkX, parkY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            if (_layered)
            {
                SetLayeredWindowAttributes(_hwnd, 0, 255, LWA_ALPHA);
                DisableWindowFade();
            }
        }

        /// <summary>Whole-window fade: constant alpha on a layered window (backdrop included).</summary>
        private void EnableWindowFade()
        {
            if (_layered)
            {
                return;
            }
            SetStyleBits(_hwnd, GWL_EXSTYLE, WS_EX_LAYERED, true);
            _layered = true;
            ApplyCorners(!IsHostMode); // style rewrites reset the corner preference
        }

        private void DisableWindowFade()
        {
            if (!_layered)
            {
                return;
            }
            SetStyleBits(_hwnd, GWL_EXSTYLE, WS_EX_LAYERED, false);
            _layered = false;
            ApplyCorners(!IsHostMode);
        }

        /// <summary>
        /// The accent underline sweep: width and opacity glide to the state
        /// target with a QuadraticEase (FluentFlyout's indicator treatment).
        /// The transparent host renders once per pill, so there the target
        /// state is applied directly.
        /// </summary>
        private void PlayIndicator(bool? accent)
        {
            if (!accent.HasValue)
            {
                return;
            }
            _indWTo = accent.Value ? IndicatorOnWidth : IndicatorOffWidth;
            _indOTo = accent.Value ? 1.0 : 0.2;
            if (IsHostMode)
            {
                _indicator.Width = _indWTo;
                _indicator.Opacity = _indOTo;
                return;
            }
            _indWFrom = _indicator.ActualWidth is > 0 ? _indicator.ActualWidth : IndicatorOffWidth;
            _indOFrom = _indicator.Opacity;
            _indStart = DateTime.UtcNow;
            _indTimer ??= CreateIndicatorTimer();
            _indTimer.Stop();
            _indTimer.Start();
        }

        private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateIndicatorTimer()
        {
            var t = _dispatcher.CreateTimer();
            t.Interval = TimeSpan.FromMilliseconds(16);
            t.IsRepeating = true;
            t.Tick += (_, _) =>
            {
                var p = Math.Min(1.0, (DateTime.UtcNow - _indStart).TotalMilliseconds / IndicatorMs);
                var eased = 1 - Math.Pow(1 - p, 2); // QuadraticEase EaseOut
                _indicator.Width = _indWFrom + (_indWTo - _indWFrom) * eased;
                _indicator.Opacity = _indOFrom + (_indOTo - _indOFrom) * eased;
                if (p >= 1)
                {
                    _indTimer?.Stop();
                    _indicator.Width = _indWTo;
                    _indicator.Opacity = _indOTo;
                }
            };
            return t;
        }

        private void StartHideTimer()
        {
            _hideTimer ??= CreateHideTimer();
            _hideTimer.Stop();
            _hideTimer.Interval = TimeSpan.FromMilliseconds(HoldMs);
            _hideTimer.Start();
        }

        private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateHideTimer()
        {
            var t = _dispatcher.CreateTimer();
            t.IsRepeating = false;
            t.Tick += (_, _) =>
            {
                if (!_visible)
                {
                    return;
                }
                if (_moving)
                {
                    // Still entering (a replacement reset the timer): let the
                    // entrance finish, then hide.
                    _hideTimer.Interval = TimeSpan.FromMilliseconds(100);
                    _hideTimer.Start();
                    return;
                }
                BeginMotion(goingOut: true);
            };
            return t;
        }

        /// <summary>Monotone cubic-bezier easing with a 101-entry lookup.</summary>
        private sealed class Ease
        {
            private readonly double[] _xs = new double[101];
            private readonly double[] _ys = new double[101];

            public Ease(double x1, double y1, double x2, double y2)
            {
                for (int i = 0; i <= 100; i++)
                {
                    double t = i / 100.0, u = 1 - t;
                    _xs[i] = 3 * x1 * u * t * t + 3 * x2 * u * u * t + t * t * t;
                    _ys[i] = 3 * y1 * u * t * t + 3 * y2 * u * u * t + t * t * t;
                }
            }

            public double this[double p]
            {
                get
                {
                    p = Math.Clamp(p, 0, 1);
                    int lo = 0, hi = 100;
                    while (hi - lo > 1)
                    {
                        int mid = (lo + hi) / 2;
                        if (_xs[mid] < p) lo = mid; else hi = mid;
                    }
                    double span = _xs[hi] - _xs[lo];
                    double f = span <= 1e-9 ? 0 : (p - _xs[lo]) / span;
                    return _ys[lo] + (_ys[hi] - _ys[lo]) * f;
                }
            }
        }

        // ---------------------------------------------------------------- interop

        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const long WS_CAPTION = 0x00C00000;
        private const long WS_THICKFRAME = 0x00040000;
        private const long WS_EX_TOOLWINDOW = 0x00000080;
        private const long WS_EX_TRANSPARENT = 0x00000020;
        private const long WS_EX_LAYERED = 0x00080000;
        private const long WS_EX_NOACTIVATE = 0x08000000;
        private const uint LWA_ALPHA = 0x00000002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_DONOTROUND = 1;
        private const int DWMWCP_ROUND = 2;

        private static void SetStyleBits(IntPtr hwnd, int index, long bits, bool on)
        {
            long style = GetWindowLongPtrW(hwnd, index).ToInt64();
            long want = on ? style | bits : style & ~bits;
            if (want != style)
            {
                SetWindowLongPtrW(hwnd, index, new IntPtr(want));
            }
        }

        private static void StripWindowChrome(IntPtr hwnd) =>
            SetStyleBits(hwnd, GWL_STYLE, WS_CAPTION | WS_THICKFRAME, false);

        private static void SetToolWindow(IntPtr hwnd) =>
            SetStyleBits(hwnd, GWL_EXSTYLE, WS_EX_TOOLWINDOW, true);

        /// <summary>
        /// OSD-only ex-style: WS_EX_NOACTIVATE (never takes focus when shown
        /// or clicked) + WS_EX_TRANSPARENT (fully click-through, the pill is
        /// a passive display and mouse events must reach the app underneath).
        /// </summary>
        private static void SetHeadsUpStyles(IntPtr hwnd) =>
            SetStyleBits(hwnd, GWL_EXSTYLE, WS_EX_NOACTIVATE | WS_EX_TRANSPARENT, true);

        /// <summary>System rounded corners (8px). Applied last: style rewrites reset the preference.</summary>
        private void ApplyCorners(bool round)
        {
            int preference = round ? DWMWCP_ROUND : DWMWCP_DONOTROUND;
            DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
        }

        /// <summary>
        /// A frameless window loses the standard drop shadow; a sliver of
        /// extended frame brings it back (tray-flyout pattern). Removed for
        /// the transparent host mode, where it would outline an invisible box.
        /// </summary>
        private void ApplyShadow(bool on)
        {
            var margins = on ? new MARGINS { Top = 1, Bottom = 1 } : new MARGINS();
            DwmExtendFrameIntoClientArea(_hwnd, ref margins);
        }

        private delegate IntPtr SUBCLASSPROC(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr refData);

        /// <summary>
        /// WM_GETMINMAXINFO: the default minimum track size clamps windows to
        /// 136px wide here, which would stop short labels from hugging.
        /// </summary>
        private static IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr refData)
        {
            const uint WM_GETMINMAXINFO = 0x0024;
            if (msg == WM_GETMINMAXINFO)
            {
                var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                info.MinTrackX = 1;
                info.MinTrackY = 1;
                Marshal.StructureToPtr(info, lParam, false);
                return IntPtr.Zero;
            }
            return DefSubclassProc(hWnd, msg, wParam, lParam);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT Reserved, MaxSize, MaxPosition;
            public int MinTrackX, MinTrackY, MaxTrackX, MaxTrackY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS { public int Left, Right, Top, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize, style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth, biHeight;
            public ushort biPlanes, biBitCount;
            public uint biCompression, biSizeImage;
            public int biXPelsPerMeter, biYPelsPerMeter;
            public uint biClrUsed, biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

        [DllImport("comctl32.dll")]
        private static extern bool SetWindowSubclass(IntPtr hWnd, SUBCLASSPROC pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hWnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr ho);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string? lpModuleName);
    }
}
