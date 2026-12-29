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
        Settings.DetectedRamTotalGB = 32;
        Settings.DetectedGpuVramTotalGB = 8;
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
            new PowerReading(60.3f, PowerSource.Components));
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
            int page = 0, string key = "CPU.Load")
        {
            using var bitmap = new Bitmap(layout.Width, layout.Height + (detail > 0 ? layout.DetailHeight : 0),
                PixelFormat.Format32bppPArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                renderer.Draw(graphics, progress, detail, page, default, detail > 0 ? key : null);
                if (progress == 1 && detail == 0 && page == 0) CheckReadingFonts(graphics, renderer);
            }
            Check(bitmap.GetPixel(0, 0).A == 0, "Window corner passes through");
            var box = renderer.Bounds(progress, detail);
            Check(bitmap.GetPixel(box.Width / 2 + box.Left, box.Height / 2 + box.Top).A >= (progress > 0 ? 230 : 190), "Visible surface");
            bitmap.Save(Path.Combine(dir, name + ".png"), ImageFormat.Png);
        }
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
        Check(label.Size == unit.Size, "Chinese labels follow the unit size in the bar and trend view");
        Check(unit.Name == "Segoe UI Semibold" && unit.Size < Field<Font>(renderer, "_number").Size,
            "Compact semibold units on the island");
        foreach (var field in new[] { "_number", "_numberSmall" })
        {
            var font = Field<Font>(renderer, field);
            Check(font.Bold, $"Keep readings bold at {font.Size}px");
            float Width(char digit) => graphics.MeasureString(digit.ToString(), font, PointF.Empty, format).Width;
            float zero = Width('0');
            Check("123456789".All(digit => Math.Abs(Width(digit) - zero) < 0.01f),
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
