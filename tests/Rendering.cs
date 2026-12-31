using System.Diagnostics;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;
using LiteMonitor.src.UI;

namespace LiteMonitor.Tests;

internal static partial class Program
{
    private static readonly string[] ExampleKeys =
    [
        "DASH.Uptime", "CPU.Load", "GPU.Load", "GPU.Temp", "SYS.Power", "MEM.Load", "MEM.Percent",
        "NET.Down", "NET.Up", "DATA.DayDown", "DATA.DayUp"
    ];

    internal static Settings Example()
    {
        var cfg = new Settings();
        cfg.Normalize();
        foreach (var item in cfg.MonitorItems)
        {
            int index = Array.IndexOf(ExampleKeys, item.Key);
            item.VisibleInPanel = index >= 0;
            item.SortIndex = index < 0 ? item.SortIndex + 20 : index;
        }
        return cfg;
    }

    private static void Render(string dir)
    {
        Directory.CreateDirectory(dir);
        CheckSmallText();
        var cfg = new Settings();
        cfg.Normalize();
        var plan = new SamplingPlan(cfg, true);
        var values = new Dictionary<string, float?>()
        {
            ["DASH.Uptime"] = 36600, ["CPU.Load"] = 24.5f, ["CPU.Temp"] = 48, ["CPU.Power"] = 42.3f,
            ["CPU.Clock"] = 4200, ["GPU.Load"] = 8.6f, ["GPU.Temp"] = 43, ["GPU.Power"] = 18,
            ["GPU.VRAM"] = 60, ["MEM.Load"] = 52.1f, ["NET.Down"] = 1580000, ["NET.Up"] = 82100,
            ["MEM.Percent"] = 52.1f, ["SYS.Power"] = 60.3f,
            ["DATA.DayDown"] = 1603000000, ["DATA.DayUp"] = 83400000, ["DISK.Read"] = 0,
            ["DISK.Write"] = 1200000, ["DISK.Activity"] = 85, ["DISK.Temp"] = 52,
            ["BAT.Percent"] = 96, ["BAT.Power"] = -23.4f, ["BAT.Voltage"] = 17.4f, ["GPU.Clock"] = 1547,
            ["FAN.1"] = 1900, ["FAN.2"] = 2300, ["MOBO.Temp"] = null
        };
        var frame = new SampleFrame(plan, 60000, values, new SensorStatus(true, false, "GPU", "SSD", [], []), "", [], 0, 0,
            new PowerReading(60.3f, PowerSource.Components))
        {
            SampledAt = new DateTimeOffset(new DateTime(2026, 12, 30, 10, 25, 35, DateTimeKind.Local)),
            Origins = new()
            {
                ["MEM.Load"] = new(new(ReadingSource.Windows, TotalGb: 32), 60000),
                ["GPU.VRAM"] = new(new(ReadingSource.Sensor, TotalGb: 8), 60000)
            }
        };
        CheckTrendCursor(dir, frame);
        var history = new Dictionary<string, MetricHistory>();
        var trace = history["CPU.Load"] = new MetricHistory();
        var power = history["SYS.Power"] = new MetricHistory();
        var uptime = history["DASH.Uptime"] = new MetricHistory();
        var flatTraffic = history["DATA.DayDown"] = new MetricHistory();
        flatTraffic.Push(59900, values["DATA.DayDown"]);
        flatTraffic.Push(60000, values["DATA.DayDown"]);
        for (int i = 0; i <= 600; i++)
        {
            float load = 22 + 6 * MathF.Sin(i * 0.08f) + 3 * MathF.Cos(i * 0.27f) +
                34 * MathF.Pow(MathF.Abs(MathF.Sin(i * 0.027f)), 20);
            trace.Push(i * 100, load);
            power.Push(i * 100, 38 + 0.8f * load);
            uptime.Push(i * 100, 36540 + i / 10);
        }
        foreach (int dpi in new[] { 96, 120, 144, 192 })
        {
            var layout = new IslandLayout(cfg, 2560, dpi);
            using var renderer = new IslandRenderer(cfg, layout, history);
            renderer.Apply(frame, 0);
            using (var edge = new Bitmap(layout.Width, layout.Height, PixelFormat.Format32bppPArgb))
            {
                using var g = Graphics.FromImage(edge);
                renderer.Draw(g, 1, 0, 0, default, null);
                renderer.Draw(g, 0, 0, 0, default, null);
                Check(edge.GetPixel(layout.Width / 2, 0).A > 0, "Grip touches first row of pixels");
                Check(edge.GetPixel(layout.Width / 2, layout.Grip.Bottom).A == 0 &&
                    edge.GetPixel(layout.Width / 2, layout.BarTop + 8).A == 0 &&
                    edge.GetPixel(layout.Grip.Left - 2, 0).A == 0, "Title bar and empty edge pass through");
                Check(renderer.Bounds(0, 0) == layout.Grip && renderer.Bounds(1, 0) == layout.Bar,
                    "Animation endpoints match the grip and the full bar");
                bool clean = true;
                for (int y = 0; y < edge.Height && clean; y++)
                for (int x = 0; x < edge.Width; x++)
                {
                    if (layout.Grip.Contains(x, y) || edge.GetPixel(x, y).A == 0) continue;
                    clean = false;
                    break;
                }
                Check(clean, "Closing leaves no visible pixels outside the grip");
                edge.Save(Path.Combine(dir, $"edge-{dpi}.png"), ImageFormat.Png);
            }
            Capture($"expanded-{dpi}", layout, renderer, 1, 0);
            Capture($"detail-{dpi}", layout, renderer, 1, 1);
            Capture($"cursor-{dpi}", layout, renderer, 1, 1, cursorX: layout.Chart.Left + layout.Chart.Width / 3);
            if (dpi == 96 || dpi == 192)
            {
                Benchmark("grip", _ => (0f, 0f));
                Benchmark("expanded", _ => (1f, 0f));
                Benchmark("transition", x => ((x % 50) / 49f, 0f));
                Benchmark("chart", _ => (1f, 1f));
            }
            void Benchmark(string name, Func<int, (float, float)> phase)
            {
                var durations = new double[100];
                using var canvas = new Bitmap(layout.Width, layout.Height + (name == "chart" ? layout.DetailHeight : 0),
                    PixelFormat.Format32bppPArgb);
                for (int x = 0; x < durations.Length; x++)
                {
                    var (openness, level) = phase(x);
                    long since = Stopwatch.GetTimestamp();
                    using (var g = Graphics.FromImage(canvas))
                        renderer.Draw(g, openness, level, 0, default, level > 0 ? "CPU.Load" : null);
                    durations[x] = Stopwatch.GetElapsedTime(since).TotalMilliseconds;
                }
                Stats($"Draw {name} {dpi}dpi", durations);
            }
            if (dpi == 96)
                foreach (float progress in new[] { 0.2f, 0.5f, 0.8f, 0.94f })
                    Capture($"transition-{progress}", layout, renderer, progress, 0);
        }
        Preview(dir, cfg, frame, history);
        foreach (var single in new[] { true, false })
        foreach (int size in new[] { 12, 16, 20, 24, 32 })
        {
            var draft = cfg.DeepClone();
            draft.ExpandedFontSize = size;
            draft.FloatBarSingleRow = single;
            var layout = new IslandLayout(draft, 1920, 96);
            using var renderer = new IslandRenderer(draft, layout, history);
            for (int page = 0; page < layout.Pages.Length; page++)
            {
                renderer.Apply(frame, page);
                Capture($"font-{size}-{(single ? "single" : "double")}-{page}", layout, renderer, 1, 0, page);
                if (single && layout.Pages[page].Any(cell => cell.Key == "SYS.Power"))
                    Capture(size == 12 ? "power-detail" : $"power-detail-{size}", layout, renderer, 1, 1, page, "SYS.Power");
                if (single && size == 12 && layout.Pages[page].Any(cell => cell.Key == "DATA.DayDown"))
                    Capture("flat-traffic", layout, renderer, 1, 1, page, "DATA.DayDown");
                if (single && size == 12 && layout.Pages[page].Any(cell => cell.Key == "DASH.Uptime"))
                {
                    Check(renderer.Tooltip("DASH.Uptime").Contains("10h 10m", StringComparison.Ordinal),
                        "Uptime keeps both unit suffixes in plain text");
                    Capture("uptime-detail", layout, renderer, 1, 1, page, "DASH.Uptime");
                }
            }
        }
        foreach (int size in new[] { 12, 32 })
        {
            var compact = cfg.DeepClone();
            compact.MonitorItems = [new() { Key = "SYS.Power", VisibleInPanel = true }];
            compact.ExpandedFontSize = size;
            compact.FloatBarSingleRow = true;
            var narrow = new IslandLayout(compact, 1920, 96);
            Check(narrow.StackDetail == (size == 32), "Move the graph below large readings on narrow bars");
            using var renderer = new IslandRenderer(compact, narrow, history);
            renderer.Apply(frame, 0);
            Capture($"power-narrow-{size}", narrow, renderer, 1, 1, 0, "SYS.Power");
            Capture($"cursor-narrow-{size}", narrow, renderer, 1, 1, 0, "SYS.Power",
                narrow.Chart.Left + narrow.Chart.Width / 2);
        }
        cfg.FloatBarSingleRow = false;
        var labelled = new IslandLayout(cfg, 2560, 120);
        using (var renderer = new IslandRenderer(cfg, labelled, history))
        {
            renderer.Apply(frame, 0);
            Capture("labelled", labelled, renderer, 1, 0);
        }
        cfg.FloatBarSingleRow = true;
        foreach (var item in cfg.MonitorItems) item.VisibleInPanel = true;
        var overflow = new IslandLayout(cfg, 1024, 120);
        using var all = new IslandRenderer(cfg, overflow, history);
        for (int page = 0; page < overflow.Pages.Length; page++)
        {
            all.Apply(frame, page);
            Capture($"page-{page}", overflow, all, 1, 0, page);
        }
        cfg.HideAtEdge = false;
        var floating = new IslandLayout(cfg, 1024, 96);
        using var line = new IslandRenderer(cfg, floating, history);
        Capture("floating-grip", floating, line, 0, 0);

        void Capture(string name, IslandLayout layout, IslandRenderer renderer, float progress, float detail,
            int page = 0, string key = "CPU.Load", int? cursorX = null)
        {
            using var bitmap = new Bitmap(layout.Width, layout.Height + (detail > 0 ? layout.DetailHeight : 0),
                PixelFormat.Format32bppPArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                IslandHit hover = cursorX.HasValue ? new(IslandAction.Detail, ChartX: cursorX) : default;
                renderer.Draw(graphics, progress, detail, page, hover, detail > 0 ? key : null);
                if (progress == 1 && detail == 0 && page == 0) CheckReadingFonts(graphics, renderer);
            }
            Check(bitmap.GetPixel(0, 0).A == 0, "Window corner passes through");
            var box = renderer.Bounds(progress, detail);
            Check(bitmap.GetPixel(box.Width / 2 + box.Left, box.Height / 2 + box.Top).A >= (progress > 0 ? 230 : 190), "Visible surface");
            bitmap.Save(Path.Combine(dir, name + ".png"), ImageFormat.Png);
        }
    }

