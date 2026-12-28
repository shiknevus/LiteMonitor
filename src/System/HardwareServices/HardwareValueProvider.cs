using System.Diagnostics;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

namespace LiteMonitor.src.SystemServices;

internal sealed record SensorFrame(SamplingPlan Plan, long Finished, Dictionary<string, float?> Values,
    SensorStatus Status, double DurationMs);

/// <summary>
/// Exclusive owner of the LHM hardware graph. Work is paced by elapsed time,
/// not a modulo of the wall clock (which ran a slow scan ten times at 100 ms).
/// </summary>
internal sealed class HardwareValueProvider : IDisposable
{
    private readonly Computer _computer = new();
    private readonly SensorMap _map = new();
    private readonly DiskManager _disk = new();
    private readonly FirmwareSensors _firmware = new();
    private readonly Dictionary<string, float?> _values = new();
    private Dictionary<string, ISensor> Sensors => _map.Readings;
    private SensorStatus _status = SensorStatus.Starting;
    private Dictionary<string, float?>? _snapshot;
    private SamplingPlan? _plan;
    private string[] _gpuKeys = [], _cpuKeys = [], _boardKeys = [], _batteryKeys = [], _diskKeys = [], _fans = [];
    private bool _open, _probeGpu, _gpuNative;
    private int _force;
    private long _nextCpu, _nextGpu, _nextDisk, _nextBattery, _nextBoard, _nextFans;
    private long _nextOpen;
    private long _nextPlatform, _nextOtherGpu, _lastCpu;
    private bool _diskFallback;
    private int _gpuFailures;

    public void ForceRefresh() => Interlocked.Exchange(ref _force, 1);

