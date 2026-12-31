using LiteMonitor.src.Core;

namespace LiteMonitor.src.SystemServices;

/// <summary>The sensor timer is the sole owner of the local device graph. A
/// deliberate request may replace it with a private reader for this session.</summary>
internal sealed class SensorProvider : ISensorProvider
{
    private HardwareValueProvider? _local;
    private SensorBridge? _remote;
    private int _force;

    public bool Remote => Volatile.Read(ref _remote) != null;

    public void SetReader(SensorBridge? reader)
    {
        Interlocked.Exchange(ref _remote, reader)?.Dispose();
        ForceRefresh();
    }

    public void ForceRefresh() => Interlocked.Exchange(ref _force, 1);

    public SensorFrame Poll(SamplingPlan plan, SensorDemand demand)
    {
        bool force = Interlocked.Exchange(ref _force, 0) != 0;
        var reader = Volatile.Read(ref _remote);
        if (reader != null)
        {
            _local?.Dispose();
            _local = null;
            try
            {
                if (force) reader.ForceRefresh();
                return reader.Poll(plan, demand);
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(ref _remote, null, reader) == reader)
                {
                    reader.Dispose();
                    Diagnostics.Report("增强读取已中断，已恢复普通读取", ex, notify: true);
                }
            }
        }
        _local ??= new HardwareValueProvider();
        if (force) _local.ForceRefresh();
        return _local.Poll(plan, demand);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _remote, null)?.Dispose();
        _local?.Dispose();
    }
}
