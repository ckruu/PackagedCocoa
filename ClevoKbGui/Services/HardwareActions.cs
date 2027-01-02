using System.Diagnostics;

namespace ClevoKbGui.Services;

/// <summary>
/// Shared write paths for state that several pages/tray surfaces drive.
/// Keeps the Home page, Battery page and tray flyout from drifting apart.
/// </summary>
public static class HardwareActions
{
    // Post-Restore re-apply timing. Restore relaunches stock FnKey; ~15 s after
    // its AddFn handshake (measured 2027-01-02 19:57: FnKey process +5 s,
    // AddFn +12 s, WMI_Write 103/244 SetData=191 +27 s, Set Fan Mode +28 s) it
    // rewrites the EC: fan mode from its power-mode table (IQST=9) + offset 0
    // and keyboard backlight duty to its persisted stock level. Wait a bounded
    // window after FnKey appears so those writes land before we re-apply.
    private const int FnKeyWaitMs = 20000;
    private const int FnKeySettleMs = 30000;
    private const int SettlePollMs = 500;
    private const int AckTimeoutMs = 5000;

    // Stock EC backlight duty table for this keyboard type (kbtype 6, verified:
    // dchu13 kbtype=6, stock levels 1..4 = 47/95/143/191).
    private static readonly int[] BacklightLevelDuty = { 47, 95, 143, 191 };

    /// <summary>Result of the post-Restore re-apply (logged to gui.log + hardware.log).</summary>
    public sealed record PostRestoreResult(bool FanApplied, bool BacklightApplied, string Summary);

    /// <summary>Pushes <paramref name="state"/>'s charge mode to the EC.</summary>
    public static void ApplyCharge(KbState state)
    {
        var (enabled, start, stop) = state.ChargeMode switch
        {
            "recommended" => (true, 70, 80),
            "custom" => (true, state.ChargeStart, state.ChargeStop),
            _ => (false, state.ChargeStart, state.ChargeStop),
        };

        HardwareBridge.SendCharge(enabled, start, stop);
    }

    /// <summary>Pushes <paramref name="state"/>'s fan mode/curve/offset to the EC.</summary>
    public static void ApplyFan(KbState state) =>
        HardwareBridge.SendConfigure(state.FanMode, state.FanCurve, state.FanMode == "custom", state.FanOffset);

    /// <summary>
    /// Re-applies the user's live fan mode/offset/curve and keyboard backlight
    /// state after a stock Restore relaunched FnKey. FnKey's startup writes
    /// (~20-25 s after it appears) reset the EC fan mode to its power-mode
    /// table (IQST=9) and the backlight duty to its persisted stock level,
    /// clobbering the app's state. The live settings are read fresh from
    /// state.ini after the bounded settle window (so changes made during the
    /// wait are respected), then:
    /// - fan: two-step configure (transient mode -> target, both acked) so the
    ///   helper's cached m_fanMode can never turn the write into a no-op;
    /// - backlight: helper setbacklight setlevel/setstatus syncs AppSettings
    ///   (2,35)/(2,80) + stock duty, then the live state.ini Mode/Brightness is
    ///   restored through the normal apply path when it differs from the stock
    ///   level duty (e.g. slider 255 vs level-4 191).
    /// Only uses the existing verified helper actions (configure, setbacklight)
    /// and the existing state.ini apply path. Idempotent; no effect when FnKey
    /// did not run.
    /// </summary>
    public static async Task<PostRestoreResult> ReapplyAfterRestoreAsync()
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var fnKeyPid = 0;
            while (sw.ElapsedMilliseconds < FnKeyWaitMs)
            {
                if (IsFnKeyRunning(out fnKeyPid))
                {
                    break;
                }

                await Task.Delay(SettlePollMs).ConfigureAwait(false);
            }

            if (fnKeyPid == 0)
            {
                App.Log($"oem: post-restore re-apply skipped (FnKey process not found within {FnKeyWaitMs / 1000} s)");
                return new PostRestoreResult(false, false, "FnKey not found; re-apply skipped");
            }

