namespace LiteMonitor.src.Core;

// The island, settings dialog and configuration migration share one catalog.
internal static class MetricLabelResolver
{
    internal readonly record struct Definition(string Key, string Name, string Label, bool Default = false);
    internal static readonly Definition[] Items =
    [
        new("DASH.Uptime", "系统运行时间", "运行时间", true),
        new("CPU.Load", "CPU 使用率", "CPU", true),
        new("CPU.Temp", "CPU 温度", "CPU 温度", true),
        new("GPU.Load", "GPU 使用率", "GPU", true),
        new("GPU.Temp", "GPU 温度", "GPU 温度", true),
        new("SYS.Power", "总功耗", "总功耗", true),
        new("MEM.Load", "已用内存", "已用内存", true),
        new("MEM.Percent", "内存使用率", "内存占比", true),
        new("NET.Down", "下载速度", "下载", true),
        new("NET.Up", "上传速度", "上传", true),
        new("DATA.DayDown", "今日下载流量", "今日下载", true),
        new("DATA.DayUp", "今日上传流量", "今日上传", true),
        new("CPU.Power", "CPU 功耗", "CPU 功耗"),
        new("CPU.Clock", "CPU 频率", "CPU 频率"),
        new("GPU.VRAM", "显存占用", "显存"),
        new("GPU.Power", "GPU 功耗", "GPU 功耗"),
        new("GPU.Clock", "GPU 频率", "GPU 频率"),
        new("DISK.Read", "磁盘读取速度", "磁盘读"),
        new("DISK.Write", "磁盘写入速度", "磁盘写"),
        new("DISK.Temp", "磁盘温度", "磁盘温度"),
        new("DISK.Activity", "磁盘活动时间", "磁盘活动"),
        new("FAN.1", "风扇 1 转速", "风扇 1"),
        new("FAN.2", "风扇 2 转速", "风扇 2"),
        new("BAT.Percent", "电池电量", "电量"),
        new("BAT.Power", "充放电功率", "充放电"),
        new("BAT.Voltage", "电池电压", "电池电压"),
        new("MOBO.Temp", "主板温度", "主板温度")
    ];
    private static readonly Dictionary<string, Definition> Catalog = Items.ToDictionary(i => i.Key, StringComparer.OrdinalIgnoreCase);

    public static string? CanonicalKey(string? key) => Catalog.GetValueOrDefault(key?.Trim() ?? "").Key;
    public static string GetFriendlyName(string key) => Catalog.GetValueOrDefault(key).Name ?? key;
    public static string ShortName(string key) => Catalog.GetValueOrDefault(key).Label ?? key;
}