    private static void CheckTrendCursor(string dir, SampleFrame frame)
    {
        var cfg = new Settings
        {
            ExpandedFontSize = 12,
            MonitorItems = [new() { Key = "CPU.Load" }, new() { Key = "GPU.Load" },
                new() { Key = "MEM.Percent" }, new() { Key = "NET.Down" }, new() { Key = "CPU.Temp" }]
        };
        var history = new MetricHistory();
        for (int second = 0; second <= 60; second++)
        {
            float load = second switch { 8 => 48, 25 => 88, 40 => 24.5f, 48 => 72, _ => 12 };
            history.Push(second * 1000, load, 1000);
        }
        var layout = new IslandLayout(cfg, 1920, 96);
        using var renderer = new IslandRenderer(cfg, layout, new() { ["CPU.Load"] = history });
        renderer.Apply(frame, 0);
        var chart = layout.Chart;
        using var bitmap = new Bitmap(layout.Width, layout.Height + layout.DetailHeight, PixelFormat.Format32bppPArgb);
        void Draw(int? x)
        {
            using var g = Graphics.FromImage(bitmap);
            renderer.Draw(g, 1, 1, 0, new(IslandAction.Detail, ChartX: x), "CPU.Load");
        }
        int column = chart.Left + (int)Math.Round(chart.Width * 2d / 3);
        int level = chart.Bottom - (int)Math.Round(chart.Height * 0.245);
        int mid = chart.Left + chart.Width / 2;
        bool HasReadout() => Enumerable.Range(chart.Bottom + 4, layout.DetailRowHeight - 6)
            .Any(y => Enumerable.Range(mid - 20, 40).Any(x => bitmap.GetPixel(x, y).G > 145));
        Draw(null);
        Check(!HasReadout() && renderer.PlotArea.Contains(chart.Right, chart.Bottom),
            "Idle plot includes the latest point but no hover reading");
        int background = bitmap.GetPixel(column, chart.Top + 3).G;
        Draw(column);
        Check(bitmap.GetPixel(column, chart.Top + 3).G > background + 25 &&
            bitmap.GetPixel(column, level - 1).G > 190 && HasReadout(),
            "Marker, highlighted observation and time/value label follow the same sample");
        bitmap.Save(Path.Combine(dir, "trend-hover.png"), ImageFormat.Png);
        Draw(chart.Left);
        Check(bitmap.GetPixel(chart.Left, chart.Top + 3).G > background + 25 &&
            bitmap.GetPixel(column, chart.Top + 3).G == background, "Moving the cursor clears its previous column");
        Draw(null);
        Check(!HasReadout() && bitmap.GetPixel(chart.Left, chart.Top + 3).G == background,
            "Leaving the graph removes the marker and center label");
        using var empty = new IslandRenderer(cfg, layout, new());
        empty.Apply(frame, 0);
        using var graphics = Graphics.FromImage(bitmap);
        empty.Draw(graphics, 1, 1, 0, new(IslandAction.Detail, ChartX: mid), "CPU.Load");
        Check(empty.PlotArea.IsEmpty, "Missing data never exposes a stale graph target");
    }