            App.Log($"oem: post-restore settle: FnKey pid={fnKeyPid} seen at {sw.ElapsedMilliseconds} ms; waiting {FnKeySettleMs / 1000} s for its delayed EC writes");
            var baseline = HardwareBridge.Read();
            var last = baseline;
            App.Log($"oem: post-restore settle: baseline FanMode={baseline.FanMode} EcFanMode={baseline.EcFanMode} FanOffset={baseline.FanOffset} backlight={baseline.BacklightStatus}/{baseline.BacklightLevel}/{baseline.BacklightDuty}");

            var settleStart = sw.ElapsedMilliseconds;
            while (sw.ElapsedMilliseconds - settleStart < FnKeySettleMs)
            {
                await Task.Delay(SettlePollMs).ConfigureAwait(false);
                if (!IsFnKeyRunning(out _))
                {
                    App.Log($"oem: post-restore re-apply aborted (FnKey exited during settle at {sw.ElapsedMilliseconds} ms)");
                    return new PostRestoreResult(false, false, "FnKey exited during settle; re-apply aborted");
                }

                var hw = HardwareBridge.Read();
                if (!hw.FileExists)
                {
                    continue;
                }

                LogHardwareChanges(last, hw, sw.ElapsedMilliseconds);
                last = hw;
            }

            App.Log($"oem: post-restore settle complete at {sw.ElapsedMilliseconds} ms: FnKey changed EcFanMode {baseline.EcFanMode}->{last.EcFanMode}, FanOffset {baseline.FanOffset}->{last.FanOffset}, backlight {baseline.BacklightStatus}/{baseline.BacklightLevel}/{baseline.BacklightDuty}->{last.BacklightStatus}/{last.BacklightLevel}/{last.BacklightDuty}");

            if (!IsFnKeyRunning(out _))
            {
                App.Log("oem: post-restore re-apply aborted (FnKey not running after settle)");
                return new PostRestoreResult(false, false, "FnKey exited; re-apply aborted");
            }

            if (!HelperProcess.IsRunning(out _))
            {
                App.Log("oem: post-restore helper not running; trying to start it");
                if (!HelperProcess.EnsureRunning())
                {
                    App.Log("oem: post-restore re-apply skipped (helper not running)");
                    return new PostRestoreResult(false, false, "helper not running; re-apply skipped");
                }

                await Task.Delay(2000).ConfigureAwait(false);
            }

            // ---- fan mode + curve + FanOffset ----------------------------------
            var fanApplied = false;
            var fanSummary = "fan not re-applied";
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var live = StateStore.Load();
                var fanMode = NormalizeFanMode(live.FanMode);
                var fanCurve = live.FanCurve ?? "";
                var fanOffset = Math.Clamp(live.FanOffset, 0, 100);
                var desiredStock = StockFanMode(fanMode);
                var desiredHelper = HelperFanMode(fanMode);
                var hw = HardwareBridge.Read();
                if (hw.EcFanMode == desiredStock && hw.FanMode == desiredHelper && hw.FanOffset == fanOffset)
                {
                    fanApplied = true;
                    fanSummary = $"fan {fanMode} already matches (FanMode={hw.FanMode} EcFanMode={hw.EcFanMode} FanOffset={hw.FanOffset}%)";
                    App.Log("oem: post-restore " + fanSummary);
                    break;
                }

                App.Log($"oem: post-restore fan re-apply: live FanMode={fanMode} FanOffset={fanOffset}% (target EC {desiredStock}); hardware had FanMode={hw.FanMode} EcFanMode={hw.EcFanMode} FanOffset={hw.FanOffset}%");
                // Two-step transition so the helper's cached m_fanMode never
                // makes the target configure a no-op (the EC byte may differ
                // from the cached mode after FnKey's startup write). Target
                // auto is reached via max first so the cache moves either way.
                var transient = fanMode == "auto" ? "max" : "auto";
                var step1 = HardwareBridge.SendConfigure(transient, fanCurve, false, fanOffset);
                var ack1 = await HardwareBridge.WaitForAckAsync(step1, AckTimeoutMs).ConfigureAwait(false);
                if (!ack1)
                {
                    App.Log($"oem: post-restore fan step '{transient}' NOT acknowledged (gen={step1})");
                }

