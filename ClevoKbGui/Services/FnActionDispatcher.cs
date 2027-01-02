using System.Threading.Tasks;

namespace ClevoKbGui.Services;

/// <summary>
/// Standalone Fn engine dispatcher (spec-events.md §4.1 / §5.2): maps Arg001
/// values delivered by FnEventClient (helper-owned AcpiBridge notify loop) to
/// actions + OSD pills. Runs on the UI thread. Events are dropped unless the
/// helper reports the engine as Owned (Passive = stock stack owns the device).
///
/// Action policy (live machine keys first):
///   89        Fn+3   profile cycle via FnKeyActions (the Fn Key page path)
///   129/130   Fn+-/++ backlight dim/bright  -> helper setbacklight + pill
///   158/159/63 np Fn+* backlight toggle     -> helper setbacklight + pill
///   32/33     backlight dim/bright variants -> helper setbacklight + pill
///   131       np Fn+/ open/toggle PackagedCocoa + pill
///   37        Fn lock flip via helper setkeysettings + pill
///   93/252/253, 246/247, 143/112, 134 -> pill only (EC/OS-native actions)
///   199-204   skipped (LockKeyMonitor already shows lock-key pills)
///   others    pill only where ShowArg001 maps them; never an EC write.
/// </summary>
public sealed class FnActionDispatcher
{
    private readonly MainWindow _shell;
    private readonly FnEventClient _client;

    public FnActionDispatcher(MainWindow shell, FnEventClient client)
    {
        _shell = shell;
        _client = client;
        _client.EventReceived += OnEvent;
    }

    private void OnEvent(int value)
    {
        var state = _client.RefreshStateNow();
        if (state != FnEventClient.EngineState.Owned)
        {
            App.Log($"fnevent: drop value={value} code={value & 0xFF} (engine state={state})");
            return;
        }

        _shell.UiDispatcher.TryEnqueue(() => _ = HandleAsync(value));
    }

    private async Task HandleAsync(int value)
    {
        try
        {
            var code = value & 0xFF;
            var osd = _shell.OsdService;
            App.Log($"fnevent: dispatch value={value} code={code} sub={(value >> 8) & 0xFF}");

            if (code is >= 199 and <= 204)
            {
                App.Log($"fnevent: skip code={code} (LockKeyMonitor owns lock-key pills)");
                return;
            }

            switch (code)
            {
                case 89:
                    await HandleProfileCycleAsync(value);
                    return;
                case 129:
                case 32:
                    await HandleBacklightAsync(value, "dim");
                    return;
                case 130:
                case 33:
                    await HandleBacklightAsync(value, "bright");
                    return;
                case 63:
                case 138:
                case 158:
                case 159:
                    await HandleBacklightAsync(value, "toggle");
                    return;
                case 131:
                    HandleControlCenter(value);
                    return;
                case 37:
                    await HandleFnLockAsync(value);
                    return;
                default:
                    // Pill-only codes: EC/OS-native actions (93/252/253 touchpad,
                    // 246/247 camera, 143/112 fan, 134 airplane) and every other
                    // code ShowArg001 knows; no EC writes here.
                    osd?.ShowArg001(value, notify: true);
                    return;
            }
        }
        catch (Exception ex)
        {
            App.Log($"fnevent: dispatch FAILED value={value}: {ex}");
        }
    }

    private async Task HandleProfileCycleAsync(int value)
    {
        var applied = await FnKeyActions.CyclePowerModeAsync(_shell);
        App.Log($"fnevent: profile cycle applied={applied} profile={_shell.State.PowerProfile}");
        _shell.OsdService?.ShowArg001(value, notify: true);
    }

