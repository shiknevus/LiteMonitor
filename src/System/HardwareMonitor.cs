using System.Diagnostics;
using LiteMonitor.src.Core;

namespace LiteMonitor.src.SystemServices;

internal sealed class SamplingPlan
{
    public Settings Config { get; }
    public string[] Keys { get; }
    public string[] SensorKeys { get; }
    public bool TotalPower { get; }
    public bool Network { get; }
    public bool Gpu { get; }
    public bool Sensors { get; }
    public bool DiskIO { get; }
    public bool InspectAll { get; }
    public bool Has(string key) => Array.IndexOf(Keys, key) >= 0;
    public bool HasGroup(string prefix) => Array.Exists(Keys, key => key.StartsWith(prefix, StringComparison.Ordinal));

    // Visual-only changes must not reset PDH baselines or blank active sensors.
    public bool EquivalentTo(SamplingPlan other) =>
        InspectAll == other.InspectAll && Config.RefreshMs == other.Config.RefreshMs &&
        Config.UseWinPerCounters == other.Config.UseWinPerCounters &&
        Config.IgnoreSmbTraffic == other.Config.IgnoreSmbTraffic &&
        Config.PreferredNetwork == other.Config.PreferredNetwork &&
        Config.PreferredGpu == other.Config.PreferredGpu && Config.PreferredDisk == other.Config.PreferredDisk &&
        Keys.Length == other.Keys.Length && Keys.All(other.Has);

    public SamplingPlan(Settings settings, bool inspectAll)
    {
        // Workers must never enumerate a list that the settings dialog is editing.
        Config = settings.DeepClone();
        Config.Normalize();
        InspectAll = inspectAll;
        var keys = Config.MonitorItems.Where(x => inspectAll || x.VisibleInPanel).Select(x => x.Key);
        if (!Config.FloatBarMinimal) keys = keys.Append(Config.CompactLeft).Append(Config.CompactRight);
        Keys = keys.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        TotalPower = Has("SYS.Power");
        // Dependencies must be sampled even when the user only displays the total.
        // Only Keys is published to the UI and history.
        SensorKeys = TotalPower
            ? Keys.Concat(["CPU.Power", "CPU.Platform", "GPU.Power", "BAT.Power"]).Distinct().ToArray()
            : Keys;
        Network = HasGroup("NET.") || HasGroup("DATA.");
        Gpu = TotalPower || HasGroup("GPU.");
        DiskIO = Has("DISK.Read") || Has("DISK.Write") || Has("DISK.Activity");
        Sensors = Array.Exists(Keys, key => key is not ("NET.Up" or "NET.Down" or "DATA.DayDown" or "DATA.DayUp"
            or "DASH.Uptime" or "MEM.Load" or "MEM.Percent" or "CPU.Load"));
    }
}

internal sealed record SensorStatus(
    bool Ready, bool PawnIo, string Gpu, string Disk,
    HardwareScanner.GpuOption[] Gpus, string[] Disks, string? Error = null, bool IsNvidia = false,
    bool IsDiscrete = false)
{
    public static readonly SensorStatus Starting = new(false, false, "", "", [], []);
}

internal sealed record SampleFrame(SamplingPlan Plan, long Timestamp, Dictionary<string, float?> Values,
    SensorStatus Sensors, string Network, string[] Networks, double SampleMs, double SensorMs,
    PowerReading Power = default, bool NativePackage = false)
{
    public string? Problem(string key)
    {
        if (Values.GetValueOrDefault(key) is float v && float.IsFinite(v)) return null;
        if (key.StartsWith("NET.", StringComparison.Ordinal)) return Network.Length == 0 ? "没有已连接的网卡" : "正在建立网速采样基准";
        if (key is "CPU.Load" or "MEM.Load" or "MEM.Percent") return "正在读取系统计数器";
        if (!Sensors.Ready) return "正在检测硬件";
        if (Sensors.Error != null) return Sensors.Error;
        if (key == "SYS.Power") return Power.Description;
        if (key is "CPU.Temp" or "CPU.Power" or "MOBO.Temp" && !Sensors.PawnIo)
            return "未检测到 PawnIO，当前传感器无读数";
        if (key.StartsWith("FAN.", StringComparison.Ordinal)) return "固件未提供此风扇的转速";
        if (key.StartsWith("BAT.", StringComparison.Ordinal)) return "未检测到电池或对应传感器";
        if (key.StartsWith("GPU.", StringComparison.Ordinal)) return Sensors.Gpu.Length == 0 ? "未检测到显卡" : "所选显卡未提供此读数";
        if (key == "DISK.Temp") return "所选磁盘未提供有效温度";
        if (key == "MOBO.Temp") return "主板固件未提供可用的温度传感器";
        return "设备或驱动未提供有效读数";
    }
}

