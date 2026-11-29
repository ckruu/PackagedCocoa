using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;

namespace ClevoKbGui.Services;

/// <summary>
/// Current desktop wallpaper source for the dashboard's laptop-overview screen
/// fill. Read order: SPI_GETDESKWALLPAPER → registry WallPaper → the theme
/// cache (TranscodedWallpaper). Slideshow wallpapers rotate, so consumers must
/// re-render on the Changed event (polling the path is cheap and reliable,
/// including across Wallpaper Engine overrides that rewrite the registry).
/// </summary>
public static class WallpaperService
{
    private const int SpiGetDesktopWallpaper = 0x0073;

    private static string? _lastPath;
    private static DispatcherQueueTimer? _pollTimer;

    /// <summary>Fires on the UI thread when the wallpaper path changed.</summary>
    public static event Action? Changed;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int SystemParametersInfoW(uint action, uint param, StringBuilder buffer, uint init);

    public static string? GetPath()
    {
        // 1) SPI - what Windows reports as the active wallpaper.
        try
        {
            var sb = new StringBuilder(520);
            if (SystemParametersInfoW(SpiGetDesktopWallpaper, 520, sb, 0) != 0)
            {
                var path = sb.ToString();
                if (path.Length > 0 && File.Exists(path))
                {
                    return path;
                }
            }
        }
        catch
        {
        }

        // 2) Registry value (what the Settings app writes; Wallpaper Engine and
        //    slideshows rewrite this periodically).
        try
        {
            var path = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WallPaper", null) as string;
            if (path is { Length: > 0 } && File.Exists(path))
            {
                return path;
            }
        }
        catch
        {
        }

        // 3) Transcoded cache - slideshows point here; it is always a decodable
        //    image (JPEG/PNG) of the current slide.
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Starts the change poll on the caller's DispatcherQueue.</summary>
    public static void StartPolling(DispatcherQueue queue)
    {
        if (_pollTimer is not null)
        {
            return;
        }

        _lastPath = GetPath();
        _pollTimer = queue.CreateTimer();
        _pollTimer.Interval = TimeSpan.FromSeconds(3);
        _pollTimer.Tick += (_, _) =>
        {
            var path = GetPath();
            if (!string.Equals(path, _lastPath, StringComparison.OrdinalIgnoreCase))
            {
                _lastPath = path;
                Changed?.Invoke();
            }
        };
        _pollTimer.Start();
    }

    public static void StopPolling()
    {
        _pollTimer?.Stop();
        _pollTimer = null;
    }
}
