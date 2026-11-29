using System.Diagnostics;

namespace ClevoKbGui.Services;

/// <summary>
/// Live CPU telemetry via the WMI formatted perf class, unelevated and
/// kernel-driver-free (HVCI blocks WinRing0-based sensor stacks). Per-core
/// effective frequency = "% Processor Performance" x nominal base clock; load
/// comes from "% Processor Utility". CPU package temperature comes from the EC
/// via the helper's hardware feed.
///
/// PDH was tried first but its formatted-array API returns PDH_INVALID_
/// DATASOURCE on this Insider build (26340) even for plain real-time queries,
/// while the WMI perf provider serves the same counters fine - so queries run
/// on a background worker at ~1 Hz and Sample() hands back the last snapshot.
/// </summary>
public sealed class CpuPerfMonitor : IDisposable
{
    public sealed record CpuSample(double LoadPct, double AvgClockMhz, double MaxClockMhz);

    private double _baseMhz = 2000;
    private CpuSample? _last;
    private DateTime _lastQuery = DateTime.MinValue;
    private volatile bool _querying;
    private int _failLogs;

    public bool Start()
    {
        _baseMhz = ReadBaseClockMhz();
        Refresh();
        return true;
    }

    public CpuSample? Sample()
    {
        // Kick a background refresh at most ~1x/second; return the last value.
        if (!_querying && (DateTime.UtcNow - _lastQuery).TotalMilliseconds > 900)
        {
            Refresh();
        }

        return _last;
    }

    private void Refresh()
    {
        _querying = true;
        _ = Task.Run(() =>
        {
            try
            {
                double perfTotal = -1, utilTotal = 0, maxPerf = 0;
                using var searcher = new System.Management.ManagementObjectSearcher(
                    "root\\CIMV2",
                    "SELECT Name, PercentProcessorPerformance, PercentProcessorUtility FROM Win32_PerfFormattedData_Counters_ProcessorInformation");
                foreach (var item in searcher.Get())
                {
                    var name = item["Name"]?.ToString() ?? "";
                    var perf = ToDouble(item["PercentProcessorPerformance"]);
                    if (name == "_Total")
                    {
                        perfTotal = perf;
                        utilTotal = ToDouble(item["PercentProcessorUtility"]);
                    }
                    else if (name.Contains(','))
                    {
                        // Per-core instances are "node,core" like "0,0".
                        maxPerf = Math.Max(maxPerf, perf);
                    }
                }

                if (perfTotal >= 0)
                {
                    _last = new CpuSample(
                        Math.Clamp(utilTotal, 0, 100),
                        _baseMhz * perfTotal / 100.0,
                        _baseMhz * Math.Max(maxPerf, perfTotal) / 100.0);
                }
                else if (++_failLogs <= 3)
                {
                    DiagLog.Write("wmi perf: no _Total row");
                }
            }
            catch (Exception ex)
            {
                if (++_failLogs <= 3)
                {
                    DiagLog.Write("wmi perf failed: " + ex.Message);
                }
            }
            finally
            {
                _lastQuery = DateTime.UtcNow;
                _querying = false;
            }
        });
    }

    private static double ToDouble(object? value) =>
        value switch
        {
            null => 0,
            double d => d,
            _ => double.TryParse(value.ToString(), out var parsed) ? parsed : 0,
        };

    private static double ReadBaseClockMhz()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine
                .OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int mhz && mhz > 100)
            {
                return mhz;
            }
        }
        catch
        {
        }

        return 2000;
    }

    public void Dispose()
    {
    }
}
