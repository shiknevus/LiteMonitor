using LiteMonitor.src.Core;

namespace LiteMonitor.src.UI;

internal enum IslandAction { None, Body, Metric, Refresh, Pin, Settings, Collapse, NextPage, Detail }
internal readonly record struct IslandHit(IslandAction Action, string? Key = null, int? ChartX = null);
internal readonly record struct MetricCell(string Key, string Label, Rectangle Bounds);

/// <summary>
/// Layout depends on the chosen metrics and physical display, never the current
/// reading. Digit changes and KB/s → MB/s transitions cannot move click targets.
/// </summary>
internal sealed class IslandLayout
{
    public float Scale { get; }
    public float TextScale { get; }
    public bool SingleRow { get; }
    public int Width { get; }
    public int Height => BarHeight + Px(12);
    public int DetailRowHeight => Math.Max(Px(22), TextPx(22));
    private int DetailWidth => Bar.Width - Px(43) - Px(44);
    private int MinChartWidth => Math.Max(Px(104), TextPx(120));
    // The time and reading must fit on the axis, even with a single metric.
    public bool StackDetail => DetailWidth < TextPx(120) + MinChartWidth;
    public int DetailHeight => Px(34) + 3 * DetailRowHeight + (StackDetail ? Px(52) + DetailRowHeight : 0);
    public Rectangle DetailLabels => new(Bar.Left + Px(43), Bar.Bottom + Px(6) + Px(11),
        StackDetail ? DetailWidth : Math.Min(Math.Max(Px(180), TextPx(128)), DetailWidth - MinChartWidth),
        3 * DetailRowHeight);
    public Rectangle Chart
    {
        get
        {
            var labels = DetailLabels;
            return Rectangle.FromLTRB(StackDetail ? labels.Left : labels.Right,
                StackDetail ? labels.Bottom + Px(4) : labels.Top + Px(7),
                Bar.Right - Px(44), Bar.Bottom + DetailHeight - Px(8) - DetailRowHeight);
        }
    }
    public int BarTop => Px(5);
    public int BarHeight => Px(BarSize(SingleRow, TextScale));
    public int Margin => Px(7);
    public Rectangle Bar => new(Margin, BarTop, Width - Margin * 2, BarHeight);
    // Draw the grip inside the current work area. Moving the window above
    // it would put the island on a vertically adjacent monitor.
    public Rectangle Grip { get; private set; }
    public MetricCell[][] Pages { get; }
    public IReadOnlyDictionary<IslandAction, Rectangle> Tools { get; }
    public int Px(float logical) => (int)Math.Round(logical * Scale);
    public int TextPx(float logical) => Px(logical * TextScale);

    private static float BarSize(bool single, float text) =>
        (single ? 34 : 56) + Math.Max(0, text - 1) * (single ? 22 : 42);

    public IslandLayout(Settings cfg, int workWidth, int dpi, int workHeight = int.MaxValue)
    {
        // Even a portrait screen at high zoom must fit one tile and all actions.
        workWidth = Math.Max(1, workWidth);
        Scale = Math.Min(Math.Max(0.5f, dpi / 96f * cfg.FloatBarScale / 100f), workWidth / 400f);
        SingleRow = cfg.FloatBarSingleRow;
        var requested = Math.Clamp(cfg.ExpandedFontSize, Settings.MinExpandedFont, Settings.MaxExpandedFont)
            / (float)Settings.DefaultExpandedFont;
        var items = cfg.MonitorItems.Where(x => x.VisibleInPanel)
            .OrderBy(x => x.SortIndex).DistinctBy(x => x.Key).ToArray();
        if (items.Length == 0)
            items = [new MonitorItemConfig { Key = "CPU.Load" }, new MonitorItemConfig { Key = "MEM.Load" }];
        int[] widths;
        int pageCount, lo, content;
        // Resolve width first. Only shrink when the actual (possibly stacked)
        // detail panel would extend below this display's work area.
        for (int attempt = 0; ; attempt++)
        {
            int available = workWidth - Px(24);
            int fixedWidth = 2 * Margin + Px(26) + 4 * Px(31);
            // Grow only the metric typography and its cells. Reserve the toolbar
            // before fitting a single large reading on a narrow display.
            int padding = SingleRow ? 16 : 8;
            int[] units = items.Select(item => CellWidth(item.Key) - padding).ToArray();
            if (units.Length > 1 && units.Sum(unit => Px(padding + unit * requested)) > available - fixedWidth)
                fixedWidth += Px(55);
            int maxContent = available - fixedWidth;
            TextScale = Math.Min(requested, (maxContent / Scale - padding) / units.Max());
            widths = units.Select(unit => Px(padding + unit * TextScale)).ToArray();
            pageCount = CountPages(widths, maxContent);
            // Minimize the longest page at this page count. No nearly empty tail.
            lo = widths.Max();
            int hi = maxContent;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (CountPages(widths, mid) <= pageCount) hi = mid;
                else lo = mid + 1;
            }
            content = Math.Max(lo, Px(132));
            Width = Math.Min(workWidth, fixedWidth + content);
            int fullHeight = Height + DetailHeight;
            if (fullHeight <= workHeight || attempt >= 4) break;
            Scale *= Math.Max(1, workHeight - 6) / (float)fullHeight;
        }
        int gripWidth = Math.Min(Bar.Width, Px(cfg.HideAtEdge ? 92 : 112));
        Grip = new Rectangle((Width - gripWidth) / 2, cfg.HideAtEdge ? 0 : BarTop,
            gripWidth, Math.Max(2, Px(cfg.HideAtEdge ? 3 : 6)));

