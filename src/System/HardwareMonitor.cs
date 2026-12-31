using System.Diagnostics;
using LiteMonitor.src.Core;

namespace LiteMonitor.src.SystemServices;

internal sealed class SamplingPlan
{
    public Settings Config { get; }
    public string[] Keys { get; }
    public bool TrackNetwork => Network || Config.TrackDailyTraffic;
    public string[] GpuKeys { get; }
    public string[] SensorKeys { get; }
    public bool TotalPower { get; }
    public bool Network { get; }
    public bool Gpu { get; }
    public bool DisplayGpu { get; }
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
        Config.TrackDailyTraffic == other.Config.TrackDailyTraffic &&
        Config.PreferredNetwork == other.Config.PreferredNetwork &&
        Config.PreferredGpu == other.Config.PreferredGpu && Config.PreferredDisk == other.Config.PreferredDisk &&
        Keys.Length == other.Keys.Length && Keys.All(other.Has);

    public SamplingPlan(Settings settings, bool inspectAll)
    {
        // Workers must never enumerate a list that the settings dialog is editing.
        Config = settings.DeepClone();
        Config.Normalize();
        InspectAll = inspectAll;
        Keys = Config.MonitorItems.Where(x => inspectAll || x.VisibleInPanel).Select(x => x.Key).ToArray();
        TotalPower = Has("SYS.Power");
        // Dependencies must be sampled even when the user only displays the total.
        // Only Keys is published to the UI and history.
        SensorKeys = TotalPower
            ? Keys.Concat(["CPU.Power", "CPU.Platform", "GPU.Power", "BAT.Power"]).Distinct().ToArray()
            : Keys;
        GpuKeys = SensorKeys.Where(k => k.StartsWith("GPU.", StringComparison.Ordinal)).ToArray();
        Network = HasGroup("NET.") || HasGroup("DATA.");
        DisplayGpu = HasGroup("GPU.");
        Gpu = TotalPower || DisplayGpu;
        DiskIO = Has("DISK.Read") || Has("DISK.Write") || Has("DISK.Activity");
        Sensors = Array.Exists(Keys, key => key is not ("NET.Up" or "NET.Down" or "DATA.DayDown" or "DATA.DayUp"
            or "DASH.Uptime" or "MEM.Load" or "MEM.Percent" or "CPU.Load"));
    }
}

/// <summary>The clock owns Windows counters, a separate worker owns LHM,
/// and one coalescing worker serializes all direct NVIDIA driver calls.</summary>
internal sealed class HardwareMonitor : IDisposable
{
    private readonly PerformanceCounterManager _counters = new();
    private readonly NetworkManager _network = new();
    private readonly ISensorProvider _provider;
    private readonly GpuSampler _gpu;
    private readonly object _shutdown = new();
    private Task? _stopping;
    private (string Name, Task Worker)[] _shutdownSteps = [];
    internal string[] PendingShutdownSteps => _shutdownSteps.Where(s => !s.Worker.IsCompleted).Select(s => s.Name).ToArray();
    private sealed record WorkerState(SamplingPlan Plan, int Revision, SensorDemand Demand);
    private volatile WorkerState? _workerState;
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
    private int _diskFailures;
    public bool IsCurrent(SampleFrame sample) => sample.Plan == _plan && sample.Revision == Volatile.Read(ref _refresh);

    public event Action<SampleFrame>? Sampled;

