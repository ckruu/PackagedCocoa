using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace ClevoKbGui
{
    /// <summary>
    /// Native hotkey OSD: stacked pill cards (icon + label + accent underline)
    /// replacing / mirroring the stock Control Center overlay. Built to the
    /// user's mockups: full labels ("Backlight High") or compact ("Backlight"),
    /// six anchored positions (bottom/top x left/center/right) against the
    /// work area, and an acrylic or solid-dark backdrop.
    ///
    /// The window is borderless, topmost, click-through and never activates
    /// (WS_EX_NOACTIVATE | WS_EX_TRANSPARENT): it is a heads-up display, it
    /// must not steal focus from whatever the user is doing or swallow clicks.
    /// </summary>
    public sealed class OsdWindow : Window
    {
        public sealed record Pill(string Key, string Icon, string FullLabel, string CompactLabel, bool Accent);

        private const int VisibleMs = 1400;
        private const int FadeMs = 150;
        private const double EdgeMarginDp = 16;   // screen-edge inset for the anchor
        private const double BottomGapDp = 14;    // extra gap above the taskbar edge
        private const double PillGapDp = 10;

        private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
        private readonly Border _rootBorder;
        private readonly StackPanel _stack;
        private readonly IntPtr _hwnd;
        private Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop? _acrylic;

        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hideTimer;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _fadeTimer;
        private DateTime _fadeStart;
        private bool _fadingOut;
        private bool _shown;
        private string _backdrop = "acrylic";

        public OsdWindow()
        {
            _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
                // Must come LAST: presenter property setters re-apply window
                // styles and resurrect the caption (flyout lesson).
                presenter.SetBorderAndTitleBar(false, false);
            }
            AppWindow.IsShownInSwitchers = false;

            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            EnableRoundCorners(_hwnd);
            StripWindowChrome(_hwnd);
            SetToolWindow(_hwnd);
            SetHeadsUpStyles(_hwnd); // click-through + never-activate

            _stack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Spacing = PillGapDp,
            };

            _rootBorder = new Border
            {
                Child = _stack,
                Padding = new Thickness(0),
            };
            Content = _rootBorder;
            ApplyBackdrop(_backdrop);
        }

        /// <summary>
        /// Shows a pill stack. Re-renders, re-sizes, re-anchors and restarts the
        /// auto-hide timer, so rapid presses simply swap the content in place.
        /// </summary>
        public void ShowPills(IReadOnlyList<Pill> pills, string style, string backdrop, string position)
        {
            if (pills.Count == 0)
            {
                return;
            }

            ApplyBackdrop(backdrop);
            _stack.Children.Clear();
            var compact = style == "compact";
            var width = compact ? 214.0 : 296.0;
            foreach (var pill in pills)
            {
                _stack.Children.Add(BuildPill(pill, compact ? pill.CompactLabel : pill.FullLabel, width));
            }

            // Size and position BEFORE show so the window paints in its final
            // place; one correction pass with the live scale afterwards (the
            // first-ever show measures without a XamlRoot scale - flyout lesson).
            FitToContent();
            PositionAtAnchor(position);
            // Always Show (idempotent). Gating on a _shown flag stranded the
            // window hidden forever when the first Show silently failed
            // (observed: correct 296x106 rect at the bottom-center anchor,
            // WS_VISIBLE never set, every later preview skipped Show).
            AppWindow.Show();
            _shown = true;
            App.Log($"osd: show vis={AppWindow.IsVisible} size={AppWindow.Size.Width}x{AppWindow.Size.Height}");

            FitToContent();
            PositionAtAnchor(position);
            PlayFadeIn();
            StartHideTimer();
        }

        // ---------------------------------------------------------------- pills

        private FrameworkElement BuildPill(Pill pill, string label, double width)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(new FontIcon
            {
                Glyph = pill.Icon,
                FontSize = 20,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 240, 232, 232)),
            });
            row.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 239, 239)),
            });

            // Accent underline: lit when the state is "on"/active, dim when off
            // (mockup: Scroll Lock on/off pills differ only in this bar).
            var accent = (Color)Application.Current.Resources["SystemAccentColor"];
            var underline = new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Width = 132,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = new SolidColorBrush(pill.Accent
                    ? accent
                    : Color.FromArgb(255, 62, 48, 53)),
            };

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(row, 0);
            Grid.SetRow(underline, 1);
            grid.Children.Add(row);
            grid.Children.Add(underline);

            return new Border
            {
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(20, 13, 20, 11),
                Width = width,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = PillBrush(),
                Child = grid,
            };
        }

        /// <summary>The mockup's dark maroon vertical gradient.</summary>
        private static Brush PillBrush() => new LinearGradientBrush
        {
            StartPoint = new global::Windows.Foundation.Point(0, 0),
            EndPoint = new global::Windows.Foundation.Point(0, 1),
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(255, 47, 24, 31), Offset = 0 },
                new GradientStop { Color = Color.FromArgb(255, 30, 17, 22), Offset = 1 },
            },
        };

        private void ApplyBackdrop(string backdrop)
        {
            if (_backdrop == backdrop && (_acrylic is not null || _rootBorder.Background is not null))
            {
                return;
            }

            _backdrop = backdrop;
            if (backdrop == "acrylic")
            {
                _rootBorder.Background = null;
                _acrylic ??= new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
                SystemBackdrop = _acrylic;
            }
            else
            {
                SystemBackdrop = null;
                // No backdrop: the window composites over black, so this must
                // be a fully opaque dark fill to read as "solid dark".
                _rootBorder.Background = new SolidColorBrush(Color.FromArgb(255, 24, 17, 20));
            }
        }

        // ---------------------------------------------------------------- layout

        private void FitToContent()
        {
            try
            {
                var scale = _rootBorder.XamlRoot?.RasterizationScale ?? 1.0;
                _rootBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var w = (int)Math.Ceiling(_rootBorder.DesiredSize.Width * scale);
                var h = (int)Math.Ceiling(_rootBorder.DesiredSize.Height * scale);
                if (w > 0 && h > 0)
                {
                    AppWindow.Resize(new SizeInt32(w, h));
                }
            }
            catch
            {
                // Measure before first layout can fail on some SDK builds;
                // the post-show correction pass fixes the size.
            }
        }

        /// <summary>
        /// Anchors the window inside the primary monitor's work area (taskbar
        /// excluded by Windows, so "bottom" sits right above it).
        /// </summary>
        private void PositionAtAnchor(string position)
        {
            try
            {
                var scale = _rootBorder.XamlRoot?.RasterizationScale ?? 1.0;
                var work = DisplayArea.Primary.WorkArea;
                var w = AppWindow.Size.Width;
                var h = AppWindow.Size.Height;
                var margin = (int)Math.Round(EdgeMarginDp * scale);
                var bottomGap = (int)Math.Round(BottomGapDp * scale);

                var x = position switch
                {
                    "bottom-left" or "top-left" => work.X + margin,
                    "bottom-right" or "top-right" => work.X + work.Width - margin - w,
                    _ => work.X + (work.Width - w) / 2, // *-center
                };
                var y = position.StartsWith("top", StringComparison.Ordinal)
                    ? work.Y + margin
                    : work.Y + work.Height - bottomGap - h;

                AppWindow.Move(new PointInt32(
                    Math.Clamp(x, work.X, work.X + Math.Max(0, work.Width - w)),
                    Math.Clamp(y, work.Y, work.Y + Math.Max(0, work.Height - h))));
            }
            catch
            {
                // Positioning is cosmetic; the default top-left placement works.
            }
        }

        // ---------------------------------------------------------------- fade

        private void PlayFadeIn()
        {
            _fadingOut = false;
            _fadeTimer?.Stop();
            _rootBorder.Opacity = 1;
        }

        private void StartHideTimer()
        {
            _hideTimer ??= CreateOneShot();
            _hideTimer.Stop();
            _hideTimer.Interval = TimeSpan.FromMilliseconds(VisibleMs);
            _hideTimer.Start();
        }

        private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateOneShot()
        {
            var t = _dispatcher.CreateTimer();
            t.IsRepeating = false;
            t.Tick += (_, _) => PlayFadeOut();
            return t;
        }

        private void PlayFadeOut()
        {
            _fadingOut = true;
            _fadeStart = DateTime.UtcNow;
            _fadeTimer ??= CreateFade();
            _fadeTimer.Start();
        }

        private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateFade()
        {
            var t = _dispatcher.CreateTimer();
            t.Interval = TimeSpan.FromMilliseconds(16);
            t.IsRepeating = true;
            t.Tick += (_, _) =>
            {
                if (!_fadingOut)
                {
                    t.Stop();
                    return;
                }

                var p = Math.Min(1.0, (DateTime.UtcNow - _fadeStart).TotalMilliseconds / FadeMs);
                _rootBorder.Opacity = 1 - p;
                if (p >= 1)
                {
                    t.Stop();
                    _fadingOut = false;
                    AppWindow.Hide();
                    _shown = false;
                }
            };
            return t;
        }

        // ---------------------------------------------------------------- interop
        // Same chrome helpers as the tray flyout (verified on-screen there).

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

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
        /// OSD-only ex-style: WS_EX_NOACTIVATE (never takes focus when shown or
        /// clicked) + WS_EX_TRANSPARENT (fully click-through - the pills are a
        /// passive display, mouse events must reach the app underneath).
        /// </summary>
        private static void SetHeadsUpStyles(IntPtr hwnd)
        {
            try
            {
                const int GWL_EXSTYLE = -20;
                const long WS_EX_NOACTIVATE = 0x08000000;
                const long WS_EX_TRANSPARENT = 0x00000020;
                var ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE).ToInt64();
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT));
            }
            catch
            {
                // Worst case the OSD takes focus on show; display still works.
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
    }
}
