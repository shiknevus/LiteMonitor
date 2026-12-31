using LiteMonitor.src.Core;

namespace LiteMonitor.src.SystemServices;

internal interface IGpuReader : IDisposable
{
    float TotalGb { get; }
    bool TryOpen(string name);
    float? Read(string key);
    void Reset();
    void RetryLater();
}

internal readonly record struct GpuReading(float Value, long Time, bool Cached = false);

internal sealed record GpuFrame(SamplingPlan Plan, int Revision, string Id, long Started,
    Dictionary<string, GpuReading> Values, float TotalGb, bool Complete, bool IncludesPower)
{
    private int Lifetime => Math.Max(2000, 3 * Plan.Config.RefreshMs);
    public bool Covers(bool power, long now) => Complete && (!power || IncludesPower) && now - Started <= Lifetime;

    public GpuReading? Read(string key, long now) =>
        Values.TryGetValue(key, out var reading) && now - reading.Time <= Lifetime ? reading : null;

    // Reuse the original sample times. An unsuccessful poll is not a new observation.
    public GpuFrame AsCache()
    {
        if (!Complete && Values.Values.All(value => value.Cached)) return this;
        return this with
        {
            Complete = false,
            Values = Values.ToDictionary(p => p.Key, p => p.Value with { Cached = true }, StringComparer.Ordinal)
        };
    }
}

/// <summary>One owner for the whole native lifecycle. The Windows clock never waits
/// on a driver. Requests coalesce into a single slot while a read is in progress.</summary>
internal sealed class GpuSampler(IGpuReader reader)
{
    private readonly record struct Request(SamplingPlan Plan, int Revision, string Id, string Name, bool Power);
    private readonly object _gate = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _worker;
    private Request? _wanted;
    private GpuFrame? _latest;
    private long _next;
    private bool _pending, _closing;

    public GpuFrame? Update(SamplingPlan plan, int revision, SensorStatus status, bool needPower)
    {
        bool enabled = plan.Gpu && status.IsNvidia && status.Ready && (needPower || plan.DisplayGpu);
        Request? request = enabled
            ? new Request(plan, revision, status.GpuIdentity, status.Gpu, needPower)
            : null;
        lock (_gate)
        {
            if (_closing || request == null && _wanted == null) return null;
            long now = Environment.TickCount64;
            if (_wanted != request)
            {
                if (_wanted?.Plan != plan || _wanted?.Revision != revision || _wanted?.Id != request?.Id)
                    _latest = null;
                _wanted = request;
                _next = 0;
            }
            if (_worker == null)
            {
                _worker = new Thread(Run) { IsBackground = true, Name = "LiteMonitor NVML" };
                _worker.Start();
            }
            if (now >= _next)
            {
                _pending = true;
                Monitor.Pulse(_gate);
            }
            // Keep stale metadata for diagnostics. Read and Covers enforce the deadline.
            return _latest;
        }
    }

    private void Run()
    {
        string? id = null;
        int revision = -1, failures = 0;
        try
        {
            while (true)
            {
                Request? current;
                GpuFrame? last;
                lock (_gate)
                {
                    while (!_closing && !_pending) Monitor.Wait(_gate);
                    if (_closing) return;
                    _pending = false;
                    current = _wanted;
                    last = _latest;
                    if (Environment.TickCount64 < _next) continue;
                }

                long started = Environment.TickCount64;
                GpuFrame? result = null;
                int delay = 0;
                try
                {
                    if (id != current?.Id || revision != current?.Revision)
                    {
                        reader.Reset();
                        id = current?.Id;
                        revision = current?.Revision ?? -1;
                        failures = 0;
                    }
                    if (current is not { } request) continue;
                    if (reader.TryOpen(request.Name))
                    {
                        var readings = new Dictionary<string, GpuReading>(5, StringComparer.Ordinal);
                        bool complete = true, fresh = false;
                        foreach (var key in request.Plan.GpuKeys)
                        {
                            if (key == "GPU.Power" && !request.Power) continue;
                            long at = Environment.TickCount64;
                            if (reader.Read(key) is float value && float.IsFinite(value))
                            {
                                readings[key] = new(value, at);
                                fresh = true;
                            }
                            else
                            {
                                // A single failed field must not blank other values or
                                // stamp the previous measurement with the current time.
                                complete = false;
                                if (last != null && last.Values.TryGetValue(key, out var old))
                                    readings[key] = old with { Cached = true };
                            }
                        }
                        if (fresh)
                        {
                            failures = 0;
                            result = new GpuFrame(request.Plan, request.Revision, request.Id, started, readings,
                                reader.TotalGb, complete, request.Power);
                        }
                        else if (++failures >= 3)
                        {
                            reader.RetryLater();
                            failures = 0;
                            delay = 1000;
                        }
                    }
                    else delay = 1000;
                }
                catch (Exception ex)
                {
                    Diagnostics.Report("NVIDIA 传感器", ex);
                    delay = 1000;
                }
                long now = Environment.TickCount64;
                if (now - started > 100) delay = Math.Max(delay, 500);
                lock (_gate)
                {
                    if (_closing || _wanted != current) continue;
                    _latest = result ?? last?.AsCache();
                    _next = now + delay;
                }
            }
        }
        catch (Exception ex) { Diagnostics.Report("显卡采集线程", ex, notify: true); }
        finally
        {
            try { reader.Dispose(); }
            catch (Exception ex) { Diagnostics.Report("关闭显卡采集", ex); }
            _stopped.TrySetResult();
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_closing) return _stopped.Task;
            _closing = true;
            if (_worker == null) _stopped.TrySetResult();
            else Monitor.Pulse(_gate);
            return _stopped.Task;
        }
    }
}
