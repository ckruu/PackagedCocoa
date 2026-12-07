using System.Runtime.InteropServices;

namespace GpuWorker;

/// <summary>
/// NVIDIA Management Library bindings plus the return-code vocabulary. These
/// P/Invokes used to live in the GUI process (ClevoKbGui.Services.NvmlMonitor);
/// they live here now so a fault inside nvml.dll can only kill this process.
/// </summary>
internal static class Nvml
{
    // nvml.h return codes (the ones this worker can act on are named).
    internal const int Success = 0;
    internal const int Uninitialized = 1;
    internal const int InvalidArgument = 2;
    internal const int NotSupported = 3;
    internal const int NoPermission = 4;
    internal const int NotFound = 6;
    internal const int InsufficientSize = 7;
    internal const int DriverNotLoaded = 9;
    internal const int Timeout = 10;
    internal const int CorruptedInmemory = 14;
    internal const int GpuIsLost = 15;
    internal const int ResetRequired = 16;
    internal const int LibRmVersionMismatch = 18;
    internal const int Memory = 20;
    internal const int NoData = 21;
    internal const int InsufficientVersion = 23;
    internal const int Unknown = 999;

    internal const int ClockGraphics = 0;
    internal const int ClockMem = 2;
    internal const int TempGpu = 0;
    internal const int TempGpuMax = 1; // hottest part of the die, driver 615+

    [StructLayout(LayoutKind.Sequential)]
    internal struct Utilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryInfo
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nvmlDeviceGetCount_v2(out uint count);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nvmlDeviceGetName(nint device, byte[] name, uint length);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nvmlDeviceGetClockInfo(nint device, int type, out uint clock);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nvmlDeviceGetUtilizationRates(nint device, out Utilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nvmlDeviceGetTemperature(nint device, int sensor, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nvmlDeviceGetPowerUsage(nint device, out uint milliwatts);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int nvmlDeviceGetMemoryInfo(nint device, out MemoryInfo memory);

    /// <summary>The GPU simply has no such sensor/field; the rest of the sample is still good.</summary>
    internal static bool IsFieldUnsupported(int code) => code is NotSupported or NoData;

    /// <summary>Every other failure means NVML's own device state is no longer trustworthy.</summary>
    internal static bool IsStateBroken(int code) => code != Success && !IsFieldUnsupported(code);

    internal static string Name(int code) => code switch
    {
        Success => "ok",
        Uninitialized => "UNINITIALIZED",
        InvalidArgument => "INVALID_ARGUMENT",
        NotSupported => "NOT_SUPPORTED",
        NoPermission => "NO_PERMISSION",
        5 => "ALREADY_INITIALIZED",
        NotFound => "NOT_FOUND",
        InsufficientSize => "INSUFFICIENT_SIZE",
        8 => "INSUFFICIENT_POWER",
        DriverNotLoaded => "DRIVER_NOT_LOADED",
        Timeout => "TIMEOUT",
        11 => "IRQ_ISSUE",
        12 => "LIBRARY_NOT_FOUND",
        13 => "FUNCTION_NOT_FOUND",
        CorruptedInmemory => "CORRUPTED_INMEMORY",
        GpuIsLost => "GPU_IS_LOST",
        ResetRequired => "RESET_REQUIRED",
        17 => "OPERATING_SYSTEM",
        LibRmVersionMismatch => "LIB_RM_VERSION_MISMATCH",
        19 => "IN_USE",
        Memory => "MEMORY",
        NoData => "NO_DATA",
        22 => "VGPU_ECC_NOT_SUPPORTED",
        InsufficientVersion => "INSUFFICIENT_VERSION",
        Unknown => "UNKNOWN",
        _ => "code " + code,
    };
}

/// <summary>A device call returned a code that invalidates NVML's device state.</summary>
internal sealed class NvmlStateException(string call, int code) : Exception(call + " -> " + Nvml.Name(code))
{
    public string Call { get; } = call;

    public int Code { get; } = code;
}