    private static void CheckSmallText()
    {
        using var mask = new IslandTextMask();
        using var bitmap = new Bitmap(200, 32, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bitmap);
        using var format = StringFormat.GenericTypographic;
        using var font = new Font("Segoe UI Semibold", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        var area = new Rectangle(4, 4, 80, 24);
        mask.Draw(g, "99.9 %", font, Color.Red, area, format);
        g.Clear(Color.Transparent);
        mask.Draw(g, "RPM", font, Color.White, area, format);
        bool solid = false, smooth = false, clean = true;
        for (int y = 0; y < bitmap.Height; y++)
        for (int x = 0; x < bitmap.Width; x++)
        {
            var pixel = bitmap.GetPixel(x, y);
            if (pixel.A == 0) continue;
            solid |= pixel.A == 255;
            smooth |= pixel.A is > 0 and < 255;
            clean &= area.Contains(x, y) && pixel.R == pixel.G && pixel.G == pixel.B;
        }
        Check(solid && smooth, "Small text has solid strokes and antialiased edges");
        Check(clean, "No color fringe or stale glyphs when the text surface is reused");
        g.Clear(Color.Transparent);
        mask.Draw(g, "CPU 使用率", font, Color.White, new Rectangle(0, 0, 200, 32), format);
        g.Clear(Color.Transparent);
        mask.Draw(g, "", font, Color.White, area, format);
        Check(Enumerable.Range(0, area.Width).All(x => bitmap.GetPixel(area.X + x, area.Y + 7).A == 0),
            "Empty text keeps the layered window transparent after resizing");
    }

    private static void CheckReadingFonts(Graphics graphics, IslandRenderer renderer)
    {
        var format = Field<StringFormat>(renderer, "_format");
        var unit = Field<Font>(renderer, "_expandedUnit");
        var label = Field<Font>(renderer, "_expandedLabel");
        var mask = Field<IslandTextMask>(renderer, "_textMask");
        var layout = Field<IslandLayout>(renderer, "_layout");
        Check(label.Size >= unit.Size && label.Size >= layout.Px(11), "Small units do not shrink Chinese labels");
        Check(unit.Name == "Segoe UI" && unit.Style == FontStyle.Regular && unit.Size == layout.TextPx(12),
            "Regular units at three quarters of the primary reading size");
        foreach (var field in new[] { "_number", "_numberSmall" })
        {
            var font = Field<Font>(renderer, field);
            Check(font.Name == "Segoe UI Semibold" && !font.Bold, $"Use the CCLite face at {font.Size}px");
            int Width(string value) => mask.MeasureNumber(graphics, value, font, format);
            Check("123456789".All(digit => Width(new string(digit, 4)) == Width("0000")) &&
                Width("11.1") == Width("88.8") && Width("11.1") < Width("1111"),
                $"Digits keep the unit stationary at {font.Size}px ({font.Name})");
        }
    }

    private static void Preview(string dir, Settings cfg, SampleFrame frame, Dictionary<string, MetricHistory> history)
    {
        var plain = new IslandLayout(cfg, 2560, 120);
        var alternate = cfg.DeepClone();
        alternate.FloatBarSingleRow = false;
        var labelled = new IslandLayout(alternate, 2560, 120);
        using var canvas = new Bitmap(plain.Width + 84, 364, PixelFormat.Format32bppPArgb);
        using var backdrop = Graphics.FromImage(canvas);
        using var tint = new LinearGradientBrush(new Rectangle(Point.Empty, canvas.Size),
            Color.FromArgb(232, 240, 248), Color.FromArgb(209, 219, 237), 24f);
        backdrop.FillRectangle(tint, 0, 0, canvas.Width, canvas.Height);
        Draw(plain, cfg, 0, 0, 0);
        Draw(plain, cfg, 28, 1, 0);
        Draw(labelled, alternate, 128, 1, 1);
        canvas.Save(Path.Combine(dir, "island.png"), ImageFormat.Png);

        void Draw(IslandLayout layout, Settings draft, int y, int open, int details)
        {
            using var renderer = new IslandRenderer(draft, layout, history);
            renderer.Apply(frame, 0);
            using var surface = new Bitmap(layout.Width, layout.Height + details * layout.DetailHeight,
                PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(surface))
                renderer.Draw(g, open, details, 0, default, details > 0 ? "CPU.Load" : null);
            backdrop.DrawImageUnscaled(surface, (canvas.Width - surface.Width) / 2, y);
        }
    }
}
