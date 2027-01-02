using System.Diagnostics;
using System.Management;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;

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
/// Stash (CLEV-46) additionally blocks the stock stack from OPENING at all
/// while stashed: every stock executable gets an Image File Execution Options
/// "Debugger" blocker (the helper's `--stock-blocked` mode logs and exits, so
/// the target never runs), the elevated helper watchdog kills anything whose
/// image path is under the stock directories (WindowsApps\CLEVOCO.*,
/// ControlCenter\), and extra autostart surfaces (other scheduled tasks, Run /
/// RunOnce values, Startup-folder shortcuts, AppX StartupTasks) are backed up
/// and disabled. Restore undoes every layer from the recorded state.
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
    public static string WatchdogStatePath => Path.Combine(StateStore.Directory, "oem-block.ini");

    // ---- full stock block (CLEV-46) -----------------------------------------

    public const string HelperExeName = "KBInsydeColours.exe";
    public const string StockBlockedArgument = "--stock-blocked";
    public const string WatchdogStateFileName = "oem-block.ini";
    private const string IfeoSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";

    // Our own components are never blocked or killed, even if a future layout
    // puts them beside the stock stack.
    public static readonly string[] ProtectedProcessNames = { "PackagedCocoa.exe", "KBInsydeColours.exe", "GpuWorker.exe" };

    // Curated IFEO block list: every stock executable whose image name is
    // specific enough not to collide with unrelated software (live inventory
    // 2026-01-02: all 36 names have no existing IFEO key). IFEO matches by
    // image basename only, so generic names are deliberately left to the
    // helper's path-based watchdog (see StockIfeoExcludedExeNames).
    public static readonly string[] StockBlockedExeNames =
    {
        "AddFn.exe", "BGExecu.exe", "CC30_BG.exe", "CC40.exe", "CClnk.exe", "CMSIFile.exe",
        "COUWP.exe", "ClearR0_1.02.exe", "ControlGPU.exe", "CustomizeItem.exe", "DCHUService.exe",
        "FnKey.exe", "HKClipSvc.exe", "HKFltrInstaller.exe", "HyCcd.exe", "ImeMode.exe",
        "LaunchFnkey.exe", "LoadUI.exe", "ME_PG_DISABLED.exe", "MSPower_Device.exe",
        "MovieRuntime.exe", "OSFD.exe", "PCC.exe", "PCI5X17_R.exe", "PopUI.exe", "PreCC30.exe",
        "RemoveAPP.exe", "SoundBoostControl.exe", "TPStatus.exe", "WKEVENT.exe", "WKGPU.exe",
        "WKRECLAIM.exe", "WKUNBLOCK.exe", "WakePanelUp_Hook.exe", "WarningWindow.exe",
        "perkeyhook.exe",
    };

    // Stock executables without an IFEO entry:
    // - cc30wk.exe: the helper stages its own copy to %LOCALAPPDATA%\ClevoKb\gpu
    //   for the app's dGPU switch; IFEO is name-based and would block that copy
    //   too. Stock-path copies are still killed by the watchdog.
    // - generic names (devcon/clean/Config/ON/OFF/Rem/REIN/ColorProfile/
    //   RunAutoInstall) could collide with unrelated software; the watchdog
    //   blocks every process under the stock directories by path.
    public static readonly string[] StockIfeoExcludedExeNames =
    {
        "cc30wk.exe", "devcon.exe", "clean.exe", "Config.exe", "ON.exe", "OFF.exe", "Rem.exe",
        "REIN.exe", "ColorProfile.exe", "RunAutoInstall.exe",
    };

    // ---------------------------------------------------------------- model

    public enum OverallStatus { NotInstalled, Uninstalled, Running, Stashed, StoppedOnly, Mixed }

    public sealed record ItemState(string Name, string State, string Detail);

    public sealed class OemStatus
    {
        public OverallStatus Overall { get; set; }
        public int BlockedExecutableCount { get; set; }
        public bool WatchdogActive { get; set; }
        public int WatchdogKills { get; set; }
        public string OverallText => Overall switch
        {
            OverallStatus.NotInstalled => "Not installed",
            OverallStatus.Uninstalled => "Uninstalled",
            OverallStatus.Running => "Running",
            OverallStatus.Stashed => BlockedExecutableCount > 0 ? "Stashed (stock fully blocked)" : "Stashed (disabled)",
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

        // ---- CLEV-46 block layers (absent in older records; nullable) ----
        public int SchemaVersion { get; set; } = 1;
        public string? HelperPath { get; set; }
        public List<IfeoBlockEntry>? IfeoEntries { get; set; }
        public List<StockExeInfo>? StockExecutables { get; set; }
        public List<string>? BlockedNames { get; set; }
        public Dictionary<string, string>? ExtraTaskStates { get; set; }
        public List<RunEntryBackup>? RemovedRunEntries { get; set; }
        public List<StartupFileBackup>? MovedStartupFiles { get; set; }
        public List<StartupTaskBackup>? DisabledStartupTasks { get; set; }
        public List<StartupApprovedInfo>? StartupApprovedInventory { get; set; }
    }

    private sealed class IfeoBlockEntry
    {
        public string Name { get; set; } = "";
        public string View { get; set; } = "64";          // "64" native / "32" WOW6432Node
        public string RegistryPath { get; set; } = "";    // under HKLM (view-selected)
        public bool KeyExisted { get; set; }
        public bool DebuggerExisted { get; set; }
        public string? PreviousDebugger { get; set; }
        public string? DebuggerValue { get; set; }
        public bool Added { get; set; }
    }

    private sealed class StockExeInfo
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public string Source { get; set; } = "";
    }

    private sealed class RunEntryBackup
    {
        public string Hive { get; set; } = "HKLM";
        public string View { get; set; } = "64";
        public string SubKey { get; set; } = "";
        public string ValueName { get; set; } = "";
        public string ValueData { get; set; } = "";
        public string ValueKind { get; set; } = "String";
    }

    private sealed class StartupFileBackup
    {
        public string OriginalPath { get; set; } = "";
        public string BackupPath { get; set; } = "";
        public string Target { get; set; } = "";
    }

    private sealed class StartupTaskBackup
    {
        public string PackageFamily { get; set; } = "";
        public string TaskId { get; set; } = "";
        public bool EnabledInManifest { get; set; }
        public string RegistryPath { get; set; } = "";
        public bool StateExisted { get; set; }
        public int? PreviousState { get; set; }
        public bool Disabled { get; set; }
    }

    private sealed class StartupApprovedInfo
    {
        public string Hive { get; set; } = "";
        public string SubKey { get; set; } = "";
        public string ValueName { get; set; } = "";
        public string DataHex { get; set; } = "";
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

        // CLEV-46 block layers, verified live (registry + helper state file).
        var blockedNames = record is null ? 0 : CountInstalledIfeoBlocks(record);
        var (watchdogActive, watchdogKills) = ReadWatchdogState();
        status.BlockedExecutableCount = blockedNames;
        status.WatchdogActive = watchdogActive;
        status.WatchdogKills = watchdogKills;
        status.Items.Add(new ItemState("Stock executable block",
            blockedNames > 0
                ? $"{blockedNames} blocked; watchdog {(watchdogActive ? "active" : "inactive")}"
                    + (watchdogKills > 0 ? $" ({watchdogKills} kills)" : "")
                : "Not active",
            blockedNames > 0 ? "IFEO Debugger blockers + helper watchdog" : "no IFEO blockers recorded"));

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
            if (blockedNames > 0)
            {
                status.StashRecordNote += $" Stock CCC is fully blocked from opening while stashed ({blockedNames} executables blocked via IFEO; helper watchdog {(watchdogActive ? "active" : "not detected")}). Restore removes the block and re-enables the stock stack.";
            }
        }

        return status;
    }

    // ---------------------------------------------------------------- operations

    /// <summary>Stops + disables everything stock and blocks stock executables
    /// from opening (IFEO + helper watchdog + autostart surfaces), keeping
    /// packages installed. Reversible via Restore.</summary>
    public static int Stash()
    {
        var existing = TryLoadRecord();
        if (existing is not null)
        {
            App.Log("oem: stash skipped (a stash record already exists — Restore first; not overwriting)");
            return 0;
        }

        var record = new StashRecord { CreatedUtc = DateTime.UtcNow, SchemaVersion = 2 };
        App.Log("oem: stash begin (full stock block)");

        // ---- 1) read-only inventory + backup plan (no mutations yet) ----
        foreach (var name in ServiceNames)
        {
            var (state, startMode) = QueryService(name);
            record.ServiceStartModes[name] = startMode;
            record.ServiceStates[name] = state;
            App.Log($"oem: inventory service {name} state={state} start={startMode}");
        }

        foreach (var task in TaskNames)
        {
            var state = QueryTask(task);
            record.TaskStates[task] = state;
            App.Log($"oem: inventory task {task} status={state}");
        }

        var fnKey = FindFnKeyProcess();
        record.FnKeyWasRunning = fnKey is not null;
        App.Log($"oem: inventory fnkey running={(fnKey is not null ? "yes pid=" + fnKey.Id : "no")}");

        var packageLines = new List<string>();
        var startupTasks = new List<StartupTaskBackup>();
        var exes = EnumerateStockExecutables(packageLines, startupTasks);
        record.StockExecutables = exes;
        foreach (var line in packageLines)
        {
            App.Log("oem: inventory " + line);
        }
        foreach (var exe in exes)
        {
            App.Log($"oem: inventory exe {exe.Path}");
        }
        var stockNames = exes.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        App.Log($"oem: inventory stock-exes files={exes.Count} names={stockNames.Count} ifeo-planned={StockBlockedExeNames.Length} ifeo-skipped={string.Join(",", StockIfeoExcludedExeNames)}");

        var helperPath = ResolveHelperPath();
        var debuggerValue = helperPath is null ? "" : "\"" + helperPath + "\" " + StockBlockedArgument;
        record.HelperPath = helperPath;
        record.BlockedNames = StockBlockedExeNames.ToList();
        record.IfeoEntries = new List<IfeoBlockEntry>();
        if (helperPath is null)
        {
            App.Log("oem: stash WARNING helper exe KBInsydeColours.exe not found beside app; IFEO blockers cannot be installed");
        }
        else
        {
            foreach (var name in StockBlockedExeNames)
            {
                foreach (var view in new[] { "64", "32" })
                {
                    var entry = new IfeoBlockEntry
                    {
                        Name = name,
                        View = view,
                        RegistryPath = IfeoSubKey + "\\" + name,
                        DebuggerValue = debuggerValue,
                    };
                    try
                    {
                        using var baseKey = OpenBase("HKLM", view);
                        using var key = baseKey.OpenSubKey(entry.RegistryPath, writable: false);
                        var prior = key?.GetValue("Debugger") as string;
                        var ownLeftover = prior is not null
                            && prior.Contains(StockBlockedArgument, StringComparison.OrdinalIgnoreCase)
                            && prior.Contains(HelperExeName, StringComparison.OrdinalIgnoreCase);
                        if (ownLeftover)
                        {
                            // Leftover blocker from a stash whose record was lost:
                            // treat our own key/value as absent so Restore removes it.
                            entry.KeyExisted = key is not null && (key.ValueCount > 1 || key.SubKeyCount > 0);
                            entry.DebuggerExisted = false;
                            entry.PreviousDebugger = null;
                        }
                        else
                        {
                            entry.KeyExisted = key is not null;
                            entry.DebuggerExisted = prior is not null;
                            entry.PreviousDebugger = prior;
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Log($"oem: inventory ifeo {name} view={view} query failed: {ex.Message}");
                    }
                    record.IfeoEntries.Add(entry);
                }
            }
            App.Log($"oem: inventory ifeo-plan keys={record.IfeoEntries.Count} names={StockBlockedExeNames.Length} debugger={debuggerValue}");
        }

        record.ExtraTaskStates = CollectExtraStockTasks();
        record.RemovedRunEntries = CollectStockRunEntries();
        record.MovedStartupFiles = CollectStockStartupFiles(stockNames);
        record.DisabledStartupTasks = startupTasks;
        record.StartupApprovedInventory = CollectStartupApprovedInventory();

        // ---- 2) save the record early: arms the helper watchdog within ~250 ms
        //         and keeps Restore crash-safe if a later step fails ----
        SaveRecord(record);
        App.Log("oem: stash record saved (block layers backed up; watchdog arms on next helper tick)");

        // ---- 3) mutations ----
        var failures = new List<string>();

        foreach (var name in ServiceNames)
        {
            var (state, _) = QueryService(name);
            if (state == "Running" || state == "Start Pending" || state == "Pause Pending")
            {
                RunTool("sc.exe", $"stop \"{name}\"");
            }
            RunTool("sc.exe", $"config \"{name}\" start= disabled");
        }

        foreach (var task in TaskNames)
        {
            RunTool("schtasks.exe", $"/Change /TN \"{task}\" /DISABLE");
        }

        DisableExtraStockTasks(record.ExtraTaskStates);

        if (record.RemovedRunEntries is not null)
        {
            foreach (var entry in record.RemovedRunEntries)
            {
                if (DeleteRunEntry(entry))
                {
                    App.Log($"oem: removed startup run entry {entry.Hive} view={entry.View} {entry.SubKey}\\{entry.ValueName} = {entry.ValueData}");
                }
                else
                {
                    failures.Add("run:" + entry.ValueName);
                }
            }
        }

        if (record.MovedStartupFiles is not null)
        {
            foreach (var file in record.MovedStartupFiles)
            {
                try
                {
                    var backupDir = Path.GetDirectoryName(file.BackupPath);
                    if (!string.IsNullOrEmpty(backupDir))
                    {
                        Directory.CreateDirectory(backupDir);
                    }
                    if (File.Exists(file.OriginalPath))
                    {
                        File.Move(file.OriginalPath, file.BackupPath, overwrite: true);
                        App.Log($"oem: moved stock startup shortcut {file.OriginalPath} -> {file.BackupPath}");
                    }
                }
                catch (Exception ex)
                {
                    failures.Add("startup:" + Path.GetFileName(file.OriginalPath));
                    App.Log("oem: move stock startup shortcut failed: " + ex.Message);
                }
            }
        }

        DisableAppxStartupTasks(record.DisabledStartupTasks);

        // Install the IFEO Debugger blockers (both registry views).
        var addedKeys = 0;
        if (record.IfeoEntries is not null)
        {
            foreach (var entry in record.IfeoEntries)
            {
                entry.Added = false;
                try
                {
                    using var baseKey = OpenBase("HKLM", entry.View);
                    using var key = baseKey.CreateSubKey(entry.RegistryPath, writable: true);
                    if (key is not null)
                    {
                        key.SetValue("Debugger", entry.DebuggerValue ?? debuggerValue, RegistryValueKind.String);
                        entry.Added = true;
                        addedKeys++;
                    }
                }
                catch (Exception ex)
                {
                    App.Log($"oem: IFEO add failed {entry.Name} view={entry.View}: {ex.Message}");
                }
            }
        }
        var blockedNames = record.IfeoEntries?.Where(e => e.Added).Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() ?? 0;
        App.Log($"oem: IFEO blockers installed names={blockedNames} keys={addedKeys} debugger={debuggerValue}");
        if (blockedNames == 0)
        {
            failures.Add("ifeo");
        }

        // Close every running stock process (path-based; never our three).
        var killed = KillStockProcesses();

        // Persist the actual results (record stays compatible with old readers).
        SaveRecord(record);

        App.Log($"oem: stash complete (services disabled, tasks disabled, {blockedNames} stock executables blocked via {addedKeys} IFEO keys, {killed} stock processes closed, watchdog armed; failures=[{string.Join(", ", failures)}])");
        return failures.Count == 0 ? 0 : 2;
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

    /// <summary>Undoes a Stash from the saved record (exact original start modes,
    /// removes the IFEO blockers + watchdog, restores autostart surfaces).</summary>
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

        // 1) Remove the block layers that could prevent stock processes from
        //    starting (IFEO first, then autostart surfaces). Extra tasks are
        //    re-enabled after the watchdog is disarmed so they cannot spawn a
        //    stock process while the record still exists.
        RestoreIfeo(record);
        RestoreRunEntries(record);
        RestoreStartupFiles(record);
        RestoreAppxStartupTasks(record);

        // 2) Restore service start modes (config only; started after disarm)
        //    and primary task enable/disable states.
        var servicesToStart = new List<string>();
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
                servicesToStart.Add(name);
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

        // 3) Disarm the helper watchdog by removing the stash record and wait
        //    until it observes the deletion (oem-block.ini Active=0) before
        //    anything stock is allowed to start.
        File.Delete(StashRecordPath);
        WaitForWatchdogDisarm(3000);

        // 4) Re-enable extra stock tasks, start the recorded services and
        //    relaunch FnKey (stock FnKey startup resets the EC fan mode; the
        //    Settings page re-applies the user's fan config afterwards).
        RestoreExtraStockTasks(record);

        foreach (var name in servicesToStart)
        {
            RunTool("sc.exe", $"start \"{name}\"");
        }

        if (record.FnKeyWasRunning && PackageFamilyPresent(FnHotkeyPackageFamily))
        {
            LaunchFnKey();
            fnKeyRelaunched = true;
        }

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

        KillStockProcesses();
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

        var record = TryLoadRecord();
        if (record is not null)
        {
            // Never leave IFEO blockers / moved autostart entries behind when
            // the stash record is removed by Uninstall.
            RestoreIfeo(record);
            RestoreRunEntries(record);
            RestoreStartupFiles(record);
            RestoreAppxStartupTasks(record);
            RestoreExtraStockTasks(record);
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

    // ---------------------------------------------------------------- full stock block plumbing

    private static string? ResolveHelperPath()
    {
        var baseDir = AppContext.BaseDirectory;
        foreach (var candidate in new[]
                 {
                     Path.Combine(baseDir, HelperExeName),
                     Path.Combine(baseDir, "..", HelperExeName),
                 })
        {
            var full = Path.GetFullPath(candidate);
            if (File.Exists(full))
            {
                return full;
            }
        }
        return null;
    }

    private static RegistryKey OpenBase(string hive, string view)
    {
        var hiveKind = hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase)
            ? RegistryHive.CurrentUser
            : RegistryHive.LocalMachine;
        var viewKind = view == "32" ? RegistryView.Registry32 : RegistryView.Registry64;
        return RegistryKey.OpenBaseKey(hiveKind, viewKind);
    }

    private static (string PackagePrefix, string ControlCenterPrefix) StockPrefixes()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrEmpty(pf))
        {
            pf = @"C:\Program Files";
        }
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (string.IsNullOrEmpty(pf86))
        {
            pf86 = @"C:\Program Files (x86)";
        }
        return (Path.Combine(pf, "WindowsApps", "CLEVOCO."), Path.Combine(pf86, "ControlCenter") + "\\");
    }

    private static bool IsStockPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        var p = path.Trim().Trim('"');
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            p = p[4..];
        }
        var (packagePrefix, controlCenterPrefix) = StockPrefixes();
        return p.StartsWith(packagePrefix, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(controlCenterPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsStockPath(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        var (packagePrefix, controlCenterPrefix) = StockPrefixes();
        return text.Contains(packagePrefix, StringComparison.OrdinalIgnoreCase)
            || text.Contains(controlCenterPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractExecutablePath(string commandLine)
    {
        var text = Environment.ExpandEnvironmentVariables(commandLine.Trim());
        if (text.Length == 0)
        {
            return "";
        }
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : text.Trim('"');
        }
        var exeIndex = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIndex >= 0)
        {
            return text[..(exeIndex + 4)].Trim();
        }
        var space = text.IndexOf(' ');
        return space > 0 ? text[..space] : text;
    }

    // ---- inventory (live, read-only; logged to gui.log at Stash time) ----

    private static List<StockExeInfo> EnumerateStockExecutables(List<string> packageLines, List<StartupTaskBackup> startupTasks)
    {
        var results = new List<StockExeInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ScanDir(string root, string source)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                return;
            }
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.exe", SearchOption.AllDirectories))
                {
                    if (!seenPaths.Add(file))
                    {
                        continue;
                    }
                    results.Add(new StockExeInfo { Name = Path.GetFileName(file), Path = file, Source = source });
                }
            }
            catch (Exception ex)
            {
                App.Log($"oem: inventory exe scan failed for {root}: {ex.Message}");
            }
        }

        try
        {
            var manager = new Windows.Management.Deployment.PackageManager();
            foreach (var pkg in manager.FindPackagesForUser(string.Empty))
            {
                var id = pkg.Id;
                var isClevo = id.Name.StartsWith("CLEVOCO.", StringComparison.OrdinalIgnoreCase);
                var isAcerUeip = id.FamilyName.Equals(AcerUeipPackageFamily, StringComparison.OrdinalIgnoreCase);
                if (!isClevo && !isAcerUeip)
                {
                    continue;
                }

                var location = "";
                try
                {
                    location = pkg.InstalledLocation?.Path ?? "";
                }
                catch (Exception ex)
                {
                    App.Log($"oem: inventory package {id.Name} location failed: {ex.Message}");
                }

                var version = id.Version;
                packageLines.Add($"package {id.Name} {version.Major}.{version.Minor}.{version.Build}.{version.Revision} family={id.FamilyName} location={location}");
                InspectPackageManifest(id.FamilyName, location, packageLines, startupTasks);
                if (isClevo)
                {
                    ScanDir(location, "package:" + id.Name);
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("oem: inventory package scan failed: " + ex.Message);
        }

        ScanDir(@"C:\Program Files (x86)\ControlCenter", "ControlCenter");
        results.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
        return results;
    }

    private static void InspectPackageManifest(string family, string location, List<string> packageLines, List<StartupTaskBackup> startupTasks)
    {
        if (string.IsNullOrEmpty(location))
        {
            return;
        }
        var manifestPath = Path.Combine(location, "AppxManifest.xml");
        if (!File.Exists(manifestPath))
        {
            packageLines.Add($"manifest {family} missing at {manifestPath}");
            return;
        }

        try
        {
            var doc = XDocument.Load(manifestPath);
            foreach (var app in doc.Descendants().Where(e => e.Name.LocalName == "Application"))
            {
                var appId = app.Attribute("Id")?.Value ?? "";
                var executable = app.Attribute("Executable")?.Value ?? "";
                var entryPoint = app.Attribute("EntryPoint")?.Value ?? "";
                packageLines.Add($"app {family} id={appId} executable={executable} entry={entryPoint}");
            }

            var protocols = 0;
            foreach (var extension in doc.Descendants().Where(e => e.Name.LocalName == "Extension"))
            {
                var category = extension.Attribute("Category")?.Value ?? "";
                if (category.Equals("windows.protocol", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var protocol in extension.Descendants().Where(e => e.Name.LocalName == "Protocol"))
                    {
                        var protocolName = protocol.Attribute("Name")?.Value ?? "";
                        protocols++;
                        var registered = false;
                        try
                        {
                            using var key = Registry.ClassesRoot.OpenSubKey(protocolName);
                            registered = key is not null;
                        }
                        catch
                        {
                            // registration probe is best-effort inventory only
                        }
                        packageLines.Add($"protocol {family} {protocolName} hkcr-registered={registered}");
                    }
                }
                else if (category.Contains("startupTask", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var task in extension.Descendants().Where(e => e.Name.LocalName == "StartupTask"))
                    {
                        var taskId = task.Attribute("TaskId")?.Value ?? "";
                        var enabled = string.Equals(task.Attribute("Enabled")?.Value ?? "true", "true", StringComparison.OrdinalIgnoreCase);
                        var registryPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\"
                            + family + "\\" + taskId;
                        var backup = new StartupTaskBackup
                        {
                            PackageFamily = family,
                            TaskId = taskId,
                            EnabledInManifest = enabled,
                            RegistryPath = registryPath,
                        };
                        try
                        {
                            using var key = Registry.CurrentUser.OpenSubKey(registryPath, writable: false);
                            var state = key?.GetValue("State");
                            if (state is int stateValue)
                            {
                                backup.StateExisted = true;
                                backup.PreviousState = stateValue;
                            }
                        }
                        catch (Exception ex)
                        {
                            packageLines.Add($"startup-task {family} {taskId} state-query-failed: {ex.Message}");
                        }
                        startupTasks.Add(backup);
                        packageLines.Add($"startup-task {family} task={taskId} manifest-enabled={enabled} state-existed={backup.StateExisted} previous-state={(backup.PreviousState?.ToString() ?? "-")}");
                    }
                }
            }
            if (protocols == 0)
            {
                packageLines.Add($"protocol {family} (none declared)");
            }
            if (!startupTasks.Any(t => t.PackageFamily.Equals(family, StringComparison.OrdinalIgnoreCase)))
            {
                packageLines.Add($"startup-task {family} (none declared)");
            }
        }
        catch (Exception ex)
        {
            packageLines.Add($"manifest {family} parse failed: {ex.Message}");
        }
    }

    private static Dictionary<string, string> CollectExtraStockTasks()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scanned = 0;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                App.Log("oem: inventory task scan failed: Schedule.Service unavailable");
                return result;
            }
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            dynamic root = service.GetFolder("\\");
            WalkTaskFolder(root, result, ref scanned);
        }
        catch (Exception ex)
        {
            App.Log("oem: inventory task scan failed: " + ex.Message);
        }
        App.Log($"oem: inventory scan scheduled-tasks scanned={scanned} stock-extra={result.Count} (primary tasks handled separately: {string.Join(", ", TaskNames)})");
        return result;
    }

    private static void WalkTaskFolder(dynamic folder, Dictionary<string, string> stockTasks, ref int scanned)
    {
        try
        {
            dynamic tasks = folder.GetTasks(1); // TASK_ENUM_HIDDEN
            foreach (dynamic task in tasks)
            {
                scanned++;
                try
                {
                    string path = task.Path;
                    bool enabled = task.Enabled;
                    if (TaskNames.Any(t => t.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    if (path.Equals(@"\ClevoKbHelper", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    dynamic actions = task.Definition.Actions;
                    var matches = false;
                    var evidence = "";
                    foreach (dynamic action in actions)
                    {
                        var execute = "";
                        var arguments = "";
                        try { execute = action.Path as string ?? ""; } catch { /* action type without Path */ }
                        try { arguments = action.Arguments as string ?? ""; } catch { /* action type without Arguments */ }
                        if (IsStockPath(execute) || ContainsStockPath(arguments))
                        {
                            matches = true;
                            evidence = (execute + " " + arguments).Trim();
                            break;
                        }
                    }

                    if (matches)
                    {
                        stockTasks[path] = enabled ? "Enabled" : "Disabled";
                        App.Log($"oem: inventory extra-task {path} state={(enabled ? "Enabled" : "Disabled")} action={evidence}");
                    }
                }
                catch (Exception ex)
                {
                    App.Log("oem: inventory task inspect failed: " + ex.Message);
                }
            }

            dynamic subFolders = folder.GetFolders(0);
            foreach (dynamic sub in subFolders)
            {
                WalkTaskFolder(sub, stockTasks, ref scanned);
            }
        }
        catch (Exception ex)
        {
            App.Log("oem: inventory task folder walk failed: " + ex.Message);
        }
    }

    private static (string Folder, string Name) SplitTaskPath(string path)
    {
        var trimmed = path.TrimStart('\\');
        var idx = trimmed.LastIndexOf('\\');
        return idx < 0 ? ("\\", trimmed) : ("\\" + trimmed[..idx], trimmed[(idx + 1)..]);
    }

    private static void DisableExtraStockTasks(Dictionary<string, string>? extraTasks)
    {
        if (extraTasks is null || extraTasks.Count == 0)
        {
            return;
        }
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                return;
            }
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            foreach (var path in extraTasks.Keys)
            {
                try
                {
                    var (folderPath, name) = SplitTaskPath(path);
                    dynamic folder = service.GetFolder(folderPath);
                    dynamic task = folder.GetTask(name);
                    task.Enabled = false;
                    App.Log($"oem: disabled extra stock task {path}");
                }
                catch (Exception ex)
                {
                    App.Log($"oem: disable extra stock task {path} failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("oem: extra stock task disable failed: " + ex.Message);
        }
    }

    private static void RestoreExtraStockTasks(StashRecord record)
    {
        if (record.ExtraTaskStates is null || record.ExtraTaskStates.Count == 0)
        {
            return;
        }
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                return;
            }
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            foreach (var pair in record.ExtraTaskStates)
            {
                try
                {
                    var (folderPath, name) = SplitTaskPath(pair.Key);
                    dynamic folder = service.GetFolder(folderPath);
                    dynamic task = folder.GetTask(name);
                    var enable = pair.Value.Equals("Enabled", StringComparison.OrdinalIgnoreCase);
                    task.Enabled = enable;
                    App.Log($"oem: restored extra stock task {pair.Key} enabled={enable}");
                }
                catch (Exception ex)
                {
                    App.Log($"oem: restore extra stock task {pair.Key} failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("oem: extra stock task restore failed: " + ex.Message);
        }
    }

    private static readonly (string Hive, string View, string SubKey)[] RunLocations =
    {
        ("HKLM", "64", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
        ("HKLM", "64", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce"),
        ("HKLM", "32", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
        ("HKLM", "32", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce"),
        ("HKCU", "64", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
        ("HKCU", "64", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce"),
    };

    private static List<RunEntryBackup> CollectStockRunEntries()
    {
        var result = new List<RunEntryBackup>();
        var checkedKeys = 0;
        var entries = 0;
        foreach (var (hive, view, subKey) in RunLocations)
        {
            try
            {
                using var baseKey = OpenBase(hive, view);
                using var key = baseKey.OpenSubKey(subKey, writable: false);
                if (key is null)
                {
                    continue;
                }
                checkedKeys++;
                foreach (var valueName in key.GetValueNames())
                {
                    entries++;
                    var data = key.GetValue(valueName);
                    var kind = key.GetValueKind(valueName);
                    var text = data as string ?? "";
                    var exe = ExtractExecutablePath(text);
                    if (!IsStockPath(exe))
                    {
                        continue;
                    }
                    result.Add(new RunEntryBackup
                    {
                        Hive = hive,
                        View = view,
                        SubKey = subKey,
                        ValueName = valueName,
                        ValueData = text,
                        ValueKind = kind.ToString(),
                    });
                    App.Log($"oem: inventory run-entry {hive} view={view} {subKey}\\{valueName} = {text}");
                }
            }
            catch (Exception ex)
            {
                App.Log($"oem: inventory run key {hive} view={view} {subKey} failed: {ex.Message}");
            }
        }
        App.Log($"oem: inventory scan run-keys checked={checkedKeys} entries={entries} stock={result.Count}");
        return result;
    }

    private static bool DeleteRunEntry(RunEntryBackup entry)
    {
        try
        {
            using var baseKey = OpenBase(entry.Hive, entry.View);
            using var key = baseKey.OpenSubKey(entry.SubKey, writable: true);
            if (key is null)
            {
                return true;
            }
            key.DeleteValue(entry.ValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"oem: delete run entry {entry.ValueName} failed: {ex.Message}");
            return false;
        }
    }

    private static void RestoreRunEntries(StashRecord record)
    {
        if (record.RemovedRunEntries is null)
        {
            return;
        }
        foreach (var entry in record.RemovedRunEntries)
        {
            try
            {
                using var baseKey = OpenBase(entry.Hive, entry.View);
                using var key = baseKey.CreateSubKey(entry.SubKey, writable: true);
                if (key is null)
                {
                    continue;
                }
                var kind = Enum.TryParse<RegistryValueKind>(entry.ValueKind, ignoreCase: true, out var parsed)
                    ? parsed
                    : RegistryValueKind.String;
                key.SetValue(entry.ValueName, entry.ValueData, kind);
                App.Log($"oem: restored run entry {entry.Hive} view={entry.View} {entry.SubKey}\\{entry.ValueName} = {entry.ValueData}");
            }
            catch (Exception ex)
            {
                App.Log($"oem: restore run entry {entry.ValueName} failed: {ex.Message}");
            }
        }
    }

    private static List<StartupFileBackup> CollectStockStartupFiles(HashSet<string> stockNames)
    {
        var result = new List<StartupFileBackup>();
        var backupRoot = Path.Combine(StateStore.Directory, "oem-stash-backup", "startup");
        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
        };
        var scanned = 0;
        var index = 0;
        foreach (var folder in folders)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                continue;
            }
            string[] files;
            try
            {
                files = Directory.GetFiles(folder);
            }
            catch (Exception ex)
            {
                App.Log($"oem: inventory startup folder {folder} failed: {ex.Message}");
                continue;
            }
            foreach (var file in files)
            {
                scanned++;
                var fileName = Path.GetFileName(file);
                string target = file;
                string args = "";
                if (Path.GetExtension(file).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    (target, args) = ResolveShortcut(file);
                }
                var matches = IsStockPath(target) || ContainsStockPath(args);
                if (!matches && stockNames.Contains(fileName))
                {
                    matches = true;
                }
                if (!matches)
                {
                    continue;
                }
                index++;
                var backupPath = Path.Combine(backupRoot, $"{index:D2}-{fileName}");
                result.Add(new StartupFileBackup { OriginalPath = file, BackupPath = backupPath, Target = target });
                App.Log($"oem: inventory startup-file {file} target={target} args={args}");
            }
        }
        App.Log($"oem: inventory scan startup-folders checked=2 files={scanned} stock={result.Count}");
        return result;
    }

    private static (string Target, string Arguments) ResolveShortcut(string lnkPath)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null)
            {
                return ("", "");
            }
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            var target = shortcut.TargetPath as string ?? "";
            var args = shortcut.Arguments as string ?? "";
            return (target, args);
        }
        catch
        {
            return ("", "");
        }
    }

    private static void RestoreStartupFiles(StashRecord record)
    {
        if (record.MovedStartupFiles is null)
        {
            return;
        }
        foreach (var file in record.MovedStartupFiles)
        {
            try
            {
                if (!File.Exists(file.BackupPath))
                {
                    continue;
                }
                if (File.Exists(file.OriginalPath))
                {
                    App.Log($"oem: restore startup shortcut skipped (already exists) {file.OriginalPath}");
                    continue;
                }
                var dir = Path.GetDirectoryName(file.OriginalPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.Move(file.BackupPath, file.OriginalPath);
                App.Log($"oem: restored startup shortcut {file.OriginalPath}");
            }
            catch (Exception ex)
            {
                App.Log("oem: restore startup shortcut failed: " + ex.Message);
            }
        }

        try
        {
            var backupDir = Path.Combine(StateStore.Directory, "oem-stash-backup", "startup");
            if (Directory.Exists(backupDir) && !Directory.EnumerateFileSystemEntries(backupDir).Any())
            {
                Directory.Delete(backupDir, recursive: false);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private static void DisableAppxStartupTasks(List<StartupTaskBackup>? tasks)
    {
        if (tasks is null || tasks.Count == 0)
        {
            return;
        }
        foreach (var task in tasks)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(task.RegistryPath, writable: true);
                if (key is null)
                {
                    continue;
                }
                // StartupTask state: 1 = disabled, 2 = enabled.
                key.SetValue("State", 1, RegistryValueKind.DWord);
                task.Disabled = true;
                App.Log($"oem: disabled AppX startup task {task.PackageFamily}\\{task.TaskId} (State=1)");
            }
            catch (Exception ex)
            {
                App.Log($"oem: disable AppX startup task {task.PackageFamily}\\{task.TaskId} failed: {ex.Message}");
            }
        }
    }

    private static void RestoreAppxStartupTasks(StashRecord record)
    {
        if (record.DisabledStartupTasks is null)
        {
            return;
        }
        foreach (var task in record.DisabledStartupTasks)
        {
            if (!task.Disabled)
            {
                continue;
            }
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(task.RegistryPath, writable: true);
                if (key is null)
                {
                    continue;
                }
                if (task.StateExisted && task.PreviousState is int previous)
                {
                    key.SetValue("State", previous, RegistryValueKind.DWord);
                    App.Log($"oem: restored AppX startup task {task.PackageFamily}\\{task.TaskId} State={previous}");
                }
                else
                {
                    key.DeleteValue("State", throwOnMissingValue: false);
                    App.Log($"oem: restored AppX startup task {task.PackageFamily}\\{task.TaskId} (removed State)");
                }
            }
            catch (Exception ex)
            {
                App.Log($"oem: restore AppX startup task {task.PackageFamily}\\{task.TaskId} failed: {ex.Message}");
            }
        }
    }

    private static List<StartupApprovedInfo> CollectStartupApprovedInventory()
    {
        var result = new List<StartupApprovedInfo>();
        var locations = new[]
        {
            ("HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"),
            ("HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32"),
            ("HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"),
            ("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"),
            ("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32"),
            ("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"),
        };
        var stockHints = StockBlockedExeNames
            .Concat(StockIfeoExcludedExeNames)
            .Concat(new[] { "FnKey", "CC40", "Clevo", "ControlCenter", "clevofnkey" })
            .ToArray();
        var scanned = 0;
        var matched = 0;
        foreach (var (hive, subKey) in locations)
        {
            try
            {
                using var baseKey = OpenBase(hive, "64");
                using var key = baseKey.OpenSubKey(subKey, writable: false);
                if (key is null)
                {
                    continue;
                }
                foreach (var name in key.GetValueNames())
                {
                    scanned++;
                    if (!stockHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    var data = key.GetValue(name);
                    var bytes = data as byte[] ?? Array.Empty<byte>();
                    var hex = Convert.ToHexString(bytes);
                    matched++;
                    result.Add(new StartupApprovedInfo { Hive = hive, SubKey = subKey, ValueName = name, DataHex = hex });
                    App.Log($"oem: inventory startup-approved {hive} {subKey}\\{name} = {hex}");
                }
            }
            catch (Exception ex)
            {
                App.Log($"oem: inventory startup-approved {hive} {subKey} failed: {ex.Message}");
            }
        }
        App.Log($"oem: inventory scan startup-approved scanned={scanned} stock={matched}");
        return result;
    }

    private static int KillStockProcesses()
    {
        var killed = 0;
        var seen = new HashSet<int>();
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\CIMV2", "SELECT ProcessId, Name, ExecutablePath FROM Win32_Process");
            foreach (var obj in searcher.Get())
            {
                using var mo = (ManagementObject)obj;
                int pid;
                try
                {
                    pid = Convert.ToInt32(mo["ProcessId"]);
                }
                catch
                {
                    continue;
                }
                if (pid <= 4 || pid == Environment.ProcessId || !seen.Add(pid))
                {
                    continue;
                }
                var name = mo["Name"] as string ?? "";
                var path = mo["ExecutablePath"] as string ?? "";
                if (ProtectedProcessNames.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                if (!IsStockPath(path))
                {
                    continue;
                }
                TryKillStockProcess(pid, name, path, ref killed);
            }
        }
        catch (Exception ex)
        {
            App.Log("oem: stock process enumeration (WMI) failed: " + ex.Message);
        }

        // Fallback for FnKey even when WMI could not report its path.
        try
        {
            foreach (var process in Process.GetProcessesByName(FnKeyProcessName))
            {
                using (process)
                {
                    if (!seen.Add(process.Id))
                    {
                        continue;
                    }
                    TryKillStockProcess(process.Id, process.ProcessName + ".exe", "", ref killed);
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("oem: FnKey fallback close failed: " + ex.Message);
        }
        return killed;
    }

    private static void TryKillStockProcess(int pid, string name, string path, ref int killed)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill();
            process.WaitForExit(1500);
            killed++;
            App.Log($"oem: closed stock process {name} (pid {pid}) path={path}");
        }
        catch (Exception ex)
        {
            App.Log($"oem: close stock process {name} (pid {pid}) failed: {ex.Message}");
        }
    }

    private static int CountInstalledIfeoBlocks(StashRecord record)
    {
        if (record.IfeoEntries is null || record.IfeoEntries.Count == 0)
        {
            return 0;
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in record.IfeoEntries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }
            try
            {
                using var baseKey = OpenBase("HKLM", entry.View);
                using var key = baseKey.OpenSubKey(entry.RegistryPath, writable: false);
                var current = key?.GetValue("Debugger") as string ?? "";
                if (current.Contains(StockBlockedArgument, StringComparison.OrdinalIgnoreCase)
                    && current.Contains(HelperExeName, StringComparison.OrdinalIgnoreCase))
                {
                    names.Add(entry.Name);
                }
            }
            catch
            {
                // unreadable key counts as not blocked
            }
        }
        return names.Count;
    }

    private static (bool Active, int Kills) ReadWatchdogState()
    {
        try
        {
            if (!File.Exists(WatchdogStatePath))
            {
                return (false, 0);
            }
            var active = ReadIniValue(WatchdogStatePath, "StashBlock", "Active") == "1";
            var updated = long.TryParse(ReadIniValue(WatchdogStatePath, "StashBlock", "Updated"), out var u) ? u : 0;
            var kills = int.TryParse(ReadIniValue(WatchdogStatePath, "StashBlock", "Kills"), out var k) ? k : 0;
            var now = Environment.TickCount64;
            var fresh = updated > 0 && now >= updated && now - updated < 15000;
            return (active && fresh, kills);
        }
        catch
        {
            return (false, 0);
        }
    }

    private static string ReadIniValue(string path, string section, string key)
    {
        try
        {
            var current = "";
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                {
                    continue;
                }
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    current = line[1..^1];
                    continue;
                }
                if (!current.Equals(section, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }
                if (line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    return line[(eq + 1)..].Trim();
                }
            }
        }
        catch
        {
            // unreadable state file reads as absent
        }
        return "";
    }

    private static void WaitForWatchdogDisarm(int timeoutMs)
    {
        // Give the helper at least one poll interval (250 ms) to observe the
        // removed record before any stock process is allowed to start.
        Thread.Sleep(400);
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (!File.Exists(WatchdogStatePath))
            {
                return;
            }
            if (ReadIniValue(WatchdogStatePath, "StashBlock", "Active") == "0")
            {
                return;
            }
            if (long.TryParse(ReadIniValue(WatchdogStatePath, "StashBlock", "Updated"), out var tick))
            {
                var now = Environment.TickCount64;
                if (now >= tick && now - tick > 15000)
                {
                    // Stale state file from a dead helper: no watchdog running.
                    return;
                }
            }
            Thread.Sleep(100);
        }
        App.Log("oem: restore watchdog disarm wait timed out; continuing");
    }

    private static void RestoreIfeo(StashRecord record)
    {
        if (record.IfeoEntries is null)
        {
            return;
        }
        var removed = 0;
        var restored = 0;
        foreach (var entry in record.IfeoEntries)
        {
            try
            {
                using var baseKey = OpenBase("HKLM", entry.View);
                using var key = baseKey.OpenSubKey(entry.RegistryPath, writable: true);
                if (key is null)
                {
                    continue;
                }

                if (entry.KeyExisted)
                {
                    if (entry.DebuggerExisted && entry.PreviousDebugger is not null)
                    {
                        key.SetValue("Debugger", entry.PreviousDebugger, RegistryValueKind.String);
                        restored++;
                        App.Log($"oem: restore IFEO {entry.Name} view={entry.View} previous Debugger restored");
                    }
                    else
                    {
                        key.DeleteValue("Debugger", throwOnMissingValue: false);
                        removed++;
                        App.Log($"oem: restore IFEO {entry.Name} view={entry.View} Debugger value removed (key kept)");
                    }
                }
                else
                {
                    key.DeleteValue("Debugger", throwOnMissingValue: false);
                    var empty = key.ValueCount == 0 && key.SubKeyCount == 0;
                    key.Close();
                    if (empty)
                    {
                        using var parent = baseKey.OpenSubKey(IfeoSubKey, writable: true);
                        parent?.DeleteSubKey(entry.Name, throwOnMissingSubKey: false);
                    }
                    removed++;
                    App.Log($"oem: restore IFEO {entry.Name} view={entry.View} key removed");
                }
            }
            catch (Exception ex)
            {
                App.Log($"oem: restore IFEO {entry.Name} view={entry.View} failed: {ex.Message}");
            }
        }
        App.Log($"oem: IFEO restore done (removed={removed}, restored={restored})");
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
