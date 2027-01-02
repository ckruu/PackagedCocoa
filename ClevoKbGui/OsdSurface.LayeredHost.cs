using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Pill = ClevoKbGui.OsdWindow.Pill;

namespace ClevoKbGui
{
    // The "None" backdrop: no material at all, only the pill content. A WinUI
    // window cannot be per-pixel transparent on Windows App SDK 1.7 (with no
    // system backdrop its host paints an opaque theme fill, and neither a
    // color key nor an extended frame lifts it), so the XAML content is
    // rendered to a bitmap and displayed through a plain layered window
    // (UpdateLayeredWindow with the premultiplied ARGB pixels straight from
    // the render target). The XAML window only serves as the renderer: it is
    // shown once far off-screen, so its XamlRoot carries the monitor's scale,
    // and never reaches a monitor.
    internal sealed partial class OsdSurface
    {
        private bool IsHostMode { get; }
        private IntPtr _host;                 // plain layered window
        private IntPtr _memDc, _dib, _bits;
        private int _dibW, _dibH;
        private static WNDPROC? s_hostProc;
        private const string HostClass = "PackagedCocoa.OsdLayeredHost";
        private const long WS_EX_TOPMOST = 0x00000008;
        private const uint WS_POPUP = 0x80000000;

        /// <summary>Time for a resize of the hidden window to reach its XAML root before rendering.</summary>
        private const int RenderSettleMs = 40;

        private sealed record RenderedPill(int W, int H, byte[] Pixels);

        // Rendered-pill cache keyed by (pill key, style, accent, scale): a
        // repeat pill skips AppWindow.Resize + the 40 ms render settle +
        // RenderTargetBitmap and goes straight to the DIB memcpy +
        // UpdateLayeredWindow (~2 ms). ~30 KB per entry, bounded.
        private const int PillCacheMax = 96;
        private readonly Dictionary<(string Key, string Style, bool? Accent, int Scale), RenderedPill> _pillCache = new();

        private delegate IntPtr WNDPROC(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private async Task<RenderedPill> GetRenderedPillAsync(Pill pill, string style)
        {
            var key = (pill.Key, style, pill.Accent, (int)Math.Round(Scale * 100));
            if (_pillCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var rendered = await RenderPillAsync();
            if (_pillCache.Count >= PillCacheMax)
            {
                _pillCache.Clear();
            }
            _pillCache[key] = rendered;
            return rendered;
        }

        /// <summary>
        /// Renders the current pill content. The render target covers the
        /// whole XAML root, so the hidden window is first sized to the pill.
        /// </summary>
        private async Task<RenderedPill> RenderPillAsync()
        {
            var (w, h) = MeasureNatural();
            AppWindow.Resize(new SizeInt32(w, h));
            await Task.Delay(RenderSettleMs);
            _root.UpdateLayout();

            var rtb = new RenderTargetBitmap();
            await rtb.RenderAsync(_chrome);
            var buffer = await rtb.GetPixelsAsync();
            var pixels = new byte[buffer.Length];
            Windows.Storage.Streams.DataReader.FromBuffer(buffer).ReadBytes(pixels);
            App.Log($"osd: none rendered {rtb.PixelWidth}x{rtb.PixelHeight} (natural {w}x{h})");
            return new RenderedPill(rtb.PixelWidth, rtb.PixelHeight, pixels);
        }

        private static IntPtr HostWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            const uint WM_NCHITTEST = 0x0084;
            const uint WM_MOUSEACTIVATE = 0x0021;
            if (msg == WM_NCHITTEST)
            {
                return new IntPtr(-1);   // HTTRANSPARENT: every click passes through
            }
            if (msg == WM_MOUSEACTIVATE)
            {
                return new IntPtr(3);    // MA_NOACTIVATE
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private void EnsureHost()
        {
            if (_host != IntPtr.Zero)
            {
                return;
            }
            s_hostProc ??= HostWndProc;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_hostProc),
                hInstance = GetModuleHandleW(null),
                lpszClassName = HostClass,
            };
            RegisterClassExW(ref wc);
            // LAYERED | TRANSPARENT | TOOLWINDOW | NOACTIVATE | TOPMOST
            _host = CreateWindowExW(
                (uint)(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST),
                HostClass, "", WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            App.Log($"osd: transparent host created (hwnd {_host})");
        }

        private void SetHostPixels(int w, int h, byte[] bgraPremultiplied)
        {
            if (_dib != IntPtr.Zero && (_dibW != w || _dibH != h))
            {
                DeleteDC(_memDc);
                DeleteObject(_dib);
                _dib = IntPtr.Zero;
            }
            if (_dib == IntPtr.Zero)
            {
                IntPtr screen = GetDC(IntPtr.Zero);
                _memDc = CreateCompatibleDC(screen);
                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = w,
                        biHeight = -h,   // top-down
                        biPlanes = 1,
                        biBitCount = 32,
                    },
                };
                _dib = CreateDIBSection(screen, ref bmi, 0, out _bits, IntPtr.Zero, 0);
                SelectObject(_memDc, _dib);
                ReleaseDC(IntPtr.Zero, screen);
                _dibW = w;
                _dibH = h;
            }
            Marshal.Copy(bgraPremultiplied, 0, _bits, w * h * 4);
        }

        /// <summary>Shows the host exactly like the XAML window: below the taskbar in the topmost band, never activating.</summary>
        private void ShowHost()
        {
            EnsureHost();
            int y = _animation == "win11" ? _yEnter : _yRest;
            var taskbar = FindWindowW("Shell_TrayWnd", null);
            SetWindowPos(_host, HWND_TOPMOST, _x, y, _w, _h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            if (taskbar != IntPtr.Zero)
            {
                SetWindowPos(_host, taskbar, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            PresentHost(_x, y);
        }

        /// <summary>Presents the bitmap at (x, y) with the current view alpha.</summary>
        private void PresentHost(int x, int y)
        {
            if (_host == IntPtr.Zero || _dib == IntPtr.Zero)
            {
                return;
            }
            var dst = new POINT { X = x, Y = y };
            var size = new SIZE { X = _dibW, Y = _dibH };
            var src = new POINT();
            var blend = new BLENDFUNCTION
            {
                BlendOp = 0,                                               // AC_SRC_OVER
                SourceConstantAlpha = (byte)Math.Round(255 * _viewAlpha),
                AlphaFormat = 1,                                           // AC_SRC_ALPHA
            };
            if (!UpdateLayeredWindow(_host, IntPtr.Zero, ref dst, ref size, _memDc, ref src, 0, ref blend, 0x00000002))
            {
                App.Log($"osd: UpdateLayeredWindow FAILED ({Marshal.GetLastWin32Error()})");
            }
        }

        private void HideHost()
        {
            if (_host != IntPtr.Zero)
            {
                ShowWindow(_host, 0);   // SW_HIDE
            }
        }

        private void DestroyHost()
        {
            if (_host != IntPtr.Zero)
            {
                DestroyWindow(_host);
                _host = IntPtr.Zero;
            }
            if (_dib != IntPtr.Zero)
            {
                DeleteDC(_memDc);
                DeleteObject(_dib);
                _dib = IntPtr.Zero;
                _memDc = IntPtr.Zero;
            }
        }

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    }
}
