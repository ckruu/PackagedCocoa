using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace ClevoKbGui
{
    /// <summary>
    /// Tiny transparent window used only as a XamlRoot host for the tray
    /// right-click <see cref="MenuFlyout"/>. A MenuFlyout anchored to the main
    /// window renders nothing while that window is hidden to the tray (the
    /// popup needs a *visible* owner); this host is shown at the cursor size 1x1
    /// so the popup has a live XamlRoot, and is hidden again when the menu
    /// closes. The popup is not clipped to the host bounds.
    /// </summary>
    public sealed class TrayMenuHost : Window
    {
        private readonly FrameworkElement _root;
        private bool _shown;

        public TrayMenuHost()
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
                presenter.IsResizable = false;
                presenter.SetBorderAndTitleBar(false, false);
            }

            AppWindow.IsShownInSwitchers = false;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            EnableRoundCorners(hwnd);
            StripWindowChrome(hwnd);
            SetToolWindow(hwnd);

            _root = new Grid
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            };
            Content = _root;

            // Closing this window must never tear the app down; the menu host is
            // a disposable helper (the real exit path closes it explicitly).
            Closed += (_, _) => _shown = false;
        }

        /// <summary>The XamlRoot-bearing element to pass to MenuFlyout.ShowAt.</summary>
        public FrameworkElement Root => _root;

        /// <summary>
        /// Positions/shows the 1x1 host at the cursor and returns once its
        /// XamlRoot is ready (immediately on later opens).
        /// </summary>
        public async Task<FrameworkElement> ShowAtAsync(int x, int y)
        {
            AppWindow.Move(new PointInt32(x, y));
            AppWindow.Resize(new SizeInt32(1, 1));
            AppWindow.Show();
            Activate();
            _shown = true;

            if (_root.XamlRoot is null)
            {
                var loaded = new TaskCompletionSource();
                void OnLoaded(object sender, RoutedEventArgs e)
                {
                    _root.Loaded -= OnLoaded;
                    loaded.TrySetResult();
                }

                _root.Loaded += OnLoaded;

                // The Loaded event may have fired between Show() and subscribing.
                if (_root.XamlRoot is not null)
                {
                    _root.Loaded -= OnLoaded;
                    loaded.TrySetResult();
                }

                await loaded.Task;
            }

            return _root;
        }

        public void HideHost()
        {
            if (_shown)
            {
                _shown = false;
                AppWindow.Hide();
            }
        }

        // ---------------------------------------------------------------- interop

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private static void EnableRoundCorners(IntPtr hwnd)
        {
            try
            {
                var preference = 2; // DWMWCP_ROUND
                _ = DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int));
            }
            catch
            {
                // Cosmetic-only.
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