/// <summary>
/// Two non-overlapping workers. Native Windows metrics keep their cadence even
/// while a driver is opening, waiting on SMART, or recovering after resume.
/// The UI only receives complete, immutable-by-convention frames.
/// </summary>
internal sealed class HardwareMonitor : IDisposable
{
    private readonly PerformanceCounterManager _counters = new();
    private readonly NetworkManager _network = new();
    private readonly HardwareValueProvider _provider = new();
    private readonly NvidiaReader _nvidia = new();
    private volatile SamplingPlan? _nativeGpuPlan;
    private volatile SamplingPlan? _nativePackagePlan;
    private volatile bool _needClockFallback;
    private readonly SamplingClock _timer;
    private readonly System.Threading.Timer _sensorTimer;
    private volatile SamplingPlan _plan;
    private SamplingPlan? _counterPlan;
    private volatile SensorFrame? _slow;
    private int _polling, _refresh, _refreshSeen;
    private bool _started;
    private volatile bool _disposed;
    private long _nextSave = Environment.TickCount64 + 60_000;
    private int _savePending;
    private volatile bool _needDiskFallback;
    private int _diskFailures;
    private int _gpuFailures;

    public event Action<SampleFrame>? Sampled;

    public HardwareMonitor(Settings config)
    {
        _plan = new SamplingPlan(config, false);
        _timer = new SamplingClock(ReadWindows);
        _sensorTimer = new System.Threading.Timer(ReadSensors);
    }

    public void Configure(Settings settings, bool inspectAll = false)
    {
        if (_disposed) return;
        var plan = new SamplingPlan(settings, inspectAll);
        if (_started && _plan.EquivalentTo(plan)) return;
        _started = true;
        _plan = plan;
        int period = plan.Config.RefreshMs;
        _sensorTimer.Change(plan.Sensors ? 0 : Timeout.Infinite, period);
        _timer.Change(period);
    }

    public void Refresh()
    {
        if (_disposed) return;
        Interlocked.Increment(ref _refresh);
        _provider.ForceRefresh();
        _slow = null;
        _network.Invalidate();
        _sensorTimer.Change(_plan.Sensors ? 0 : Timeout.Infinite, _plan.Config.RefreshMs);
        _timer.Change(_plan.Config.RefreshMs);
    }

