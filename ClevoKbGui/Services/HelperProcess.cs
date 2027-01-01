using System.Diagnostics;

namespace ClevoKbGui.Services;

/// <summary>Lifecycle state of the background helper as the tray surfaces it.</summary>
public enum HelperStatus
{
    Stopped,
    Running,
    Starting,
    Restarting,
    Stopping,
}

/// <summary>
/// Manages the hidden <c>KBInsydeColours.exe run</c> helper that owns the
/// animation loop and all EC writes. The GUI only ever talks to it through
/// the state file; the helper keeps running (or is adopted) across GUI restarts.
/// </summary>
public static class HelperProcess
{
    private const string HelperName = "KBInsydeColours";
    private static readonly TimeSpan PendingTimeout = TimeSpan.FromSeconds(10);
    private static readonly object StatusLock = new();

    private static string? _cachedExePath;
    private static HelperStatus? _pendingAction;
    private static DateTime _pendingSinceUtc;
    private static bool _pendingStartIssued;

    /// <summary>Raised when a start/stop/restart operation begins or settles.</summary>
    public static event Action? StatusChanged;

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

    /// <summary>
    /// The helper's current lifecycle state: an in-flight start/restart/stop
    /// (until it settles or times out, mirroring the flyout's status label) or
    /// Running/Stopped from <see cref="IsRunning"/>.
    /// </summary>
    public static HelperStatus GetStatus(out int pid)
    {
        var running = IsRunning(out pid);

        HelperStatus? pending;
        DateTime since;
        bool startIssued;
        lock (StatusLock)
        {
            pending = _pendingAction;
            since = _pendingSinceUtc;
            startIssued = _pendingStartIssued;
        }

        if (pending is { } action)
        {
            // Restarting must wait for the new process: while the old helper is
            // still alive (stop phase) running is true and must not settle it.
            var settled = action switch
            {
                HelperStatus.Starting => running,
                HelperStatus.Restarting => running && startIssued,
                HelperStatus.Stopping => !running,
                _ => true,
            };
            if (settled || DateTime.UtcNow - since > PendingTimeout)
            {
                ClearPending(action);
                pending = null;
            }
        }

        return pending ?? (running ? HelperStatus.Running : HelperStatus.Stopped);
    }

    private static void SetPending(HelperStatus action)
    {
        lock (StatusLock)
        {
            _pendingAction = action;
            _pendingSinceUtc = DateTime.UtcNow;
            _pendingStartIssued = false;
        }

        StatusChanged?.Invoke();
    }

    private static void ClearPending(HelperStatus action)
    {
        var cleared = false;
        lock (StatusLock)
        {
            if (_pendingAction == action)
            {
                _pendingAction = null;
                cleared = true;
            }
        }

        if (cleared)
        {
            StatusChanged?.Invoke();
        }
    }

    /// <summary>Starts the helper if it is not already running. Returns success.</summary>
    public static bool EnsureRunning()
    {
        if (IsRunning(out _))
        {
            return true;
        }

        SetPending(HelperStatus.Starting);
        var started = StartHelper();
        if (!started)
        {
            ClearPending(HelperStatus.Starting);
        }

        return started;
    }

    private static bool StartHelper()
    {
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
        var wasRunning = IsRunning(out _);
        if (wasRunning)
        {
            SetPending(HelperStatus.Stopping);
        }

        try
        {
            StopHelper();
        }
        finally
        {
            if (wasRunning && !IsRunning(out _))
            {
                ClearPending(HelperStatus.Stopping);
            }
        }
    }

    private static void StopHelper()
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
        SetPending(HelperStatus.Restarting);
        try
        {
            StopHelper();
            Thread.Sleep(300);
            if (!StartHelper())
            {
                ClearPending(HelperStatus.Restarting);
            }
            else
            {
                lock (StatusLock)
                {
                    if (_pendingAction == HelperStatus.Restarting)
                    {
                        _pendingStartIssued = true;
                    }
                }
            }
        }
        catch
        {
            ClearPending(HelperStatus.Restarting);
            throw;
        }
    }
}
