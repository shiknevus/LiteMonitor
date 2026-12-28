using System.Management;

namespace LiteMonitor.src.SystemServices;

/// <summary>Read only RPM channels that the firmware explicitly advertises.</summary>
internal sealed class FirmwareSensors : IDisposable
{
    private ManagementObject? _provider;
    private readonly HashSet<uint> _readable = [];
    private long _nextProbe;
    private const uint Fan1 = 0x04030001, Fan2 = 0x04030002;

    public float? ReadFan(int channel)
    {
        if (channel is not (1 or 2)) return null;
        uint id = channel == 1 ? Fan1 : Fan2;
        try
        {
            if (_provider == null && Environment.TickCount64 >= _nextProbe) Probe();
            if (_provider == null || !_readable.Contains(id)) return null;
            using var input = _provider.GetMethodParameters("GetFeatureValue");
            input["IDs"] = id;
            using var output = _provider.InvokeMethod("GetFeatureValue", input, null);
            if (output?["value"] is uint rpm && rpm <= 20000) return rpm;
        }
        catch (Exception ex) when (ex is ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            _nextProbe = Environment.TickCount64 + 60_000;
            Dispose();
        }
        return null;
    }

    private void Probe()
    {
        _nextProbe = Environment.TickCount64 + 60_000;
        _readable.Clear();
        using var caps = new ManagementObjectSearcher(@"root\wmi",
            "SELECT IDs, Capability, Active FROM LENOVO_CAPABILITY_DATA_00");
        using var rows = caps.Get();
        foreach (ManagementObject row in rows)
        {
            using (row)
                if (row["Active"] is true && row["IDs"] is uint id && id is Fan1 or Fan2 &&
                    (Convert.ToUInt32(row["Capability"], System.Globalization.CultureInfo.InvariantCulture) & 3) == 3) _readable.Add(id);
        }
        if (_readable.Count == 0) return;
        using var query = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM LENOVO_OTHER_METHOD");
        using var providers = query.Get();
        foreach (ManagementObject provider in providers)
        {
            if (provider["Active"] is true) { _provider = provider; break; }
            provider.Dispose();
        }
    }

    public void Dispose()
    {
        _provider?.Dispose();
        _provider = null;
    }
}
