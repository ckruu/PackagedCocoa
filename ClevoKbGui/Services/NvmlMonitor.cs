using System.Runtime.InteropServices;

namespace ClevoKbGui.Services;

/// <summary>
/// Live GPU telemetry via NVML (nvml.dll ships with the GeForce driver in
/// System32; user-mode, no elevation, no nvidia-smi CLI dependency).
/// Field mapping verified against the NVML docs: GRAPHICS clock = core clock,
/// MEM clock = DDR base MHz (MT/s = 2x), utilization struct = gpu/memory %,
/// NVML_TEMPERATURE_GPU_MAX (driver 615+) = junction/hotspot, best-effort with
/// die-temp fallback. GPU voltage is not exposed by NVML on GeForce - the
/// dashboard shows power draw instead.
///
/// Detachment safety (crash fix 2026-11-29): the dGPU can be power-gated at
/// any moment (Power Saving profile, Fn hotkey, GC6). A CACHED device handle
/// then goes stale and the NEXT nvml call AccessViolates inside nvml.dll -
/// an AccessViolationException that .NET 8 cannot deliver to managed catch
/// handlers, so the process dies (Event Viewer id=1026, faulting in
/// nvmlDeviceGetClockInfo - reproduced twice). Fix: the poll never uses a
/// cached handle. Every tick re-checks nvmlDeviceGetCount_v2 (handle-less,
/// safe against removal) and re-acquires the handle fresh; any detachment is
/// detected BEFORE a stale-handle call can happen.
/// </summary>
public sealed class NvmlMonitor : IDisposable
{
    private const int ClockGraphics = 0;
    private const int ClockMem = 2;
    private const int TempGpu = 0;
    private const int TempGpuMax = 1; // hottest part of the die, driver 615+

    public sealed record GpuSample(
        string Name,
        double CoreClockMhz,
        double MemClockMhz,
        int UtilGpu,
        int UtilMem,
        double TempC,
        double? JunctionC,
        double PowerW,
        ulong MemUsedMb,
        ulong MemTotalMb);

    private bool _dllMissing;
    private bool _gpuMaxTried;
    private bool _gpuMaxSupported;
    private bool _initialized;

    public bool Available { get; private set; }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCount_v2(out uint count);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetName(nint device, byte[] name, uint length);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetClockInfo(nint device, int type, out uint clock);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(nint device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(nint device, int sensor, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(nint device, out uint milliwatts);

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(nint device, out NvmlMemory memory);

    public bool Start()
    {
        if (Available)
        {
            return true;
        }

        if (_dllMissing)
        {
            return false;
        }

        try
        {
            if (nvmlInit_v2() == 0 && DevicePresent())
            {
                _initialized = true;
                Available = true;
                _gpuMaxTried = false;
            }
        }
        catch (DllNotFoundException)
        {
            _dllMissing = true;
            Available = false;
        }

        return Available;
    }

    /// <summary>
    /// Handle-less presence check: safe to call even while the dGPU is
    /// detached (no stale handle involved). Returns true when at least one
    /// NVIDIA device is enumerable right now.
    /// </summary>
    private static bool DevicePresent()
    {
        try
        {
            return nvmlDeviceGetCount_v2(out var count) == 0 && count > 0;
        }
        catch
        {
            return false;
        }
    }

    public GpuSample? Sample()
    {
        // The dGPU may have been detached since the last tick (Power Saving
        // profile, Fn hotkey, GC6). Re-init when flagged; re-check presence
        // EVERY tick before touching any device handle.
        if (!Available && !Start())
        {
            return null;
        }

        if (!DevicePresent())
        {
            // The device went away (power-gated/detached): drop the handle
            // state; the next tick re-inits once it is restored.
            Available = false;
            _initialized = false;
            return null;
        }

        if (SampleOnce(out var sample))
        {
            return sample;
        }

        // A failed sample means the device went away mid-poll: drop state so
        // the next tick starts clean (fresh init + fresh handle).
        Available = false;
        _initialized = false;
        return null;
    }

    private bool SampleOnce(out GpuSample? sample)
    {
        sample = null;
        try
        {
            if (nvmlDeviceGetHandleByIndex_v2(0, out var handle) != 0)
            {
                return false;
            }

            var nameBytes = new byte[96];
            string name = "GPU";
            if (nvmlDeviceGetName(handle, nameBytes, (uint)nameBytes.Length) == 0)
            {
                var end = Array.IndexOf(nameBytes, (byte)0);
                name = System.Text.Encoding.UTF8.GetString(nameBytes, 0, end < 0 ? nameBytes.Length : end).TrimEnd('\0');
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = "GPU";
                }
            }

            nvmlDeviceGetClockInfo(handle, ClockGraphics, out var coreClock);
            nvmlDeviceGetClockInfo(handle, ClockMem, out var memClock);
            nvmlDeviceGetUtilizationRates(handle, out var util);
            nvmlDeviceGetTemperature(handle, TempGpu, out var temp);
            nvmlDeviceGetPowerUsage(handle, out var milliwatts);
            nvmlDeviceGetMemoryInfo(handle, out var mem);

            double? junction = null;
            if (!_gpuMaxTried)
            {
                _gpuMaxTried = true;
                _gpuMaxSupported = nvmlDeviceGetTemperature(handle, TempGpuMax, out _) == 0;
            }

            if (_gpuMaxSupported && nvmlDeviceGetTemperature(handle, TempGpuMax, out var hot) == 0)
            {
                junction = hot;
            }

            sample = new GpuSample(
                name,
                coreClock,
                memClock,
                (int)util.Gpu,
                (int)util.Memory,
                temp,
                junction,
                milliwatts / 1000.0,
                mem.Used / (1024 * 1024),
                mem.Total / (1024 * 1024));
            return true;
        }
        catch
        {
            // A transient NVML failure (device busy, GC6 transition) - skip a beat.
            return false;
        }
    }

    public void Dispose()
    {
        if (_initialized)
        {
            try
            {
                nvmlShutdown();
            }
            catch
            {
            }
        }

        Available = false;
        _initialized = false;
    }
}
