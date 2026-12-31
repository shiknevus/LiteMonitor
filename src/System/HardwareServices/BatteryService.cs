using LibreHardwareMonitor.Hardware;

namespace LiteMonitor.src.SystemServices;

internal static class BatteryService
{
    // LHM 0.9.6 publishes an absolute value in watts and puts the direction
    // of BATTERY_STATUS.Rate in the sensor name. AC presence is independent.
    internal static float? SignedWatts(string name, float value)
    {
        if (!float.IsFinite(value) || Math.Abs(value) > 1000) return null;
        if (value == 0) return 0;
        if (name.Equals("Discharge Rate", StringComparison.OrdinalIgnoreCase)) return -Math.Abs(value);
        if (name.Equals("Charge Rate", StringComparison.OrdinalIgnoreCase)) return Math.Abs(value);
        return null;
    }

    public static float? GetBatteryValue(string key, Dictionary<string, ISensor> sensors)
    {
        if (sensors.TryGetValue(key, out var sensor) && sensor.Value is float value && float.IsFinite(value))
        {
            if (key == "BAT.Percent") return value is >= 0 and <= 100 ? value : null;
            if (key == "BAT.Voltage") return value > 0 ? value : null;
            if (key == "BAT.Power") return SignedWatts(sensor.Name, value);
        }
        if (key != "BAT.Percent") return null;
        var status = System.Windows.Forms.SystemInformation.PowerStatus;
        if (status.BatteryChargeStatus is BatteryChargeStatus.Unknown or BatteryChargeStatus.NoSystemBattery ||
            status.BatteryLifePercent is < 0 or > 1) return null;
        return status.BatteryLifePercent * 100f;
    }
}
