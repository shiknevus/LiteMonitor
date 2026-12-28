using LibreHardwareMonitor.Hardware;

namespace LiteMonitor.src.SystemServices;

internal static class BatteryService
{
    public static float? GetBatteryValue(string key, Dictionary<string, ISensor> sensors)
    {
        if (sensors.TryGetValue(key, out var sensor) && sensor.Value is float value && float.IsFinite(value))
        {
            if (key == "BAT.Percent") return value is >= 0 and <= 100 ? value : null;
            if (key == "BAT.Voltage") return value > 0 ? value : null;
            if (key == "BAT.Power")
                return System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus switch
                {
                    PowerLineStatus.Online => Math.Abs(value),
                    PowerLineStatus.Offline => -Math.Abs(value),
                    _ => (float?)null
                };
        }
        if (key != "BAT.Percent") return null;
        var status = System.Windows.Forms.SystemInformation.PowerStatus;
        if (status.BatteryChargeStatus is BatteryChargeStatus.Unknown or BatteryChargeStatus.NoSystemBattery ||
            status.BatteryLifePercent is < 0 or > 1) return null;
        return status.BatteryLifePercent * 100f;
    }
}
