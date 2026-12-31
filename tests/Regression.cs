using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;
using LiteMonitor.src.UI;

namespace LiteMonitor.Tests;

internal static partial class Program
{
    private static void Regression()
    {
        Check(PerformanceCounterManager.BusyPercent(175, 250) == 30, "CPU busy fraction");
        Check(PerformanceCounterManager.BusyPercent(100, 100) == 0 && PerformanceCounterManager.BusyPercent(0, 100) == 100,
            "Idle and busy CPU boundaries");
        Check(PerformanceCounterManager.BusyPercent(110, 100) == null && PerformanceCounterManager.BusyPercent(0, 0) == null,
            "Counter reset is unavailable");
        StorageTests();
        LayoutTests();
        var cfg = new Settings();
        cfg.Normalize();
        Check(cfg.RefreshMs == 100 && cfg.FloatBarSingleRow && !cfg.FloatBarPinned, "Default capsule");
        Check(cfg.HideAtEdge, "An unpinned capsule hides at the edge by default");
        Check(cfg.ExpandedFontSize == 16, "Default expanded text size");
        var invalidSize = new Settings { ExpandedFontSize = -1 };
        invalidSize.Normalize();
        Check(invalidSize.ExpandedFontSize == 12, "Clamp small font");
        invalidSize.ExpandedFontSize = int.MaxValue;
        invalidSize.Normalize();
        Check(invalidSize.ExpandedFontSize == 32, "Clamp large font");
        Check(cfg.MonitorItems.Count(k => k.VisibleInPanel) == 12, "Default twelve");
        Check(MetricLabelResolver.Items.Select(i => i.Key).Distinct().Count() == 27, "Unique catalog");
        PowerTests();
        Check(!SensorMap.CpuTemperature("Core #4 Distance to TjMax") && SensorMap.CpuTemperature("CPU Package"), "CPU temperature type");
        Check(!DiskManager.IsReading("Critical Temperature") && DiskManager.IsReading("Temperature #2"), "Reject SMART limits");
        Check(MetricUtils.FormatReading("BAT.Power", -40, cfg) == ("-40", "W"), "Battery discharge sign");
        Check(MetricUtils.FormatReading("BAT.Voltage", 16, cfg).Unit == "V", "Battery voltage");
        Check(MetricUtils.FormatReading("DISK.Read", 2 * 1048576, cfg).Unit == "MB/s", "Disk units");
        Check(MetricUtils.FormatReading("DATA.DayDown", 3 * 1073741824f, cfg).Unit == "GB", "Traffic units");
        Check(MetricUtils.GetState("NET.Up", 1048576, cfg) == MetricUtils.STATE_WARN, "Network warn boundary");
        Check(MetricUtils.GetState("NET.Up", 2097152, cfg) == MetricUtils.STATE_CRIT, "Network critical boundary");
        Check(MetricUtils.GetState("BAT.Percent", 20, cfg) == MetricUtils.STATE_CRIT &&
              MetricUtils.GetState("BAT.Percent", 65, cfg) == MetricUtils.STATE_SAFE, "Inverted battery limits");
        Check(MetricUtils.FormatReading("FAN.1", 0, cfg) == ("0", "RPM") &&
              MetricUtils.FormatReading("FAN.1", null, cfg) == ("—", ""), "Stopped vs disconnected");
        Check(MetricUtils.FormatReading("MEM.Load", 50, cfg, total: 32) == (16f.ToString("0.0"), "GB"), "RAM capacity");
        Check(MetricUtils.FormatReading("GPU.VRAM", 50, cfg, total: 8) == (4f.ToString("0.00"), "GB"), "VRAM capacity");
        cfg.MemoryDisplayMode = 0;
        Check(MetricUtils.FormatReading("GPU.VRAM", 50, cfg, total: 8) == ("50", "%"), "VRAM percentage");
        Check(MetricUtils.FormatReading("MEM.Load", 50, cfg, total: 32).Unit == "GB" &&
            MetricUtils.FormatReading("MEM.Percent", 50, cfg) == (50f.ToString("0.0"), "%"), "Independent RAM capacity and percent");
        Check(MetricUtils.GetState("MEM.Percent", 91, cfg) == MetricUtils.STATE_CRIT, "RAM percent threshold");
        var legacyRam = new Settings { MemoryDisplayMode = 0,
            MonitorItems = [new() { Key = "MEM.Load", UserLabel = "RAM" }] };
        legacyRam.Normalize();
        legacyRam.Normalize();
        Check(legacyRam.MonitorItems.First() is { Key: "MEM.Percent", UserLabel: "RAM", VisibleInPanel: true } &&
            !legacyRam.MonitorItems.Single(i => i.Key == "MEM.Load").VisibleInPanel,
            "Legacy RAM percentage choice survives migration and normalization");
        var ramOnly = new SamplingPlan(new Settings {
            MonitorItems = [new() { Key = "MEM.Percent" }] }, false);
        Check(!ramOnly.Sensors && ramOnly.Keys is ["MEM.Percent"], "RAM percentage needs no hardware sweep");

        var cpu = new SamplingPlan(new Settings { MonitorItems = [new() { Key = "CPU.Load" }] }, false);
        Check(!cpu.Network && cpu.Keys is ["CPU.Load"], "No hidden network readings when only CPU is selected");
        var traffic = new Settings { MonitorItems = [new() { Key = "DATA.DayDown" }] };
        var netPlan = new SamplingPlan(traffic, false);
        Check(netPlan.Network && !netPlan.Sensors && netPlan.Keys is ["DATA.DayDown"], "Traffic-only plan");
        traffic.MonitorItems.Add(new() { Key = "NET.Up" });
        var withSpeed = new SamplingPlan(traffic, false);
        Check(!withSpeed.Has("NET.Down") && withSpeed.Has("NET.Up") && !netPlan.EquivalentTo(withSpeed), "Explicit network items only");
        traffic.FloatBarScale = 120;
        Check(withSpeed.EquivalentTo(new SamplingPlan(traffic, false)), "Visual change keeps samplers");
        traffic.PreferredNetwork = "Test";
        Check(!withSpeed.EquivalentTo(new SamplingPlan(traffic, false)), "Device change rebinds");
        var motion = new IslandMotion();
        motion.Set(true, 0, true, 220);
        motion.Advance(70);
        float before = motion.Value;
        motion.Set(false, 70, true, 175);
        Check(before is > 0 and < 1 && motion.Value == before, "Animation reverses without jumps");
        motion.Advance(500);
        Check(!motion.Moving && motion.Value == 0, "Animation settles");
        motion.Set(true, 501, false, 0);
        Check(motion.Value == 1, "Disabled animation is immediate");

        var history = new MetricHistory();
        Check(history.Nearest(0, 1) == null, "Empty chart has no selection");
        history.Push(0, null);
        Check(history.Summary() == null, "No data is not zero");
        for (int i = 1; i <= 900; i++) history.Push(i * 100, i);
        Check(history.Count == 601 && history[0].Time == 30000 && history[600].Time == 90000, "60 second time window");
        Check(history.Summary() == (300f, 900f, 599.5f), "Time-weighted left-held readings over a bounded minute");
        Check(history.Nearest(30000, 0)?.Value == 300 && history.Nearest(90000, 0)?.Value == 900 &&
            history.Nearest(60047, 0)?.Value == 600 && history.Nearest(60052, 0)?.Value == 601,
            "Cursor finds the nearest timestamp after the history ring wraps");
        history.Push(151000, float.NaN);
        history.Push(151100, 9);
        Check(history.Summary() == (9f, 9f, 9f), "Ignore gaps after resume");
        Check(history.Nearest(151000, 1) == null && history.Nearest(151100, 0)?.Value == 9 &&
            history.Nearest(150800, 5) == null, "No cursor reading on a missing sample or before startup");
        var irregular = new MetricHistory();
        irregular.Push(0, 0, 100);
        irregular.Push(100, 1, 100);
        irregular.Push(900, 2, 1000);
        irregular.Push(10000, 3, 1000);
        Check(irregular.Nearest(325, 1)?.Value == 1 && irregular.Nearest(700, 1)?.Value == 2 &&
            irregular.Nearest(5000, 10) == null && irregular.Nearest(9995, 10)?.Value == 3,
            "Variable cadence uses time, and only real samples are selectable next to gaps");
        irregular.Push(10000, 4, 1000);
        Check(irregular.Nearest(10000, 0)?.Value == 4, "Latest observation wins at identical timestamps");
    }