                var step2 = HardwareBridge.SendConfigure(fanMode, fanCurve, fanMode == "custom", fanOffset);
                var ack2 = await HardwareBridge.WaitForAckAsync(step2, AckTimeoutMs).ConfigureAwait(false);
                var after = HardwareBridge.Read();
                App.Log($"oem: post-restore fan configure {fanMode} gen={step2} ack={ack2} -> hardware FanMode={after.FanMode} EcFanMode={after.EcFanMode} FanOffset={after.FanOffset}% Detail=\"{after.AckDetail}\"");
                if (ack2 && after.FanMode == desiredHelper && after.EcFanMode == desiredStock && after.FanOffset == fanOffset)
                {
                    fanApplied = true;
                    fanSummary = $"fan {fanMode} re-applied (FanMode={after.FanMode} EcFanMode={after.EcFanMode} FanOffset={after.FanOffset}%)";
                    break;
                }

                if (attempt == 1)
                {
                    fanSummary = $"fan {fanMode} re-apply NOT verified (FanMode={after.FanMode} EcFanMode={after.EcFanMode} FanOffset={after.FanOffset}%)";
                    App.Log("oem: post-restore " + fanSummary);
                }
            }

            if (!IsFnKeyRunning(out _))
            {
                App.Log("oem: post-restore backlight re-apply aborted (FnKey no longer running)");
                var aborted = $"{fanSummary}; backlight re-apply aborted (FnKey exited)";
                App.Log($"oem: post-restore re-apply complete at {sw.ElapsedMilliseconds} ms: {aborted}");
                return new PostRestoreResult(fanApplied, false, aborted);
            }

            // ---- keyboard backlight (status/level/duty + live Brightness) -------
            var backlightApplied = false;
            var backlightSummary = "backlight not re-applied";
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var live = StateStore.Load();
                var mode = (live.Mode ?? "static").Trim().ToLowerInvariant();
                var brightness = Math.Clamp(live.Brightness, 0, 255);
                var on = mode != "off" && brightness > 0;
                var level = NearestBacklightLevel(brightness);
                var levelDuty = BacklightDuty(level);
                var desiredStatus = on ? 1 : 0;
                var hw = HardwareBridge.Read();
                App.Log($"oem: post-restore backlight re-apply: live Mode={mode} Brightness={brightness} -> status={desiredStatus} level={level} (stock duty {levelDuty}); AppSettings status={hw.BacklightStatus} level={hw.BacklightLevel} duty={hw.BacklightDuty}");

                var gen = on
                    ? HardwareBridge.SendBacklight("setlevel", level: level)
                    : HardwareBridge.SendBacklight("setstatus", status: 0);
                var ack = await HardwareBridge.WaitForAckAsync(gen, AckTimeoutMs).ConfigureAwait(false);
                var after = HardwareBridge.Read();
                App.Log($"oem: post-restore backlight {(on ? $"setlevel {level}" : "setstatus 0")} gen={gen} ack={ack} -> AppSettings status={after.BacklightStatus} level={after.BacklightLevel} duty={after.BacklightDuty} Detail=\"{after.AckDetail}\"");

                // setbacklight mirrors the stock level into state.ini
                // ([State] Mode/Brightness, Command=none). Restore the live
                // values and let the helper's normal apply path send the exact
                // brightness when it differs from the stock level duty.
                var afterState = StateStore.Load();
                var callbackMode = on ? mode : "off";
                if (afterState.Mode != mode || afterState.Brightness != brightness)
                {
                    if (afterState.Mode == callbackMode && afterState.Brightness == levelDuty)
                    {
                        afterState.Mode = mode;
                        afterState.Brightness = brightness;
                        StateStore.Save(afterState, applyLighting: true);
                        App.Log($"oem: post-restore state re-applied through helper apply path (Mode={mode} Brightness={brightness}, Generation={afterState.Generation})");
                    }
                    else
                    {
                        App.Log($"oem: post-restore state changed during backlight re-apply (Mode={afterState.Mode} Brightness={afterState.Brightness}); keeping newer values");
                        if (attempt == 0)
                        {
                            continue;
                        }
                    }
                }

                var runtime = await WaitForRuntimeAsync(on, brightness, mode, 2500).ConfigureAwait(false);
                var stateNow = StateStore.Load();
                App.Log($"oem: post-restore backlight readback: AppSettings status={after.BacklightStatus} level={after.BacklightLevel} duty={after.BacklightDuty}; state Mode={stateNow.Mode} Brightness={stateNow.Brightness}; runtime Brightness={runtime.Brightness} Enabled={runtime.Enabled} Mode={runtime.Mode}");

                var stateOk = stateNow.Mode == mode && stateNow.Brightness == brightness;
                var appSettingsOk = ack && after.BacklightStatus == desiredStatus && after.BacklightLevel == level;
                var runtimeOk = mode == "music" || (on ? runtime.Brightness == brightness && runtime.Enabled == 1 : runtime.Enabled == 0);
                if (stateOk && appSettingsOk && runtimeOk)
                {
                    backlightApplied = true;
                    backlightSummary = $"backlight {(on ? $"on level {level}" : "off")} re-applied (AppSettings {after.BacklightStatus}/{after.BacklightLevel} duty {after.BacklightDuty}, state Brightness={brightness}, runtime Brightness={runtime.Brightness})";
                    break;
                }

                if (attempt == 1)
                {
                    backlightSummary = $"backlight re-apply NOT verified (AppSettings {after.BacklightStatus}/{after.BacklightLevel}, state Mode={stateNow.Mode} Brightness={stateNow.Brightness}, runtime Brightness={runtime.Brightness} Enabled={runtime.Enabled})";
                    App.Log("oem: post-restore " + backlightSummary);
                }
            }

            var summary = $"{fanSummary}; {backlightSummary}";
            App.Log($"oem: post-restore re-apply complete at {sw.ElapsedMilliseconds} ms: {summary}");
            return new PostRestoreResult(fanApplied, backlightApplied, summary);
        }
        catch (Exception ex)
        {
            App.Log("oem: post-restore re-apply FAILED: " + ex.Message);
            return new PostRestoreResult(false, false, "re-apply failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Readback check used by the Settings page after Restore: compares the
    /// live state.ini with the helper's hardware.ini snapshot (fan mode/offset
    /// and backlight status/level).
    /// </summary>
    public static (bool Ok, string Detail) DescribePostRestoreState()
    {
        try
        {
            var live = StateStore.Load();
            var hw = HardwareBridge.Read();
            var fanMode = NormalizeFanMode(live.FanMode);
            var fanOffset = Math.Clamp(live.FanOffset, 0, 100);
            var fanOk = hw.EcFanMode == StockFanMode(fanMode) && hw.FanOffset == fanOffset;
            var mode = (live.Mode ?? "static").Trim().ToLowerInvariant();
            var brightness = Math.Clamp(live.Brightness, 0, 255);
            var on = mode != "off" && brightness > 0;
            var level = NearestBacklightLevel(brightness);
            var backlightOk = hw.BacklightStatus == (on ? 1 : 0) && (!on || hw.BacklightLevel == level);
            var detail = $"fan {fanMode} (EC {hw.EcFanMode}, offset {hw.FanOffset}%), backlight {hw.BacklightStatus}/{hw.BacklightLevel}, brightness {brightness}";
            return (fanOk && backlightOk, detail);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Applies a power profile (3 Balanced / 2 Turbo / 1 Battery / 0 Quiet) to
    /// <paramref name="state"/> with the CCC dGPU pairing: entering Battery
    /// powers the dGPU down (after <paramref name="confirm"/> when the user
    /// asked to be reminded), leaving Battery brings it back. Profile and
    /// dGPU travel as ONE command — separate sends overwrite each other.
    /// Returns Applied=false when the confirmation was cancelled; otherwise
    /// the dGPU action to send with the profile (0 detach / 1 restore / null
    /// unchanged).
    /// </summary>
    public static async Task<(bool Applied, int? DgpuAction)> ApplyProfileAsync(
        KbState state,
        int profile,
        Func<Task<(bool Confirmed, bool DontAsk)?>> confirm)
    {
        int? dgpuAction = null;
        if (profile == 1 && state.DgpuEnabled)
        {
            if (state.DgpuAskBeforeSwitch)
            {
                var confirmed = await confirm();
                if (confirmed is null)
                {
                    return (false, null);
                }

                if (confirmed.Value.DontAsk)
                {
                    state.DgpuAskBeforeSwitch = false;
                }
            }

            state.DgpuEnabled = false;
            dgpuAction = 0;
        }
        else if (profile != 1 && !state.DgpuEnabled)
        {
            state.DgpuEnabled = true;
            dgpuAction = 1;
        }

        state.PowerProfile = profile;
        return (true, dgpuAction);
    }

    private static bool IsFnKeyRunning(out int pid)
    {
        pid = 0;
        try
        {
            var processes = Process.GetProcessesByName(OemCenterService.FnKeyProcessName);
            if (processes.Length == 0)
            {
                return false;
            }

            pid = processes[0].Id;
            foreach (var process in processes)
            {
                process.Dispose();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void LogHardwareChanges(HardwareBridge.HardwareSnapshot previous, HardwareBridge.HardwareSnapshot current, long elapsedMs)
    {
        if (current.EcFanMode != previous.EcFanMode)
        {
            App.Log($"oem: post-restore FnKey change at {elapsedMs} ms: EcFanMode {previous.EcFanMode} -> {current.EcFanMode}");
        }

        if (current.FanMode != previous.FanMode)
        {
            App.Log($"oem: post-restore FnKey change at {elapsedMs} ms: FanMode {previous.FanMode} -> {current.FanMode}");
        }

        if (current.FanOffset != previous.FanOffset)
        {
            App.Log($"oem: post-restore FnKey change at {elapsedMs} ms: FanOffset {previous.FanOffset} -> {current.FanOffset}");
        }

        if (current.BacklightStatus != previous.BacklightStatus || current.BacklightLevel != previous.BacklightLevel || current.BacklightDuty != previous.BacklightDuty)
        {
            App.Log($"oem: post-restore FnKey change at {elapsedMs} ms: backlight {previous.BacklightStatus}/{previous.BacklightLevel}/{previous.BacklightDuty} -> {current.BacklightStatus}/{current.BacklightLevel}/{current.BacklightDuty}");
        }
    }

    private static string NormalizeFanMode(string? fanMode) => (fanMode ?? "").Trim().ToLowerInvariant() switch
    {
        "max" => "max",
        "custom" => "custom",
        "iqst" => "iqst",
        _ => "auto",
    };

    private static int StockFanMode(string fanMode) => fanMode switch
    {
        "max" => 1,
        "custom" => 6,
        "iqst" => 9,
        _ => 0,
    };

    private static int HelperFanMode(string fanMode) => fanMode switch
    {
        "max" => 1,
        "custom" => 2,
        "iqst" => 3,
        _ => 0,
    };

    private static int NearestBacklightLevel(int brightness)
    {
        var best = 1;
        var bestDistance = int.MaxValue;
        for (var i = 0; i < BacklightLevelDuty.Length; i++)
        {
            var distance = Math.Abs(BacklightLevelDuty[i] - brightness);
            if (distance <= bestDistance)
            {
                bestDistance = distance;
                best = i + 1;
            }
        }

        return best;
    }

    private static int BacklightDuty(int level) => BacklightLevelDuty[Math.Clamp(level, 1, BacklightLevelDuty.Length) - 1];

    private static async Task<(int Brightness, int Enabled, string Mode)> WaitForRuntimeAsync(bool on, int brightness, string mode, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var last = ReadRuntime();
        while (Environment.TickCount64 < deadline)
        {
            last = ReadRuntime();
            var ok = mode == "music" || (on ? last.Brightness == brightness && last.Enabled == 1 : last.Enabled == 0);
            if (ok)
            {
                return last;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        return last;
    }

    private static (int Brightness, int Enabled, string Mode) ReadRuntime()
    {
        try
        {
            var path = Path.Combine(StateStore.Directory, "runtime.ini");
            if (!File.Exists(path))
            {
                return (-1, -1, "");
            }

            var brightness = -1;
            var enabled = -1;
            var mode = "";
            var inRuntime = false;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inRuntime = line[1..^1].Trim().Equals("Runtime", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inRuntime)
                {
                    continue;
                }

                var eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();
                if (key.Equals("Brightness", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var b))
                {
                    brightness = b;
                }
                else if (key.Equals("Enabled", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var e))
                {
                    enabled = e;
                }
                else if (key.Equals("Mode", StringComparison.OrdinalIgnoreCase))
                {
                    mode = value;
                }
            }

            return (brightness, enabled, mode);
        }
        catch
        {
            return (-1, -1, "");
        }
    }
}
