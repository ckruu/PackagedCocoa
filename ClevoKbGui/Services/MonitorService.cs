using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace ClevoKbGui.Services;

public enum MonitorControl
{
    Brightness,
    Contrast,
    Volume,
}

public enum DisplayMode
{
    PcScreenOnly,
    Duplicate,
    Extend,
    SecondScreenOnly,
}

public sealed class MonitorEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string HardwareId { get; set; } = "";
    public string GdiName { get; set; } = "";
    public int DisplayNumber { get; set; }
    public bool IsBuiltIn { get; set; }
    public bool IsPrimary { get; set; }
    public string WmiInstance { get; set; } = "";
    public bool HasBrightness { get; set; }
    public bool HasContrast { get; set; }
    public bool HasVolume { get; set; }
    public int BrightnessMax { get; set; } = 100;
    public int ContrastMax { get; set; } = 100;
    public int VolumeMax { get; set; } = 100;
    public int Brightness { get; set; }
    public int Contrast { get; set; }
    public int Volume { get; set; }
    internal IntPtr HMonitor { get; set; }

    public MonitorEntry Clone() => (MonitorEntry)MemberwiseClone();

    public string Signature =>
        $"{Id}|{Name}|{IsBuiltIn}|{IsPrimary}|{HasBrightness}|{HasContrast}|{HasVolume}";
}

public sealed class MonitorSnapshot
{
    public IReadOnlyList<MonitorEntry> Monitors { get; init; } = Array.Empty<MonitorEntry>();
    public DisplayMode Mode { get; init; }
    public bool Initialized { get; init; }
}

/// <summary>
/// DDC/CI + WMI brightness control, monitor identity and display-mode switching
/// ported from PowerToys PowerDisplay (DdcCiController / WmiController /
/// MonitorManager) plus the Win+P topology API PowerDisplay itself only reads
/// (SetDisplayConfig). DDC VCP codes follow PowerDisplay exactly: 0x10
/// brightness, 0x12 contrast, 0x62 volume, values scaled 0..100 over each
/// monitor's reported VCP maximum. The built-in panel is driven over
/// root\WMI (WmiMonitorBrightness / WmiMonitorBrightnessMethods.WmiSetBrightness),
/// external monitors over dxva2.dll DDC/CI. Writes run on one background
/// writer thread with latest-value-wins coalescing so dragging a slider never
/// floods the DDC bus.
/// </summary>
public sealed class MonitorService
{
    public static MonitorService Instance { get; } = new();

    private const byte VcpBrightness = 0x10;
    private const byte VcpContrast = 0x12;
    private const byte VcpVolume = 0x62;

    private const uint SdcTopologyInternal = 0x1;
    private const uint SdcTopologyClone = 0x2;
    private const uint SdcTopologyExtend = 0x4;
    private const uint SdcTopologyExternal = 0x8;
    private const uint SdcApply = 0x80;

    private readonly object _gate = new();
    private List<MonitorEntry> _monitors = new();
    // Built-in panel identity survives topology changes: the WMI brightness
    // instance names the panel's hardware id (CMN1521), and the GDI→internal
    // map remembers which outputs were the built-in one even while it is off.
    private readonly HashSet<string> _internalHardwareIds = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, bool> _gdiInternal = new(StringComparer.OrdinalIgnoreCase);
    private DisplayMode _mode = DisplayMode.PcScreenOnly;
    private bool _initialized;
    private string _activeSignature = "";
    private Task? _refreshTask;

    // Boot-time restore (PowerDisplay's RestoreSettingsOnStartup): remembered
    // levels stay armed until the display is present with a working control.
    // DDC/CI on external monitors can lag behind boot (monitor still powering
    // up), so a later refresh applies them as soon as the display responds.
    private readonly Dictionary<string, MonitorMemory> _pendingRestore = new(StringComparer.OrdinalIgnoreCase);

    private readonly Thread _writer;
    private readonly AutoResetEvent _writeSignal = new(false);
    private readonly Dictionary<(string Id, MonitorControl Control), int> _pending = new();
    private readonly Dictionary<(string Id, MonitorControl Control), DateTime> _lastFailLog = new();

    public event Action? Changed;