    private void ReadSensors(object? state)
    {
        if (_disposed || Interlocked.Exchange(ref _polling, 1) != 0) return;
        try
        {
            var plan = _plan;
            int refresh = Volatile.Read(ref _refresh);
            if (plan.Sensors)
            {
                var result = _provider.Poll(plan, _needDiskFallback, _needClockFallback,
                    _nativeGpuPlan == plan, _nativePackagePlan == plan);
                if (!_disposed && _plan == plan && refresh == Volatile.Read(ref _refresh)) _slow = result;
            }
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
        finally { Volatile.Write(ref _polling, 0); }
    }

    private void ReadWindows()
    {
        if (_disposed) return;
        try
        {
            var plan = _plan;
            var cfg = plan.Config;
            int refresh = Volatile.Read(ref _refresh);
            if (_refreshSeen != refresh)
            {
                _refreshSeen = refresh;
                _counters.Dispose();
                _counterPlan = null;
                _nativeGpuPlan = null;
                _nativePackagePlan = null;
                _nvidia.Reset();
            }
            if (_counterPlan != plan)
            {
                bool enabled = cfg.UseWinPerCounters;
                _counters.Configure(enabled && plan.Has("CPU.Load"), enabled && plan.Has("CPU.Clock"),
                    enabled && plan.DiskIO && cfg.PreferredDisk.Length == 0, plan.Network && cfg.IgnoreSmbTraffic,
                    enabled && (plan.TotalPower || plan.Has("CPU.Power")), enabled && plan.TotalPower);
                _counterPlan = plan;
                _needDiskFallback = false;
                _diskFailures = 0;
            }

            long started = Stopwatch.GetTimestamp();
            _counters.Update();
            (float? Up, float? Down) speed = plan.Network ? _network.Update(cfg, _counters) : default;
            var traffic = plan.Network ? TrafficLogger.Current.GetTodayStats() : default;
            var slow = _slow;
            if (slow != null && (Environment.TickCount64 - slow.Finished > Math.Max(5000, cfg.RefreshMs * 3) ||
                slow.Plan.Config.PreferredGpu != cfg.PreferredGpu || slow.Plan.Config.PreferredDisk != cfg.PreferredDisk))
                slow = null;
            _needClockFallback = plan.Has("CPU.Clock") && _counters.CpuFrequency == null;
            _nativePackagePlan = _counters.PackagePower.HasValue ? plan : null;
            if (_nvidia.IsOpen && (!plan.Gpu || slow?.Status is { Ready: true, IsNvidia: false }))
                _nvidia.Reset();
            bool nvml = plan.Gpu && slow?.Status.IsNvidia == true && _nvidia.TryOpen(slow.Status.Gpu);
            bool nativeOnly = nvml;
            bool gpuRead = false;
            float? cpuWatts = _counters.PackagePower ?? slow?.Values.GetValueOrDefault("CPU.Power");
            float? gpuWatts = null;
            if (nvml && (plan.TotalPower || plan.Has("GPU.Power")))
            {
                gpuWatts = _nvidia.Read("GPU.Power");
                nativeOnly &= gpuWatts.HasValue;
                gpuRead = gpuWatts.HasValue;
            }
            gpuWatts ??= slow?.Values.GetValueOrDefault("GPU.Power");
            var power = plan.TotalPower
                ? PowerReading.Select(_counters.SystemPower, slow?.Values.GetValueOrDefault("BAT.Power"),
                    slow?.Values.GetValueOrDefault("CPU.Platform"), cpuWatts,
                    slow?.Status.IsDiscrete == true ? gpuWatts : slow?.Values.GetValueOrDefault("SYS.Discrete"))
                : default;
            if (plan.DiskIO && (plan.Has("DISK.Read") && _counters.DiskRead == null ||
                plan.Has("DISK.Write") && _counters.DiskWrite == null ||
                plan.Has("DISK.Activity") && _counters.DiskActivity == null))
                _needDiskFallback = ++_diskFailures >= 3;
            else
            {
                _diskFailures = 0;
                _needDiskFallback = false;
            }

            var values = new Dictionary<string, float?>(plan.Keys.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var key in plan.Keys)
            {
                float? value = key switch
                {
                    "CPU.Load" => _counters.CpuLoad,
                    "CPU.Clock" => _counters.CpuFrequency,
                    "CPU.Power" => cpuWatts,
                    "GPU.Power" => gpuWatts,
                    "SYS.Power" => power.Watts,
                    "MEM.Load" or "MEM.Percent" => _counters.MemoryLoad,
                    "DISK.Read" => _counters.DiskRead,
                    "DISK.Write" => _counters.DiskWrite,
                    "DISK.Activity" => _counters.DiskActivity,
                    "NET.Down" => speed.Down,
                    "NET.Up" => speed.Up,
                    "DATA.DayDown" => traffic.down,
                    "DATA.DayUp" => traffic.up,
                    "DASH.Uptime" => Uptime.Seconds,
                    _ when nvml && key.StartsWith("GPU.", StringComparison.Ordinal) => _nvidia.Read(key),
                    _ => null
                };
                if (nvml && key.StartsWith("GPU.", StringComparison.Ordinal))
                {
                    gpuRead |= value.HasValue;
                    nativeOnly &= value.HasValue;
                }
                value ??= slow?.Values.GetValueOrDefault(key);
                values[key] = value is float reading && float.IsFinite(reading) ? value : null;
            }

            _nativeGpuPlan = nativeOnly ? plan : null;
            if (!nvml || gpuRead) _gpuFailures = 0;
            else if (++_gpuFailures >= 3)
            {
                _nvidia.RetryLater();
                _gpuFailures = 0;
            }
            if (!_disposed && plan == _plan)
                Sampled?.Invoke(new SampleFrame(plan, SamplingClock.Milliseconds, values,
                    slow?.Plan == plan ? slow.Status : SensorStatus.Starting,
                    _network.SelectedName, _network.Names, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    slow?.DurationMs ?? 0, power, _counters.PackagePower.HasValue));

            if (Environment.TickCount64 >= _nextSave && Interlocked.Exchange(ref _savePending, 1) == 0)
            {
                _nextSave = Environment.TickCount64 + 60_000;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { TrafficLogger.Current.Save(); }
                    finally { Volatile.Write(ref _savePending, 0); }
                });
            }
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        _sensorTimer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _network.Dispose();
        _nvidia.Dispose();
        _counters.Dispose();
        _provider.Dispose();
    }
}
