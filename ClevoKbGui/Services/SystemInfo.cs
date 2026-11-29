using System.Management;
using Microsoft.Win32;

namespace ClevoKbGui.Services;

/// <summary>
/// Static hardware identity for the Home overview card: CPU name/base clock,
/// installed RAM (type + speed) and the OS disk. Everything is queried once,
/// cached forever, and degrades to empty strings when a source is missing.
/// </summary>
public static class SystemInfo
{
    public sealed record CpuInfo(string Brand, string Model, double BaseGHz);

    public sealed record RamInfo(long TotalBytes, string Type, int SpeedMTs);

    public sealed record DiskInfo(string Model, long TotalBytes);

    private static CpuInfo? _cpu;
    private static RamInfo? _ram;
    private static DiskInfo? _osDisk;
    private static readonly object _lock = new();

    /// <summary>CPU marketing name + base clock from the registry (CCC reads the same keys).</summary>
    public static CpuInfo GetCpu()
    {
        if (_cpu is { } cached)
        {
            return cached;
        }

        lock (_lock)
        {
            if (_cpu is { } again)
            {
                return again;
            }

            var name = "";
            double mhz = 0;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                name = key?.GetValue("ProcessorNameString") as string ?? "";
                if (key?.GetValue("~MHz") is int reported && reported > 0)
                {
                    mhz = reported;
                }
                else if (int.TryParse(key?.GetValue("~MHz") as string, out var parsed) && parsed > 0)
                {
                    mhz = parsed;
                }
            }
            catch
            {
                // Registry read is best-effort.
            }

            var (brand, model) = ParseCpuName(name);
            _cpu = new CpuInfo(brand, model, mhz / 1000.0);
            return _cpu;
        }
    }

    /// <summary>
    /// "12th Gen Intel(R) Core(TM) i5-12450H" becomes ("12th Intel i5", "12450H").
    /// AMD names fall back to their model token; unknown names to the raw string.
    /// </summary>
    private static (string Brand, string Model) ParseCpuName(string name)
    {
        var raw = name.Trim();
        if (raw.Length == 0)
        {
            return ("", "");
        }

        var brand = raw.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel" :
                    raw.Contains("AMD", StringComparison.OrdinalIgnoreCase) ? "AMD" : "";
        var gen = "";
        var genMatch = System.Text.RegularExpressions.Regex.Match(raw, @"(\d+)(st|nd|rd|th) Gen", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (genMatch.Success)
        {
            gen = genMatch.Groups[1].Value + genMatch.Groups[2].Value + " ";
        }

        var tier = "";
        var tierMatch = System.Text.RegularExpressions.Regex.Match(raw, @"Core\(TM\)\s+(i\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (tierMatch.Success)
        {
            tier = " " + tierMatch.Groups[1].Value;
        }
        else
        {
            var ryzen = System.Text.RegularExpressions.Regex.Match(raw, @"Ryzen[^\w]*\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (ryzen.Success)
            {
                tier = " Ryzen " + ryzen.Groups[1].Value;
            }
        }

        var model = "";
        var modelMatch = System.Text.RegularExpressions.Regex.Match(raw, @"(i\d-\w+|Ryzen[^\w]*\s*\d \w+ \d+\w*)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (modelMatch.Success)
        {
            model = modelMatch.Groups[1].Value;
        }

        return (gen + brand + tier, model);
    }

    /// <summary>Installed SODIMMs via WMI (same source CCC uses) with DDR class + fastest MT/s.</summary>
    public static RamInfo? GetRam()
    {
        if (_ram is { } cached)
        {
            return cached;
        }

        lock (_lock)
        {
            if (_ram is { } again)
            {
                return again;
            }

            long total = 0;
            var speed = 0;
            var type = "";
            try
            {
                using var searcher = new ManagementObjectSearcher("root\\CIMV2", "SELECT Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType FROM Win32_PhysicalMemory");
                foreach (var item in searcher.Get())
                {
                    if (item["Capacity"] is not null && ulong.TryParse(item["Capacity"].ToString(), out var cap))
                    {
                        total += (long)cap;
                    }

                    var configured = ToInt(item["ConfiguredClockSpeed"]);
                    var rated = ToInt(item["Speed"]);
                    speed = Math.Max(speed, configured > 0 ? configured : rated);

                    var smbios = ToInt(item["SMBIOSMemoryType"]);
                    type = smbios switch
                    {
                        26 => "DDR4",
                        34 => "DDR5",
                        24 => "DDR3",
                        18 => "DDR",
                        _ => type,
                    };
                }
            }
            catch (Exception ex)
            {
                DiagLog.Write("ram query failed: " + ex.Message);
                return null; // not cached; the next call retries
            }

            if (total == 0)
            {
                return null;
            }

            _ram = new RamInfo(total, type, speed);
            return _ram;
        }
    }

    /// <summary>Model + size of the disk Windows boots from (the "System storage" row).</summary>
    public static DiskInfo? GetOsDisk()
    {
        if (_osDisk is { } cached)
        {
            return cached;
        }

        lock (_lock)
        {
            if (_osDisk is { } again)
            {
                return again;
            }

            var model = "";
            long bytes = 0;
            try
            {
                // Resolve the volume Windows actually runs from (%SystemDrive%, the
                // C: drive) to its underlying PHYSICAL disk through the WMI
                // association chain. The old query used Win32_DiskPartition
                // BootPartition=TRUE, which on UEFI/GPT marks the EFI SYSTEM
                // partition — that lives on whatever disk the firmware boots from
                // (here the secondary VRX SSD), so the row reported the wrong drive.
                var systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
                var deviceId = "";
                using (var maps = new ManagementObjectSearcher("root\\CIMV2",
                    $"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID='{systemDrive}'}} WHERE AssocClass = Win32_LogicalDiskToPartition"))
                {
                    foreach (var p in maps.Get())
                    {
                        deviceId = p["DeviceID"]?.ToString() ?? "";
                        break;
                    }
                }

                var diskIndex = -1;
                if (deviceId.Length > 0)
                {
                    using (var maps = new ManagementObjectSearcher("root\\CIMV2",
                        $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{deviceId.Replace("\\", "\\\\")}'}} WHERE AssocClass = Win32_DiskDriveToDiskPartition"))
                    {
                        foreach (var d in maps.Get())
                        {
                            if (d["Index"] is not null && int.TryParse(d["Index"].ToString(), out var idx))
                            {
                                diskIndex = idx;
                            }
                            break;
                        }
                    }
                }

                var filter = diskIndex >= 0 ? $"WHERE Index = {diskIndex}" : $"WHERE DeviceID LIKE '{systemDrive[0]}%'";
                using var drives = new ManagementObjectSearcher("root\\CIMV2", $"SELECT Model, Size, Index FROM Win32_DiskDrive {filter}");
                foreach (var d in drives.Get())
                {
                    model = d["Model"]?.ToString() ?? "";
                    if (d["Size"] is not null && ulong.TryParse(d["Size"].ToString(), out var size))
                    {
                        bytes = (long)size;
                    }
                    break;
                }
            }
            catch (Exception ex)
            {
                DiagLog.Write("disk query failed: " + ex.Message);
                return null; // not cached; the next call retries
            }

            if (model.Length == 0 || bytes == 0)
            {
                return null;
            }

            _osDisk = new DiskInfo(model, bytes);
            return _osDisk;
        }
    }

    private static int ToInt(object? value)
    {
        return value switch
        {
            null => 0,
            int i => i,
            ushort us => us,
            uint ui => (int)ui,
            _ => int.TryParse(value.ToString(), out var parsed) ? parsed : 0,
        };
    }
}