    private MonitorService()
    {
        _writer = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "MonitorWrites",
        };
        _writer.Start();
    }

    public bool IsInitialized
    {
        get
        {
            lock (_gate)
            {
                return _initialized;
            }
        }
    }

    public DisplayMode CurrentMode
    {
        get
        {
            lock (_gate)
            {
                return _mode;
            }
        }
    }

    public MonitorSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new MonitorSnapshot
            {
                Monitors = _monitors.Select(m => m.Clone()).ToList(),
                Mode = _mode,
                Initialized = _initialized,
            };
        }
    }

    /// <summary>Structure signature of the current monitors for the flyout rebuild check.</summary>
    public string Signature()
    {
        lock (_gate)
        {
            return string.Join("~", _monitors.Select(m => m.Signature));
        }
    }

    public string KnownInternalHardwareId
    {
        get
        {
            lock (_gate)
            {
                return _internalHardwareIds.FirstOrDefault() ?? "";
            }
        }
    }

    /// <summary>Restores the built-in panel id remembered from an earlier session.</summary>
    public void SeedInternalHardwareId(string hardwareId)
    {
        if (!string.IsNullOrWhiteSpace(hardwareId))
        {
            lock (_gate)
            {
                _internalHardwareIds.Add(hardwareId);
            }
        }
    }

    public bool HasPendingWrites
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count > 0;
            }
        }
    }

    public string Describe()
    {
        var snap = GetSnapshot();
        var sb = new StringBuilder();
        sb.Append($"mode={snap.Mode} count={snap.Monitors.Count}");
        foreach (var m in snap.Monitors)
        {
            sb.Append($" | '{m.Name}' id={m.Id} builtin={m.IsBuiltIn} primary={m.IsPrimary} caps="
                + $"{(m.HasBrightness ? "B" : "-")}{(m.HasContrast ? "C" : "-")}{(m.HasVolume ? "V" : "-")}"
                + $" bright={m.Brightness}/{m.BrightnessMax} contrast={m.Contrast}/{m.ContrastMax} volume={m.Volume}/{m.VolumeMax}");
        }
        return sb.ToString();
    }

    /// <summary>Re-enumerates displays, reads capabilities/values and the active topology.</summary>
    public Task RefreshAsync()
    {
        lock (_gate)
        {
            if (_refreshTask is { IsCompleted: false })
            {
                return _refreshTask;
            }

            _refreshTask = Task.Run(RefreshCore);
            return _refreshTask;
        }
    }

    private void RefreshCore()
    {
        try
        {
            var active = EnumerateActive();
            var internalGdi = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var gdiInternal = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var (wmi, wmiOk) = ReadWmiBrightness();
            var entries = new List<MonitorEntry>();

            foreach (var a in active)
            {
                var entry = new MonitorEntry
                {
                    GdiName = a.GdiName,
                    IsPrimary = a.Primary,
                    DisplayNumber = ParseDisplayNumber(a.GdiName),
                };
                var (deviceId, hardwareId) = ReadMonitorDevice(a.GdiName);
                entry.Id = deviceId;
                entry.HardwareId = hardwareId;

                WmiBrightness? wmiMatch = wmi
                    .Where(w => !string.IsNullOrEmpty(hardwareId)
                        && w.InstanceName.Contains("\\" + hardwareId + "\\", StringComparison.OrdinalIgnoreCase))
                    .Select(w => (WmiBrightness?)w)
                    .FirstOrDefault();
                var knownInternal = !string.IsNullOrEmpty(hardwareId)
                    && _internalHardwareIds.Contains(hardwareId);
                if (wmiMatch is { } match)
                {
                    entry.IsBuiltIn = true;
                    entry.WmiInstance = match.InstanceName;
                    entry.HasBrightness = true;
                    entry.BrightnessMax = 100;
                    entry.Brightness = match.Brightness;
                    if (!string.IsNullOrEmpty(hardwareId))
                    {
                        _internalHardwareIds.Add(hardwareId);
                    }
                }
                else if (knownInternal)
                {
                    // Built-in panel active but WMI did not list it this pass:
                    // keep it identified as the internal display (no WMI
                    // brightness instance is available to drive it right now).
                    internalGdi.Add(a.GdiName);
                }
                else
                {
                    // External: probe the three VCP features PowerDisplay exposes.
                    if (TryReadDdc(a.HMonitor, VcpBrightness, out var cur, out var max))
                    {
                        entry.HasBrightness = true;
                        entry.BrightnessMax = max;
                        entry.Brightness = ToPercent(cur, max);
                    }

                    if (TryReadDdc(a.HMonitor, VcpContrast, out cur, out max))
                    {
                        entry.HasContrast = true;
                        entry.ContrastMax = max;
                        entry.Contrast = ToPercent(cur, max);
                    }

                    if (TryReadDdc(a.HMonitor, VcpVolume, out cur, out max))
                    {
                        entry.HasVolume = true;
                        entry.VolumeMax = max;
                        entry.Volume = ToPercent(cur, max);
                    }
                }

                entry.Name = ReadEdidName(hardwareId);
                if (string.IsNullOrWhiteSpace(entry.Name))
                {
                    entry.Name = entry.IsBuiltIn || internalGdi.Contains(a.GdiName)
                        ? "Built-in display"
                        : $"Display {entry.DisplayNumber}";
                }

                if (internalGdi.Contains(a.GdiName))
                {
                    entry.IsBuiltIn = true;
                }

                if (entry.IsBuiltIn)
                {
                    internalGdi.Add(a.GdiName);
                }

                gdiInternal[a.GdiName] = entry.IsBuiltIn;
                entries.Add(entry);
            }

            // Mockup order: external monitors first, built-in display last.
            entries = entries
                .OrderBy(e => e.IsBuiltIn ? 1 : 0)
                .ThenBy(e => e.DisplayNumber)
                .ToList();

            // A lone active display is "PC screen only" when it is the built-in
            // panel and "2nd screen only" when it is an external one (the
            // built-in panel is known from WMI or an earlier session).
            bool anyInternalKnown;
            lock (_gate)
            {
                anyInternalKnown = _internalHardwareIds.Count > 0;
            }

            var mode = DetectMode(active, internalGdi, anyInternalKnown);
            var sig = ActiveSignature(active);
            var restores = new List<(MonitorEntry Target, MonitorMemory Memory, int Value)>();

            lock (_gate)
            {
                foreach (var e in entries)
                {
                    e.HMonitor = active.FirstOrDefault(x => x.GdiName == e.GdiName)?.HMonitor ?? IntPtr.Zero;
                }

                _monitors = entries;
                foreach (var kv in gdiInternal)
                {
                    _gdiInternal[kv.Key] = kv.Value;
                }

                _mode = mode;
                _activeSignature = sig;
                _initialized = true;

                foreach (var memoryId in _pendingRestore.Keys.ToList())
                {
                    var memory = _pendingRestore[memoryId];
                    var target = FindMemoryTarget(memory);
                    if (target is not null && target.HasBrightness)
                    {
                        restores.Add((target.Clone(), memory.Clone(), Math.Clamp(memory.Brightness, 0, 100)));
                        _pendingRestore.Remove(memoryId);
                    }
                }
            }

            App.Log("monitors: refresh " + Describe());

            if (restores.Count > 0)
            {
                foreach (var restore in restores)
                {
                    var ok = WriteHardware(restore.Target, MonitorControl.Brightness, restore.Value);
                    App.Log($"monitors: restore '{restore.Target.Name}' brightness={restore.Value} ok={ok}");
                    lock (_gate)
                    {
                        if (ok)
                        {
                            var live = _monitors.FirstOrDefault(m => m.Id == restore.Target.Id);
                            if (live is not null)
                            {
                                live.Brightness = restore.Value;
                            }
                        }
                        else if (!_pendingRestore.ContainsKey(restore.Memory.Id))
                        {
                            // Keep it armed for the next refresh unless the user
                            // already set this monitor themselves.
                            _pendingRestore[restore.Memory.Id] = restore.Memory;
                        }
                    }
                }

                App.Log("monitors: restore pass done, pending=" + PendingRestoreCount);
            }

            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _initialized = true;
            }

            App.Log("monitors: refresh failed: " + ex);
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Cheap poll (no DDC/WMI) run once a second while the flyout is open:
    /// tracks the live display topology for the Mode tiles and kicks a full
    /// refresh when displays are added/removed/rearranged.
    /// </summary>
    public void Poll()
    {
        List<ActiveDisplay> active;
        try
        {
            active = EnumerateActive();
        }
        catch
        {
            return;
        }

        var internalGdi = ClassifyInternal(active);
        bool modeChanged;
        bool topoChanged;
        lock (_gate)
        {
            var mode = DetectMode(active, internalGdi, _internalHardwareIds.Count > 0);
            modeChanged = _initialized && mode != _mode;
            if (modeChanged)
            {
                _mode = mode;
            }

            topoChanged = _initialized && ActiveSignature(active) != _activeSignature;
            if (topoChanged)
            {
                // Claim the new signature so one change triggers one refresh.
                _activeSignature = ActiveSignature(active);
            }
        }

        if (modeChanged)
        {
            Changed?.Invoke();
        }

        if (topoChanged)
        {
            _ = RefreshAsync();
        }
    }

    /// <summary>
    /// Which active displays are the built-in panel? Matches each output's
    /// monitor hardware id against the ids WMI identified as internal, with
    /// the last full refresh's GDI map as fallback.
    /// </summary>
    private HashSet<string> ClassifyInternal(List<ActiveDisplay> active)
    {
        var internalGdi = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in active)
        {
            var (_, hardwareId) = ReadMonitorDevice(a.GdiName);
            bool isInternal;
            lock (_gate)
            {
                isInternal = !string.IsNullOrEmpty(hardwareId)
                    ? _internalHardwareIds.Contains(hardwareId)
                    : _gdiInternal.TryGetValue(a.GdiName, out var known) && known;
            }

            if (isInternal)
            {
                internalGdi.Add(a.GdiName);
            }
        }

        return internalGdi;
    }

    public void SetValue(string id, MonitorControl control, int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        lock (_gate)
        {
            var entry = _monitors.FirstOrDefault(m => m.Id == id);
            if (entry is null)
            {
                return;
            }

            switch (control)
            {
                case MonitorControl.Brightness:
                    entry.Brightness = percent;
                    break;
                case MonitorControl.Contrast:
                    entry.Contrast = percent;
                    break;
                default:
                    entry.Volume = percent;
                    break;
            }

            if (control == MonitorControl.Brightness && _pendingRestore.Count > 0)
            {
                // The user set this monitor themselves: a boot restore still
                // waiting for it must not overwrite the new value later.
                foreach (var memoryId in _pendingRestore.Keys.ToList())
                {
                    var target = FindMemoryTarget(_pendingRestore[memoryId]);
                    if (target is not null && target.Id == id)
                    {
                        _pendingRestore.Remove(memoryId);
                    }
                }
            }

            _pending[(id, control)] = percent;
        }

        _writeSignal.Set();
    }

    /// <summary>
    /// Arms the remembered brightness levels (PowerDisplay's
    /// RestoreSettingsOnStartup). The next refresh — and any later one if a
    /// display is not ready yet — writes each level once its monitor is
    /// present with a working brightness control.
    /// </summary>
    public int ArmStartupRestore(IEnumerable<MonitorMemory> memories)
    {
        var armed = 0;
        lock (_gate)
        {
            foreach (var memory in memories)
            {
                if (memory.Brightness >= 0 && !string.IsNullOrEmpty(memory.Id))
                {
                    _pendingRestore[memory.Id] = memory.Clone();
                    armed++;
                }
            }
        }

        return armed;
    }

    public int PendingRestoreCount
    {
        get
        {
            lock (_gate)
            {
                return _pendingRestore.Count;
            }
        }
    }

    /// <summary>True when a still-pending restore belongs to a display that is currently enumerated.</summary>
    public bool HasPendingRestoreForPresentMonitor()
    {
        lock (_gate)
        {
            return _pendingRestore.Values.Any(m => FindMemoryTarget(m) is not null);
        }
    }

    /// <summary>
    /// Link-brightness seed: PowerDisplay's LinkedBrightnessPlanner picks the
    /// first brightness-capable monitor ordered by monitor number, then id.
    /// </summary>
    public int? LinkedSeedPercent()
    {
        lock (_gate)
        {
            return _monitors
                .Where(m => m.HasBrightness)
                .OrderBy(m => m.DisplayNumber > 0 ? m.DisplayNumber : int.MaxValue)
                .ThenBy(m => m.Id, StringComparer.Ordinal)
                .Select(m => (int?)m.Brightness)
                .FirstOrDefault();
        }
    }

    private MonitorEntry? FindMemoryTarget(MonitorMemory memory)
    {
        var byId = _monitors.FirstOrDefault(m => string.Equals(m.Id, memory.Id, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
        {
            return byId;
        }

        if (!string.IsNullOrWhiteSpace(memory.Name))
        {
            var byName = _monitors.Where(m => string.Equals(m.Name, memory.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count == 1)
            {
                return byName[0];
            }
        }

        return null;
    }

    /// <summary>Switches the active projection topology (Win+P: PC screen / Duplicate / Extend / 2nd screen).</summary>
    public async Task<bool> SwitchModeAsync(DisplayMode target)
    {
        App.Log($"monitors: switch mode {CurrentMode} -> {target}");
        var applied = await Task.Run(() => ApplyTopology(target));
        // The display driver applies the new topology asynchronously; wait for it to land.
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(250);
            try
            {
                var active = EnumerateActive();
                bool anyInternalKnown;
                lock (_gate)
                {
                    anyInternalKnown = _internalHardwareIds.Count > 0;
                }

                if (DetectMode(active, ClassifyInternal(active), anyInternalKnown) == target)
                {
                    break;
                }
            }
            catch
            {
                // Transient during the modeset.
            }
        }

        // Let the modeset settle so the post-switch DDC/WMI read is complete.
        await Task.Delay(600);
        await RefreshAsync();
        var reached = CurrentMode == target;
        App.Log($"monitors: switch mode done requested={target} applied={applied} reached={reached} live={CurrentMode}");
        if (!reached && target == DisplayMode.Duplicate
            && CurrentMode is DisplayMode.PcScreenOnly or DisplayMode.SecondScreenOnly)
        {
            App.Log($"monitors: Duplicate is not supported across these adapters; Windows fell back to {CurrentMode} (Win+P Duplicate behaves the same)");
        }

        return reached;
    }

    private static bool ApplyTopology(DisplayMode target)
    {
        var flags = target switch
        {
            DisplayMode.PcScreenOnly => SdcTopologyInternal,
            DisplayMode.Duplicate => SdcTopologyClone,
            DisplayMode.Extend => SdcTopologyExtend,
            DisplayMode.SecondScreenOnly => SdcTopologyExternal,
            _ => 0u,
        } | SdcApply;

        var result = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, flags);
        if (result == 0)
        {
            return true;
        }

        App.Log($"monitors: SetDisplayConfig {target} -> {result}; falling back to DisplaySwitch.exe");
        try
        {
            var arg = target switch
            {
                DisplayMode.PcScreenOnly => "/internal",
                DisplayMode.Duplicate => "/clone",
                DisplayMode.Extend => "/extend",
                DisplayMode.SecondScreenOnly => "/external",
                _ => "/internal",
            };
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "DisplaySwitch.exe"),
                Arguments = arg,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi);
            process?.WaitForExit(5000);
            return true;
        }
        catch (Exception ex)
        {
            App.Log("monitors: DisplaySwitch.exe failed: " + ex.Message);
            return false;
        }
    }

    // ------------------------------------------------------------ writer thread

    private void WriterLoop()
    {
        while (true)
        {
            _writeSignal.WaitOne();
            while (true)
            {
                KeyValuePair<(string Id, MonitorControl Control), int> job;
                MonitorEntry? entry;
                lock (_gate)
                {
                    if (_pending.Count == 0)
                    {
                        break;
                    }

                    job = _pending.First();
                    _pending.Remove(job.Key);
                    entry = _monitors.FirstOrDefault(m => m.Id == job.Key.Id)?.Clone();
                }

                if (entry is null)
                {
                    continue;
                }

                var ok = WriteHardware(entry, job.Key.Control, job.Value);
                if (!ok)
                {
                    LogWriteFailure(entry, job.Key.Control, job.Value);
                }
                else
                {
                    App.Log($"monitors: set '{entry.Name}' {job.Key.Control}={job.Value} ok");
                }

                if (!entry.IsBuiltIn)
                {
                    Thread.Sleep(20); // DDC/CI inter-message gap
                }
            }
        }
    }

    private void LogWriteFailure(MonitorEntry entry, MonitorControl control, int value)
    {
        lock (_gate)
        {
            var key = (entry.Id, control);
            if (_lastFailLog.TryGetValue(key, out var last) && (DateTime.UtcNow - last).TotalSeconds < 5)
            {
                return;
            }

            _lastFailLog[key] = DateTime.UtcNow;
        }

        App.Log($"monitors: set '{entry.Name}' {control}={value} FAILED");
    }

    private static bool WriteHardware(MonitorEntry entry, MonitorControl control, int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        if (entry.IsBuiltIn)
        {
            return control == MonitorControl.Brightness && WmiSetBrightness(entry.WmiInstance, percent);
        }

        var (vcp, max) = control switch
        {
            MonitorControl.Brightness => (VcpBrightness, entry.BrightnessMax),
            MonitorControl.Contrast => (VcpContrast, entry.ContrastMax),
            _ => (VcpVolume, entry.VolumeMax),
        };
        if (max <= 0)
        {
            max = 100;
        }

        var raw = (uint)Math.Round(percent * max / 100.0);
        return TryWriteDdc(entry.HMonitor, vcp, raw, out _);
    }

    // ------------------------------------------------------------ enumeration

    private sealed class ActiveDisplay
    {
        public IntPtr HMonitor;
        public string GdiName = "";
        public RECT Rect;
        public bool Primary;
    }

    private static List<ActiveDisplay> EnumerateActive()
    {
        var list = new List<ActiveDisplay>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hmon, IntPtr hdc, ref RECT rect, IntPtr data) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(hmon, ref info))
            {
                list.Add(new ActiveDisplay
                {
                    HMonitor = hmon,
                    GdiName = info.szDevice ?? "",
                    Rect = info.rcMonitor,
                    Primary = (info.dwFlags & 1) != 0,
                });
            }

            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static DisplayMode DetectMode(List<ActiveDisplay> active, HashSet<string> internalGdi, bool anyInternalKnown)
    {
        if (active.Count <= 1)
        {
            if (active.Count == 1 && !internalGdi.Contains(active[0].GdiName) && anyInternalKnown)
            {
                return DisplayMode.SecondScreenOnly;
            }

            return DisplayMode.PcScreenOnly;
        }

        var first = active[0].Rect;
        var same = active.All(a => a.Rect.Left == first.Left && a.Rect.Top == first.Top
            && a.Rect.Right == first.Right && a.Rect.Bottom == first.Bottom);
        return same ? DisplayMode.Duplicate : DisplayMode.Extend;
    }

    private static string ActiveSignature(List<ActiveDisplay> active) =>
        string.Join(";", active
            .OrderBy(a => a.GdiName, StringComparer.OrdinalIgnoreCase)
            .Select(a => $"{a.GdiName}:{a.Rect.Left},{a.Rect.Top},{a.Rect.Right},{a.Rect.Bottom}:{(a.Primary ? 1 : 0)}"));

    private static int ParseDisplayNumber(string gdiName)
    {
        var i = gdiName.Length;
        while (i > 0 && char.IsDigit(gdiName[i - 1]))
        {
            i--;
        }

        return i < gdiName.Length && int.TryParse(gdiName[i..], out var n) ? n : 0;
    }

    private static (string DeviceId, string HardwareId) ReadMonitorDevice(string gdiName)
    {
        try
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (EnumDisplayDevicesW(gdiName, 0, ref dd, 0) && !string.IsNullOrWhiteSpace(dd.DeviceID))
            {
                // MONITOR\SKY0010\{class guid}\0002
                var parts = dd.DeviceID.Split('\\');
                var hw = parts.Length > 1 ? parts[1] : "";
                return (dd.DeviceID, hw);
            }
        }
        catch
        {
            // Fall through to the GDI name.
        }

        return (gdiName, "");
    }

    private static string ReadEdidName(string hardwareId)
    {
        if (string.IsNullOrWhiteSpace(hardwareId))
        {
            return "";
        }

        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Enum\DISPLAY\" + hardwareId);
            if (baseKey is null)
            {
                return "";
            }

            foreach (var instance in baseKey.GetSubKeyNames())
            {
                using var instanceKey = baseKey.OpenSubKey(instance);
                using var paramsKey = instanceKey?.OpenSubKey("Device Parameters");
                if (paramsKey?.GetValue("EDID") is not byte[] edid || edid.Length < 72)
                {
                    continue;
                }

                for (var i = 54; i + 18 <= Math.Min(edid.Length, 126); i += 18)
                {
                    if (edid[i] == 0 && edid[i + 1] == 0 && edid[i + 3] == 0xFC)
                    {
                        var name = Encoding.ASCII.GetString(edid, i + 5, 13)
                            .Trim('\n', '\r', ' ', '\0');
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            return name;
                        }
                    }
                }
            }
        }
        catch
        {
            // No EDID / access denied: caller falls back to a generic name.
        }

        return "";
    }

    // ------------------------------------------------------------ WMI brightness

    private readonly record struct WmiBrightness(string InstanceName, int Brightness);

    private static (List<WmiBrightness> Instances, bool Ok) ReadWmiBrightness()
    {
        var list = new List<WmiBrightness>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\WMI", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness");
            foreach (var obj in searcher.Get())
            {
                using var mo = (ManagementObject)obj;
                if (mo["InstanceName"] is string name && mo["CurrentBrightness"] is not null)
                {
                    list.Add(new WmiBrightness(name, Convert.ToInt32(mo["CurrentBrightness"])));
                }
            }

            return (list, true);
        }
        catch (Exception ex)
        {
            App.Log("monitors: WMI brightness query unavailable: " + ex.Message);
            return (list, false);
        }
    }

    private static bool WmiSetBrightness(string instanceName, int percent)
    {
        if (string.IsNullOrEmpty(instanceName))
        {
            return false;
        }

        try
        {
            var escaped = instanceName.Replace("\\", "\\\\").Replace("'", "\\'");
            using var searcher = new ManagementObjectSearcher(
                @"root\WMI", $"SELECT * FROM WmiMonitorBrightnessMethods WHERE InstanceName = '{escaped}'");
            foreach (var obj in searcher.Get())
            {
                using var mo = (ManagementObject)obj;
                using var args = mo.GetMethodParameters("WmiSetBrightness");
                args["Timeout"] = (uint)0;
                args["Brightness"] = (byte)Math.Clamp(percent, 0, 100);
                using var outParams = mo.InvokeMethod("WmiSetBrightness", args, null);
                var status = outParams?["ReturnValue"];
                return status is null || Convert.ToUInt32(status) == 0;
            }
        }
        catch (Exception ex)
        {
            App.Log("monitors: WMI set brightness failed: " + ex.Message);
        }

        return false;
    }

    // ------------------------------------------------------------ DDC/CI

    private static int ToPercent(int current, int max) =>
        max > 0 ? (int)Math.Round(Math.Clamp(current, 0, max) * 100.0 / max) : 0;

    private static bool TryReadDdc(IntPtr hmon, byte vcp, out int current, out int max)
    {
        current = 0;
        max = 0;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
            {
                Thread.Sleep(120);
            }

            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hmon, out var count) || count == 0)
            {
                continue;
            }

            var arr = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hmon, count, arr))
            {
                continue;
            }

            try
            {
                for (var i = 0; i < arr.Length; i++)
                {
                    if (arr[i].hPhysicalMonitor == IntPtr.Zero)
                    {
                        continue;
                    }

                    if (GetVCPFeatureAndVCPFeatureReply(arr[i].hPhysicalMonitor, vcp, IntPtr.Zero, out var cur, out var mx)
                        && mx > 0)
                    {
                        current = (int)cur;
                        max = (int)mx;
                        return true;
                    }
                }
            }
            finally
            {
                DestroyPhysicalMonitors(count, arr);
            }
        }

        return false;
    }

    private static bool TryWriteDdc(IntPtr hmon, byte vcp, uint value, out int error)
    {
        error = 0;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
            {
                Thread.Sleep(120);
            }

            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hmon, out var count) || count == 0)
            {
                error = Marshal.GetLastWin32Error();
                continue;
            }

            var arr = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hmon, count, arr))
            {
                error = Marshal.GetLastWin32Error();
                continue;
            }

            try
            {
                for (var i = 0; i < arr.Length; i++)
                {
                    if (arr[i].hPhysicalMonitor == IntPtr.Zero)
                    {
                        continue;
                    }

                    if (SetVCPFeature(arr[i].hPhysicalMonitor, vcp, value))
                    {
                        return true;
                    }

                    error = Marshal.GetLastWin32Error();
                }
            }
            finally
            {
                DestroyPhysicalMonitors(count, arr);
            }
        }

        return false;
    }

    // ------------------------------------------------------------ interop

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? device, uint deviceNumber, ref DISPLAY_DEVICE displayDevice, uint flags);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint numPathArrayElements, IntPtr pathArray, uint numModeInfoArrayElements, IntPtr modeInfoArray, uint flags);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] physicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint count, [In] PHYSICAL_MONITOR[] physicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr hPhysicalMonitor, byte vcpCode, IntPtr vct, out uint currentValue, out uint maximumValue);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetVCPFeature(IntPtr hPhysicalMonitor, byte vcpCode, uint newValue);
}
