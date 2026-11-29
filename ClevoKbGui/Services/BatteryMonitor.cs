using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ClevoKbGui.Services;

/// <summary>
/// Battery state: live charge/AC via GetSystemPowerStatus (zero-dep P/Invoke)
/// and design/full-charge health via a one-shot powercfg /batteryreport parse
/// (the report works unelevated - verified on this machine; the firmware's
/// BatteryStaticData WMI class is broken here, so the report is the source).
/// </summary>
public sealed class BatteryMonitor
{
    public sealed record BatteryLive(int Percent, bool AcOnline, bool Charging, bool Valid);

    public sealed record BatteryHealth(int DesignMwh, int FullMwh, int CycleCount, bool Valid)
    {
        public double HealthPct => DesignMwh > 0 ? FullMwh * 100.0 / DesignMwh : 0;
    }

    private static BatteryHealth? _cachedHealth;

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte AcLineStatus;      // 0 = on battery, 1 = on AC
        public byte BatteryFlag;       // bit 3 (0x08) = charging; 0x80 = no battery
        public byte BatteryLifePercent; // 0-100, 255 = unknown
        public byte Reserved1;
        public int BatteryLifeTime;    // seconds, -1 = unknown
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    public static BatteryLive GetLive()
    {
        if (!GetSystemPowerStatus(out var status) || status.BatteryFlag == 128)
        {
            return new BatteryLive(0, false, false, Valid: false);
        }

        var percent = status.BatteryLifePercent;
        if (percent > 100)
        {
            percent = 0;
        }

        return new BatteryLive(
            percent,
            status.AcLineStatus == 1,
            (status.BatteryFlag & 0x08) != 0,
            Valid: true);
    }

    /// <summary>Health from the cached report parse, or a fresh one.</summary>
    public static async Task<BatteryHealth> GetHealthAsync(bool force = false)
    {
        if (_cachedHealth is { } cached && !force)
        {
            return cached;
        }

        return _cachedHealth = await Task.Run(GenerateHealth).ConfigureAwait(false);
    }

    private static BatteryHealth GenerateHealth()
    {
        try
        {
            var dir = StateStore.Directory;
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "battery-report.html");
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powercfg",
                Arguments = $"/batteryreport /output \"{path}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            process?.WaitForExit(15000);

            if (!File.Exists(path))
            {
                return new BatteryHealth(0, 0, 0, Valid: false);
            }

            var html = File.ReadAllText(path);
            var design = MatchMwh(html, "DESIGN CAPACITY");
            var full = MatchMwh(html, "FULL CHARGE CAPACITY");
            var cycles = MatchCycles(html);
            return new BatteryHealth(design, full, cycles, design > 0 && full > 0);
        }
        catch
        {
            return new BatteryHealth(0, 0, 0, Valid: false);
        }
    }

    private static int MatchMwh(string html, string label)
    {
        var match = Regex.Match(
            html,
            $@"{Regex.Escape(label)}</span></td><td>\s*([\d.,]+)\s*mWh",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return 0;
        }

        return int.TryParse(match.Groups[1].Value.Replace(",", "").Replace(".", ""), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static int MatchCycles(string html)
    {
        var match = Regex.Match(
            html,
            @"CYCLE COUNT</span></td><td>\s*(\d+)",
            RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var value) ? value : 0;
    }
}
