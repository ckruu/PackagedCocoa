using System.Runtime.InteropServices;

namespace GpuWorker;

/// <summary>
/// Windows' own view of the NVIDIA GPU (PnP), asked BEFORE any NVML call.
/// This is the only presence check that does not depend on NVML's internal
/// state: nvmlDeviceGetCount answers from a list built at nvmlInit, so it keeps
/// reporting a device whose cached data NVML has already released - which is
/// exactly the state that faults in nvmlDeviceGetClockInfo.
/// </summary>
internal static class NvidiaPnp
{
    private const uint DigcfPresent = 0x00000002;
    private const uint DnStarted = 0x00000008;
    private const uint DnHasProblem = 0x00000400;
    private const uint CrSuccess = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SpDevinfoData deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr deviceInfoSet, ref SpDevinfoData deviceInfoData, char[] deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    // cfgmgr32 exports this one without the usual W suffix.
    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);

    /// <summary>
    /// True when an NVIDIA display device is present and its driver is started.
    /// If Windows cannot answer the question at all, returns true: the PnP view
    /// is an extra guard, never a reason by itself to hide GPU telemetry.
    /// </summary>
    public static bool IsOnline()
    {
        try
        {
            return QueryOnline();
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static bool QueryOnline()
    {
        // GUID_DEVCLASS_DISPLAY.
        var displayClass = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");
        IntPtr set = SetupDiGetClassDevsW(ref displayClass, IntPtr.Zero, IntPtr.Zero, DigcfPresent);
        if (set == new IntPtr(-1))
        {
            return true;
        }

        try
        {
            for (uint index = 0; ; index++)
            {
                var info = new SpDevinfoData { cbSize = (uint)Marshal.SizeOf<SpDevinfoData>() };
                if (!SetupDiEnumDeviceInfo(set, index, ref info))
                {
                    break;
                }

                var idBuffer = new char[512];
                if (!SetupDiGetDeviceInstanceIdW(set, ref info, idBuffer, (uint)idBuffer.Length, out _)
                    || !StartsWithNvidiaPci(idBuffer))
                {
                    continue;
                }

                if (CM_Get_DevNode_Status(out var status, out var problem, info.DevInst, 0) == CrSuccess
                    && (status & DnStarted) != 0
                    && (status & DnHasProblem) == 0
                    && problem == 0)
                {
                    return true;
                }
            }

            // Enumerated fine but no NVIDIA device is started (absent, powered
            // gated, or carrying a problem code): offline.
            return false;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool StartsWithNvidiaPci(char[] instanceId)
    {
        const string prefix = "PCI\\VEN_10DE";
        if (instanceId.Length < prefix.Length)
        {
            return false;
        }

        for (var i = 0; i < prefix.Length; i++)
        {
            if (char.ToUpperInvariant(instanceId[i]) != prefix[i])
            {
                return false;
            }
        }

        return true;
    }
}
