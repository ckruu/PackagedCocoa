using System.Diagnostics;

namespace ClevoKbGui.Services;

/// <summary>
/// Manages the hidden <c>KBInsydeColours.exe run</c> helper that owns the
/// animation loop and all EC writes. The GUI only ever talks to it through
/// the state file; the helper keeps running (or is adopted) across GUI restarts.
/// </summary>
public static class HelperProcess
{
    private const string HelperName = "KBInsydeColours";

    private static string? _cachedExePath;

    public static string? FindHelperExe()
    {
        if (_cachedExePath is not null && File.Exists(_cachedExePath))
        {
            return _cachedExePath;
        }

        var baseDir = AppContext.BaseDirectory;

        foreach (var candidate in new[]
                 {
                     Path.Combine(baseDir, HelperName + ".exe"),
                     Path.Combine(baseDir, "..", HelperName + ".exe"),
                 })
        {
            var full = Path.GetFullPath(candidate);
            if (File.Exists(full))
            {
                _cachedExePath = full;
                return full;
            }
        }

        return null;
    }

    public static bool IsRunning(out int pid)
    {
        pid = 0;

        try
        {
            var pidPath = Path.Combine(StateStore.Directory, "helper.pid");
            if (!File.Exists(pidPath))
            {
                return false;
            }

            var text = File.ReadAllText(pidPath).Trim();
            if (!int.TryParse(text, out pid) || pid <= 0)
            {
                return false;
            }

            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }

            return process.ProcessName.Equals(HelperName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Starts the helper if it is not already running. Returns success.</summary>
    public static bool EnsureRunning()
    {
        if (IsRunning(out _))
        {
            return true;
        }

        var exe = FindHelperExe();
        if (exe is null)
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "run",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            };

            // The GUI runs elevated; the child inherits the token, so no extra UAC prompt.
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Asks the helper to exit via the state file, killing it if it ignores us.</summary>
    public static void Stop()
    {
        StateStore.RequestHelperExit();

        for (var i = 0; i < 15; i++)
        {
            Thread.Sleep(200);
            if (!IsRunning(out _))
            {
                return;
            }
        }

        if (IsRunning(out var pid))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone.
            }
        }
    }

    /// <summary>Stops and relaunches the helper (Settings page "Restart helper").</summary>
    public static void Restart()
    {
        Stop();
        Thread.Sleep(300);
        EnsureRunning();
    }
}