    private static void PowerTests()
    {
        Check(PerformanceCounterManager.Watts(45230) == 45.23f && PerformanceCounterManager.Watts(0) == null &&
            PerformanceCounterManager.Watts(float.NaN) == null && PerformanceCounterManager.Watts(float.PositiveInfinity) == null,
            "Reject empty meters and convert milliwatts once");
        Check(PowerReading.Select(80, -70, 60, 30, 10) == new PowerReading(80, PowerSource.Meter), "Meter wins without double counting");
        Check(PowerReading.Select(0, -70, 60, 30, 10) == new PowerReading(70, PowerSource.Battery), "Discharging battery");
        Check(PowerReading.Select(null, 20, 60, 30, 10) == new PowerReading(60, PowerSource.Platform), "Charging is not consumption");
        var estimate = PowerReading.Select(0, 0, 0, 30, 10);
        Check(estimate is { Watts: 40, Estimated: true } && MetricUtils.FormatReading("SYS.Power", estimate.Watts, new(),
            estimate.Estimated) == ("≈40", "W"), "CPU plus discrete GPU is explicitly approximate");
        Check(PowerReading.Select(null, 20, null, 30, null) == default &&
            PowerReading.Select(null, 0, null, float.NaN, 10) == default &&
            PowerReading.Select(0, float.NegativeInfinity, 0, null, 0) == default, "No fabricated total from incomplete data");
        Check(!HardwareRules.IsDiscreteGpu(LibreHardwareMonitor.Hardware.HardwareType.GpuIntel, "Intel(R) Graphics") &&
            !HardwareRules.IsDiscreteGpu(LibreHardwareMonitor.Hardware.HardwareType.GpuAmd, "AMD Radeon 780M Graphics") &&
            HardwareRules.IsDiscreteGpu(LibreHardwareMonitor.Hardware.HardwareType.GpuNvidia, "NVIDIA GeForce RTX"),
            "Do not add integrated graphics power to CPU package");
        var total = new SamplingPlan(new Settings {
            MonitorItems = [new() { Key = "SYS.Power" }] }, false);
        Check(total.Keys is ["SYS.Power"] && total.Gpu && total.Sensors &&
            new[] { "CPU.Power", "GPU.Power", "BAT.Power", "CPU.Platform" }.All(total.SensorKeys.Contains),
            "Hidden power dependencies stay out of display keys");
    }

