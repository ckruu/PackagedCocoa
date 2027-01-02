using System.Diagnostics;
using System.Text.Json;

namespace ClevoKbGui.Services;

/// <summary>
/// Controls the machine's STOCK OEM software — the stack this platform shipped
/// with (it reports itself as an Acer Aspire A715-59G; the hotkey/OSD layer is
/// the CLEVOCO.FnhotkeysandOSD package, the support layer is Clevo Control
/// Center 6.093 + Acer's DriverStore services). Everything here was ENUMERATED
/// AND STOP-TESTED LIVE on 2026-11-28 (see Tools/evidence-2026-11-20-batch5/
/// oem-stoptest-*.txt) — nothing below is guessed from a name:
///
/// - CCDCHUService ("Control Center Hotkey Service"): stopping it does NOT stop
///   Fn-key actions (user-tested live: Fn+backlight/fan/power-mode/F1-F12 all
///   keep working, the original CCC dGPU dialog still spawns) — only the
///   ON-SCREEN OSD POPUPS disappear. It is the OSD/event hub FnKey talks to.
/// - HKClipSvc, AcerORDService, AcerDeviceEnablingServiceV2: stopping changed
///   nothing observable in 13 s windows.
/// - UEIPSvc + the two UEIP tasks: telemetry, already stopped/manual.
/// - FnKey.exe autostart: the CLEVOCO package registers the `clevofnkey:`
///   protocol; LaunchFnkey/AddFn (periodic, service-side) re-launch/verify it.
///   Killing FnKey + disabling the services therefore keeps it dead.
///
/// Operations need admin. When the GUI runs unelevated they re-launch this exe
/// elevated one-shot (`--oem-op`, the BootTaskService.RunElevatedSelf pattern).
/// </summary>
public sealed class OemCenterService
{
    // ---- inventory (live-verified 2026-11-28) --------------------------------

    public static readonly string[] ServiceNames =
        { "CCDCHUService", "HKClipSvc", "AcerORDService", "AcerDeviceEnablingServiceV2", "UEIPSvc" };

    public static readonly string[] TaskNames = { "\\UEIPInvitation", "\\UbtFrameworkService" };

    public const string FnHotkeyPackageFamily = "CLEVOCO.FnhotkeysandOSD_6h6z29zh29qx0";
    public const string AcerUeipPackageFamily = "AcerIncorporated.UserExperienceImprovementProgramV_48frkmn4z8aw4";
    public const string FnKeyProcessName = "FnKey";
    // Start-menu app id (verified via Get-StartApps) — protocol-free launch path.
    public const string FnKeyLaunchTarget = @"shell:AppsFolder\" + FnHotkeyPackageFamily + "!App";

    public const string AcerConfigManagerMsiCode = "{22165EE8-F79D-4400-A6FB-8E35391B8BEF}";
    public const string ControlCenterSetupExe =
        @"C:\Program Files (x86)\InstallShield Installation Information\{52CF73F1-9FE1-4917-AE56-55BF319988EC}\setup.exe";

    public static string StashRecordPath => Path.Combine(StateStore.Directory, "oem-stash.json");

    // ---------------------------------------------------------------- model

    public enum OverallStatus { NotInstalled, Uninstalled, Running, Stashed, StoppedOnly, Mixed }

    public sealed record ItemState(string Name, string State, string Detail);

    public sealed class OemStatus
    {
        public OverallStatus Overall { get; set; }
        public string OverallText => Overall switch
        {
            OverallStatus.NotInstalled => "Not installed",
            OverallStatus.Uninstalled => "Uninstalled",
            OverallStatus.Running => "Running",
            OverallStatus.Stashed => "Stashed (disabled)",
            OverallStatus.StoppedOnly => "Stopped (temporary)",
            _ => "Mixed / partial",
        };
        public List<ItemState> Items { get; } = new();
        public string StashRecordNote { get; set; } = "";
    }

