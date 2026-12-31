using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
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
        private readonly IntPtr _hwnd;
        private readonly DispatcherQueue _dispatcher;
        private bool _shown;
        private int _showGeneration;
        private IntPtr _mouseHook;
        private HOOKPROC? _mouseHookProc;

        /// <summary>Invoked on the UI thread when a press lands outside the menu popups.</summary>
        public Action? DismissRequested { get; set; }

        /// <summary>
        /// Returns true when the point is on our own tray icon. Presses there
        /// are left to the tray callback (mouse-up): a left click opens the
        /// flyout and a right click toggles this menu, instead of hiding the
        /// popup on mouse-down and immediately reopening it.
        /// </summary>
        public Func<int, int, bool>? IsOwnTrayIcon { get; set; }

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

            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            // The host is a 2x2 invisible anchor; DWM's rounded-corner frame
            // (DWMWCP_ROUND) around a window this small draws a visible ring
            // over the tray icon while the menu is open, so keep it square.
            DisableRoundCorners(_hwnd);
            StripWindowChrome(_hwnd);
            SetToolWindow(_hwnd);

            _root = new Grid
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            };
            Content = _root;

            // Closing this window must never tear the app down; the menu host is
            // a disposable helper (the real exit path closes it explicitly).
            Closed += (_, _) =>
            {
                _shown = false;
                UninstallDismissHook();
            };
        }

        /// <summary>The XamlRoot-bearing element to pass to MenuFlyout.ShowAt.</summary>
        public FrameworkElement Root => _root;

        /// <summary>
        /// Positions/shows the 1x1 host at the cursor and returns once its
        /// XamlRoot is ready (immediately on later opens).
        /// </summary>
        public async Task<FrameworkElement> ShowAtAsync(int x, int y)
        {
            _showGeneration++;
            // Offset the 2x2 host from the exact cursor point: it sits on top
            // of the tray icon, and the caller compensates with
            // FlyoutShowOptions.Position = (-HostOffset, -HostOffset) so the
            // menu still opens at the cursor. Keeping the host off the click
            // point lets the next click on the icon reach the taskbar instead
            // of being swallowed by the host window.
            AppWindow.Move(new PointInt32(x + HostOffset, y + HostOffset));
            AppWindow.Resize(new SizeInt32(1, 1));
            AppWindow.Show();
            Activate();
            EnsureForeground();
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

            InstallDismissHook();
            return _root;
        }

        /// <summary>
        /// Brings the host to the foreground (same AttachThreadInput pattern as
        /// TrayFlyoutWindow.ForceForeground). A tray click leaves explorer in
        /// the foreground; without this the host and its menu popup open
        /// inactive, the acrylic backdrop falls back to its solid fill and an
        /// outside click never deactivates the host to light-dismiss the menu.
        /// </summary>
        public void EnsureForeground()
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

        public void HideHost()
        {
            UninstallDismissHook();
            if (_shown)
            {
                _shown = false;
                AppWindow.Hide();
            }
        }

        // ---------------------------------------------------------------- interop

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private static void DisableRoundCorners(IntPtr hwnd)
        {
            try
            {
                var preference = 1; // DWMWCP_DONOTROUND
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

        /// <summary>Offset of the 2x2 host from the cursor point (see ShowAtAsync).</summary>
        public const int HostOffset = 2;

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

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr hWnd);

        // ------------------------------------------------------ click-outside hook

        // Global low-level mouse hook: any press outside this host and its menu
        // popups dismisses the menu (MenuFlyout's own light dismiss only fires
        // while the host is active). The host itself is not part of the menu, so
        // a press on its 2x2 anchor counts as outside too.
        private const int WH_MOUSE_LL = 14;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_MBUTTONDOWN = 0x0205;
        private const int WM_XBUTTONDOWN = 0x020B;
        private const uint GA_ROOT = 2;

        private delegate IntPtr HOOKPROC(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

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
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hwnd, StringBuilder sb, int max);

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
                    App.Log("tray menu: dismiss hook FAILED, err=" + Marshal.GetLastWin32Error());
                }
            }
            catch (Exception ex)
            {
                App.Log("tray menu: dismiss hook install failed: " + ex.Message);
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

        private IntPtr DismissHookProc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                var msg = wParam.ToInt64();
                if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN)
                {
                    var click = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    var onHost = IsOnHost(click.X, click.Y);
                    if (!IsInsideMenu(click.X, click.Y)
                        && (onHost || IsOwnTrayIcon?.Invoke(click.X, click.Y) != true))
                    {
                        var gen = _showGeneration;
                        _dispatcher.TryEnqueue(() =>
                        {
                            if (_shown && gen == _showGeneration)
                            {
                                DismissRequested?.Invoke();
                            }
                        });
                    }
                }
            }

            return CallNextHookEx(_mouseHook, code, wParam, lParam);
        }

        /// <summary>True when the press landed on the tiny host window itself.</summary>
        private bool IsOnHost(int x, int y)
        {
            try
            {
                var hwnd = WindowFromPoint(new POINT { X = x, Y = y });
                return hwnd != IntPtr.Zero && GetAncestor(hwnd, GA_ROOT) == _hwnd;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>True when the press landed on one of this process's menu popups.</summary>
        private bool IsInsideMenu(int x, int y)
        {
            try
            {
                var hwnd = WindowFromPoint(new POINT { X = x, Y = y });
                if (hwnd == IntPtr.Zero)
                {
                    return false;
                }

                var root = GetAncestor(hwnd, GA_ROOT);
                if (root == _hwnd)
                {
                    return false;
                }

                GetWindowThreadProcessId(root, out var pid);
                if (pid != (uint)Environment.ProcessId)
                {
                    return false;
                }

                var cls = new StringBuilder(256);
                GetClassNameW(root, cls, cls.Capacity);
                return cls.ToString() == "Microsoft.UI.Content.PopupWindowSiteBridge";
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Desktop acrylic backdrop that is always input active, for transient
    /// surfaces that may open without foreground: the tray right-click menu
    /// popups and the tray flyout window.
    ///
    /// WinUI's built-in DesktopAcrylicBackdrop / MenuFlyout backdrop derive
    /// IsInputActive from the window/popup activation state, which on the very
    /// first open still reports inactive when the backdrop attaches (a tray
    /// click leaves explorer in the foreground, and popups open without taking
    /// focus), so the first open rendered the solid inactive fallback until
    /// the user clicked the surface. Both hosts are kept foreground while open,
    /// so each target's backdrop can be active unconditionally.
    ///
    /// A MenuFlyout shares one SystemBackdrop instance across its root popup
    /// and every submenu popup (WinUI forwards the flyout's backdrop to the
    /// submenu popup via MenuFlyoutSubItem::ForwardSystemBackdropToPopup), so
    /// this class keeps a separate controller + configuration per connected
    /// target, like the framework's DesktopAcrylicBackdrop. Using a single
    /// controller and detaching all targets on connect made the root menu
    /// transparent as soon as a submenu opened.
    /// </summary>
    public sealed class AlwaysActiveAcrylicBackdrop : SystemBackdrop
    {
        private readonly string _label;

        /// <param name="label">Log prefix, e.g. "tray menu" or "flyout".</param>
        public AlwaysActiveAcrylicBackdrop(string label = "tray menu")
        {
            _label = label;
        }

        private sealed class TargetEntry
        {
            public TargetEntry(
                ICompositionSupportsSystemBackdrop target,
                DesktopAcrylicController controller,
                SystemBackdropConfiguration config,
                FrameworkElement? themeSource)
            {
                Target = target;
                Controller = controller;
                Config = config;
                ThemeSource = themeSource;
            }

            public ICompositionSupportsSystemBackdrop Target { get; }
            public DesktopAcrylicController Controller { get; }
            public SystemBackdropConfiguration Config { get; }
            public FrameworkElement? ThemeSource { get; }
            public float BaseTintOpacity { get; set; }
            public float BaseLuminosityOpacity { get; set; }

            public void OnThemeChanged(FrameworkElement sender, object args)
            {
                Config.Theme = ToBackdropTheme(sender.ActualTheme);
            }
        }

        private readonly Dictionary<ICompositionSupportsSystemBackdrop, TargetEntry> _targets = new();
        private double _opacity = 1.0;

        /// <summary>
        /// Scales the acrylic tint/luminosity opacity (0..1) so the flyout can
        /// fade its material in and out with the open/close slide. 1 restores
        /// the controller's own theme defaults.
        /// </summary>
        public void SetOpacity(double opacity)
        {
            _opacity = Math.Clamp(opacity, 0.0, 1.0);
            foreach (var entry in _targets.Values)
            {
                ApplyOpacity(entry);
            }
        }

        private void ApplyOpacity(TargetEntry entry)
        {
            try
            {
                entry.Controller.TintOpacity = (float)(entry.BaseTintOpacity * _opacity);
                entry.Controller.LuminosityOpacity = (float)(entry.BaseLuminosityOpacity * _opacity);
            }
            catch
            {
                // Controller not ready / already disposed: cosmetic-only.
            }
        }

        private static SystemBackdropTheme ToBackdropTheme(ElementTheme theme) =>
            theme == ElementTheme.Light ? SystemBackdropTheme.Light : SystemBackdropTheme.Dark;

        private static ElementTheme ResolveTheme(FrameworkElement? source) =>
            source?.ActualTheme
                ?? (Application.Current.RequestedTheme == ApplicationTheme.Light ? ElementTheme.Light : ElementTheme.Dark);

        protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
        {
            try
            {
                if (_targets.TryGetValue(connectedTarget, out var existing))
                {
                    Detach(existing);
                }

                // The connected target is the popup's composition bridge, not a
                // FrameworkElement; the popup's XamlRoot.Content is the
                // MenuFlyoutPresenter, whose ActualTheme follows the popup.
                var themeSource = xamlRoot?.Content as FrameworkElement ?? connectedTarget as FrameworkElement;
                var config = new SystemBackdropConfiguration
                {
                    IsInputActive = true,
                    Theme = ToBackdropTheme(ResolveTheme(themeSource)),
                };
                var controller = new DesktopAcrylicController();
                controller.AddSystemBackdropTarget(connectedTarget);
                controller.SetSystemBackdropConfiguration(config);
                var entry = new TargetEntry(connectedTarget, controller, config, themeSource)
                {
                    BaseTintOpacity = controller.TintOpacity,
                    BaseLuminosityOpacity = controller.LuminosityOpacity,
                };
                if (Math.Abs(_opacity - 1.0) > 0.001)
                {
                    ApplyOpacity(entry);
                }
                if (themeSource is not null)
                {
                    themeSource.ActualThemeChanged += entry.OnThemeChanged;
                }
                _targets[connectedTarget] = entry;
                App.Log($"{_label} backdrop: connected theme={config.Theme} targets={_targets.Count}");
            }
            catch (Exception ex)
            {
                App.Log($"{_label} backdrop FAILED: " + ex.Message);
            }
        }

        protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
        {
            try
            {
                if (_targets.TryGetValue(disconnectedTarget, out var entry))
                {
                    Detach(entry);
                    App.Log($"{_label} backdrop: disconnected targets={_targets.Count}");
                }
            }
            catch (Exception ex)
            {
                App.Log($"{_label} backdrop disconnect FAILED: " + ex.Message);
            }
        }

        private void Detach(TargetEntry entry)
        {
            if (entry.ThemeSource is not null)
            {
                entry.ThemeSource.ActualThemeChanged -= entry.OnThemeChanged;
            }
            _targets.Remove(entry.Target);
            try
            {
                entry.Controller.RemoveSystemBackdropTarget(entry.Target);
            }
            catch (Exception ex)
            {
                App.Log($"{_label} backdrop remove target FAILED: " + ex.Message);
            }
            try
            {
                entry.Controller.Dispose();
            }
            catch (Exception ex)
            {
                App.Log($"{_label} backdrop close FAILED: " + ex.Message);
            }
        }
    }
}
