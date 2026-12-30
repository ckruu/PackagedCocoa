using Microsoft.UI.Xaml;
using System.IO;

namespace ClevoKbGui
{
    public partial class App : Application
    {
        public static MainWindow? Window { get; private set; }

        /// <summary>Process startup clock for the splash/startup log timings.</summary>
        public static readonly System.Diagnostics.Stopwatch StartupClock = System.Diagnostics.Stopwatch.StartNew();

        public App()
        {
            this.InitializeComponent();
            this.UnhandledException += (s, e) =>
            {
                Log("UNHANDLED: " + e.Message + "\n" + e.Exception?.ToString());
                e.Handled = true;
            };
        }

        private static readonly object LogGate = new();

        public static void Log(string message)
        {
            // More than one thread logs (the UI thread and the OSD poll
            // thread): one writer at a time, so a line is never lost to a
            // sharing violation.
            lock (LogGate)
            {
                try
                {
                    File.AppendAllText(
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClevoKb", "gui.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff ") + message + Environment.NewLine);
                }
                catch
                {
                    // Logging must never crash the app.
                }
            }
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            // Elevated one-shot mode: `--task-only create-task|delete-task` runs a
            // single scheduled-task operation (spawned by BootTaskService with one
            // UAC prompt) and exits without any UI. This is the ONLY code path in
            // the app that ever runs elevated.
            var cliArgs = Environment.GetCommandLineArgs();
            if (cliArgs.Any(a => a.Equals("--task-only", StringComparison.OrdinalIgnoreCase)))
            {
                var operation = cliArgs.SkipWhile(a => !a.Equals("--task-only", StringComparison.OrdinalIgnoreCase))
                    .Skip(1).FirstOrDefault() ?? "";
                int exitCode;
                try
                {
                    exitCode = operation.Equals("create-task", StringComparison.OrdinalIgnoreCase)
                        ? (Services.BootTaskService.Create() ? 0 : 1)
                        : operation.Equals("delete-task", StringComparison.OrdinalIgnoreCase)
                            ? (Services.BootTaskService.Delete() ? 0 : 1)
                            : 2;
                    Log($"task-only '{operation}' -> exit {exitCode}");
                }
                catch (Exception ex)
                {
                    Log($"task-only '{operation}' FAILED: {ex}");
                    exitCode = 3;
                }

                Environment.Exit(exitCode);
                return;
            }

            // Macro-buffer restore: `--restore-macros <bundle.json>` writes the
        // bundle's macro expressions back to the device and verifies byte-exact
        // (the Essential75 macro buffer is RAM-backed and resets on power loss).
        // The whole run executes on a thread-pool thread: OnLaunched's main
        // thread carries the WinUI DispatcherQueue SynchronizationContext, so
        // any `.Result` on an async method here deadlocks (the await's
        // continuation posts to the blocked dispatcher — observed live: the
        // 0x0C went out, the 0x0D never started, the task never completed).
        var restoreIdx = Array.FindIndex(cliArgs, a => a.Equals("--restore-macros", StringComparison.OrdinalIgnoreCase));
        if (restoreIdx >= 0 && cliArgs.Length > restoreIdx + 1)
        {
            int restoreCode;
            try
            {
                restoreCode = Task.Run(() => Services.ViaProbe.RunRestoreMacros(cliArgs[restoreIdx + 1]))
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log($"restore-macros FAILED: {ex}");
                restoreCode = 3;
            }

            Environment.Exit(restoreCode);
            return;
        }

        // Headless VIA capability probe: `--via-probe` walks the dynamic-keymap
        // command set against the connected board (research batch — read-mostly,
        // the only writes are no-op 0x05 round trips) and exits.
        if (cliArgs.Any(a => a.Equals("--via-probe", StringComparison.OrdinalIgnoreCase)))
        {
            int probeCode;
            try
            {
                probeCode = Services.ViaProbe.Run();
            }
            catch (Exception ex)
            {
                Log($"via-probe FAILED: {ex}");
                probeCode = 3;
            }

            Environment.Exit(probeCode);
            return;
        }

        // Stock-OEM software operation: `--oem-op stash|stop|restore|uninstall`
        // performs one control operation and exits. Spawned elevated by
        // OemCenterService.RunWithElevation when the GUI is unelevated (the
        // BootTaskService.RunElevatedSelf pattern). MUST run on a pool thread —
        // OnLaunched's main thread carries the WinUI DispatcherQueue
        // SynchronizationContext and any `.Result` there deadlocks.
        var oemOpIdx = Array.FindIndex(cliArgs, a => a.Equals("--oem-op", StringComparison.OrdinalIgnoreCase));
        if (oemOpIdx >= 0 && cliArgs.Length > oemOpIdx + 1)
        {
            int oemCode;
            try
            {
                oemCode = Task.Run(() => Services.OemCenterService.RunCli(cliArgs[oemOpIdx + 1]))
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log($"oem-op FAILED: {ex}");
                oemCode = 3;
            }

            Log($"oem-op '{cliArgs[oemOpIdx + 1]}' -> exit {oemCode}");
            Environment.Exit(oemCode);
            return;
        }

        // Maintenance entry point: `--uninstall-ccc [--dry-run]` removes the
        // stock CLEVO/Acer Control Center stack. The work needs admin rights,
        // so the unelevated path re-launches this exe through
        // OemCenterService.RunWithElevation (one UAC prompt, `--oem-op
        // uninstall`). `--dry-run` only reports the plan and never changes
        // anything, so it is safe to run from an ordinary shell.
        if (cliArgs.Any(a => a.Equals("--uninstall-ccc", StringComparison.OrdinalIgnoreCase)))
        {
            bool dryRun = cliArgs.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
            int uninstallCode;
            try
            {
                uninstallCode = dryRun
                    ? Services.OemCenterService.DescribeUninstall()
                    : (Services.OemCenterService.RunWithElevation("uninstall") ? 0 : 1);
            }
            catch (Exception ex)
            {
                Log($"uninstall-ccc FAILED: {ex}");
                uninstallCode = 3;
            }

            Log($"uninstall-ccc ({(dryRun ? "dry-run" : "apply")}) -> exit {uninstallCode}");
            Environment.Exit(uninstallCode);
            return;
        }

        Log("OnLaunched");

            // Single instance (batch item 10): the scheduled task starts the
            // logon instance; a later manual launch must show THAT instance's
            // window instead of starting a second process (two processes would
            // fight over the VIA HID interface). A second launch signals the
            // first through an auto-reset event and exits.
            if (!System.Threading.EventWaitHandle.TryOpenExisting(ShowEventName, out var existing))
            {
                // We are the first instance.
                _showRequested = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, ShowEventName);
            }
            else
            {
                using (existing)
                {
                    existing.Set();
                }
                Log("second launch detected - showed the running instance instead");
                Environment.Exit(0);
                return;
            }

            try
            {
                // The MainWindow constructor only builds the splash screen; the
                // shell/services load after the window is on screen and the
                // splash crossfades into the main UI (MainWindow.RunSplashSequenceAsync).
                Window = new MainWindow();
                Window.Activate();

                // `--background` (scheduled task at logon): the window now shows
                // the splash and transitions into the main UI like a manual
                // launch (no longer hidden in the tray only); the tray icon is
                // created before the window appears, and closing the window
                // still returns the app to the tray.
                var background = Environment.GetCommandLineArgs()
                    .Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));
                if (background)
                {
                    Log("background launch: showing splash + main window");
                }

                // Manual launches (window open or tray-only) hand off to this
                // instance: show the main window from the tray state.
                var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                _ = System.Threading.Tasks.Task.Factory.StartNew(
                    () =>
                    {
                        while (_showRequested!.WaitOne())
                        {
                            dispatcher.TryEnqueue(() => Window.ShowFromTray());
                        }
                    },
                    System.Threading.Tasks.TaskCreationOptions.LongRunning);

                Log("Window activated");
            }
            catch (Exception ex)
            {
                Log("LAUNCH FAILED: " + ex);
                throw;
            }
        }

        private const string ShowEventName = "PackagedCocoa.SingleInstance.Show";
        private static System.Threading.EventWaitHandle? _showRequested;
    }
}
