using System.Globalization;
using System.Text;

namespace GpuWorker;

/// <summary>
/// One sample request against NVML. Produces the protocol response and, when
/// NVML's state can no longer be trusted, asks the process to end so the next
/// request is served from a fresh nvmlInit (see the class comment on Program).
/// </summary>
internal sealed class GpuSampler
{
    private static readonly TimeSpan InitRetryDelay = TimeSpan.FromSeconds(10);

    private bool _initialized; // nvmlInit_v2 succeeded in this process
    private bool _dirty; // the device was out while NVML was initialized: never reuse that state
    private bool _junctionProbed;
    private bool _junctionSupported;
    private DateTime _initRetryAtUtc = DateTime.MinValue;

    public (string Response, bool Reset) Sample()
    {
        // 1. Windows' view first. While the GPU is out, NVML is not touched at all.
        if (!NvidiaPnp.IsOnline())
        {
            if (_initialized)
            {
                _dirty = true;
            }

            return ("no|gpu-offline", false);
        }

        // 2. The device went away and came back under an initialized NVML. The
        //    crash dumps show NVML keeps cached pointers from before such an
        //    outage, so hand the work to a new process instead of reusing them.
        if (_dirty)
        {
            return ("no|resetting", true);
        }

        if (!_initialized)
        {
            if (DateTime.UtcNow < _initRetryAtUtc)
            {
                return ("no|init-wait", false);
            }

            int init;
            try
            {
                init = Nvml.nvmlInit_v2();
            }
            catch (DllNotFoundException)
            {
                return ("no|nvml-missing", false);
            }
            catch (EntryPointNotFoundException)
            {
                return ("no|nvml-incompatible", false);
            }

            if (init != Nvml.Success)
            {
                // Nothing is initialized yet, so no state can be stale: stay
                // alive and retry later instead of churning processes.
                _initRetryAtUtc = DateTime.UtcNow.Add(InitRetryDelay);
                return ($"no|init-failed|{Nvml.Name(init)}", false);
            }

            _initialized = true;
        }

        try
        {
            return (SampleDevice(), false);
        }
        catch (NvmlStateException ex)
        {
            // NVML reported the device unusable, which makes every cached
            // pointer it holds suspect. End the process; the GUI restarts it
            // and the next sample starts from a clean nvmlInit.
            return ($"bad|{ex.Call}|{Nvml.Name(ex.Code)}", true);
        }
    }

    private string SampleDevice()
    {
        var countCode = Nvml.nvmlDeviceGetCount_v2(out var count);
        Check("count", countCode);
        if (count == 0)
        {
            _dirty = true;
            return "no|no-device";
        }

        var handleCode = Nvml.nvmlDeviceGetHandleByIndex_v2(0, out var device);
        Check("handle", handleCode);

        var nameBytes = new byte[96];
        var nameCode = Nvml.nvmlDeviceGetName(device, nameBytes, (uint)nameBytes.Length);
        Check("name", nameCode);

        var name = "GPU";
        if (nameCode == Nvml.Success)
        {
            var end = Array.IndexOf(nameBytes, (byte)0);
            var decoded = Encoding.UTF8.GetString(nameBytes, 0, end < 0 ? nameBytes.Length : end).TrimEnd('\0');
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                name = decoded;
            }
        }

        var coreClock = Read("clock-graphics", () => (Nvml.nvmlDeviceGetClockInfo(device, Nvml.ClockGraphics, out var v), v));
        var memClock = Read("clock-memory", () => (Nvml.nvmlDeviceGetClockInfo(device, Nvml.ClockMem, out var v), v));
        var util = Read("utilization", () => (Nvml.nvmlDeviceGetUtilizationRates(device, out var v), v));
        var temp = Read("temperature", () => (Nvml.nvmlDeviceGetTemperature(device, Nvml.TempGpu, out var v), v));

        // Junction temperature: one probe decides support for the life of the
        // process. A failed probe only means "no such sensor" (this GPU answers
        // INVALID_ARGUMENT for it); the calls after it still report real faults.
        var junction = 0u;
        if (!_junctionProbed)
        {
            _junctionProbed = true;
            _junctionSupported = Nvml.nvmlDeviceGetTemperature(device, Nvml.TempGpuMax, out _) == Nvml.Success;
        }

        if (_junctionSupported)
        {
            junction = Read("temperature-junction", () => (Nvml.nvmlDeviceGetTemperature(device, Nvml.TempGpuMax, out var v), v));
        }

        var powerMw = Read("power", () => (Nvml.nvmlDeviceGetPowerUsage(device, out var v), v));
        var mem = Read("memory", () => (Nvml.nvmlDeviceGetMemoryInfo(device, out var v), v));

        return FormattableString.Invariant(
            $"ok|{name}|{coreClock}|{memClock}|{util.Gpu}|{util.Memory}|{temp}|{(junction > 0 ? junction.ToString() : "")}|{powerMw / 1000.0:0.000}|{mem.Used / (1024 * 1024)}|{mem.Total / (1024 * 1024)}");
    }

    /// <summary>Calls one query. A field the GPU does not have reads as default.</summary>
    private static T Read<T>(string call, Func<(int Code, T Value)> query)
    {
        var (code, value) = query();
        Check(call, code);
        return code == Nvml.Success ? value : default!;
    }

    /// <summary>Any code except success and "field not supported" invalidates NVML's device state.</summary>
    private static void Check(string call, int code)
    {
        if (Nvml.IsStateBroken(code))
        {
            throw new NvmlStateException(call, code);
        }
    }
}
