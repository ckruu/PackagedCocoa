using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

namespace ClevoKbGui.Services;

/// <summary>
/// Live CPU telemetry ported from CC40's CPU clock class. The clock comes from
/// GetCurrentCpuSpeed.dll (GetProcessorPerformance x GetBaseSpeed - the same
/// DLL CC40 ships, which reads the PDH "% Processor Performance" counter and
/// WMI MaxClockSpeed for the base). When the DLL reports no performance or no
/// base, CC40 falls back to the WMI CurrentClockSpeed base and the
/// "% Processor Performance" counter; both fallbacks are kept here. Load comes
/// from "% Processor Utility" via the WMI formatted perf class (the same
/// counter CC40 reads).
/// </summary>
public sealed class CpuPerfMonitor : IDisposable
{
    public sealed record CpuSample(double LoadPct, double AvgClockMhz, double MaxClockMhz);

    [DllImport("GetCurrentCpuSpeed.dll", EntryPoint = "GetProcessorPerformance")]
    private static extern double GetProcessorPerformance();

    [DllImport("GetCurrentCpuSpeed.dll", EntryPoint = "GetBaseSpeed")]
    private static extern int GetBaseSpeed();

    private double _baseMhz = 2000;
    private bool _dllUnavailable;
    private int _dllFailLogs;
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
                using (var searcher = new ManagementObjectSearcher(
                    "root\\CIMV2",
                    "SELECT Name, PercentProcessorPerformance, PercentProcessorUtility FROM Win32_PerfFormattedData_Counters_ProcessorInformation"))
                {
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
                }

                // CC40: clock = (uint)(GetProcessorPerformance() * GetBaseSpeed()),
                // falling back to "% Processor Performance" x base / 100.
                var dllPerf = ReadProcessorPerformance();
                double clockMhz;
                if (dllPerf > 0)
                {
                    clockMhz = Math.Truncate(dllPerf * _baseMhz);
                }
                else if (perfTotal >= 0)
                {
                    clockMhz = Math.Truncate(_baseMhz * perfTotal / 100.0);
                }
                else
                {
                    clockMhz = _baseMhz;
                }

                if (clockMhz <= 0)
                {
                    clockMhz = _baseMhz;
                }

                var maxMhz = perfTotal >= 0
                    ? _baseMhz * Math.Max(maxPerf, perfTotal) / 100.0
                    : clockMhz;
                _last = new CpuSample(
                    Math.Clamp(utilTotal, 0, 100),
                    clockMhz,
                    Math.Max(maxMhz, clockMhz));

                if (perfTotal < 0 && ++_failLogs <= 3)
                {
                    DiagLog.Write("wmi perf: no _Total row");
                }
            }
            catch (Exception ex)
            {
                if (++_failLogs <= 3)
                {
                    DiagLog.Write("cpu perf failed: " + ex.Message);
                }
            }
            finally
            {
                _lastQuery = DateTime.UtcNow;
                _querying = false;
            }
        });
    }

    private double ReadProcessorPerformance()
    {
        if (_dllUnavailable)
        {
            return 0;
        }

        try
        {
            return GetProcessorPerformance();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _dllUnavailable = true;
            DiagLog.Write("GetCurrentCpuSpeed.dll unavailable: " + ex.Message);
            return 0;
        }
        catch (Exception ex)
        {
            if (++_dllFailLogs <= 3)
            {
                DiagLog.Write("GetProcessorPerformance failed: " + ex.Message);
            }

            return 0;
        }
    }

    private static double ToDouble(object? value) =>
        value switch
        {
            null => 0,
            double d => d,
            _ => double.TryParse(value.ToString(), out var parsed) ? parsed : 0,
        };

    /// <summary>
    /// CC40's base clock: GetBaseSpeed() (the DLL reads WMI MaxClockSpeed), then
    /// WMI Win32_Processor.CurrentClockSpeed, then the registry ~MHz value as a
    /// last resort.
    /// </summary>
    private double ReadBaseClockMhz()
    {
        try
        {
            var dllBase = GetBaseSpeed();
            if (dllBase > 0)
            {
                return dllBase;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _dllUnavailable = true;
            DiagLog.Write("GetCurrentCpuSpeed.dll unavailable: " + ex.Message);
        }
        catch (Exception ex)
        {
            DiagLog.Write("GetBaseSpeed failed: " + ex.Message);
        }

        try
        {
            using var searcher = new ManagementObjectSearcher("root\\CIMV2", "SELECT CurrentClockSpeed FROM Win32_Processor");
            foreach (var item in searcher.Get())
            {
                var mhz = ToDouble(item["CurrentClockSpeed"]);
                if (mhz >= 1000)
                {
                    return mhz;
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("wmi base clock failed: " + ex.Message);
        }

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
