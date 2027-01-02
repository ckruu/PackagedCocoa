using System.Diagnostics;
using ClevoKbGui.Controls;
using Microsoft.Win32;

namespace ClevoKbGui.Services;

/// <summary>
/// Real Flexikey engine facade (Wave 2). Replaces the Wave 1 placeholder
/// service behind the same <see cref="State"/> + mutator surface the page
/// renders from.
///
/// Storage: PackagedCocoa's own store <c>%LOCALAPPDATA%\ClevoKb\flexikey.xml</c>
/// in CC40's XML schema (never CC40's C:\ComboKey\profile.xml) plus
/// <c>flexikey-macros.xml</c> for recorded mouse macros.
///
/// Ownership: PackagedCocoa is the Flexikey manager while this app runs. The
/// kernel filter driver has a single shared macro table per device and
/// ClearFilterMacro wipes all of it; stock CC40's Flexikey is disabled on this
/// machine (DCHU (1,8)/(1,9) = 0/0) and C:\ComboKey\profile.xml is left
/// untouched. If CC40's Flexikey is enabled later, the last writer wins.
/// </summary>
public sealed class FlexikeyService : IDisposable
{
    public static FlexikeyService Instance { get; } = new();

    private readonly object _gate = new();
    private readonly FlexikeyEngine _engine = new();
    private readonly FlexikeyMouseRecorder _recorder = new();
    private EventLog? _outLog;
    private bool _initialized;
    private bool _statsRunning;
    private int _disposed;

    public FlexikeyState State { get; } = new();

    /// <summary>Raised after any state change (toggle, OutLog sync, profile edit, macro list).</summary>
    public event Action? StateChanged;

    /// <summary>Raised when the Statistics view should re-render (poll tick / reset).</summary>
    public event Action? StatisticsChanged;

    /// <summary>Title + message for the page's error InfoBar.</summary>
    public event Action<string, string>? Error;

    public string StorePath { get; } = Path.Combine(StateStore.Directory, "flexikey.xml");
    public string MacrosPath { get; } = Path.Combine(StateStore.Directory, "flexikey-macros.xml");
    public bool IsStatisticsRunning => _statsRunning;
    public bool IsRecordingMouseMacro => _recorder.IsRecording;
    public string LastError { get; private set; } = "";

    private FlexikeyService()
    {
    }

    // ------------------------------------------------------------ lifecycle

