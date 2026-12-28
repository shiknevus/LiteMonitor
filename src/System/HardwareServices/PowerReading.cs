namespace LiteMonitor.src.SystemServices;

internal enum PowerSource { None, Meter, Battery, Platform, Components }

internal readonly record struct PowerReading(float? Watts, PowerSource Source)
{
    public bool Estimated => Source == PowerSource.Components;
    public string Description => Source switch
    {
        PowerSource.Meter => "Windows 电源计",
        PowerSource.Battery => "电池放电功率",
        PowerSource.Platform => "平台功耗传感器",
        PowerSource.Components => "估算 · CPU 封装 + 独显",
        _ => "缺少整机功耗或 CPU 与独显功耗读数"
    };

    public static PowerReading Select(float? meter, float? battery, float? platform, float? package, float? discrete)
    {
        // Never add readings with overlapping coverage. A charging battery,
        // a zero-valued platform placeholder and an integrated GPU are not totals.
        if (meter is > 0 and <= 4000) return new(meter, PowerSource.Meter);
        if (battery is < 0 and >= -1000) return new(-battery, PowerSource.Battery);
        if (platform is > 0 and <= 4000) return new(platform, PowerSource.Platform);
        if (package is > 0 and <= 1500 && discrete is > 0 and <= 2000)
            return new(package + discrete, PowerSource.Components);
        return default;
    }
}
