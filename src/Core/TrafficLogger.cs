using System.Globalization;

namespace LiteMonitor.src.Core;

/// <summary>Update byte counts in memory. Serialize a snapshot off the sampling thread only when dirty.</summary>
internal sealed class TrafficLogger(string path, TimeProvider? time = null)
{
    internal static readonly TrafficLogger Current = new(Path.Combine(AppContext.BaseDirectory, "TrafficHistory.json"));
    private readonly record struct DailyRecord(long Upload, long Download);
    private sealed class TrafficData
    {
        public required Dictionary<string, DailyRecord?> History { get; init; }
    }

    private readonly PortableJson<TrafficData> _storage = new(path);
    private readonly object _io = new(), _gate = new();
    private Dictionary<string, DailyRecord?> _history = [];
    private DateTime _day;
    private string _key = "";
    private long _revision, _savedRevision;

    public void Load()
    {
        lock (_io)
        {
            var data = _storage.Load();
            lock (_gate)
            {
                _history = data?.History ?? [];
                _savedRevision = _revision = 0;
            }
        }
    }

    public void AddTraffic(long up, long down)
    {
        if (up < 0 || down < 0 || (up == 0 && down == 0)) return;
        lock (_gate)
        {
            string today = Today();
            var record = _history.GetValueOrDefault(today) ?? default;
            _history[today] = new DailyRecord(Sum(record.Upload, up), Sum(record.Download, down));
            _revision++;
        }
    }

    private static long Sum(long previous, long delta) => Math.Clamp(previous, 0, long.MaxValue - delta) + delta;

    public (long up, long down) GetTodayStats()
    {
        lock (_gate)
        {
            var record = _history.GetValueOrDefault(Today()) ?? default;
            return (Math.Max(0, record.Upload), Math.Max(0, record.Download));
        }
    }

    private string Today()
    {
        var date = time?.GetLocalNow().Date ?? DateTime.Today;
        if (_day == date) return _key;
        _day = date;
        return _key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public void Save()
    {
        lock (_io)
        {
            TrafficData snapshot;
            long revision;
            lock (_gate)
            {
                if (_savedRevision == _revision) return;
                revision = _revision;
                snapshot = new TrafficData { History = new(_history) };
            }
            if (_storage.Save(snapshot)) _savedRevision = revision;
        }
    }
}