    /// <summary>Loads the store, subscribes the read-only OutLog watcher and
    /// syncs the DCHU enable bits. Idempotent. When Flexikey is enabled in DCHU
    /// the active profile is re-applied to the driver (the kernel macro table is
    /// volatile); when disabled the driver is left untouched.</summary>
    public void Initialize()
    {
        lock (_gate)
        {
            if (_initialized || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            _initialized = true;
            try
            {
                Directory.CreateDirectory(StateStore.Directory);
                LoadStoreLocked();
                SubscribeOutLogLocked();
                SyncFromDchuLocked(apply: true, clearWhenDisabled: false, source: "init");
                App.Log($"flexikey: initialized store={StorePath} profiles={State.Profiles.Count} active='{State.ActiveProfile?.Name}' enabled={State.Enabled} kb={State.KeyboardEnabled} mouse={State.MouseEnabled} macros={State.MouseMacros.Count}");
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                App.Log("flexikey: initialize FAILED: " + ex);
                RaiseError("Flexikey", "Flexikey could not initialise: " + ex.Message);
            }
        }
        StateChanged?.Invoke();
    }

    private void LoadStoreLocked()
    {
        State.Profiles.Clear();
        State.MouseMacros.Clear();
        State.ActiveProfileId = "";

        if (FlexikeyXml.TryLoadProfiles(StorePath, out var profiles, out var error) && profiles.Count > 0)
        {
            for (var i = 0; i < profiles.Count && i < FlexikeyXml.MaxProfiles; i++)
            {
                State.Profiles.Add(profiles[i]);
            }
            var active = State.Profiles.FirstOrDefault(p => p.IsSelected) ?? State.Profiles[0];
            State.ActiveProfileId = active.Id;
        }
        else
        {
            if (File.Exists(StorePath))
            {
                // Keep a copy of an unreadable store instead of silently losing it.
                try
                {
                    File.Copy(StorePath, StorePath + ".bad", overwrite: true);
                }
                catch
                {
                    // Best effort only.
                }
                LastError = error;
                App.Log("flexikey: store load failed (" + error + "), creating default profile");
                RaiseError("Flexikey settings", error + " A new default profile was created.");
            }
            var profile = new FlexikeyProfile { Id = "profile0", Name = "Profile0", IsSelected = true };
            State.Profiles.Add(profile);
            State.ActiveProfileId = profile.Id;
            SaveProfilesLocked();
        }

        State.MouseMacros.AddRange(FlexikeyXml.LoadMacros(MacrosPath));
        RefreshRecordedMacroNamesLocked();

        var activeProfile = State.ActiveProfile!;
        State.KeyboardEnabled = activeProfile.IsKbEnable;
        State.MouseEnabled = activeProfile.IsMouseEnable;
        State.Enabled = State.KeyboardEnabled || State.MouseEnabled;
    }

    private void SubscribeOutLogLocked()
    {
        try
        {
            _outLog = new EventLog { Log = "OutLog", Source = "PowerBIOSServer_Out" };
            _outLog.EntryWritten += OnOutLogEntry;
            _outLog.EnableRaisingEvents = true;
            App.Log("flexikey: OutLog watcher subscribed (PowerBIOSServer_Out/OutLog, read-only)");
        }
        catch (Exception ex)
        {
            _outLog = null;
            App.Log("flexikey: OutLog watcher unavailable: " + ex.Message);
        }
    }

    private void OnOutLogEntry(object sender, EntryWrittenEventArgs e)
    {
        try
        {
            var message = e.Entry?.Message ?? "";
            if (!message.Contains("clevofnkey^205", StringComparison.Ordinal))
            {
                return;
            }
            App.Log("flexikey: OutLog clevofnkey^205 received (Fn+Backspace)");
            _ = Task.Run(HandleFnBackspace);
        }
        catch (Exception ex)
        {
            App.Log("flexikey: OutLog handler error: " + ex.Message);
        }
    }

    private void HandleFnBackspace()
    {
        // CC40's Flexikey_Disable_Enable waits 300 ms before reading the state
        // (the native FnKey side has already flipped the DCHU bytes).
        Thread.Sleep(300);
        try
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }
                SyncFromDchuLocked(apply: true, clearWhenDisabled: true, source: "OutLog");
            }
        }
        catch (Exception ex)
        {
            App.Log("flexikey: Fn+Backspace sync FAILED: " + ex.Message);
        }
        StateChanged?.Invoke();
    }

    private void SyncFromDchuLocked(bool apply, bool clearWhenDisabled, string source)
    {
        var kb = InsydeDchu.ReadFlexikeyKb();
        var mouse = InsydeDchu.ReadFlexikeyMouse();
        if (kb < 0 || mouse < 0)
        {
            var hw = HardwareBridge.Read();
            if (kb < 0) kb = hw.FlexikeyKbEnable;
            if (mouse < 0) mouse = hw.FlexikeyMouseEnable;
        }

        var active = State.ActiveProfile;
        if (active is null)
        {
            return;
        }

        var kbOn = kb < 0 ? active.IsKbEnable : kb == 1;
        var mouseOn = mouse < 0 ? active.IsMouseEnable : mouse == 1;
        active.IsKbEnable = kbOn;
        active.IsMouseEnable = mouseOn;
        State.KeyboardEnabled = kbOn;
        State.MouseEnabled = mouseOn;
        State.Enabled = kbOn || mouseOn;
        App.Log($"flexikey: sync ({source}) DCHU(1,8)={kb} DCHU(1,9)={mouse} -> kb={kbOn} mouse={mouseOn}");
        if (kb >= 0 || mouse >= 0)
        {
            WriteRegistryBits(kbOn, mouseOn);
        }
        SaveProfilesLocked();

        if (!apply)
        {
            return;
        }
        if (kbOn || mouseOn)
        {
            ApplyNowLocked(source);
        }
        else if (clearWhenDisabled)
        {
            ClearAndDisableNowLocked(source);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        lock (_gate)
        {
            if (_outLog is not null)
            {
                try
                {
                    _outLog.EnableRaisingEvents = false;
                    _outLog.EntryWritten -= OnOutLogEntry;
                    _outLog.Close();
                }
                catch
                {
                    // Process exit: best effort.
                }
                _outLog = null;
            }
            _recorder.Dispose();
            if (_statsRunning)
            {
                try
                {
                    _engine.StopLog();
                }
                catch
                {
                    // Ignore.
                }
                _statsRunning = false;
            }
        }
    }

    // ------------------------------------------------------------- enable

    /// <summary>Enable/disable toggle: writes DCHU AppSettings (1,8)/(1,9) via
    /// the helper's InsydeDCHU wrapper (direct InsydeDCHU fallback), mirrors the
    /// registry values CC40 keeps, persists the active profile and re-applies the
    /// driver filters/mappings.</summary>
    public async Task<FlexikeyApplyReport?> SetEnabledAsync(bool enabled)
    {
        FlexikeyApplyReport? report = null;
        lock (_gate)
        {
            var profile = State.ActiveProfile;
            if (profile is null)
            {
                return null;
            }
            profile.IsKbEnable = enabled;
            profile.IsMouseEnable = enabled;
            State.KeyboardEnabled = enabled;
            State.MouseEnabled = enabled;
            State.Enabled = enabled;
            SaveProfilesLocked();
        }

        var (dchuOk, dchuDetail) = await WriteDchuBitsAsync(enabled, enabled).ConfigureAwait(false);
        WriteRegistryBits(enabled, enabled);

        await Task.Run(() =>
        {
            lock (_gate)
            {
                report = enabled ? ApplyNowLocked("toggle") : ClearAndDisableNowLocked("toggle");
                if (!dchuOk)
                {
                    report?.Error("DCHU write failed: " + dchuDetail);
                }
            }
        }).ConfigureAwait(false);

        var errText = report is { Success: true } ? "ok" : string.Join("; ", report?.Errors ?? new List<string>());
        App.Log($"flexikey: enable toggle -> {enabled} dchuOk={dchuOk} ({dchuDetail}) apply={errText}");
        StateChanged?.Invoke();
        return report;
    }

    private async Task<(bool Ok, string Detail)> WriteDchuBitsAsync(bool kb, bool mouse)
    {
        var kbByte = kb ? (byte)1 : (byte)0;
        var mouseByte = mouse ? (byte)1 : (byte)0;

        // Preferred path: the elevated helper's InsydeDCHU wrapper.
        try
        {
            var gen = HardwareBridge.SendFlexikey(kb, mouse);
            if (gen > 0)
            {
                var acked = await HardwareBridge.WaitForAckAsync(gen, 2500).ConfigureAwait(false);
                if (acked)
                {
                    var hw = HardwareBridge.Read();
                    if (hw.FlexikeyKbEnable == kbByte && hw.FlexikeyMouseEnable == mouseByte)
                    {
                        return (true, $"helper ack '{hw.AckDetail}' kb={hw.FlexikeyKbEnable} mouse={hw.FlexikeyMouseEnable}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("flexikey: helper DCHU write failed: " + ex.Message);
        }

        // Fallback: call InsydeDCHU directly (CC40's own path, works unelevated).
        var w1 = InsydeDchu.WriteByte(InsydeDchu.FlexikeyKbPage, InsydeDchu.FlexikeyKbOffset, kbByte);
        var w2 = InsydeDchu.WriteByte(InsydeDchu.FlexikeyKbPage, InsydeDchu.FlexikeyMouseOffset, mouseByte);
        var rbKb = InsydeDchu.ReadFlexikeyKb();
        var rbMouse = InsydeDchu.ReadFlexikeyMouse();
        var ok = w1 && w2 && rbKb == kbByte && rbMouse == mouseByte;
        return (ok, $"direct write kb={w1} mouse={w2} readback kb={rbKb} mouse={rbMouse}");
    }

    private static void WriteRegistryBits(bool kb, bool mouse)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\ControlCenter2.0\FlexiKey");
            key.SetValue("FlexiKey_KB_Enable", kb ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("FlexiKey_Mouse_Enable", mouse ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            App.Log("flexikey: registry write failed: " + ex.Message);
        }
    }

    // ------------------------------------------------------------- profiles

    public void SelectProfile(string profileId)
    {
        FlexikeyApplyReport? report = null;
        bool kb = false, mouse = false;
        lock (_gate)
        {
            var target = State.Profiles.FirstOrDefault(p => p.Id == profileId);
            if (target is null)
            {
                return;
            }
            if (State.ActiveProfileId == target.Id)
            {
                StateChanged?.Invoke();
                return;
            }
            State.ActiveProfileId = target.Id;
            State.KeyboardEnabled = target.IsKbEnable;
            State.MouseEnabled = target.IsMouseEnable;
            State.Enabled = target.IsKbEnable || target.IsMouseEnable;
            kb = target.IsKbEnable;
            mouse = target.IsMouseEnable;
            SaveProfilesLocked();
            report = ApplyNowLocked("select-profile");
            App.Log($"flexikey: select profile '{target.Name}' kb={kb} mouse={mouse}");
        }
        _ = Task.Run(async () =>
        {
            var (ok, detail) = await WriteDchuBitsAsync(kb, mouse).ConfigureAwait(false);
            App.Log($"flexikey: profile select DCHU kb={kb} mouse={mouse} ok={ok} ({detail})");
        });
        StateChanged?.Invoke();
    }

    public FlexikeyProfile? AddProfile(string name)
    {
        lock (_gate)
        {
            if (State.Profiles.Count >= FlexikeyXml.MaxProfiles)
            {
                RaiseError("Profile", FlexikeyXml.MaxProfilesMessage);
                return null;
            }
            var current = State.ActiveProfile;
            var profile = new FlexikeyProfile
            {
                Id = "profile" + Guid.NewGuid().ToString("N").Substring(0, 8),
                Name = string.IsNullOrWhiteSpace(name) ? "Profile" + State.Profiles.Count : name.Trim(),
                IsKbEnable = current?.IsKbEnable ?? false,
                IsMouseEnable = current?.IsMouseEnable ?? false,
            };
            State.Profiles.Add(profile);
            State.ActiveProfileId = profile.Id;
            State.KeyboardEnabled = profile.IsKbEnable;
            State.MouseEnabled = profile.IsMouseEnable;
            State.Enabled = profile.IsKbEnable || profile.IsMouseEnable;
            SaveProfilesLocked();
            ApplyNowLocked("add-profile");
            App.Log($"flexikey: add profile '{profile.Name}'");
        }
        StateChanged?.Invoke();
        return State.ActiveProfile;
    }

    public void RenameProfile(string profileId, string name)
    {
        lock (_gate)
        {
            var profile = State.Profiles.FirstOrDefault(p => p.Id == profileId);
            if (profile is null || string.IsNullOrWhiteSpace(name))
            {
                return;
            }
            profile.Name = name.Trim();
            SaveProfilesLocked();
            App.Log($"flexikey: rename profile -> '{profile.Name}'");
        }
        StateChanged?.Invoke();
    }

    public bool RemoveProfile(string profileId)
    {
        lock (_gate)
        {
            if (State.Profiles.Count <= 1)
            {
                RaiseError("Profile", "Last profile");
                return false;
            }
            var profile = State.Profiles.FirstOrDefault(p => p.Id == profileId);
            if (profile is null)
            {
                return false;
            }
            var wasActive = State.ActiveProfileId == profileId;
            State.Profiles.Remove(profile);
            if (wasActive)
            {
                var next = State.Profiles[0];
                State.ActiveProfileId = next.Id;
                State.KeyboardEnabled = next.IsKbEnable;
                State.MouseEnabled = next.IsMouseEnable;
                State.Enabled = next.IsKbEnable || next.IsMouseEnable;
            }
            SaveProfilesLocked();
            if (wasActive)
            {
                ApplyNowLocked("delete-profile");
            }
            App.Log($"flexikey: delete profile '{profile.Name}'");
        }
        StateChanged?.Invoke();
        return true;
    }

    public void SaveAssignment(string profileId, FlexikeyAssignment assignment)
    {
        FlexikeyApplyReport? report = null;
        lock (_gate)
        {
            var profile = State.Profiles.FirstOrDefault(p => p.Id == profileId) ?? State.ActiveProfile;
            if (profile is null)
            {
                return;
            }
            if (assignment.Device != FlexikeyDeviceType.Mouse)
            {
                assignment.Device = FlexikeyDeviceType.Keyboard;
                var info = FlexikeyKeyCatalog.FindById(assignment.KeyId);
                if (info is not null)
                {
                    assignment.KeyCode = info.ScanCode;
                    if (string.IsNullOrEmpty(assignment.KeyLabel)) assignment.KeyLabel = info.Name;
                    if (string.IsNullOrEmpty(assignment.KeyDisplay)) assignment.KeyDisplay = info.Legend;
                    if (string.IsNullOrEmpty(assignment.Tip)) assignment.Tip = info.Name;
                    assignment.CheckBoxName = "CB_keyCode_" + info.ScanCode;
                }
            }
            profile.Upsert(assignment);
            SaveProfilesLocked();
            if (profile.Id == State.ActiveProfileId)
            {
                report = ApplyNowLocked("edit");
            }
            App.Log($"flexikey: save assignment key={assignment.KeyLabel} ({assignment.KeyId}) type={assignment.ActionType} profile='{profile.Name}' apply={(report is null ? "n/a" : report.Success ? "ok" : string.Join("; ", report.Errors))}");
        }
        StateChanged?.Invoke();
    }

    public bool RemoveAssignment(string profileId, string keyId)
    {
        FlexikeyApplyReport? report = null;
        lock (_gate)
        {
            var profile = State.Profiles.FirstOrDefault(p => p.Id == profileId) ?? State.ActiveProfile;
            if (profile is null)
            {
                return false;
            }
            var existing = profile.Find(keyId);
            if (existing is null || !profile.Remove(keyId))
            {
                return false;
            }
            SaveProfilesLocked();
            if (profile.Id == State.ActiveProfileId)
            {
                report = ApplyNowLocked("remove-assignment");
            }
            App.Log($"flexikey: remove assignment key={existing.KeyLabel} ({keyId}) profile='{profile.Name}' apply={(report is null ? "n/a" : report.Success ? "ok" : string.Join("; ", report.Errors))}");
        }
        StateChanged?.Invoke();
        return true;
    }

    // --------------------------------------------------------- mouse buttons

    public void SaveMouseAssignment(int button, FlexikeyAssignment assignment)
    {
        FlexikeyApplyReport? report = null;
        lock (_gate)
        {
            var profile = State.ActiveProfile;
            if (profile is null || button == 0)
            {
                return;
            }
            assignment.Device = FlexikeyDeviceType.Mouse;
            assignment.KeyCode = button;
            assignment.KeyId = FlexikeyMouse.KeyIdFor(button);
            assignment.KeyLabel = FlexikeyMouse.NameFor(button);
            assignment.KeyDisplay = assignment.KeyLabel;
            assignment.Tip = assignment.KeyLabel;
            assignment.CheckBoxName = FlexikeyMouse.CheckBoxFor(button);
            assignment.RecordedMacroName = assignment.RecordedMacroId.Length > 0
                ? State.FindMacro(assignment.RecordedMacroId)?.Name ?? ""
                : "";
            profile.Upsert(assignment);
            SaveProfilesLocked();
            report = ApplyNowLocked("edit-mouse");
            App.Log($"flexikey: save mouse button={assignment.KeyLabel} type={assignment.ActionType} macro='{assignment.RecordedMacroId}' apply={(report.Success ? "ok" : string.Join("; ", report.Errors))}");
        }
        StateChanged?.Invoke();
    }

    public bool RemoveMouseAssignment(int button)
    {
        FlexikeyApplyReport? report = null;
        lock (_gate)
        {
            var profile = State.ActiveProfile;
            if (profile is null || !profile.RemoveMouse(button))
            {
                return false;
            }
            SaveProfilesLocked();
            report = ApplyNowLocked("remove-mouse");
            App.Log($"flexikey: remove mouse button={FlexikeyMouse.NameFor(button)} apply={(report.Success ? "ok" : string.Join("; ", report.Errors))}");
        }
        StateChanged?.Invoke();
        return true;
    }

    // ----------------------------------------------------- mouse macro list

    public bool StartMouseMacroRecording()
    {
        var ok = _recorder.Start();
        App.Log(ok ? "flexikey: mouse macro recording started" : "flexikey: mouse macro recording FAILED to start");
        if (!ok)
        {
            RaiseError("Mouse macro", "The mouse recorder could not be started.");
        }
        StateChanged?.Invoke();
        return ok;
    }

    public FlexikeyMouseMacro? StopMouseMacroRecording()
    {
        var steps = _recorder.Stop();
        App.Log($"flexikey: mouse macro recording stopped, steps={steps.Count}");
        if (steps.Count == 0)
        {
            StateChanged?.Invoke();
            return null;
        }

        var duration = steps.Sum(s => Math.Max(0, s.DelayMs));
        var macro = new FlexikeyMouseMacro
        {
            Id = "mm" + Guid.NewGuid().ToString("N").Substring(0, 8),
            Name = NextMacroNameLocked(),
            DurationMs = duration,
        };
        foreach (var step in steps)
        {
            macro.Steps.Add(step);
        }

        lock (_gate)
        {
            State.MouseMacros.Add(macro);
            SaveMacrosLocked();
            App.Log($"flexikey: recorded mouse macro '{macro.Name}' ({macro.Summary}, {macro.Duration})");
        }
        StateChanged?.Invoke();
        return macro;
    }

    public void CancelMouseMacroRecording()
    {
        _recorder.Stop();
        App.Log("flexikey: mouse macro recording cancelled");
        StateChanged?.Invoke();
    }

    public bool PlayMouseMacro(string id)
    {
        var macro = State.FindMacro(id);
        if (macro is null || macro.Steps.Count == 0)
        {
            return false;
        }
        var steps = macro.Steps.Select(s => s.Clone()).ToList();
        App.Log($"flexikey: play mouse macro '{macro.Name}' ({steps.Count} steps)");
        _ = Task.Run(() => FlexikeyMousePlayer.Play(steps));
        return true;
    }

    public bool DeleteMouseMacro(string id)
    {
        FlexikeyApplyReport? report = null;
        lock (_gate)
        {
            var macro = State.FindMacro(id);
            if (macro is null)
            {
                return false;
            }
            State.MouseMacros.Remove(macro);
            SaveMacrosLocked();

            var changedProfiles = false;
            foreach (var profile in State.Profiles)
            {
                var affected = profile.Assignments
                    .Where(a => a.Device == FlexikeyDeviceType.Mouse && a.RecordedMacroId == id)
                    .ToList();
                foreach (var assignment in affected)
                {
                    profile.Assignments.Remove(assignment);
                    changedProfiles = true;
                }
            }
            if (changedProfiles)
            {
                SaveProfilesLocked();
                report = ApplyNowLocked("delete-mouse-macro");
            }
            App.Log($"flexikey: delete mouse macro '{macro.Name}' clearedBindings={changedProfiles} apply={(report is null ? "n/a" : report.Success ? "ok" : string.Join("; ", report.Errors))}");
        }
        StateChanged?.Invoke();
        return true;
    }

    public string GetRecordedMacroName(string? id) => State.FindMacro(id)?.Name ?? "";

    private string NextMacroNameLocked()
    {
        for (var i = 1; i < 1000; i++)
        {
            var name = "Mouse macro " + i;
            if (State.MouseMacros.All(m => m.Name != name))
            {
                return name;
            }
        }
        return "Mouse macro";
    }

    private void SaveMacrosLocked()
    {
        try
        {
            FlexikeyXml.SaveMacros(MacrosPath, State.MouseMacros);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            App.Log("flexikey: save mouse macros FAILED: " + ex.Message);
            RaiseError("Flexikey settings", "Recorded mouse macros could not be saved: " + ex.Message);
        }
    }

    private void RefreshRecordedMacroNamesLocked()
    {
        foreach (var profile in State.Profiles)
        {
            foreach (var assignment in profile.Assignments)
            {
                if (!string.IsNullOrEmpty(assignment.RecordedMacroId))
                {
                    assignment.RecordedMacroName = State.FindMacro(assignment.RecordedMacroId)?.Name ?? "";
                }
            }
        }
    }

    // ----------------------------------------------------------- statistics

    /// <summary>Starts the driver's keyboard filter log (kb.dll StartFilterLog)
    /// while the Statistics view is open. The driver only logs keys while the
    /// filter is enabled, so statistics populate while Flexikey is enabled.</summary>
    public void StartStatistics()
    {
        lock (_gate)
        {
            if (_statsRunning)
            {
                return;
            }
            var r = _engine.StartLog();
            _statsRunning = r == 0;
            App.Log("flexikey: StartFilterLog -> " + r);
            if (r != 0)
            {
                RaiseError("Statistics", "StartFilterLog returned " + r);
            }
        }
    }

    public void RefreshStatistics()
    {
        lock (_gate)
        {
            ReadStatisticsLocked();
        }
        StatisticsChanged?.Invoke();
    }

    public void StopStatistics()
    {
        lock (_gate)
        {
            if (_statsRunning)
            {
                var r = _engine.StopLog();
                _statsRunning = false;
                App.Log("flexikey: StopFilterLog -> " + r);
            }
            ReadStatisticsLocked();
        }
        StatisticsChanged?.Invoke();
    }

    /// <summary>Reset: stop + start the driver log (clears the driver's counters)
    /// and clear the displayed per-key counts.</summary>
    public void ResetStatistics()
    {
        lock (_gate)
        {
            if (_statsRunning)
            {
                _engine.StopLog();
                var r = _engine.StartLog();
                App.Log("flexikey: statistics reset (StopFilterLog + StartFilterLog -> " + r + ")");
            }
            State.KeyStats.Clear();
        }
        StatisticsChanged?.Invoke();
    }

    private void ReadStatisticsLocked()
    {
        var rows = _engine.ReadLog();
        State.KeyStats.Clear();
        foreach (var (scanCode, presses) in rows)
        {
            if (presses <= 0)
            {
                continue;
            }
            var info = FlexikeyKeyCatalog.FindByScanCode(scanCode);
            State.KeyStats.Add(new FlexikeyKeyStat
            {
                KeyId = info?.Id ?? "s" + scanCode,
                KeyLabel = info?.Name ?? FlexikeyKeyCatalog.LabelForScanCode(scanCode),
                ScanCode = scanCode,
                PressCount = presses,
            });
        }
    }

    // ------------------------------------------------------------- import/export

    /// <summary>Writes all profiles in CC40's XML schema to <paramref name="path"/>
    /// (the Export button's file); returns "" or an error message.</summary>
    public string ExportProfilesXml(string path)
    {
        try
        {
            lock (_gate)
            {
                AssignAppEventIdsLocked();
                FlexikeyXml.SaveProfiles(path, State.Profiles);
            }
            App.Log($"flexikey: export profiles ({State.Profiles.Count}) -> {path}");
            return "";
        }
        catch (Exception ex)
        {
            App.Log("flexikey: export FAILED: " + ex.Message);
            return ex.Message;
        }
    }

    /// <summary>Loads CC40-schema profiles from <paramref name="path"/> and
    /// replaces the current profile list (CC40's ImportProfileFromOSFD does the
    /// same). Returns "" or an error message.</summary>
    public string ImportProfilesXml(string path)
    {
        if (!FlexikeyXml.TryLoadProfiles(path, out var profiles, out var error))
        {
            App.Log("flexikey: import FAILED: " + error);
            return error;
        }
        if (profiles.Count == 0)
        {
            return FlexikeyXml.LoadFailMessage;
        }
        if (profiles.Count > FlexikeyXml.MaxProfiles)
        {
            return FlexikeyXml.MaxProfilesMessage;
        }

        FlexikeyApplyReport? report;
        bool kb, mouse;
        lock (_gate)
        {
            State.Profiles.Clear();
            for (var i = 0; i < profiles.Count; i++)
            {
                profiles[i].Id = "profile" + i;
                State.Profiles.Add(profiles[i]);
            }
            var active = State.Profiles.FirstOrDefault(p => p.IsSelected) ?? State.Profiles[0];
            State.ActiveProfileId = active.Id;
            kb = active.IsKbEnable;
            mouse = active.IsMouseEnable;
            State.KeyboardEnabled = kb;
            State.MouseEnabled = mouse;
            State.Enabled = kb || mouse;
            RefreshRecordedMacroNamesLocked();
            SaveProfilesLocked();
            report = ApplyNowLocked("import");
            App.Log($"flexikey: import profiles ({State.Profiles.Count}) from {path} active='{active.Name}' kb={kb} mouse={mouse} apply={(report.Success ? "ok" : string.Join("; ", report.Errors))}");
        }
        _ = Task.Run(async () =>
        {
            var (ok, detail) = await WriteDchuBitsAsync(kb, mouse).ConfigureAwait(false);
            App.Log($"flexikey: import DCHU kb={kb} mouse={mouse} ok={ok} ({detail})");
        });
        StateChanged?.Invoke();
        return "";
    }

    // ------------------------------------------------------------- internals

    private FlexikeyApplyReport ApplyNowLocked(string reason)
    {
        var report = new FlexikeyApplyReport();
        var active = State.ActiveProfile;
        if (active is null)
        {
            return report;
        }
        AssignAppEventIdsLocked();
        State.KeyboardEnabled = active.IsKbEnable;
        State.MouseEnabled = active.IsMouseEnable;
        State.Enabled = State.KeyboardEnabled || State.MouseEnabled;
        try
        {
            FlexikeyXml.SaveProfiles(StorePath, State.Profiles);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            App.Log("flexikey: save store FAILED: " + ex.Message);
            RaiseError("Flexikey settings", "Flexikey settings could not be saved: " + ex.Message);
        }

        report = _engine.ApplyProfile(active, State.KeyboardEnabled, State.MouseEnabled, State.MouseMacros);
        var calls = string.Join(",", report.Calls);
        if (calls.Length > 400)
        {
            calls = calls.Substring(0, 400) + "\u2026";
        }
        App.Log($"flexikey: apply ({reason}) profile='{active.Name}' kb={State.KeyboardEnabled} mouse={State.MouseEnabled} actions={active.Assignments.Count} ok={report.Success} calls=[{calls}]");
        if (!report.Success)
        {
            LastError = string.Join("; ", report.Errors);
            App.Log("flexikey: apply ERRORS: " + LastError);
            RaiseError("Flexikey driver error", LastError);
        }
        return report;
    }

    private FlexikeyApplyReport ClearAndDisableNowLocked(string reason)
    {
        var report = _engine.ClearAndDisable();
        App.Log($"flexikey: clear+disable ({reason}) ok={report.Success} calls=[{string.Join(",", report.Calls)}]");
        if (!report.Success)
        {
            LastError = string.Join("; ", report.Errors);
            RaiseError("Flexikey driver error", LastError);
        }
        return report;
    }

    private void SaveProfilesLocked()
    {
        if (State.Profiles.Count == 0)
        {
            return;
        }
        AssignAppEventIdsLocked();
        var activeIndex = Math.Max(0, State.Profiles.FindIndex(p => p.Id == State.ActiveProfileId));
        for (var i = 0; i < State.Profiles.Count; i++)
        {
            State.Profiles[i].IsSelected = i == activeIndex;
        }
        State.ActiveProfileId = State.Profiles[activeIndex].Id;
        try
        {
            FlexikeyXml.SaveProfiles(StorePath, State.Profiles);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            App.Log("flexikey: save store FAILED: " + ex.Message);
            RaiseError("Flexikey settings", "Flexikey settings could not be saved: " + ex.Message);
        }
    }

    private void AssignAppEventIdsLocked()
    {
        // CC40 SaveCurrentProfile: every Launch App action gets AppEventId 256 + running index.
        var id = 256;
        foreach (var profile in State.Profiles)
        {
            foreach (var assignment in profile.Assignments)
            {
                if (assignment.ActionType == FlexikeyActionType.LaunchApp)
                {
                    assignment.AppEventId = id++;
                }
            }
        }
    }

    private void RaiseError(string title, string message)
    {
        LastError = message;
        try
        {
            Error?.Invoke(title, message);
        }
        catch
        {
            // A failing UI subscriber must not break the engine.
        }
    }
}