        var pages = new List<MetricCell[]>();
        int verticalInset = Px(SingleRow ? 3 : 5);
        for (int first = 0; first < items.Length;)
        {
            int end = first, used = 0;
            do { used += widths[end++]; } while (end < widths.Length && used + widths[end] <= lo);
            var cells = new MetricCell[end - first];
            int x = Margin + Px(12);
            int extra = content - used;
            for (int i = first; i < end; i++)
            {
                var item = items[i];
                string name = string.IsNullOrWhiteSpace(item.UserLabel)
                    ? MetricLabelResolver.ShortName(item.Key) : item.UserLabel;
                int width = widths[i] + extra / (end - i);
                extra -= width - widths[i];
                cells[i - first] = new MetricCell(item.Key, name,
                    new Rectangle(x, BarTop + verticalInset, width, BarHeight - 2 * verticalInset));
                x += width;
            }
            pages.Add(cells);
            first = end;
        }
        Pages = pages.ToArray();
        var tools = new Dictionary<IslandAction, Rectangle>();
        int right = Width - Margin - Px(11);
        foreach (var action in new[] { IslandAction.Collapse, IslandAction.Settings, IslandAction.Pin, IslandAction.Refresh })
        {
            right -= Px(31);
            tools[action] = new Rectangle(right, BarTop + (BarHeight - Px(30)) / 2, Px(30), Px(30));
        }
        if (pageCount > 1)
            tools[IslandAction.NextPage] = new Rectangle(right - Px(53), BarTop + (BarHeight - Px(28)) / 2, Px(51), Px(28));
        Tools = tools;
    }

    private int CellWidth(string key) => SingleRow ? key switch
    {
        "CPU.Load" or "GPU.Load" => 88,
        "MEM.Percent" => 90,
        "SYS.Power" => 113,
        "DASH.Uptime" => 118,
        "NET.Down" or "NET.Up" or "DISK.Read" or "DISK.Write" => 112,
        "GPU.Temp" or "CPU.Temp" or "MOBO.Temp" or "DISK.Temp" => 85,
        "FAN.1" or "FAN.2" => 110,
        _ => 101
    } : key switch
    {
        "DASH.Uptime" => 106,
        "SYS.Power" => 106,
        "NET.Down" or "NET.Up" or "DISK.Read" or "DISK.Write" => 100,
        "CPU.Load" or "GPU.Load" => 76,
        "BAT.Percent" => 84,
        "FAN.1" or "FAN.2" or "BAT.Power" => 98,
        _ => 91
    };

    private static int CountPages(int[] widths, int limit)
    {
        int pages = 1, used = 0;
        foreach (var width in widths)
        {
            if (used + width > limit) { used = 0; pages++; }
            used += width;
        }
        return pages;
    }

    public IslandHit Hit(Point point, int page, bool expanded, bool detail)
    {
        if (!expanded) return Grip.Contains(point) ? new(IslandAction.Body) : default;
        foreach (var pair in Tools)
            if (pair.Value.Contains(point)) return new IslandHit(pair.Key);
        foreach (var cell in Pages[page])
            if (cell.Bounds.Contains(point)) return new IslandHit(IslandAction.Metric, cell.Key);
        if (detail && point.Y >= Bar.Bottom) return new IslandHit(IslandAction.Detail);
        return new IslandHit(IslandAction.Body);
    }

    public void AlignGrip(int center)
    {
        int x = (int)Math.Clamp((long)center - Grip.Width / 2, Bar.Left, Bar.Right - Grip.Width);
        Grip = new Rectangle(x, Grip.Y, Grip.Width, Grip.Height);
    }

    public Point Arrange(Settings cfg, Rectangle area)
    {
        var origin = Position(cfg, area, Width, Px(10));
        switch (cfg.FloatBarPosition)
        {
            case "top_left": AlignGrip(0); break;
            case "top_right": AlignGrip(Width); break;
            case "custom" when cfg.FloatBarAnchorX is int anchor:
                AlignGrip(Math.Clamp(anchor, area.Left, area.Right) - origin.X);
                break;
        }
        return origin;
    }

    public static Point Position(Settings config, Rectangle area, int width, int edge)
    {
        int x = config.FloatBarPosition switch
        {
            "top_left" => area.Left + edge,
            "top_right" => area.Right - width - edge,
            "custom" when config.FloatBarAnchorX is int anchor => Math.Clamp(anchor, area.Left, area.Right) - width / 2,
            "custom" => config.FloatBarCustomX,
            _ => area.Left + (area.Width - width) / 2
        };
        return new Point(Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - width)), area.Top);
    }
}