    private async Task HandleBacklightAsync(int value, string op)
    {
        var osd = _shell.OsdService;
        var hw = HardwareBridge.Read();
        var oldStatus = hw.BacklightStatus >= 0 ? hw.BacklightStatus : 1;
        var oldLevel = hw.BacklightLevel is >= 1 and <= 4 ? hw.BacklightLevel : 4;
        var newStatus = oldStatus;
        var newLevel = oldLevel;
        switch (op)
        {
            case "dim":
                newLevel = Math.Max(1, oldLevel - 1);
                newStatus = 1;
                break;
            case "bright":
                newLevel = Math.Min(4, oldLevel + 1);
                newStatus = 1;
                break;
            default:
                newStatus = oldStatus != 0 ? 0 : 1;
                break;
        }

        // kbtype 6 table (live machine); the helper ack/readback is authoritative.
        var levelDuty = newLevel switch { 1 => 47, 2 => 95, 3 => 143, _ => 191 };
        var newDuty = newStatus != 0 ? levelDuty : 0;

        var generation = HardwareBridge.SendBacklight(op, op == "toggle" ? null : newLevel);
        App.Log($"fnevent: setbacklight {op} old={oldStatus}/{oldLevel} predicted={newStatus}/{newLevel} duty={newDuty} gen={generation}");

        // Optimistic pill with the predicted state, like stock: the toggle
        // mapper flips the tracked status, so seed the OLD status + NEW duty;
        // dim/bright show the new duty directly.
        if (osd is not null)
        {
            osd.SeedBacklight(op == "toggle" ? oldStatus != 0 : true, newDuty);
            osd.ShowArg001(value, notify: true);
        }

        var ack = await HardwareBridge.WaitForAckAsync(generation, 1500);
        var after = HardwareBridge.Read();
        App.Log($"fnevent: setbacklight ack={ack} status={after.BacklightStatus} level={after.BacklightLevel} duty={after.BacklightDuty} detail=\"{after.AckDetail}\"");

        var appliedStatus = ack && after.BacklightStatus >= 0 ? after.BacklightStatus : newStatus;
        var appliedLevel = ack && after.BacklightLevel is >= 1 and <= 4 ? after.BacklightLevel : newLevel;
        var appliedDuty = ack && after.BacklightDuty >= 0 ? after.BacklightDuty : newDuty;
        SyncBacklightState(appliedStatus != 0, appliedLevel, appliedDuty);
        osd?.SeedBacklight(appliedStatus != 0, appliedDuty);

        if (!ack)
        {
            App.Log($"fnevent: setbacklight NOT ACKED gen={generation}");
        }
    }

    private void SyncBacklightState(bool on, int level, int duty)
    {
        var state = _shell.State;
        var levelDuty = level switch { 1 => 47, 2 => 95, 3 => 143, _ => 191 };
        state.Brightness = Math.Clamp(duty > 0 ? duty : levelDuty, 0, 255);
        if (!on)
        {
            if (state.Mode != "off")
            {
                state.LastEffectMode = state.Mode;
                state.Mode = "off";
            }
        }
        else if (state.Mode == "off")
        {
            state.Mode = state.LastEffectMode is "off" or null or "" ? "static" : state.LastEffectMode;
        }

        _shell.SaveState(applyLighting: false);
        _shell.SyncPageState();
    }

    private void HandleControlCenter(int value)
    {
        _shell.ToggleFromTray();
        _shell.OsdService?.ShowArg001(value, notify: true);
    }

    private async Task HandleFnLockAsync(int value)
    {
        var osd = _shell.OsdService;
        var hw = HardwareBridge.Read();
        var current = hw.FnLock == 1;
        var target = !current;
        var generation = HardwareBridge.SendKeySettings(fnLock: target ? 1 : 0);
        osd?.SeedFnLock(current);
        osd?.ShowArg001(value, notify: true);
        App.Log($"fnevent: fnlock {current} -> {target} gen={generation}");

        var ack = await HardwareBridge.WaitForAckAsync(generation, 1500);
        var after = HardwareBridge.Read();
        App.Log($"fnevent: fnlock ack={ack} FnLock={after.FnLock} detail=\"{after.AckDetail}\"");
        if (ack && after.FnLock >= 0)
        {
            osd?.SeedFnLock(after.FnLock == 1);
        }

        _shell.SyncPageState();
    }
}
