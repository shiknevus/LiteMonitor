using System.Globalization;

namespace LiteMonitor.src.Core;

internal enum MetricType { Percent, Temperature, Memory, DataSize, DataSpeed, Frequency, Power, Voltage, Rpm, Uptime }

internal static class MetricUtils
{
    public const int STATE_SAFE = 0;
    public const int STATE_WARN = 1;
    public const int STATE_CRIT = 2;
    private const double MiB = 1_048_576d;
    private static readonly string[] Sizes = ["KB", "MB", "GB", "TB", "PB"];
    private static readonly string[] Rates = ["KB/s", "MB/s", "GB/s", "TB/s", "PB/s"];

    public static MetricType GetType(string key) => key switch
    {
        "CPU.Temp" or "GPU.Temp" or "MOBO.Temp" or "DISK.Temp" => MetricType.Temperature,
        "MEM.Load" or "GPU.VRAM" => MetricType.Memory,
        "NET.Down" or "NET.Up" or "DISK.Read" or "DISK.Write" => MetricType.DataSpeed,
        "DATA.DayDown" or "DATA.DayUp" => MetricType.DataSize,
        "CPU.Clock" or "GPU.Clock" => MetricType.Frequency,
        "CPU.Power" or "GPU.Power" or "BAT.Power" or "SYS.Power" => MetricType.Power,
        "BAT.Voltage" => MetricType.Voltage,
        "FAN.1" or "FAN.2" => MetricType.Rpm,
        "DASH.Uptime" => MetricType.Uptime,
        _ => MetricType.Percent
    };

    // The island draws each time suffix separately. Plain text keeps the same compact notation.
    internal static (string Major, string MajorUnit, string Minor, string MinorUnit) UptimeParts(float seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 3153600000f));
        return span.Days > 0
            ? ($"{span.Days}", "d", $"{span.Hours:00}", "h")
            : ($"{span.Hours}", "h", $"{span.Minutes:00}", "m");
    }

    public static (string Value, string Unit) FormatReading(string key, float? reading, Settings cfg, bool estimated = false)
    {
        if (reading is not float value || !float.IsFinite(value)) return ("—", "");
        switch (GetType(key))
        {
            case MetricType.Uptime:
                var time = UptimeParts(value);
                return ($"{time.Major}{time.MajorUnit} {time.Minor}{time.MinorUnit}", "");
            case MetricType.DataSpeed:
                return Size(value, Rates);
            case MetricType.DataSize:
                return Size(value, Sizes);
            case MetricType.Memory:
                float total = key == "GPU.VRAM" ? Settings.DetectedGpuVramTotalGB : Settings.DetectedRamTotalGB;
                if (key == "MEM.Load" && total <= 0) return ("—", "");
                return (key == "MEM.Load" || cfg.MemoryDisplayMode == 1) && total > 0
                    ? Size(value * 0.01d * total * 1073741824d, Sizes)
                    : (value.ToString("0.#", CultureInfo.CurrentCulture), "%");
            case MetricType.Temperature: return (value.ToString("0", CultureInfo.CurrentCulture), "°C");
            case MetricType.Frequency: return ((value / 1000f).ToString("0.00", CultureInfo.CurrentCulture), "GHz");
            case MetricType.Rpm: return (value.ToString("0", CultureInfo.CurrentCulture), "RPM");
            case MetricType.Voltage: return (value.ToString("0.#", CultureInfo.CurrentCulture), "V");
            case MetricType.Power:
                string prefix = key == "SYS.Power" && estimated ? "≈" : "";
                return (prefix + value.ToString("0.#", CultureInfo.CurrentCulture), "W");
            default:
                if (key == "BAT.Percent")
                {
                    var power = SystemInformation.PowerStatus;
                    bool charging = power.PowerLineStatus == PowerLineStatus.Online &&
                        power.BatteryChargeStatus != BatteryChargeStatus.Unknown &&
                        power.BatteryChargeStatus.HasFlag(BatteryChargeStatus.Charging);
                    return (value.ToString("0", CultureInfo.CurrentCulture), charging ? "%⚡" : "%");
                }
                return (value >= 99.95f ? "100" : value.ToString("0.0", CultureInfo.CurrentCulture), "%");
        }
    }

    private static (string, string) Size(double bytes, string[] units)
    {
        double n = Math.Max(0, bytes) / 1024d;
        int index = 0;
        while (n >= 999.5 && index < units.Length - 1) { n /= 1024; index++; }
        return (n.ToString(n < 9.995 ? "0.00" : n < 99.95 ? "0.0" : "0", CultureInfo.CurrentCulture), units[index]);
    }

    public static int GetState(string key, double value, Settings settings)
    {
        if (!double.IsFinite(value)) return STATE_SAFE;
        if (key == "BAT.Percent") return value <= 20 ? STATE_CRIT : value <= 60 ? STATE_WARN : STATE_SAFE;

        var t = settings.Thresholds;
        var thresholds = key switch
        {
            "NET.Up" => t.NetUpMB, "NET.Down" => t.NetDownMB,
            "DATA.DayUp" => t.DataUpMB, "DATA.DayDown" => t.DataDownMB,
            "DISK.Read" or "DISK.Write" => t.DiskIOMB,
            "CPU.Temp" or "GPU.Temp" or "MOBO.Temp" or "DISK.Temp" => t.Temp,
            "CPU.Load" or "GPU.Load" or "MEM.Load" or "MEM.Percent" or "GPU.VRAM" or "DISK.Activity" => t.Load,
            _ => null
        };
        if (thresholds != null)
        {
            if (GetType(key) is MetricType.DataSize or MetricType.DataSpeed) value /= MiB;
            return value >= thresholds.Crit ? STATE_CRIT : value >= thresholds.Warn ? STATE_WARN : STATE_SAFE;
        }

        double peak = key switch
        {
            "CPU.Clock" => settings.RecordedMaxCpuClock, "CPU.Power" => settings.RecordedMaxCpuPower,
            "GPU.Clock" => settings.RecordedMaxGpuClock, "GPU.Power" => settings.RecordedMaxGpuPower,
            _ => 0
        };
        if (peak <= 0) return STATE_SAFE;
        return value >= peak * 0.90 ? STATE_CRIT : value >= peak * 0.80 ? STATE_WARN : STATE_SAFE;
    }
}
