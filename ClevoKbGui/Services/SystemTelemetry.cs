namespace ClevoKbGui.Services;

/// <summary>
/// Process-wide CPU/GPU telemetry shared by Home and the tray flyout's System
/// tab. One GpuTelemetryClient means one GpuWorker child process (nvml.dll must
/// never load into the GUI, and two workers would poll the same device twice).
/// Both monitors start lazily on first use.
/// </summary>
public static class SystemTelemetry
{
    private static readonly Lazy<GpuTelemetryClient> s_gpu = new(() =>
    {
        var client = new GpuTelemetryClient();
        client.Start();
        return client;
    });

    private static readonly Lazy<CpuPerfMonitor> s_cpu = new(() =>
    {
        var monitor = new CpuPerfMonitor();
        monitor.Start();
        return monitor;
    });

    public static GpuTelemetryClient Gpu => s_gpu.Value;

    public static CpuPerfMonitor Cpu => s_cpu.Value;
}
