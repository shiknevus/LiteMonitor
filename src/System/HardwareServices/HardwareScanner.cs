using System.Security.Cryptography;
using System.Text;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Gpu;
using LibreHardwareMonitor.Hardware.Storage;

namespace LiteMonitor.src.SystemServices;

internal sealed record DeviceOption(string Label, string Value, string? Alias = null, string? LegacyId = null)
{
    internal static DeviceOption? Resolve(DeviceOption[] devices, string preferred, out bool ambiguous)
    {
        ambiguous = false;
        if (string.IsNullOrEmpty(preferred)) return null;
        var exact = Array.Find(devices, d => Matches(d.Value) || Matches(d.LegacyId));
        if (exact != null) return exact;
        DeviceOption? match = null;
        foreach (var device in devices)
        {
            if (!Matches(device.Label) && !Matches(device.Alias)) continue;
            if (match != null)
            {
                ambiguous = true;
                return null;
            }
            match = device;
        }
        return match;

        bool Matches(string? name) => preferred.Equals(name, StringComparison.OrdinalIgnoreCase);
    }
}

internal static class HardwareScanner
{
    public static bool IsGpuHardware(IHardware hardware) =>
        hardware.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuIntel or HardwareType.GpuAmd;

    public static DeviceOption[] Options(IHardware[] devices)
    {
        var ids = devices.Select(Id).ToArray();
        return devices.Select((device, index) =>
        {
            string id = ids[index];
            string fallback = device.Identifier.ToString();
            if (ids.Count(i => i == id) > 1) id = fallback;
            bool sameName = devices.Count(d => d.Name.Equals(device.Name, StringComparison.OrdinalIgnoreCase)) > 1;
            string label = sameName ? $"{device.Name} · {fallback}" : device.Name;
            if (device is StorageDevice storage && sameName)
                label = $"{device.Name} · 磁盘 {storage.Storage.DriveNumber}";
            return new DeviceOption(label, id, device.Name, IsGpuHardware(device) ? fallback : null);
        }).ToArray();
    }

    public static IHardware? FindGpuByConfig(IComputer computer, string preferred)
    {
        var gpus = computer.Hardware.Where(IsGpuHardware).ToArray();
        var options = Options(gpus);
        var match = DeviceOption.Resolve(options, preferred, out bool ambiguous);
        if (match != null) return gpus[Array.IndexOf(options, match)];
        return ambiguous ? null : gpus.OrderBy(Id, StringComparer.Ordinal).MinBy(HardwareRules.GetHwPriority);
    }

    public static string Id(IHardware? hardware)
    {
        if (hardware == null) return "";
        // Persist an opaque identifier, not a disk serial number. Use LHM's
        // identifier if the driver cannot supply a unique hardware property.
        string? identity = hardware switch
        {
            StorageDevice d when !string.IsNullOrWhiteSpace(d.Storage.SerialNumber) =>
                $"disk/{d.Storage.Model}/{d.Storage.SerialNumber.Trim()}",
            GenericGpu g when !string.IsNullOrWhiteSpace(g.DeviceId) => $"gpu/{g.DeviceId}",
            _ => null
        };
        return identity == null ? hardware.Identifier.ToString() :
            "device/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
    }
}
