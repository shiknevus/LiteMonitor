using LiteMonitor.src.Core;

namespace LiteMonitor;

internal static class SettingsHelper
{
    private static readonly PortableJson<Settings> Storage = new(Path.Combine(AppContext.BaseDirectory, "settings.json"));

    public static Settings Load()
    {
        var settings = Storage.Load() ?? new Settings();
        settings.Normalize();
        return settings;
    }

    public static bool Save(this Settings settings) => Storage.Save(settings);

    public static void Normalize(this Settings s)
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
            if (MetricLabelResolver.CanonicalKey(s.CompactLeft) == "MEM.Load") s.CompactLeft = "MEM.Percent";
            if (MetricLabelResolver.CanonicalKey(s.CompactRight) == "MEM.Load") s.CompactRight = "MEM.Percent";
        }
        s.CompactLeft = MetricLabelResolver.CanonicalKey(s.CompactLeft) ?? "NET.Down";
        s.CompactRight = MetricLabelResolver.CanonicalKey(s.CompactRight) ?? "NET.Up";
        if (s.CompactLeft == s.CompactRight) s.CompactRight = s.CompactLeft == "NET.Up" ? "NET.Down" : "NET.Up";
        s.PreferredGpu ??= "";
        s.PreferredNetwork ??= "";
        s.PreferredDisk ??= "";
        s.LastAutoDisk ??= "";
        s.LastAutoNetwork ??= "";
        s.Thresholds ??= new();
        var defaults = new ThresholdsSet();
        s.Thresholds.Load ??= defaults.Load;
        s.Thresholds.Temp ??= defaults.Temp;
        s.Thresholds.DiskIOMB ??= defaults.DiskIOMB;
        s.Thresholds.NetUpMB ??= defaults.NetUpMB;
        s.Thresholds.NetDownMB ??= defaults.NetDownMB;
        s.Thresholds.DataUpMB ??= defaults.DataUpMB;
        s.Thresholds.DataDownMB ??= defaults.DataDownMB;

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
    }
}
