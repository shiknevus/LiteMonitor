using LibreHardwareMonitor.Hardware;

namespace LiteMonitor.src.SystemServices;

internal static class HardwareScanner
{
    public sealed record GpuOption(string Label, string Value);

    public static bool IsGpuHardware(IHardware hardware) =>
        hardware.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuIntel or HardwareType.GpuAmd;

    public static GpuOption[] ListAllGpuOptions(IComputer computer)
    {
        var options = new List<GpuOption>();
        foreach (var group in computer.Hardware.Where(IsGpuHardware).GroupBy(h => h.Name, StringComparer.OrdinalIgnoreCase))
        {
            int index = 1;
            foreach (var gpu in group)
                options.Add(new GpuOption(group.Count() > 1 ? $"{gpu.Name} #{index++}" : gpu.Name, Id(gpu)));
        }
        return options.ToArray();
    }

    public static IHardware? FindGpuByConfig(IComputer computer, string preferred)
    {
        var gpus = computer.Hardware.Where(IsGpuHardware).ToArray();
        var matched = gpus.FirstOrDefault(h => Id(h).Equals(preferred, StringComparison.OrdinalIgnoreCase));
        if (matched != null) return matched;
        // Old settings stored names. Only use a name when it is unambiguous.
        var byName = gpus.Where(h => h.Name.Equals(preferred, StringComparison.OrdinalIgnoreCase)).ToArray();
        return byName.Length == 1 ? byName[0] : gpus.MinBy(HardwareRules.GetHwPriority);
    }

    private static string Id(IHardware hardware) => hardware.Identifier?.ToString() ?? hardware.Name;
}
