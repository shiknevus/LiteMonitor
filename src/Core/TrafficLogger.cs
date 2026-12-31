using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace LiteMonitor.src.Core;

/// <summary>Each instance owns only its unsaved byte deltas. Merge under the shared storage lease.</summary>
internal sealed class TrafficLogger(string path, TimeProvider? time = null)
{
    internal static readonly TrafficLogger Current = new(AppFiles.Data("TrafficHistory.json"));
    private readonly record struct DailyRecord([property: JsonRequired] long Upload, [property: JsonRequired] long Download);
    private sealed class TrafficData : IStoredData
    {
        public required Dictionary<string, DailyRecord?> History { get; init; }
        public bool IsValid() => History != null && History.All(pair =>
            DateOnly.TryParseExact(pair.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            && pair.Value is { Upload: >= 0, Download: >= 0 });
    }

    private readonly PortableJson<TrafficData> _storage = new(path);
    private readonly string _captureName = @"Global\LiteMonitor_Traffic_" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())))[..32];

    // Windows adapter counters cover the machine, not an individual desktop.
    // Only one session per destination may observe a given interval. The OS
    // releases the handle automatically if that session exits unexpectedly.
    internal EventWaitHandle? TryClaim()
    {
        try
        {
            var handle = new EventWaitHandle(false, EventResetMode.ManualReset, _captureName, out bool first);
            if (first) return handle;
            handle.Dispose();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            Diagnostics.Report("确认流量统计会话", ex);
        }
        return null;
    }
    private readonly object _io = new(), _gate = new();
    private Dictionary<string, DailyRecord?> _history = [], _pending = [];
    private DateTime _day;
    private string _key = "";

    private DateTime LocalNow => time?.GetLocalNow().DateTime ?? DateTime.Now;

    public void Load()
    {
        lock (_io)
        {
            var data = _storage.Load(out var state);
            if (ReferenceEquals(this, Current)) Diagnostics.Storage("TrafficHistory.json", state, _storage.LastError);
            lock (_gate)
            {
                _history = data?.History ?? [];
                Merge(_history, _pending);
            }
        }
    }

    public void AddTraffic(long up, long down, double intervalSeconds = 0)
    {
        if (up < 0 || down < 0 || (up == 0 && down == 0)) return;
        lock (_gate)
        {
            var now = LocalNow;
            double elapsedToday = now.TimeOfDay.TotalSeconds;
            // Estimate the split for a normal sample straddling midnight. Do not
            // invent per-day totals for a prolonged suspension.
            if (intervalSeconds is > 0 and <= 10 && intervalSeconds > elapsedToday)
            {
                double fraction = 1 - elapsedToday / intervalSeconds;
                long previousUp = Portion(up, fraction), previousDown = Portion(down, fraction);
                AddToDay(Key(now.Date.AddDays(-1)), previousUp, previousDown);
                up -= previousUp;
                down -= previousDown;
            }
            AddToDay(Key(now.Date), up, down);
        }
    }

    private static long Portion(long bytes, double fraction) =>
        (long)decimal.Round(bytes * (decimal)Math.Clamp(fraction, 0, 1));

    private void AddToDay(string day, long up, long down)
    {
        if (up == 0 && down == 0) return;
        var delta = new DailyRecord(up, down);
        Add(_history, day, delta);
        Add(_pending, day, delta);
    }

    private static void Add(Dictionary<string, DailyRecord?> records, string day, DailyRecord delta)
    {
        var record = records.GetValueOrDefault(day) ?? default;
        records[day] = new DailyRecord(Sum(record.Upload, delta.Upload), Sum(record.Download, delta.Download));
    }

    private static void Merge(Dictionary<string, DailyRecord?> into, Dictionary<string, DailyRecord?> changes)
    {
        foreach (var (day, delta) in changes)
            if (delta.HasValue) Add(into, day, delta.Value);
    }

    private static long Sum(long previous, long delta) => Math.Clamp(previous, 0, long.MaxValue - delta) + delta;

    public (long up, long down) GetTodayStats()
    {
        lock (_gate)
        {
            var record = _history.GetValueOrDefault(Key(LocalNow.Date)) ?? default;
            return (record.Upload, record.Download);
        }
    }

    private string Key(DateTime date)
    {
        if (_day == date) return _key;
        _day = date;
        return _key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public bool Save()
    {
        lock (_io)
        {
            Dictionary<string, DailyRecord?> batch;
            lock (_gate)
            {
                if (_pending.Count == 0) return true;
                batch = _pending;
                _pending = [];
            }
            TrafficData? result = null;
            bool saved = _storage.Update(current =>
            {
                result = current ?? new TrafficData { History = [] };
                Merge(result.History, batch);
                return result;
            });
            lock (_gate)
            {
                if (saved)
                {
                    _history = result!.History;
                    Merge(_history, _pending);
                }
                else Merge(_pending, batch);
            }
            if (!saved && ReferenceEquals(this, Current)) Diagnostics.SaveFailed("TrafficHistory.json", _storage.LastError, _storage.LastSaved);
            return saved;
        }
    }
}