    private sealed class StashRecord
    {
        public DateTime CreatedUtc { get; set; }
        public Dictionary<string, string> ServiceStartModes { get; set; } = new();
        // Shipped stopped-state too (UEIPSvc ships Stopped/Manual — Restore
        // must return it to stopped, not just to its start mode).
        public Dictionary<string, string> ServiceStates { get; set; } = new();
        public Dictionary<string, string> TaskStates { get; set; } = new();
        public bool FnKeyWasRunning { get; set; }
    }

    // ---------------------------------------------------------------- status

    // The stock BASELINE as shipped/probed (2026-11-28): four services Auto and
    // running, UEIPSvc Manual+Stopped (telemetry, ships stopped), the two UEIP
    // tasks Ready/Disabled, FnKey running. Status compares against THIS so the
    // shipped-stopped telemetry does not read as "we stopped things".
    private static readonly Dictionary<string, string> BaselineStartModes = new()
    {
        ["CCDCHUService"] = "Auto",
        ["HKClipSvc"] = "Auto",
        ["AcerORDService"] = "Auto",
        ["AcerDeviceEnablingServiceV2"] = "Auto",
        ["UEIPSvc"] = "Manual",
    };

    public static OemStatus GetStatus()
    {
        var status = new OemStatus();
        var record = TryLoadRecord();
        var hotkeyPackagePresent = PackageFamilyPresent(FnHotkeyPackageFamily);

        var disabledCount = 0;
        var stoppedCount = 0;
        var runningCount = 0;
        var baselineCount = 0;

        foreach (var name in ServiceNames)
        {
            var (state, startMode) = QueryService(name);
            var isRunning = state == "Running";
            var isDisabled = startMode.Equals("Disabled", StringComparison.OrdinalIgnoreCase);
            if (isDisabled)
            {
                disabledCount++;
            }
            else if (isRunning)
            {
                runningCount++;
            }
            else
            {
                stoppedCount++;
            }

            // At baseline = shipped start mode + the shipped running state.
            var baselineMode = BaselineStartModes.TryGetValue(name, out var bm) ? bm : "Auto";
            var baselineRunning = baselineMode != "Manual";
            if (startMode.Equals(baselineMode, StringComparison.OrdinalIgnoreCase) && isRunning == baselineRunning)
            {
                baselineCount++;
            }

            status.Items.Add(new ItemState(name,
                isDisabled ? "Disabled" : state,
                startMode + (record?.ServiceStartModes.ContainsKey(name) == true ? " (stashed)" : "")));
        }

        // Shipped task states: UEIPInvitation Ready, UbtFrameworkService Disabled.
        var taskBaseline = new Dictionary<string, string> { ["\\UEIPInvitation"] = "Ready", ["\\UbtFrameworkService"] = "Disabled" };
        foreach (var task in TaskNames)
        {
            var state = QueryTask(task);
            if (state.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
            {
                disabledCount++;
            }
            if (taskBaseline.TryGetValue(task, out var b) && state.Equals(b, StringComparison.OrdinalIgnoreCase))
            {
                baselineCount++;
            }

            status.Items.Add(new ItemState(task.TrimStart('\\'), state, "scheduled task"));
        }

        var fnKey = FindFnKeyProcess();
        status.Items.Add(new ItemState("FnKey.exe (Fn hotkeys + OSD daemon)",
            fnKey is null ? "Not running" : $"Running (pid {fnKey.Id})",
            hotkeyPackagePresent ? FnHotkeyPackageFamily : FnHotkeyPackageFamily + " — PACKAGE MISSING"));

        status.Items.Add(new ItemState("CLEVOCO.FnhotkeysandOSD (MSIX)",
            hotkeyPackagePresent ? "Installed" : "Not installed", "Fn hotkeys / OSD / Control Center UI"));
        status.Items.Add(new ItemState("Acer UEIP (MSIX)",
            PackageFamilyPresent(AcerUeipPackageFamily) ? "Installed" : "Not installed", "telemetry"));
        status.Items.Add(new ItemState("Acer Configuration Manager (MSI)",
            MsiProductPresent(AcerConfigManagerMsiCode) ? "Installed" : "Not installed", "driver-stack installer"));
        status.Items.Add(new ItemState("Control Center Package (InstallShield)",
            Directory.Exists(@"C:\Program Files (x86)\ControlCenter") ? "Installed" : "Not installed",
            "DCHU / AcpiBridge support files"));

        var packagesGone = !hotkeyPackagePresent && !Directory.Exists(@"C:\Program Files (x86)\ControlCenter");
        if (packagesGone && !MsiProductPresent(AcerConfigManagerMsiCode))
        {
            status.Overall = record is null ? OverallStatus.NotInstalled : OverallStatus.Uninstalled;
        }
        else if (disabledCount >= ServiceNames.Length + TaskNames.Length)
        {
            status.Overall = OverallStatus.Stashed;
        }
        else if (baselineCount == ServiceNames.Length + TaskNames.Length && fnKey is not null)
        {
            status.Overall = OverallStatus.Running;
        }
        else if (record is null && stoppedCount > 0 && runningCount > 0)
        {
            status.Overall = OverallStatus.StoppedOnly;
        }
        else
        {
            status.Overall = OverallStatus.Mixed;
        }

        if (record is not null)
        {
            status.StashRecordNote = "A stash record exists (created " + record.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + ").";
        }

        return status;
    }

    // ---------------------------------------------------------------- operations

    /// <summary>Stops + disables everything stock, keeping packages installed. Reversible via Restore.</summary>
    public static int Stash()
    {
        var record = new StashRecord { CreatedUtc = DateTime.UtcNow };

        foreach (var name in ServiceNames)
        {
            var (state, startMode) = QueryService(name);
            record.ServiceStartModes[name] = startMode;
            record.ServiceStates[name] = state;
            if (state == "Running" || state == "Start Pending" || state == "Pause Pending")
            {
                RunTool("sc.exe", $"stop \"{name}\"");
            }
            RunTool("sc.exe", $"config \"{name}\" start= disabled");
        }

        foreach (var task in TaskNames)
        {
            record.TaskStates[task] = QueryTask(task);
            RunTool("schtasks.exe", $"/Change /TN \"{task}\" /DISABLE");
        }

        var fnKey = FindFnKeyProcess();
        record.FnKeyWasRunning = fnKey is not null;
        fnKey?.Kill();

        SaveRecord(record);
        App.Log("oem: stash complete (services disabled, tasks disabled, FnKey killed)");
        return 0;
    }

    /// <summary>Stops the running services + FnKey WITHOUT touching startup config.</summary>
    public static int StopOnly()
    {
        foreach (var name in ServiceNames)
        {
            var (state, _) = QueryService(name);
            if (state == "Running" || state == "Start Pending")
            {
                RunTool("sc.exe", $"stop \"{name}\"");
            }
        }

        FindFnKeyProcess()?.Kill();
        App.Log("oem: stop-only complete");
        return 0;
    }

    /// <summary>Undoes a Stash from the saved record (exact original start modes).</summary>
    public static int Restore() => Restore(out _);

    /// <summary>Undoes a Stash; <paramref name="fnKeyRelaunched"/> is true when FnKey was (re)started.</summary>
    public static int Restore(out bool fnKeyRelaunched)
    {
        fnKeyRelaunched = false;
        var record = TryLoadRecord();
        if (record is null)
        {
            App.Log("oem: restore requested but no stash record exists");
            return 1;
        }

        foreach (var name in ServiceNames)
        {
            if (!record.ServiceStartModes.TryGetValue(name, out var originalStart))
            {
                continue;
            }

            // "Auto" (delayed/auto), "Manual", "Disabled" map straight onto sc start=.
            var mode = originalStart.ToLowerInvariant() switch
            {
                "auto" => "auto",
                "manual" => "demand",
                "disabled" => "disabled",
                _ => "demand",
            };
            RunTool("sc.exe", $"config \"{name}\" start= {mode}");
            var wasRunning = record.ServiceStates.TryGetValue(name, out var originalState)
                && (originalState == "Running" || originalState == "Start Pending");
            if (mode != "disabled" && wasRunning)
            {
                RunTool("sc.exe", $"start \"{name}\"");
            }
        }

        foreach (var task in TaskNames)
        {
            if (!record.TaskStates.TryGetValue(task, out var originalState))
            {
                continue;
            }

            if (originalState.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
            {
                RunTool("schtasks.exe", $"/Change /TN \"{task}\" /DISABLE");
            }
            else
            {
                RunTool("schtasks.exe", $"/Change /TN \"{task}\" /ENABLE");
            }
        }

        if (record.FnKeyWasRunning && PackageFamilyPresent(FnHotkeyPackageFamily))
        {
            LaunchFnKey();
            fnKeyRelaunched = true;
        }

        File.Delete(StashRecordPath);
        App.Log("oem: restore complete");
        return 0;
    }

    /// <summary>DESTRUCTIVE: removes all four stock packages. The Fn hotkey/OSD
    /// stack dies with it (OSD gone; Fn actions may stop working too —
    /// FnKey.exe is the hook that drives them).</summary>
    public static int Uninstall()
    {
        // Stop everything first so files are not locked.
        foreach (var name in ServiceNames)
        {
            var (state, _) = QueryService(name);
            if (state == "Running" || state == "Start Pending")
            {
                RunTool("sc.exe", $"stop \"{name}\"");
            }
        }

        FindFnKeyProcess()?.Kill();
        Thread.Sleep(1500);

        var failures = new List<string>();

        if (PackageFamilyPresent(FnHotkeyPackageFamily))
        {
            if (!RemovePackageByFamily(FnHotkeyPackageFamily)) { failures.Add(FnHotkeyPackageFamily); }
        }

        if (PackageFamilyPresent(AcerUeipPackageFamily))
        {
            if (!RemovePackageByFamily(AcerUeipPackageFamily)) { failures.Add(AcerUeipPackageFamily); }
        }

        if (MsiProductPresent(AcerConfigManagerMsiCode))
        {
            var r = RunTool("msiexec.exe", $"/X {AcerConfigManagerMsiCode} /qn /norestart");
            if (r != 0) { failures.Add("Acer Configuration Manager (msiexec " + r + ")"); }
        }

        if (File.Exists(ControlCenterSetupExe))
        {
            // The vendor's own remove-only entry point; InstallShield may show
            // its own window — documented in the confirm dialog.
            RunTool(ControlCenterSetupExe, "-runfromtemp -l0x0409 -removeonly -s");
        }

        if (TryLoadRecord() is not null)
        {
            File.Delete(StashRecordPath);
        }

        App.Log("oem: uninstall complete, failures=[" + string.Join(", ", failures) + "]");
        return failures.Count == 0 ? 0 : 2;
    }

    /// <summary>`--uninstall-ccc --dry-run`: reports what <see cref="Uninstall"/>
    /// would remove without changing anything. Always returns 0.</summary>
    public static int DescribeUninstall()
    {
        var status = GetStatus();
        App.Log("oem: uninstall-ccc dry run — current status: " + status.OverallText);
        foreach (var item in status.Items)
        {
            App.Log($"oem:   {item.Name} = {item.State} ({item.Detail})");
        }

        if (PackageFamilyPresent(FnHotkeyPackageFamily))
        {
            App.Log("oem: would remove package " + FnHotkeyPackageFamily);
        }

        if (PackageFamilyPresent(AcerUeipPackageFamily))
        {
            App.Log("oem: would remove package " + AcerUeipPackageFamily);
        }

        if (MsiProductPresent(AcerConfigManagerMsiCode))
        {
            App.Log("oem: would uninstall MSI " + AcerConfigManagerMsiCode);
        }

        if (File.Exists(ControlCenterSetupExe))
        {
            App.Log("oem: would run Control Center remove-only setup " + ControlCenterSetupExe);
        }

        if (TryLoadRecord() is not null)
        {
            App.Log("oem: would delete stash record " + StashRecordPath);
        }

        App.Log("oem: uninstall-ccc dry run complete (no changes made)");
        return 0;
    }

    /// <summary>Relaunches FnKey through its Start-menu app id (packaged apps
    /// cannot be started by executing the WindowsApps exe directly).</summary>
    public static void LaunchFnKey()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("explorer.exe", FnKeyLaunchTarget));
            App.Log("oem: FnKey relaunch requested via " + FnKeyLaunchTarget);
        }
        catch (Exception ex)
        {
            App.Log("oem: FnKey relaunch failed: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- CLI entry (elevated one-shot)

    /// <summary>`--oem-op stash|stop|restore|uninstall` — runs on a pool thread
    /// (the OnLaunched sync-context deadlock lesson) and exits.</summary>
    public static int RunCli(string operation) => operation.ToLowerInvariant() switch
    {
        "stash" => Stash(),
        "stop" => StopOnly(),
        "restore" => RestoreAndReapply(),
        "uninstall" => Uninstall(),
        _ => 3,
    };

    /// <summary>
    /// Restore plus the post-Restore re-apply shared by the UI path (elevated
    /// one-shot `--oem-op restore` or direct when already elevated) and the
    /// CLI path. Stock FnKey relaunches and rewrites the EC ~20 s later; the
    /// helper waits for that settle window and re-applies the user's live fan
    /// mode/offset and backlight state from state.ini.
    /// </summary>
    private static int RestoreAndReapply()
    {
        var code = Restore(out var fnKeyRelaunched);
        if (code != 0)
        {
            return code;
        }

        if (!fnKeyRelaunched)
        {
            App.Log("oem: post-restore re-apply skipped (FnKey was not relaunched)");
            return 0;
        }

        var result = HardwareActions.ReapplyAfterRestoreAsync().GetAwaiter().GetResult();
        App.Log($"oem: post-restore re-apply result: fan={(result.FanApplied ? "ok" : "FAILED")} backlight={(result.BacklightApplied ? "ok" : "FAILED")} ({result.Summary})");
        return 0;
    }

    /// <summary>Runs an operation with admin rights. Direct when elevated,
    /// otherwise a one-shot elevated copy of this exe (`--oem-op`).</summary>
    public static bool RunWithElevation(string operation)
    {
        if (BootTaskService.IsElevated())
        {
            return RunCli(operation) == 0;
        }

        var exe = Environment.ProcessPath;
        if (exe is null)
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--oem-op {operation}",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            process.WaitForExit(600000);
            App.Log($"oem: elevated '{operation}' exited {process.ExitCode}");
            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            App.Log($"oem: elevated '{operation}' failed - {ex.Message}");
            return false;
        }
    }

    // ---------------------------------------------------------------- plumbing

    private static (string State, string StartMode) QueryService(string name)
    {
        // sc.exe parsing (ServiceController lives in a NuGet package this
        // project does not reference; sc query/qc output is stable).
        try
        {
            var q = RunToolCapture("sc.exe", $"query \"{name}\"", timeoutMs: 15000);
            var state = "NotInstalled";
            foreach (var line in q.Split('\n'))
            {
                if (line.Contains("STATE", StringComparison.OrdinalIgnoreCase))
                {
                    var after = line[(line.IndexOf(':') + 1)..].Trim();
                    var num = after.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                    state = num switch
                    {
                        "2" => "Running",
                        "1" => "Stopped",
                        "4" => "Running",
                        "3" => "Start Pending",
                        _ => after.Trim(),
                    };
                }
            }

            var qc = RunToolCapture("sc.exe", $"qc \"{name}\"", timeoutMs: 15000);
            var startMode = "Unknown";
            foreach (var line in qc.Split('\n'))
            {
                if (line.Contains("START_TYPE", StringComparison.OrdinalIgnoreCase))
                {
                    var after = line[(line.IndexOf(':') + 1)..].Trim();
                    startMode = after switch
                    {
                        var s when s.Contains("AUTO_START") => "Auto",
                        var s when s.Contains("DEMAND_START") => "Manual",
                        var s when s.Contains("DISABLED") => "Disabled",
                        var s when s.Contains("BOOT_START") => "Boot",
                        var s when s.Contains("SYSTEM_START") => "System",
                        _ => after,
                    };
                }
            }

            return (state, startMode);
        }
        catch (Exception)
        {
            return ("NotInstalled", "Unknown");
        }
    }

    private static string QueryTask(string taskPath)
    {
        // NOTE: no shell redirection in the arguments — ProcessStartInfo passes
        // "2>nul" through as a LITERAL argument (caught live: both UEIP tasks
        // read "Unknown"). The capture already merges stderr.
        var r = RunToolCapture("schtasks.exe", $"/Query /TN \"{taskPath.TrimStart('\\')}\" /FO LIST", timeoutMs: 15000);
        foreach (var line in r.Split('\n'))
        {
            if (line.StartsWith("Status:", StringComparison.OrdinalIgnoreCase))
            {
                return line["Status:".Length..].Trim();
            }
        }
        return "Unknown";
    }

    private static Process? FindFnKeyProcess() =>
        Process.GetProcessesByName(FnKeyProcessName).FirstOrDefault();

    private static bool PackageFamilyPresent(string family)
    {
        try
        {
            var manager = new Windows.Management.Deployment.PackageManager();
            var pkgs = manager.FindPackagesForUser(string.Empty);
            return pkgs.Any(p => p.Id.FamilyName == family);
        }
        catch (Exception ex)
        {
            App.Log("oem: package query failed: " + ex.Message);
            return false;
        }
    }

    private static bool RemovePackageByFamily(string family)
    {
        try
        {
            var manager = new Windows.Management.Deployment.PackageManager();
            var pkg = manager.FindPackagesForUser(string.Empty)
                .FirstOrDefault(p => p.Id.FamilyName == family);
            if (pkg is null)
            {
                return true;
            }

            var op = manager.RemovePackageAsync(pkg.Id.FullName);
            // Block until finished (called off the UI thread only).
            while (op.Status == Windows.Foundation.AsyncStatus.Started)
            {
                Thread.Sleep(200);
            }
            if (op.Status != Windows.Foundation.AsyncStatus.Completed)
            {
                var err = op.ErrorCode?.Message ?? "unknown error";
                App.Log($"oem: RemovePackage {family} failed: {err}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"oem: RemovePackage {family} threw: {ex.Message}");
            return false;
        }
    }

    private static bool MsiProductPresent(string productCode)
    {
        // Direct uninstall-key existence check — the MSI may be registered under
        // HKLM Software or Wow6432Node (32-bit MSIs) depending on the package.
        // The Installer\Products keys use compressed (transposed) GUIDs, so a
        // /f search on the raw code misses.
        foreach (var root in new[]
                 {
                     @"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall",
                     @"HKLM\Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                 })
        {
            var r = RunToolCapture("reg.exe", $"query \"{root}\\{productCode}\" /v DisplayName", timeoutMs: 15000);
            if (r.Contains("DisplayName", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static int RunTool(string fileName, string arguments)
    {
        // Runs inside an ELEVATED context only (elevated GUI or the --oem-op
        // one-shot); never elevates per-call (UAC storms).
        try
        {
            using var p = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            p?.WaitForExit(30000);
            return p?.ExitCode ?? -1;
        }
        catch (Exception ex)
        {
            App.Log($"oem: {fileName} {arguments} failed: {ex.Message}");
            return -1;
        }
    }

    private static string RunToolCapture(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            var text = p?.StandardOutput.ReadToEnd() + p?.StandardError.ReadToEnd();
            p?.WaitForExit(timeoutMs);
            return text ?? "";
        }
        catch (Exception ex)
        {
            App.Log($"oem: capture {fileName} failed: {ex.Message}");
            return "";
        }
    }

    private static StashRecord? TryLoadRecord()
    {
        try
        {
            if (!File.Exists(StashRecordPath))
            {
                return null;
            }
            return JsonSerializer.Deserialize<StashRecord>(File.ReadAllText(StashRecordPath));
        }
        catch (Exception ex)
        {
            App.Log("oem: stash record unreadable: " + ex.Message);
            return null;
        }
    }

    private static void SaveRecord(StashRecord record)
    {
        try
        {
            Directory.CreateDirectory(StateStore.Directory);
            File.WriteAllText(StashRecordPath, JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            App.Log("oem: stash record save failed: " + ex.Message);
        }
    }
}
