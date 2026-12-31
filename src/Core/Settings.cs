using System.Buffers;
using LiteMonitor.src.Core;
using System.Text.Json.Serialization;

namespace LiteMonitor;

public sealed class Settings : IStoredData
{
    public bool FloatBarPinned { get; set; }
    // Migration only. The current interface has one pin switch.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FloatBarAutoHide { get; set; }
    public string FloatBarPosition { get; set; } = "top_center";
    public int FloatBarCustomX { get; set; } = -1;
    // Keep the grip under the same screen point when metric widths change.
    public int? FloatBarAnchorX { get; set; }
    public string FloatBarScreen { get; set; } = "";
    public int FloatBarScale { get; set; } = 100;
    public const int MinExpandedFont = 12, DefaultExpandedFont = 16, MaxExpandedFont = 32;
    public int ExpandedFontSize { get; set; } = DefaultExpandedFont;
    public bool FloatBarSingleRow { get; set; } = true;
    public bool FloatBarAnimations { get; set; } = true;
    public bool HideAtEdge { get; set; } = true;
    public bool HideInFullscreen { get; set; }
    public int ExpandDelayMs { get; set; } = 60;
    public int CollapseDelayMs { get; set; } = 320;
    public int RefreshMs { get; set; } = 100;
    public int MemoryDisplayMode { get; set; } = 1;
    public string PreferredNetwork { get; set; } = "";
    public string LastAutoNetwork { get; set; } = "";
    public string PreferredDisk { get; set; } = "";
    public string LastAutoDisk { get; set; } = "";
    public string PreferredGpu { get; set; } = "";
    public bool UseWinPerCounters { get; set; } = true;
    public bool IgnoreSmbTraffic { get; set; }
    public bool TrackDailyTraffic { get; set; } = true;
    public string PeakGpuId { get; set; } = "";

    public float RecordedMaxCpuPower { get; set; } = 65;
    public float RecordedMaxCpuClock { get; set; } = 4200;
    public float RecordedMaxGpuPower { get; set; } = 100;
    public float RecordedMaxGpuClock { get; set; } = 1800;
    public ThresholdsSet Thresholds { get; set; } = new();
    public List<MonitorItemConfig> MonitorItems { get; set; } = [];

    private static readonly SearchValues<char> Hex = SearchValues.Create("0123456789ABCDEFabcdef");
    public const string DefaultColorSafe = "#4ADE80";
    public const string DefaultColorWarn = "#FACC15";
    public const string DefaultColorCrit = "#F87171";
    public string ColorSafe { get; set; } = DefaultColorSafe;
    public string ColorWarn { get; set; } = DefaultColorWarn;
    public string ColorCrit { get; set; } = DefaultColorCrit;

    public static Color ParseColor(string? hex, string fallback)
    {
        if (hex is { Length: 7 } && hex[0] == '#' && hex.AsSpan(1).IndexOfAnyExcept(Hex) < 0)
            return ColorTranslator.FromHtml(hex);
        return ColorTranslator.FromHtml(fallback);
    }

    public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    bool IStoredData.IsValid() => float.IsFinite(RecordedMaxCpuPower) && float.IsFinite(RecordedMaxGpuPower)
        && float.IsFinite(RecordedMaxCpuClock) && float.IsFinite(RecordedMaxGpuClock);

    public Settings DeepClone()
    {
        var clone = (Settings)MemberwiseClone();
        clone.MonitorItems = (MonitorItems ?? []).Where(i => i != null).Select(i => new MonitorItemConfig
        {
            Key = i.Key, UserLabel = i.UserLabel, VisibleInPanel = i.VisibleInPanel, SortIndex = i.SortIndex
        }).ToList();
        clone.Thresholds = Thresholds?.Copy() ?? new();
        return clone;
    }

    public void ResetPeaks()
    {
        RecordedMaxCpuPower = 65;
        RecordedMaxCpuClock = 4200;
        RecordedMaxGpuPower = 100;
        RecordedMaxGpuClock = 1800;
    }

    public void BindGpuPeaks(string id)
    {
        if (id.Length == 0 || PeakGpuId == id) return;
        if (PeakGpuId.Length != 0)
        {
            RecordedMaxGpuPower = 100;
            RecordedMaxGpuClock = 1800;
        }
        PeakGpuId = id;
    }

    public void UpdateMaxRecord(string key, float value)
    {
        if (!float.IsFinite(value) || value <= 0) return;
        switch (key)
        {
            case "CPU.Power": RecordedMaxCpuPower = Math.Max(RecordedMaxCpuPower, value); break;
            case "CPU.Clock": RecordedMaxCpuClock = Math.Max(RecordedMaxCpuClock, value); break;
            case "GPU.Power": RecordedMaxGpuPower = Math.Max(RecordedMaxGpuPower, value); break;
            case "GPU.Clock": RecordedMaxGpuClock = Math.Max(RecordedMaxGpuClock, value); break;
        }
    }
}

public sealed class MonitorItemConfig
{
    public string Key { get; set; } = "";
    public string UserLabel { get; set; } = "";
    public bool VisibleInPanel { get; set; } = true;
    public int SortIndex { get; set; }
}

public sealed class ThresholdsSet
{
    internal ThresholdsSet Copy()
    {
        var copy = (ThresholdsSet)MemberwiseClone();
        copy.Normalize();
        return copy;
    }

    internal bool Normalize()
    {
        bool repaired = false;
        var defaults = new ThresholdsSet();
        Load = Fix(Load, defaults.Load, 100);
        Temp = Fix(Temp, defaults.Temp, 200);
        DiskIOMB = Fix(DiskIOMB, defaults.DiskIOMB);
        NetUpMB = Fix(NetUpMB, defaults.NetUpMB);
        NetDownMB = Fix(NetDownMB, defaults.NetDownMB);
        DataUpMB = Fix(DataUpMB, defaults.DataUpMB);
        DataDownMB = Fix(DataDownMB, defaults.DataDownMB);

        return repaired;

        ValueRange Fix(ValueRange? source, ValueRange fallback, double max = 1_000_000)
        {
            double warn = source?.Warn ?? double.NaN, crit = source?.Crit ?? double.NaN;
            if (!double.IsFinite(warn) || warn < 0 || warn > max) warn = fallback.Warn;
            if (!double.IsFinite(crit) || crit < 0 || crit > max) crit = fallback.Crit;
            if (source == null || crit < warn || warn != source.Warn || crit != source.Crit) repaired = true;
            return crit < warn ? fallback : new ValueRange { Warn = warn, Crit = crit };
        }
    }

    public ValueRange Load { get; set; } = new() { Warn = 60, Crit = 85 };
    public ValueRange Temp { get; set; } = new() { Warn = 50, Crit = 70 };
    public ValueRange DiskIOMB { get; set; } = new() { Warn = 2, Crit = 8 };
    public ValueRange NetUpMB { get; set; } = new() { Warn = 1, Crit = 2 };
    public ValueRange NetDownMB { get; set; } = new() { Warn = 2, Crit = 8 };
    public ValueRange DataUpMB { get; set; } = new() { Warn = 512, Crit = 1024 };
    public ValueRange DataDownMB { get; set; } = new() { Warn = 2048, Crit = 5096 };
}

public sealed class ValueRange
{
    public double Warn { get; set; } = double.NaN;
    public double Crit { get; set; } = double.NaN;
}