    public HardwareMonitor(Settings config, IGpuReader? gpu = null, ISensorProvider? provider = null)
    {
        _provider = provider ?? new SensorProvider();
        _gpu = new GpuSampler(gpu ?? new NvidiaReader());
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

    public bool Enhanced => _provider is SensorProvider { Remote: true };

    public void SetReader(SensorBridge? reader)
    {
        if (_disposed || _provider is not SensorProvider sensors) { reader?.Dispose(); return; }
        sensors.SetReader(reader);
        Refresh();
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
                var worker = _workerState;
                var demand = worker?.Plan == plan && worker.Revision == refresh ? worker.Demand : default;
                var result = _provider.Poll(plan, demand);
                if (!_disposed && _plan == plan && refresh == Volatile.Read(ref _refresh))
                    _slow = result with { Revision = refresh };
            }
        }
        catch (Exception ex) { Diagnostics.Report("慢速采样", ex); }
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
                _workerState = null;
            }
            if (_counterPlan != plan)
            {
                bool enabled = cfg.UseWinPerCounters;
                _counters.Configure(enabled && plan.Has("CPU.Load"), enabled && plan.Has("CPU.Clock"),
                    enabled && plan.DiskIO && cfg.PreferredDisk.Length == 0, cfg.TrackDailyTraffic && cfg.IgnoreSmbTraffic,
                    enabled && (plan.TotalPower || plan.Has("CPU.Power")), enabled && plan.TotalPower);
                _counterPlan = plan;
                _diskFailures = 0;
            }

            long started = Stopwatch.GetTimestamp();
            _counters.Update();
            (float? Up, float? Down) speed = default;
            if (plan.TrackNetwork) speed = _network.Update(cfg, _counters, plan.Network);
            else _network.Pause();
            var traffic = plan.Network ? TrafficLogger.Current.GetTodayStats() : default;
            var slow = _slow;
            if (slow?.Plan != plan || slow.Revision != refresh) slow = null;
            var status = slow?.Status ?? SensorStatus.Starting;
            bool clockFallback = plan.Has("CPU.Clock") && _counters.CpuFrequency == null;
            long now = Environment.TickCount64;
            bool needPower = plan.Has("GPU.Power") || plan.TotalPower && status.IsDiscrete &&
                !PowerReading.Select(_counters.SystemPower, slow?.Read("BAT.Power", now),
                    slow?.Read("CPU.Platform", now), null, null).Watts.HasValue;
            var gpu = _gpu.Update(plan, refresh, status, needPower);
            bool skipGpu = !plan.DisplayGpu && !needPower ||
                gpu?.Covers(needPower, now) == true;
            bool aggregate = cfg.UseWinPerCounters && cfg.PreferredDisk.Length == 0;
            bool missing = aggregate && plan.DiskIO && (plan.Has("DISK.Read") && _counters.DiskRead == null ||
                plan.Has("DISK.Write") && _counters.DiskWrite == null ||
                plan.Has("DISK.Activity") && _counters.DiskActivity == null);
            _diskFailures = missing ? Math.Min(3, _diskFailures + 1) : 0;
            var demand = new SensorDemand(_diskFailures >= 3, clockFallback, skipGpu,
                _counters.PackagePower.HasValue, _counters.SystemPower.HasValue);
            var previous = _workerState;
            if (previous?.Plan != plan || previous.Revision != refresh || previous.Demand != demand)
                _workerState = new WorkerState(plan, refresh, demand);
            var frame = FrameBuilder.Build(plan, _counters, slow, gpu, _network, speed, traffic,
                demand.DiskFallback, now, refresh, started);
            if (!_disposed && IsCurrent(frame)) Sampled?.Invoke(frame);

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
        catch (Exception ex) { Diagnostics.Report("系统采样", ex); }
    }

    public Task StopAsync()
    {
        lock (_shutdown)
        {
            if (_stopping != null) return _stopping;
            _disposed = true;
            _sensorTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _shutdownSteps =
            [
                ("NVML", _gpu.StopAsync()),
                ("Windows 计数器及网卡", Task.Run(() =>
                {
                    _timer.Dispose();
                    _network.Dispose();
                    _counters.Dispose();
                })),
                ("硬件传感器", Task.Run(async () =>
                {
                    await _sensorTimer.DisposeAsync().ConfigureAwait(false);
                    _provider.Dispose();
                }))
            ];
            return _stopping = Task.WhenAll(_shutdownSteps.Select(item => item.Worker));
        }
    }

    public void Dispose()
    {
        try
        {
            if (!StopAsync().Wait(TimeSpan.FromSeconds(2)))
                Diagnostics.Write("停止采样超时", "仍在等待 " + string.Join("、", PendingShutdownSteps));
        }
        catch (AggregateException ex) { Diagnostics.Write("停止采样", ex.ToString()); }
    }
}