    public SensorFrame Poll(SamplingPlan plan, bool diskFallback, bool clockFallback, bool nativeGpu, bool nativePackage)
    {
        var started = Stopwatch.GetTimestamp();
        long now = Environment.TickCount64;
        bool force = Interlocked.Exchange(ref _force, 0) != 0;
        if (_plan != plan || force) _nextOpen = 0;
        if (now < _nextOpen) return Snapshot(plan, started);
        try
        {
            if (force) ResetComputer();
            if (_plan != plan || !_open) Bind(plan);
            else if (_map.Expired) CacheSensors(plan);
            if (diskFallback != _diskFallback)
            {
                _diskFallback = diskFallback;
                _nextDisk = 0;
            }

            if (nativeGpu && !_gpuNative)
            {
                // Never replay an old GPU reading if a native query later fails.
                foreach (var key in _gpuKeys) _values.Remove(key);
                _snapshot = null;
                _nextGpu = 0;
            }
            _gpuNative = nativeGpu;
            if (!nativeGpu && _gpuKeys.Length > 0 && now >= _nextGpu)
            {
                _snapshot = null;
                try
                {
                    var t = Stopwatch.GetTimestamp();
                    ReadGpu(plan);
                    _nextGpu = now + (Stopwatch.GetElapsedTime(t).TotalMilliseconds > 30 ? 490 : 0);
                    _gpuFailures = 0;
                }
                catch (Exception ex)
                {
                    Invalidate(_gpuKeys, ex);
                    _nextGpu = now + 1000;
                    if (++_gpuFailures >= 3) ResetComputer();
                }
            }

            // On some laptops an LHM sweep costs hundreds of milliseconds. The
            // Windows package counter can refresh power without that sweep.
            if (_cpuKeys.Length > 0 && now >= _nextCpu && (clockFallback || plan.Has("CPU.Temp") ||
                (!nativePackage && (plan.TotalPower || plan.Has("CPU.Power"))) || (plan.TotalPower && now >= _nextPlatform)))
            {
                _snapshot = null;
                _nextCpu = now + 480;
                try
                {
                    var t = Stopwatch.GetTimestamp();
                    UpdateHardware(HardwareType.Cpu);
                    _lastCpu = Environment.TickCount64;
                    // Some hybrid CPUs take >350 ms to read all the core MSRs.
                    // Leave at least one second of headroom on these machines.
                    if (Stopwatch.GetElapsedTime(t).TotalMilliseconds > 100)
                        _nextCpu = Environment.TickCount64 + 990;
                    foreach (var key in _cpuKeys)
                    {
                        _values[key] = key switch
                        {
                            "CPU.Temp" => _map.CpuTemp(),
                            "CPU.Power" => ReadSensor(key) is float power && power is > 0 and <= 600 ? power : null,
                            "CPU.Platform" => ReadSensor(key) is float system && system is > 0 and <= 4000 ? system : null,
                            "CPU.Clock" => _map.CpuClock(),
                            _ => ReadSensor(key)
                        };
                    }
                    _nextPlatform = _values.GetValueOrDefault("CPU.Platform").HasValue ? 0 : now + 60_000;
                }
                catch (Exception ex) { Invalidate(_cpuKeys, ex); }
            }
            else if (now - _lastCpu > 5000 && _values.Remove("CPU.Power")) _snapshot = null;

            if ((_boardKeys.Length > 0 || _fans.Length > 0) && now >= _nextBoard)
            {
                _snapshot = null;
                _nextBoard = now + 2990;
                try
                {
                    foreach (var hardware in _computer.Hardware)
                        if (hardware.HardwareType is HardwareType.Motherboard or HardwareType.SuperIO)
                            UpdateBranch(hardware);
                    foreach (var key in _boardKeys)
                        _values[key] = key == "MOBO.Temp" ? ValidTemp(ReadSensor(key)) : ReadSensor(key);
                }
                catch (Exception ex) { Invalidate(_boardKeys, ex); }
            }

            if (_batteryKeys.Length > 0 && now >= _nextBattery)
            {
                _snapshot = null;
                _nextBattery = now + 1990;
                try
                {
                    UpdateHardware(HardwareType.Battery);
                    foreach (var key in _batteryKeys) _values[key] = BatteryService.GetBatteryValue(key, Sensors);
                }
                catch (Exception ex) { Invalidate(_batteryKeys, ex); }
            }

            // Selecting an integrated GPU for its load must not add its watts
            // to a CPU package that already includes that GPU.
            if (plan.TotalPower && _map.OtherDiscreteGpu != null && now >= _nextOtherGpu)
            {
                _snapshot = null;
                _nextOtherGpu = now + 490;
                _values["SYS.Discrete"] = null;
                if (_values.GetValueOrDefault("BAT.Power") is not < 0 &&
                    !_values.GetValueOrDefault("CPU.Platform").HasValue)
                {
                    try
                    {
                        _map.OtherDiscreteGpu.Update();
                        _values["SYS.Discrete"] = ReadSensor("SYS.Discrete");
                    }
                    catch (Exception ex) { Debug.WriteLine(ex); }
                }
            }

            bool needIo = _diskFallback || plan.Config.PreferredDisk.Length > 0 || !plan.Config.UseWinPerCounters;
            if (_diskKeys.Length > 0 && now >= _nextDisk && (needIo || plan.Has("DISK.Temp")))
            {
                _snapshot = null;
                _nextDisk = now + (needIo && plan.DiskIO ? 490 : 4990);
                try
                {
                    _disk.Update();
                    foreach (var key in _diskKeys) _values[key] = _disk.GetValue(key);
                }
                catch (Exception ex) { Invalidate(_diskKeys, ex); }
            }

            if (_fans.Length > 0 && now >= _nextFans)
            {
                _snapshot = null;
                _nextFans = now + 1990;
                try
                {
                    foreach (var key in _fans) _values[key] = _firmware.ReadFan(key == "FAN.1" ? 1 : 2) ?? ReadSensor(key);
                }
                catch (Exception ex) { Invalidate(_fans, ex); }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            ResetComputer();
            _plan = plan;
            _values.Clear();
            _snapshot = null;
            _status = new SensorStatus(true, PawnIo.IsInstalled, "", "", [], [], "硬件初始化失败，将自动重试");
            _nextOpen = now + 10_000;
        }
        return Snapshot(plan, started);
    }

    private SensorFrame Snapshot(SamplingPlan plan, long started) =>
        new(plan, Environment.TickCount64, _snapshot ??= new(_values), _status,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds);

    private void Bind(SamplingPlan plan)
    {
        _values.Clear();
        _snapshot = null;
        _gpuNative = false;
        _cpuKeys = plan.SensorKeys.Where(k => k is "CPU.Temp" or "CPU.Power" or "CPU.Clock" or "CPU.Platform").ToArray();
        _gpuKeys = plan.SensorKeys.Where(k => k.StartsWith("GPU.", StringComparison.Ordinal)).ToArray();
        _boardKeys = plan.Keys.Where(k => k == "MOBO.Temp").ToArray();
        _batteryKeys = plan.SensorKeys.Where(k => k.StartsWith("BAT.", StringComparison.Ordinal)).ToArray();
        _diskKeys = plan.Keys.Where(k => k.StartsWith("DISK.", StringComparison.Ordinal)).ToArray();
        _fans = plan.Keys.Where(k => k is "FAN.1" or "FAN.2").ToArray();

        // Enable groups lazily. LHM attaches devices to an already-open computer.
        // Keeping a group attached when hidden avoids re-opening drivers on every
        // settings edit. Hidden devices receive no further Update calls.
        // Intel integrated graphics are enumerated from the CPU group. This
        // must precede enabling GPUs even for an island showing GPU load only.
        if (_cpuKeys.Length > 0 || _gpuKeys.Length > 0) _computer.IsCpuEnabled = true;
        if (_gpuKeys.Length > 0) _computer.IsGpuEnabled = true;
        if (_boardKeys.Length > 0 || _fans.Length > 0) _computer.IsMotherboardEnabled = true;
        if (_batteryKeys.Length > 0) _computer.IsBatteryEnabled = true;
        if (_diskKeys.Length > 0) _computer.IsStorageEnabled = true;
        if (!_open) { _computer.Open(); _open = true; }
        // Some groups expose sensors only after the first read. A faulty
        // battery or board must not prevent the other groups from opening.
        try { if (_batteryKeys.Length > 0) UpdateHardware(HardwareType.Battery); }
        catch (Exception ex) { Debug.WriteLine(ex); }
        try
        {
            if (_boardKeys.Length > 0 || _fans.Length > 0)
                foreach (var hw in _computer.Hardware.Where(hw => hw.HardwareType == HardwareType.Motherboard))
                    UpdateBranch(hw);
        }
        catch (Exception ex) { Debug.WriteLine(ex); }

        CacheSensors(plan);
        _nextCpu = _nextGpu = _nextBoard = _nextBattery = _nextDisk = _nextFans = 0;
        _nextPlatform = _nextOtherGpu = _lastCpu = 0;
        _plan = plan;
    }

    private void CacheSensors(SamplingPlan plan)
    {
        _map.Rebuild(_computer, plan.Config);
        _probeGpu = true;
        _disk.Bind(_computer, plan.Config);
        var gpuName = _map.CachedGpu?.Name ?? "";
        if (gpuName != _status.Gpu) Settings.DetectedGpuVramTotalGB = 0;
        _status = new SensorStatus(true, PawnIo.IsInstalled, gpuName, _disk.SelectedName,
            HardwareScanner.ListAllGpuOptions(_computer),
            _computer.Hardware.Where(h => h.HardwareType == HardwareType.Storage).Select(h => h.Name).Distinct().ToArray(),
            IsNvidia: _map.CachedGpu?.HardwareType == HardwareType.GpuNvidia, IsDiscrete: _map.SelectedDiscrete);
        foreach (var hw in _computer.Hardware) DisableHistory(hw);
    }

    private static void DisableHistory(IHardware hardware)
    {
        foreach (var sensor in hardware.Sensors) sensor.ValuesTimeWindow = TimeSpan.Zero;
        foreach (var sub in hardware.SubHardware) DisableHistory(sub);
    }

    private void ReadGpu(SamplingPlan plan)
    {
        if (_map.CachedGpu is not { } gpu) return;
        gpu.Update();
        if (_probeGpu)
        {
            // Intel D3D load and shared memory appear only after Update().
            _map.Rebuild(_computer, plan.Config);
            DisableHistory(gpu);
            _probeGpu = false;
        }
        foreach (var key in _gpuKeys)
        {
            float? value = key switch
            {
                "GPU.VRAM" => ReadVram(),
                "GPU.Temp" => ValidTemp(ReadSensor(key)),
                _ => ReadSensor(key)
            };
            _values[key] = value;
        }
    }

    private float? ReadVram()
    {
        float? used = ReadSensor("GPU.VRAM.Used"), total = ReadSensor("GPU.VRAM.Total");
        if (total is > 0 && used is >= 0 && used <= total)
        {
            // LHM SmallData is MiB. Some external providers supply bytes.
            Settings.DetectedGpuVramTotalGB = total.Value / (total > 10485760 ? 1073741824f : 1024f);
            return used / total * 100f;
        }
        return ReadSensor("GPU.VRAM.Load");
    }

    private static float? ValidTemp(float? temp) => temp is > 0 and < 130 ? temp : null;
    private float? ReadSensor(string key) => Sensors.GetValueOrDefault(key)?.Value;

    private void UpdateHardware(HardwareType type)
    {
        foreach (var hw in _computer.Hardware)
            if (hw.HardwareType == type) hw.Update();
    }

    private static void UpdateBranch(IHardware hw)
    {
        hw.Update();
        foreach (var sub in hw.SubHardware) UpdateBranch(sub);
    }

    private void Invalidate(string[] keys, Exception exception)
    {
        Debug.WriteLine(exception);
        foreach (var key in keys) _values[key] = null;
    }

    private void ResetComputer()
    {
        _open = false;
        _plan = null;
        try { _computer.Close(); } catch (Exception ex) { Debug.WriteLine(ex); }
        _map.Clear();
    }

    public void Dispose()
    {
        _firmware.Dispose();
        ResetComputer();
    }
}
