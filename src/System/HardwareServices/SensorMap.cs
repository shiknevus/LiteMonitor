using LibreHardwareMonitor.Hardware;
using static LiteMonitor.src.SystemServices.HardwareRules;

namespace LiteMonitor.src.SystemServices;

/// <summary>
/// Bind only the sensor types displayed by the island. A missing reading is
/// preferable to a plausible number from another device or a threshold sensor.
/// </summary>
internal sealed class SensorMap
{
    public IHardware? CachedGpu { get; private set; }
    public IHardware? OtherDiscreteGpu { get; private set; }
    public bool SelectedDiscrete => CachedGpu is { } gpu && IsDiscreteGpu(gpu.HardwareType, gpu.Name);
    public Dictionary<string, ISensor> Readings { get; } = new(StringComparer.Ordinal);
    private ISensor[] _cpuTemps = [], _cpuClocks = [];
    private long _lastBuild;
    public bool Expired => Environment.TickCount64 - _lastBuild >= 600_000;

    public void Clear()
    {
        Readings.Clear();
        _cpuTemps = _cpuClocks = [];
        CachedGpu = OtherDiscreteGpu = null;
    }

    public void Rebuild(IComputer computer, Settings cfg)
    {
        Clear();
        CachedGpu = HardwareScanner.FindGpuByConfig(computer, cfg.PreferredGpu);
        var cpu = computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        if (cpu != null)
        {
            var sensors = cpu.Sensors;
            _cpuTemps = sensors.Where(s => s.SensorType == SensorType.Temperature && CpuTemperature(s.Name))
                .OrderByDescending(s => Has(s.Name, "package") || Has(s.Name, "tdie") || Has(s.Name, "tctl")).ToArray();
            _cpuClocks = sensors.Where(s => s.SensorType == SensorType.Clock && Has(s.Name, "core") && !Has(s.Name, "bus")).ToArray();
            Bind("CPU.Power", sensors, SensorType.Power, "package", "ppt");
            Bind("CPU.Platform", sensors, SensorType.Power, "cpu platform", "psys");
        }

        if (CachedGpu != null)
        {
            var sensors = CachedGpu.Sensors;
            Bind("GPU.Load", sensors, SensorType.Load, "gpu core", "d3d 3d", "graphics", "core");
            Bind("GPU.Temp", sensors, SensorType.Temperature, "gpu core", "edge", "hot spot", "soc");
            Bind("GPU.Power", sensors, SensorType.Power, "board", "package", "ppt", "gpu power", "total", "core");
            Bind("GPU.Clock", sensors, SensorType.Clock, "core", "graphics", "shader");
            bool shared = CachedGpu.HardwareType == HardwareType.GpuIntel && !IsDiscreteArc(CachedGpu.Name);
            var memory = sensors.Where(s => s.SensorType == SensorType.SmallData &&
                Has(s.Name, "shared") == shared && (Has(s.Name, "memory") || Has(s.Name, "dedicated")))
                .OrderBy(s => Has(s.Name, "D3D")).ToArray();
            Bind("GPU.VRAM.Total", memory, SensorType.SmallData, "total");
            Bind("GPU.VRAM.Used", memory, SensorType.SmallData, "used");
            Bind("GPU.VRAM.Load", sensors.Where(s => !Has(s.Name, "controller")), SensorType.Load, "memory");
        }

        if (CachedGpu != null && !SelectedDiscrete)
        {
            OtherDiscreteGpu = computer.Hardware.FirstOrDefault(h => IsDiscreteGpu(h.HardwareType, h.Name));
            if (OtherDiscreteGpu != null)
                Bind("SYS.Discrete", OtherDiscreteGpu.Sensors, SensorType.Power, "board", "package", "ppt", "gpu power", "total");
        }
        // For multiple packs use the aggregate Windows percentage only.
        var batteries = computer.Hardware.Where(h => h.HardwareType == HardwareType.Battery).ToArray();
        if (batteries is [var battery])
        {
            var sensors = battery.Sensors;
            Bind("BAT.Percent", sensors.Where(s => !Has(s.Name, "wear") && !Has(s.Name, "degradation")),
                SensorType.Level, "charge", "battery", "level");
            Bind("BAT.Power", sensors, SensorType.Power, "charge", "rate", "power");
            Bind("BAT.Voltage", sensors, SensorType.Voltage, "voltage");
        }

        var board = computer.Hardware.Where(h => h.HardwareType is HardwareType.Motherboard or HardwareType.SuperIO)
            .SelectMany(Branch).ToArray();
        Bind("MOBO.Temp", board.Where(s => DiskManager.IsReading(s.Name) &&
            !Has(s.Name, "cpu") && !Has(s.Name, "vrm")), SensorType.Temperature,
            "motherboard", "system", "mainboard", "chipset", "pch");
        var fans = board.Where(s => s.SensorType == SensorType.Fan).Take(2).ToArray();
        for (int i = 0; i < fans.Length; i++) Readings[$"FAN.{i + 1}"] = fans[i];
        _lastBuild = Environment.TickCount64;
    }

    private static IEnumerable<ISensor> Branch(IHardware hw) =>
        hw.Sensors.Concat(hw.SubHardware.SelectMany(Branch));

    internal static bool CpuTemperature(string name) =>
        !Has(name, "distance") && !Has(name, "tjmax") && !Has(name, "vrm") && !Has(name, "soc") &&
        (Has(name, "package") || Has(name, "core") || Has(name, "tctl") || Has(name, "tdie") || Has(name, "ccd"));

    private void Bind(string key, IEnumerable<ISensor> sensors, SensorType type, params string[] names)
    {
        var candidates = sensors.Where(s => s.SensorType == type).ToArray();
        foreach (string name in names)
        {
            var sensor = candidates.FirstOrDefault(s => Has(s.Name, name));
            if (sensor == null) continue;
            Readings[key] = sensor;
            return;
        }
    }

    public float? CpuTemp()
    {
        float? hottest = null;
        foreach (var sensor in _cpuTemps)
        {
            if (sensor.Value is not float t || !float.IsFinite(t) || t <= 0 || t >= 150) continue;
            if (Has(sensor.Name, "package") || Has(sensor.Name, "tdie") || Has(sensor.Name, "tctl")) return t;
            if (hottest == null || t > hottest) hottest = t;
        }
        return hottest;
    }

    public float? CpuClock()
    {
        double total = 0;
        int count = 0;
        foreach (var sensor in _cpuClocks)
            if (sensor.Value is float mhz && mhz is > 0 and < 12000) { total += mhz; count++; }
        return count > 0 ? (float)(total / count) : null;
    }
}
