using LibreHardwareMonitor.Hardware;

namespace LiteMonitor.src.SystemServices;

/// <summary>All readings in one cycle must refer to the same selected drive.</summary>
internal sealed class DiskManager
{
    private IHardware? _drive;
    private ISensor? _temperature, _read, _write, _activity;
    public DeviceOption[] Options { get; private set; } = [];
    public string SelectedName { get; private set; } = "";
    public string SelectedId { get; private set; } = "";

    public void Bind(IComputer computer, Settings cfg)
    {
        var disks = computer.Hardware.Where(h => h.HardwareType == HardwareType.Storage).ToArray();
        Options = HardwareScanner.Options(disks);
        var match = DeviceOption.Resolve(Options, cfg.PreferredDisk, out bool ambiguous);
        _drive = null;
        if (!ambiguous)
        {
            match ??= DeviceOption.Resolve(Options, cfg.LastAutoDisk, out _);
            _drive = match != null ? disks[Array.IndexOf(Options, match)] :
                disks.OrderBy(HardwareScanner.Id, StringComparer.Ordinal)
                    .MinBy(disk => FindBestTempSensor(disk) == null ? 1 : 0);
        }
        var option = _drive == null ? null : Options[Array.IndexOf(disks, _drive)];
        SelectedName = option?.Label ?? "";
        SelectedId = option?.Value ?? "";
        _temperature = _read = _write = _activity = null;
        BindSensors();
    }

    private void BindSensors()
    {
        if (_drive == null) return;
        _temperature = FindBestTempSensor(_drive);
        foreach (var sensor in _drive.Sensors)
        {
            if (sensor.SensorType == SensorType.Throughput)
            {
                if (HardwareRules.Has(sensor.Name, "read")) _read = sensor;
                if (HardwareRules.Has(sensor.Name, "write")) _write = sensor;
            }
            if (sensor.SensorType == SensorType.Load && HardwareRules.Has(sensor.Name, "total activity"))
                _activity = sensor;
        }
    }

    public void Update()
    {
        if (_drive == null) return;
        _drive.Update();
        if (_temperature == null || _read == null || _write == null) BindSensors();
    }

    public float? GetValue(string key) => key switch
    {
        "DISK.Temp" => _temperature?.Value is > 0 and < 150 ? _temperature.Value : null,
        "DISK.Read" => _read?.Value,
        "DISK.Write" => _write?.Value,
        "DISK.Activity" => _activity?.Value,
        _ => null
    };

    internal static ISensor? FindBestTempSensor(IHardware hw)
    {
        ISensor? first = null;
        foreach (var s in hw.Sensors)
        {
            if (s.SensorType != SensorType.Temperature || !IsReading(s.Name)) continue;
            if (s.Name.Equals("Temperature", StringComparison.OrdinalIgnoreCase) ||
                HardwareRules.Has(s.Name, "composite")) return s;
            first ??= s;
        }
        return first;
    }

    internal static bool IsReading(string name) => !HardwareRules.Has(name, "warning") &&
        !HardwareRules.Has(name, "critical") && !HardwareRules.Has(name, "threshold");
}
