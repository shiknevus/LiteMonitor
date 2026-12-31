using LiteMonitor.src.Core;

namespace LiteMonitor;

internal static class SettingsHelper
{
    private static readonly PortableJson<Settings> Storage = new(AppFiles.Data("settings.json"), protectExternalChanges: true);

    public static string? LastError => Storage.LastError;

    public static Settings Load()
    {
        var settings = Storage.Load(out var state) ?? new Settings();
        Diagnostics.Storage("settings.json", state, Storage.LastError);
        if (settings.Normalize())
            Diagnostics.Report("修复配置", new InvalidDataException("部分阈值或峰值无效，已按默认范围修复。"), notify: true);
        return settings;
    }

    private static readonly object Gate = new();
    private static Settings? _queued, _retry;
    private static Task<bool>? _writer;
    private static readonly System.Threading.Timer RetryTimer = new(_ => Retry());

    // Capture on the UI thread. All disk operations for a given settings path
    // are serialized, and only the latest draft needs to survive a burst.
    public static Task<bool> SaveAsync(this Settings settings)
    {
        var snapshot = settings.DeepClone();
        lock (Gate)
        {
            _queued = snapshot;
            _retry = null;
            RetryTimer.Change(Timeout.Infinite, Timeout.Infinite);
            return _writer ??= Task.Run(Drain);
        }
    }

    private static bool Drain()
    {
        while (true)
        {
            Settings snapshot;
            lock (Gate)
            {
                snapshot = _queued!;
                _queued = null;
            }
            bool saved = Storage.Save(snapshot);
            if (!saved) Diagnostics.SaveFailed("settings.json", Storage.LastError, Storage.LastSaved);
            lock (Gate)
            {
                if (_queued != null) continue;
                if (!saved)
                {
                    _retry = snapshot;
                    RetryTimer.Change(60_000, Timeout.Infinite);
                }
                _writer = null;
                return saved;
            }
        }
    }

    public static Task<bool> Retry()
    {
        lock (Gate)
        {
            if (_retry == null) return _writer ?? Task.FromResult(true);
            _queued = _retry;
            _retry = null;
            return _writer ??= Task.Run(Drain);
        }
    }

    public static bool Normalize(this Settings s)
    {
        if (s.FloatBarAutoHide == false) s.FloatBarPinned = true;
        s.FloatBarAutoHide = null;
        s.MemoryDisplayMode = s.MemoryDisplayMode == 1 ? 1 : 0;
        s.RefreshMs = Math.Clamp(s.RefreshMs, 100, 5000);
        s.FloatBarScale = Math.Clamp(s.FloatBarScale, 80, 180);
        s.ExpandedFontSize = Math.Clamp(s.ExpandedFontSize, Settings.MinExpandedFont, Settings.MaxExpandedFont);
        s.ExpandDelayMs = Math.Clamp(s.ExpandDelayMs, 0, 1500);
        s.CollapseDelayMs = Math.Clamp(s.CollapseDelayMs, 0, 5000);
        s.FloatBarScreen ??= "";
        s.FloatBarPosition = s.FloatBarPosition?.ToLowerInvariant() switch
        {
            "top_left" => "top_left", "top_right" => "top_right", "custom" => "custom",
            _ => "top_center"
        };
        // Before the separate RAM percentage item, one preference controlled both RAM and VRAM.
        if (s.MemoryDisplayMode == 0 && s.MonitorItems != null &&
            !s.MonitorItems.Any(i => MetricLabelResolver.CanonicalKey(i?.Key) == "MEM.Percent"))
        {
            foreach (var item in s.MonitorItems)
                if (item != null && MetricLabelResolver.CanonicalKey(item.Key) == "MEM.Load") item.Key = "MEM.Percent";
        }
        s.PreferredGpu ??= "";
        s.PreferredNetwork ??= "";
        s.PreferredDisk ??= "";
        s.LastAutoDisk ??= "";
        s.LastAutoNetwork ??= "";
        bool repaired = s.Thresholds == null || s.Thresholds.Normalize();
        s.Thresholds ??= new();
        s.PeakGpuId ??= "";
        s.RecordedMaxCpuClock = Peak(s.RecordedMaxCpuClock, 12_000, 4200);
        s.RecordedMaxGpuClock = Peak(s.RecordedMaxGpuClock, 12_000, 1800);
        s.RecordedMaxCpuPower = Peak(s.RecordedMaxCpuPower, 1500, 65);
        s.RecordedMaxGpuPower = Peak(s.RecordedMaxGpuPower, 2000, 100);

        float Peak(float value, float maximum, float fallback)
        {
            if (value > 0 && value <= maximum) return value;
            repaired = true;
            return fallback;
        }

        var valid = new List<MonitorItemConfig>();
        var seen = new HashSet<string>();
        foreach (var item in (s.MonitorItems ?? []).Where(i => i != null).OrderBy(i => i.SortIndex))
        {
            string? key = MetricLabelResolver.CanonicalKey(item.Key);
            if (key == null || !seen.Add(key)) continue;
            item.Key = key;
            item.UserLabel ??= "";
            item.SortIndex = valid.Count + 1;
            valid.Add(item);
        }
        bool firstRun = valid.Count == 0;
        foreach (var info in MetricLabelResolver.Items)
            if (!seen.Contains(info.Key))
                valid.Add(new MonitorItemConfig
                {
                    Key = info.Key, SortIndex = valid.Count + 1, VisibleInPanel = firstRun && info.Default
                });
        if (!valid.Any(i => i.VisibleInPanel))
            foreach (var item in valid)
                item.VisibleInPanel = item.Key is "CPU.Load" or "MEM.Load" or "NET.Down" or "NET.Up";
        s.MonitorItems = valid;
        return repaired;
    }
}
