using System.Diagnostics;

namespace ClevoKbGui.Services;

/// <summary>
/// "Restore on boot" is implemented as a logon scheduled task that launches
/// PackagedCocoa ITSELF (windowed subsystem — no console) with --background at
/// highest privileges (no UAC prompt at logon). The background instance starts
/// the helper, restores the state of EVERY device (built-in via the helper,
/// external VIA over HID, plus sync mode) and shows only the tray icon +
/// flyout + context menu (batch item 10 — the task previously ran the console
/// helper exe directly, which flashed a console window, restored only the
/// built-in keyboard and produced no tray icon).
///
/// The EC forgets everything at power-off, so nothing is written to NVRAM —
/// the helper + GUI re-apply the saved state at every logon. schtasks
/// create/delete is the ONLY operation that needs admin; those two are
/// performed by a short-lived elevated copy of this same exe (one UAC prompt
/// per toggle, nothing else ever elevates).
/// </summary>
public static class BootTaskService
{
    private const string TaskName = "ClevoKbHelper";

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit(15000);
        return (process.ExitCode, output);
    }

    public static bool IsElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    public static bool Exists()
    {
        try
        {
            return RunSchtasks($"/Query /TN \"{TaskName}\"").ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Creates the logon task. When running unelevated, a short-lived
    /// elevated copy of this exe performs the schtasks call (one UAC prompt).</summary>
    public static bool Create()
    {
        // The task starts the GUI itself, hidden (batch item 10): silent, tray
        // icon present, every device restored. The GUI is a windowed
        // (WinUI/Western) subsystem executable, so no console window flashes.
        var exe = Environment.ProcessPath;
        if (exe is null)
        {
            return false;
        }

        if (!IsElevated())
        {
            return RunElevatedSelf("create-task");
        }

        try
        {
            var (exitCode, _) = RunSchtasks(
                $"/Create /TN \"{TaskName}\" /TR \"\\\"{exe}\\\" --background\" /SC ONLOGON /RL HIGHEST /F");
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool Delete()
    {
        if (!IsElevated())
        {
            return RunElevatedSelf("delete-task");
        }

        try
        {
            RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
            return !Exists();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Launches an elevated, argument-driven copy of this app that performs one
    /// task operation and exits. Returns true when the elevated run reported
    /// success (exit code 0).
    /// </summary>
    private static bool RunElevatedSelf(string operation)
    {
        try
        {
            var appExe = Environment.ProcessPath;
            if (appExe is null)
            {
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = appExe,
                Arguments = $"--task-only {operation}",
                UseShellExecute = true,
                Verb = "runas", // the single UAC prompt
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            process.WaitForExit(30000);
            App.Log($"BootTask: elevated '{operation}' exited {process.ExitCode}");
            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            App.Log($"BootTask: elevated '{operation}' failed - {ex.Message}");
            return false; // UAC declined or shell refused
        }
    }
}