    private static void LayoutTests()
    {
        var cfg = new Settings();
        cfg.Normalize();
        foreach (var item in cfg.MonitorItems) item.VisibleInPanel = true;
        foreach (int width in new[] { 320, 640, 768, 1024, 1366, 1920, 2560, 3840, 5120 })
        foreach (int dpi in new[] { 96, 120, 144, 168, 192, 240 })
        foreach (int scale in new[] { 80, 100, 125, 180 })
        foreach (bool single in new[] { true, false })
        foreach (int font in new[] { 12, 16, 20, 24, 32 })
        {
            cfg.FloatBarScale = scale;
            cfg.FloatBarSingleRow = single;
            cfg.ExpandedFontSize = font;
            var layout = new IslandLayout(cfg, width, dpi);
            Check(layout.TextScale is >= 0.75f and <= 2f &&
                layout.TextPx(16) <= layout.BarHeight - layout.Px(10), "Expanded type fits the bar");
            Check(layout.Width <= width && layout.Grip.Left >= layout.Bar.Left &&
                layout.Grip.Right <= layout.Bar.Right, $"Bounds {width} at {dpi}/{scale}");
            Check(layout.Grip.Top == 0 && layout.Grip.Bottom <= layout.BarTop &&
                layout.Grip.Contains(new Point(layout.Width / 2, 0)), $"Edge geometry {width} at {dpi}/{scale}");
            Check(layout.Hit(Center(layout.Grip), 0, false, false).Action == IslandAction.Body &&
                layout.Hit(Center(layout.Bar), 0, false, false) == default, "Only the visible grip responds while hidden");
            Check(layout.Pages.SelectMany(p => p).Select(c => c.Key).SequenceEqual(cfg.MonitorItems.Select(i => i.Key)),
                "All metrics paginated exactly once");
            int startTools = layout.Tools.Values.Min(t => t.Left);
            Check(layout.Pages.All(page => page.Length > 0 && page[0].Bounds.Left >= layout.Bar.Left &&
                page[^1].Bounds.Right <= startTools), $"No button overlap {width} at {dpi}/{scale}");
            Check(layout.Tools.All(t => layout.Bar.Contains(t.Value) && layout.Hit(Center(t.Value), 0, true, false).Action == t.Key),
                "Button hit regions");
            Check(layout.Pages.Select((page, i) => page.All(cell =>
                layout.Hit(Center(cell.Bounds), i, true, false) == new IslandHit(IslandAction.Metric, cell.Key))).All(x => x),
                "Metric hit regions");
        }
        var fonts = new Settings();
        fonts.Normalize();
        var basic = new IslandLayout(fonts, 2560, 96);
        foreach (int size in Enumerable.Range(12, 21))
        {
            fonts.ExpandedFontSize = size;
            var layout = new IslandLayout(fonts, 2560, 96);
            Check(layout.TextPx(16) == size && layout.Grip.Size == basic.Grip.Size &&
                layout.Tools[IslandAction.Pin].Size == basic.Tools[IslandAction.Pin].Size,
                "Independent expanded text, grip and toolbar");
        }
        var negative = new Rectangle(-1920, -360, 1920, 1080);
        cfg.FloatBarPosition = "custom";
        cfg.FloatBarCustomX = -1500;
        Check(IslandLayout.Position(cfg, negative, 1000, 10) == new Point(-1500, -360), "Negative monitor coordinates");
        cfg.FloatBarCustomX = 3000;
        Check(IslandLayout.Position(cfg, negative, 1000, 10).X == -1000, "Unplugged monitor clamping");
        cfg.FloatBarPosition = "top_right";
        Check(IslandLayout.Position(cfg, negative, 1000, 10).X == -1010, "Right docking");
        var aligned = new IslandLayout(cfg, negative.Width, 96);
        var atRight = aligned.Arrange(cfg, negative);
        Check(aligned.Grip.Right == aligned.Bar.Right && atRight.Y == negative.Top, "Grip aligns with right edge");
        cfg.FloatBarPosition = "top_left";
        aligned.Arrange(cfg, negative);
        Check(aligned.Grip.Left == aligned.Bar.Left, "Grip aligns with left edge");
        cfg.FloatBarPosition = "custom";
        cfg.FloatBarAnchorX = -340;
        foreach (int scale in new[] { 80, 100, 125, 180 })
        {
            cfg.FloatBarScale = scale;
            var custom = new IslandLayout(cfg, negative.Width, 96);
            var origin = custom.Arrange(cfg, negative);
            Check(Math.Abs(origin.X + Center(custom.Grip).X + 340) <= 1 &&
                custom.Grip.Left >= custom.Bar.Left && custom.Grip.Right <= custom.Bar.Right,
                "Fixed wake point when expanded bar is clamped");
        }
        static Point Center(Rectangle rect) => new(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now = new(2025, 12, 31, 23, 59, 50, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static void StorageTests()
    {
        var dir = Directory.CreateTempSubdirectory("LiteMonitorTests-");
        try
        {
            string path = Path.Combine(dir.FullName, "settings.json");
            var storage = new PortableJson<Settings>(path);
            File.WriteAllText(path, """
            {
                "FloatBarAutoHide": false, "FloatBarPosition":"TOP_LEFT", "RefreshMs": 99,
                "MonitorItems":[null, {"Key":"gpu.load", "SortIndex":7}, {"Key":"GPU.Load", "SortIndex":8},
                                {"Key":" CPU.Temp ", "UserLabel":"核心温度","SortIndex":2}, {"Key":"legacy.invalid"}],
                "FloatBarMinimal":false, "CompactLeft": "NET.Down", "CompactRight":"NET.Up", "Thresholds":{"Load":null},
                "PreferredGpu":null, "ColorSafe":"invalid", "UnrecognizedLegacyOption":true
            }
            """);
            var cfg = storage.Load()!;
            cfg.Normalize();
            Check(cfg.FloatBarPinned && cfg.FloatBarPosition == "top_left" && cfg.RefreshMs == 100, "Migrate legacy pin and position");
            Check(cfg.MonitorItems.Count == MetricLabelResolver.Items.Length && cfg.MonitorItems[0].Key == "CPU.Temp" &&
                cfg.MonitorItems[0].UserLabel == "核心温度" && cfg.MonitorItems[1].Key == "GPU.Load" &&
                cfg.MonitorItems.Count(x => x.VisibleInPanel) == 2, "Preserve valid selections, labels and order");
            Check(cfg.PreferredGpu == "" && cfg.Thresholds.Load.Crit == 85, "Malformed settings");
            Check(Settings.ToHex(Settings.ParseColor(cfg.ColorSafe, Settings.DefaultColorSafe)) == Settings.DefaultColorSafe, "Invalid color");
            Check(!new SamplingPlan(cfg, false).Network, "Legacy dual readings cannot reactivate network sampling");
            Check(storage.Save(cfg), "Save normalized settings");
            var saved = File.ReadAllText(path);
            Check(new[] { "FloatBarAutoHide", "FloatBarMinimal", "CompactLeft", "CompactRight", "UnrecognizedLegacyOption" }
                .All(name => !saved.Contains(name)), "Remove obsolete settings");
            cfg.RefreshMs = 500;
            Check(storage.Save(cfg) && storage.Load()!.RefreshMs == 500, "Config round trip");
            File.WriteAllText(path, "{");
            Check(storage.Load()!.RefreshMs == 100 && storage.Save(cfg), "Broken primary recovered");
            Check(!File.Exists(path + ".tmp") && new PortableJson<Settings>(path + ".bak").Load()!.RefreshMs == 100,
                "Do not back up corrupt data");
            var clock = new ManualTime();
            string file = Path.Combine(dir.FullName, "TrafficHistory.json");
            var log = new TrafficLogger(file, clock);
            log.Load();
            log.AddTraffic(0, 0);
            log.AddTraffic(-1, 300);
            log.Save();
            Check(!File.Exists(file), "Idle and invalid deltas do not write");
            log.AddTraffic(1, 2);
            log.Save();
            clock.Now = clock.Now.AddSeconds(11);
            Check(log.GetTodayStats() == (0, 0), "Midnight resets today's totals");
            log.AddTraffic(3, 4);
            log.Save();
            log.Load();
            Check(log.GetTodayStats() == (3, 4), "Saved byte counts");
            File.WriteAllText(file, "bad json");
            log.Load();
            clock.Now = clock.Now.AddMinutes(-1);
            Check(log.GetTodayStats() == (1, 2), "Traffic fallback to backup");
        }
        finally
        {
            foreach (var file in dir.EnumerateFiles()) file.Delete();
            dir.Delete();
        }
    }
}
