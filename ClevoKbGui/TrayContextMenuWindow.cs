using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace ClevoKbGui
{
    /// <summary>
    /// Tray icon RIGHT-click context menu (batch item 2): the same actions as
    /// the "..." menu — Open PackagedCocoa, Helper actions, Run at startup,
    /// Close — shown at the cursor, distinct from the left-click flyout
    /// (standard Windows tray-icon convention).
    ///
    /// The menu is REAL WINDOW CONTENT, not a popup: MenuFlyoutItem is a
    /// ButtonBase, so the items render as standard menu rows when placed
    /// directly in a panel. A MenuFlyout-on-a-hidden-host-window proved
    /// undisplayable here (XamlRoot failures, then an invisible popup that
    /// logged "shown" while nothing rendered — three failed attempts,
    /// 2026-11-28), so the deterministic window-as-menu shape won. Helper
    /// actions are flattened as an indented group instead of a submenu (a
    /// nested flyout would reintroduce the popup problem).
    /// </summary>
    public sealed class TrayContextMenuWindow : Window
    {
        private readonly MainWindow _shell;
        private readonly Border _root;
        private readonly Button _runAtStartupItem;
        private readonly Button _startItem;
        private readonly Button _terminateItem;
        private bool _shown;

        public TrayContextMenuWindow(MainWindow shell)
        {
            _shell = shell;

            SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
                // Must come LAST: presenter property setters re-apply window
                // styles and resurrect the caption (the flyout's stray white
                // title bar lesson).
                presenter.SetBorderAndTitleBar(false, false);
            }
            AppWindow.IsShownInSwitchers = false;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            EnableRoundCorners(hwnd);
            StripWindowChrome(hwnd);
            SetToolWindow(hwnd);
            EnableShadow(hwnd);

            // ---- menu content -------------------------------------------------
            var openItem = MenuRow("Open PackagedCocoa", "\uE8A7");
            openItem.Click += (_, _) => { HideMenu(); _shell.ShowFromTray(); };

            var helperHeader = new TextBlock
            {
                Text = "Helper actions",
                FontSize = 12,
                Margin = new Thickness(12, 8, 12, 2),
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            };
            _startItem = MenuRow("Start", "\uE768", indent: true);
            _startItem.Click += (_, _) => { HideMenu(); System.Threading.Tasks.Task.Run(Services.HelperProcess.EnsureRunning); };
            var restartItem = MenuRow("Restart", "\uE72C", indent: true);
            restartItem.Click += (_, _) => { HideMenu(); System.Threading.Tasks.Task.Run(Services.HelperProcess.Restart); };
            _terminateItem = MenuRow("Terminate", "\uE711", indent: true);
            _terminateItem.Click += (_, _) => { HideMenu(); System.Threading.Tasks.Task.Run(Services.HelperProcess.Stop); };

            _runAtStartupItem = MenuRow("Run at startup", glyph: null);
            _runAtStartupItem.Click += (_, _) =>
            {
                _shell.SetRunAtStartup(!_shell.State.RestoreOnBoot);
                SyncRunAtStartup(); // keep the check mark in step while open
            };

            var closeItem = MenuRow("Close", "\uE711");
            closeItem.Click += (_, _) => { HideMenu(); _shell.ExitApplication(stopHelper: true); };

            var items = new StackPanel { MinWidth = 232 };
            items.Children.Add(openItem);
            items.Children.Add(MenuSeparator());
            items.Children.Add(helperHeader);
            items.Children.Add(_startItem);
            items.Children.Add(restartItem);
            items.Children.Add(_terminateItem);
            items.Children.Add(MenuSeparator());
            items.Children.Add(_runAtStartupItem);
            items.Children.Add(MenuSeparator());
            items.Children.Add(closeItem);

            _root = new Border
            {
                Background = (Brush)Application.Current.Resources["LayerFillColorDefaultBrush"],
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(4),
                Child = items,
            };
            // Fixed menu geometry: a just-created window's detached tree cannot
            // be measured reliably (first ShowAt measured ~40 px and clipped
            // the menu to a sliver — observed 2026-11-28). 6 items x 40 px +
            // header + 3 separators + padding ≈ 340x244 at 100 % DPI.
            _root.Width = 244;
            _root.Height = 340;
            items.VerticalAlignment = VerticalAlignment.Top;
            Content = _root;

            SyncRunAtStartup();

            // Light dismiss: any focus loss (outside click, tray click, task
            // switch) hides the window — the same contract as the flyout.
            Activated += (_, e) =>
            {
                if (e.WindowActivationState == WindowActivationState.Deactivated)
                {
                    HideNow();
                }
            };
            RootKeyDown();
        }

        private void RootKeyDown()
        {
            ((FrameworkElement)Content).KeyDown += (_, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Escape)
                {
                    HideNow();
                }
            };
        }

        /// <summary>
        /// One menu row, built from plain controls. MenuFlyoutItem was tried
        /// first but its Icon never renders when the item is hosted in a plain
        /// panel instead of a MenuFlyout popup (two builds, explicit font —
        /// observed 2026-11-28), so rows are Buttons carrying an icon + label
        /// StackPanel. The checkmark occupies the ICON SLOT itself and an
        /// unchecked row has no icon at all (batch item 9 — no stray
        /// whitespace column).
        /// </summary>
        private static Button MenuRow(string text, string? glyph, bool indent = false)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            if (glyph is not null)
            {
                row.Children.Add(new FontIcon
                {
                    Glyph = glyph,
                    FontFamily = new FontFamily("Segoe Fluent Icons"),
                    FontSize = 16,
                });
            }

            row.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var button = new Button
            {
                Content = row,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(12, 6, 12, 6),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = 38,
            };
            if (indent)
            {
                button.Margin = new Thickness(14, 0, 0, 0);
            }
            return button;
        }

        private static FontIcon MenuGlyph(string glyph) => new()
        {
            Glyph = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 16,
        };

        /// <summary>Shows the context menu with its top-left near the cursor,
        /// flipped/clamped to stay inside the monitor's work area.</summary>
        public void ShowAt(int x, int y)
        {
            SyncRunAtStartup();
            var helperRunning = Services.HelperProcess.IsRunning(out _);
            _startItem.IsEnabled = !helperRunning;
            _terminateItem.IsEnabled = helperRunning;

            const int w = 244; // the fixed _root geometry
            const int h = 340;
            var work = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(x, y), DisplayAreaFallback.Nearest).WorkArea;
            var px = Math.Clamp(x, work.X + 2, work.X + work.Width - w - 2);
            var py = y + h + 8 <= work.Y + work.Height
                ? y + 8
                : Math.Clamp(y - h - 8, work.Y + 2, work.Y + work.Height - h - 2);
            AppWindow.Resize(new Windows.Graphics.SizeInt32(w, h));
            AppWindow.Move(new Windows.Graphics.PointInt32(px, py));

            AppWindow.Show();
            Activate();
            _shown = true;
            App.Log($"tray context menu: shown at {px},{py} ({w}x{h})");
        }

        private void HideMenu() => HideNow();

        /// <summary>Hides the menu from outside (flyout/main-window opens dismiss it).</summary>
        public void HideFromOutside() => HideNow();

        private void HideNow()
        {
            if (!_shown)
            {
                return;
            }

            _shown = false;
            AppWindow.Hide();
        }

        private void SyncRunAtStartup()
        {
            // Item 9: the checkmark lives in the ICON SLOT itself — inserted as
            // the row's first child; an unchecked row has no glyph and no gap.
            var row = (StackPanel)_runAtStartupItem.Content;
            var existing = row.Children.OfType<FontIcon>().FirstOrDefault();
            if (_shell.State.RestoreOnBoot)
            {
                if (existing is null)
                {
                    row.Children.Insert(0, MenuGlyph("\uE73E"));
                }
            }
            else if (existing is not null)
            {
                row.Children.Remove(existing);
            }
        }

        /// <summary>1 px divider row (a MenuFlyoutSeparator inside a plain panel).</summary>
        private static Border MenuSeparator() => new()
        {
            Height = 1,
            Margin = new Thickness(8, 4, 8, 4),
            Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
        };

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
                _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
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
                _ = DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int));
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

        private static void StripWindowChrome(IntPtr hwnd)
        {
            try
            {
                const int GWL_STYLE = -16;
                const long WS_CAPTION = 0x00C00000;
                const long WS_THICKFRAME = 0x00040000;
                var style = GetWindowLongPtrW(hwnd, GWL_STYLE).ToInt64();
                _ = SetWindowLongPtrW(hwnd, GWL_STYLE, new IntPtr(style & ~(WS_CAPTION | WS_THICKFRAME)));
            }
            catch
            {
                // Cosmetic-only.
            }
        }

        private static void SetToolWindow(IntPtr hwnd)
        {
            try
            {
                const int GWL_EXSTYLE = -20;
                const long WS_EX_TOOLWINDOW = 0x00000080;
                var ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE).ToInt64();
                _ = SetWindowLongPtrW(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TOOLWINDOW));
            }
            catch
            {
                // Cosmetic-only.
            }
        }
    }
}
