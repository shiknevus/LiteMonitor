using LibreHardwareMonitor.Hardware;

namespace LiteMonitor.src.SystemServices;

internal static class HardwareRules
{
    public static bool Has(string source, string part) => source.Contains(part, StringComparison.OrdinalIgnoreCase);

    // Integrated graphics power is normally part of the processor package.
    public static bool IsDiscreteGpu(HardwareType type, string name) => type switch
    {
        HardwareType.GpuNvidia => true,
        HardwareType.GpuIntel => IsDiscreteArc(name),
        HardwareType.GpuAmd => Has(name, "Radeon RX ") || Has(name, "Radeon PRO W") || Has(name, "Radeon VII"),
        _ => false
    };

    public static int GetHwPriority(IHardware hw)
    {
        if (Has(hw.Name, "Basic Render")) return 100;
        if (hw.HardwareType == HardwareType.GpuNvidia) return 0;
        if (hw.HardwareType == HardwareType.GpuAmd)
            return hw.Name.Equals("AMD Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        if (hw.HardwareType == HardwareType.GpuIntel)
            return IsDiscreteArc(hw.Name) ? 0 : Has(hw.Name, "Arc") ? 1 : 3;
        return 4;
    }

    public static bool IsDiscreteArc(string name)
    {
        if (!Has(name, "Arc")) return false;
        foreach (var word in name.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (word.Length >= 3 && word[0] is 'A' or 'a' or 'B' or 'b' &&
                char.IsAsciiDigit(word[1]) && char.IsAsciiDigit(word[2])) return true;
        return false;
    }
}
