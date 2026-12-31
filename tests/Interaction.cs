using System.Diagnostics;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;
using LiteMonitor.src.UI;

namespace LiteMonitor.Tests;

internal static partial class Program
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, Private)!.GetValue(target)!;
    private static object? Invoke(object target, string name, params object[] arguments) =>
        target.GetType().GetMethod(name, Private)!.Invoke(target, arguments);

    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr handles, uint timeout, uint mask, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);

    private static void Pump(int milliseconds, Func<bool>? done = null)
    {
        var watch = Stopwatch.StartNew();
        do
        {
            Application.DoEvents();
            if (done?.Invoke() == true) return;
            MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, 10, 0x04ff, 4);
        } while (watch.ElapsedMilliseconds < milliseconds);
        Application.DoEvents();
    }

    private static void Interaction(string dir)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Directory.CreateDirectory(dir);
        EdgeInteraction();
        TooltipAndQueue();
        var config = Example();
        config.CollapseDelayMs = 5000;
        using var island = new FloatBarForm(config, useShell: false, () => Screen.PrimaryScreen!.WorkingArea.Location);
        _ = island.Handle;
        var layout = Field<IslandLayout>(island, "_layout");
        var opening = Field<IslandMotion>(island, "_opening");
        var detail = Field<IslandMotion>(island, "_details");
        Check(!opening.Moving && opening.Value == 0, "Startup skips all numeric readings");
        Check(island.Size == new Size(layout.Width, layout.Grip.Bottom), "Layered surface size");
        var area = Screen.PrimaryScreen!.WorkingArea;
        Check(island.Left == area.Left + (area.Width - island.Width) / 2, "Island centered");

        void Click(Rectangle rect)
        {
            var args = new MouseEventArgs(MouseButtons.Left, 1, rect.Left + rect.Width / 2, rect.Top + rect.Height / 2, 0);
            Invoke(island, "OnMouseDown", args);
            Invoke(island, "OnMouseUp", args);
        }

        var buffer = Field<LayeredBuffer>(island, "_buffer");
        Check(buffer.Present(island.Handle, island.Bounds, Field<Action<Graphics>>(island, "_draw")), "UpdateLayeredWindow");
        Click(layout.Grip);
        Pump(1000, () => !opening.Moving);
        Check(opening.Value == 1, "Click to expand");
        Click(layout.Pages[0][1].Bounds);
        Pump(1000, () => !detail.Moving);
        Check(detail.Value == 1 && island.Height == layout.Height + layout.DetailHeight, "Metric opens history");
        Invoke(island, "AdjustFont", 30);
        layout = Field<IslandLayout>(island, "_layout");
        Check(config.ExpandedFontSize == 32 && Field<string>(island, "_detailKey") == "CPU.Load" &&
            detail.Value == 1 && island.Height == layout.Height + layout.DetailHeight, "Font increase keeps selected trend visible");
        Invoke(island, "AdjustFont", -30);
        Check(config.ExpandedFontSize == 12, "Shortcut lower bound");
        Invoke(island, "AdjustFont", 4);
        Pump(550);
        layout = Field<IslandLayout>(island, "_layout");
        Check(config.ExpandedFontSize == 16 && SettingsHelper.Load().ExpandedFontSize == 16, "Coalesced wheel settings saved");
        Click(new Rectangle(10, layout.Height, layout.Width - 20, layout.DetailHeight));
        Pump(1000, () => !detail.Moving);
        Check(detail.Value == 0 && island.Height == layout.Height, "Click to close history");
        Click(layout.Tools[IslandAction.Pin]);
        island.Collapse();
        Check(config.FloatBarPinned && opening.Value == 1, "Pinned island resists auto collapse");
        Click(layout.Tools[IslandAction.Collapse]);
        Pump(1000, () => !opening.Moving);
        Check(!config.FloatBarPinned && opening.Value == 0, "Manual close also unpins");

        var dragOrigin = new MouseEventArgs(MouseButtons.Left, 1, layout.Width / 2, layout.Grip.Top + 1, 0);
        Invoke(island, "OnMouseDown", dragOrigin);
        typeof(FloatBarForm).GetField("_dragging", Private)!.SetValue(island, true);
        Invoke(island, "MoveWithPointer", new Point(area.Left + 2, area.Top + 2));
        Invoke(island, "OnMouseUp", dragOrigin);
        Check(island.Left >= area.Left && island.Top == area.Top && island.Right <= area.Right, "Drag stays in work area");
        Check(config.FloatBarPosition == "top_left" || area.Width - island.Width <= layout.Px(48), "Snap to edge");
        Check(SettingsHelper.Retry().GetAwaiter().GetResult() && SettingsHelper.Load().FloatBarPosition == config.FloatBarPosition, "Docking saved to disk");
        config.FloatBarPosition = "top_center";
        island.ApplySettingsChange();
        Check(island.Left == area.Left + (area.Width - island.Width) / 2, "Reset to center");

        using var process = Process.GetCurrentProcess();
        uint before = GetGuiResources(process.Handle, 0);
        for (int i = 0; i < 8; i++)
        {
            island.Expand();
            Pump(45);
            island.Collapse();
            Pump(30);
        }
        island.Collapse();
        Pump(400, () => !opening.Moving);
        Check(opening.Value == 0 && !opening.Moving, "Repeated animation reversals finish");
        uint after = GetGuiResources(process.Handle, 0);
        Console.WriteLine($"GDI handles around repeated animations: {before} to {after}");
        Check(after <= before + 8, "No accumulation of GDI handles");

        var ticks = new List<long>();
        using (var timing = new CompositionClock(island, () => ticks.Add(Stopwatch.GetTimestamp())))
        {
            timing.Start();
            Pump(1300);
            timing.Stop();
            int stopped = ticks.Count;
            Pump(80);
            Check(ticks.Count == stopped && stopped > 10, "Compositor starts/stops without backlog");
        }
        Stats("Compositor", ticks.Zip(ticks.Skip(1), (a,b) => Stopwatch.GetElapsedTime(a,b).TotalMilliseconds));
        Console.WriteLine($"Compositor {ticks.Count} ticks in 1.3s, display DPI {island.DeviceDpi}");

        var monitor = Field<HardwareMonitor>(island, "_monitor");
        monitor.Configure(config, inspectAll: true);
        SampleFrame? Last() => Field<SampleFrame?>(island, "_sample");
        Pump(20000, () => Last() is { Plan.InspectAll: true, Sensors.Ready: true } full &&
            full.Values["CPU.Load"].HasValue && full.Values["NET.Down"].HasValue && full.Values["GPU.Load"].HasValue);
        var frame = Last()!;
        Check(frame is { Sensors.Ready: true, Plan.InspectAll: true }, "Full sensor scan");
        Console.WriteLine($"Live survey {frame.Values.Count(x => x.Value.HasValue)}/{frame.Values.Count}  {frame.Sensors.Error}");
        var history = Field<Dictionary<string, MetricHistory>>(island, "_history");
        Check(history.ContainsKey("GPU.Load") && history.ContainsKey("NET.Down"), "History for live sources");
        var switched = frame with
        {
            Sensors = frame.Sensors with { Gpu = "Test GPU", GpuId = "gpu:2" }, Network = "Test interface",
            Origins = new(frame.Origins)
            {
                ["GPU.Load"] = new(new(ReadingSource.Sensor, "gpu:2"), frame.CapturedAt),
                ["NET.Down"] = new(new(ReadingSource.Network, "test:2"), frame.CapturedAt)
            }
        };
        Invoke(island, "CheckSources", switched);
        Check(!history.ContainsKey("GPU.Load") && !history.ContainsKey("NET.Down") && history.ContainsKey("CPU.Load"),
            "Switch clears only affected history");
        Invoke(island, "CheckSources", frame);
        using var settings = new SettingsForm(config)
        {
            Opacity = 0, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            Location = new Point(area.Left - 5000, area.Top)
        };
        settings.Show();
        Pump(300);
        settings.UpdateReadings(frame with { Timestamp = frame.Timestamp - 1200 });
        Invoke(settings, "RefreshMetricRows");
        Check(!Field<Button>(settings, "_available").Enabled, "Unavailable until the hardware survey has warmed up");
        settings.UpdateReadings(frame);
        var pages = Field<Panel[]>(settings, "_pages");
        var grid = Field<DataGridView>(settings, "_grid");
        var nav = Field<Button[]>(settings, "_navigation");
        for (int i = 0; i < nav.Length; i++)
        {
            nav[i].PerformClick();
            Pump(60);
            Check(pages[i].Visible && pages.Count(p => p.Visible) == 1, $"Page {i}");
            CaptureForm(settings, Path.Combine(dir, $"settings-{i}.png"));
        }
        nav[1].PerformClick();
        Pump(30);
        Check(grid.RowCount == MetricLabelResolver.Items.Length && grid.Rows[0].Cells[2].Value?.ToString() != "—", "Live metric values");
        grid.CurrentCell = grid.Rows[0].Cells[1];
        var first = grid.Rows[0].Tag;
        Invoke(settings, "MoveMetric", 1);
        Check(grid.Rows[1].Tag == first && grid.CurrentRow?.Index == 1, "Move metric");
        Invoke(settings, "MoveMetric", -1);
        Check(grid.Rows[0].Tag == first, "Restore order");
        settings.UpdateReadings(frame with
        {
            Timestamp = frame.Timestamp + 500, Values = new(frame.Values) { ["GPU.Load"] = null }
        });
        Field<Button>(settings, "_available").PerformClick();
        var draft = (List<MonitorItemConfig>)Invoke(settings, "DraftItems")!;
        Check(draft.Count(k => k.VisibleInPanel) == frame.Values.Count(p => p.Value.HasValue), "Select available only");
        Check(draft.Single(i => i.Key == "GPU.Load").VisibleInPanel, "Brief missing field keeps recent availability");
        Check(config.MonitorItems.Count(x => x.VisibleInPanel) == ExampleKeys.Length, "Unsaved draft is isolated");
        nav[0].PerformClick();
        var preview = Field<IslandLayout>(settings, "_previewLayout");
        var target = config.DeepClone();
        target.MonitorItems = draft;
        var expected = new IslandLayout(target, area.Width, island.DeviceDpi, area.Height);
        Check(preview.Pages.Length == expected.Pages.Length && preview.Width == expected.Width,
            "Preview uses target work area before scaling to the settings panel");
        var dock = Field<ComboBox>(settings, "_position");
        dock.SelectedIndex = 2;
        settings.SyncPosition();
        Check(dock.SelectedIndex == 2, "Live dock sync cannot overwrite an unsaved choice");
        dock.SelectedIndex = 0;
        var size = Field<NumericUpDown>(settings, "_fontSize");
        size.Focus();
        size.Value = 24;
        Pump(80);
        Check(Field<IslandLayout>(settings, "_previewLayout").TextPx(16) == 24 && config.ExpandedFontSize == 16,
            "Preview font is independent of live settings");
        CaptureForm(settings, Path.Combine(dir, "settings-font.png"));
        Field<ComboBox>(settings, "_style").SelectedIndex = 1;
        Field<NumericUpDown>(settings, "_scale").Value = 150;
        Field<CheckBox>(settings, "_animate").Checked = false;
        Field<CheckBox>(settings, "_edge").Checked = false;
        Field<CheckBox>(settings, "_pin").Checked = true;
        Check(!Field<CheckBox>(settings, "_edge").Enabled, "Pinning disables edge control without losing preference");
        Field<Button>(settings, "_apply").PerformClick();
        Pump(200);
        var saved = SettingsHelper.Load();
        Check(!saved.FloatBarSingleRow && saved.FloatBarScale == 150, "Settings persisted");
        Check(saved.ExpandedFontSize == 24 && config.ExpandedFontSize == 24, "Expanded type persists");
        Check(!saved.FloatBarAnimations && !saved.HideAtEdge && saved.FloatBarPinned && opening.Value == 1, "Apply without animation");
        layout = Field<IslandLayout>(island, "_layout");
        if (layout.Pages.Length > 1)
        {
            Click(layout.Tools[IslandAction.NextPage]);
            Check(Field<int>(island, "_page") == 1, "Click next page");
            Invoke(island, "OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, 0, 0, 120));
            Check(Field<int>(island, "_page") == 0, "Wheel page back");
        }
        CaptureForm(settings, Path.Combine(dir, "settings-expanded.png"));
        settings.Size = settings.MinimumSize;
        Pump(50);
        var status = Field<Label>(settings, "_status");
        Check(status.Text.Contains("/27") && status.Left > nav[^1].Right && status.Right <= settings.ClientSize.Width, "Status fits header");
        for (int i = 0; i < nav.Length; i++)
        {
            nav[i].PerformClick();
            Pump(50);
            CaptureForm(settings, Path.Combine(dir, $"settings-small-{i}.png"));
            var largest = pages[i].Controls.Cast<Control>().MaxBy(c => c.Right)!;
            Console.WriteLine($"Page {i} client {pages[i].ClientSize} display {pages[i].DisplayRectangle} end {largest.Right} {largest.GetType().Name}");
            Check(!pages[i].HorizontalScroll.Visible, $"Small page {i} uses available width");
        }
        settings.Close();
        Pump(20);
    }

    private static void TooltipAndQueue()
    {
        var cfg = new Settings
        {
            FloatBarAnimations = false, FloatBarPinned = true, TrackDailyTraffic = false,
            MonitorItems = [new() { Key = "CPU.Load" }]
        };
        using var island = new FloatBarForm(cfg, useShell: false, () => Point.Empty);
        _ = island.Handle;
        var monitor = Field<HardwareMonitor>(island, "_monitor");
        Check(monitor.StopAsync().Wait(2000), "Stop live source before controlled UI observations");
        Pump(20);
        var plan = Field<SamplingPlan>(monitor, "_plan");
        var layout = Field<IslandLayout>(island, "_layout");
        var box = layout.Pages[0][0].Bounds;
        var point = new Point(box.Left + box.Width / 2, box.Top + box.Height / 2);
        var tooltip = Field<ToolTip>(island, "_tip");
        var histories = Field<Dictionary<string, MetricHistory>>(island, "_history");
        histories.Clear();
        long time = SamplingClock.Milliseconds;
        void Queue(float value) => Invoke(island, "PostSample", new SampleFrame(plan, time += 100,
            new() { ["CPU.Load"] = value }, SensorStatus.Starting, "", [], 0, 0));
        Queue(10);
        Pump(20);
        Invoke(island, "HoverAt", point, false);
        Check(tooltip.GetToolTip(island)?.Contains("10") == true, "Initial tooltip");
        Queue(90);
        Pump(30);
        Check(tooltip.GetToolTip(island)?.Contains("90") == true, "Stationary pointer sees the latest tooltip");
        Queue(99);
        Queue(15);
        Pump(30);
        Check(histories["CPU.Load"].Summary()?.Max == 99 &&
            Field<SampleFrame>(island, "_sample").Values["CPU.Load"] == 15, "Coalesced repaint keeps intermediate peak");
        Invoke(island, "ToggleDetail", "CPU.Load");
        var renderer = Field<IslandRenderer>(island, "_renderer");
        var chart = layout.Chart;
        Check(renderer.PlotArea.Contains(chart.Left, chart.Top), "Plot is interactive after expanding a metric");
        void Move(int x, int y) => Invoke(island, "OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, x, y, 0));
        int height = chart.Top + chart.Height / 2;
        Move(chart.Left, height);
        Check(Field<IslandHit>(island, "_hover").ChartX == chart.Left && island.Cursor == Cursors.Cross &&
            string.IsNullOrEmpty(tooltip.GetToolTip(island)), "Entering plot shows crosshair without the old metric tooltip");
        Move(chart.Right, height);
        Pump(60);
        Check(Field<IslandHit>(island, "_hover").ChartX == chart.Right,
            "Moving horizontally inside one detail hit updates the cursor");
        Move(chart.Left - 1, height);
        Check(Field<IslandHit>(island, "_hover").ChartX == null && island.Cursor != Cursors.Cross,
            "Statistics area is outside the graph");
        Move(chart.Right, chart.Bottom + 2);
        Check(Field<IslandHit>(island, "_hover").ChartX == chart.Right, "Axis is part of plot hover");
        Invoke(island, "OnMouseLeave", EventArgs.Empty);
        Check(Field<IslandHit>(island, "_hover") == default && island.Cursor == Cursors.Default,
            "Pointer exit clears chart hover even while pinned");
        Move(chart.Right, height);
        Invoke(island, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, chart.Right, height, 0));
        Invoke(island, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, chart.Right - 1, height, 0));
        Check(renderer.PlotArea.IsEmpty && island.Height == layout.Height, "Click still closes a hovered chart");
    }

    // Exercise WM_MOUSELEAVE gaps without moving the user's physical cursor.
    private static void EdgeInteraction()
    {
        var cfg = Example();
        cfg.ExpandDelayMs = 30;
        cfg.CollapseDelayMs = 80;
        var pointer = Screen.PrimaryScreen!.WorkingArea.Location;
        using var form = new FloatBarForm(cfg, useShell: false, () => pointer);
        _ = form.Handle;
        var layout = Field<IslandLayout>(form, "_layout");
        var opening = Field<IslandMotion>(form, "_opening");
        var center = layout.Width / 2;
        var outside = form.PointToScreen(new Point(center, layout.Height + 25));
        void Move(int x, int y)
        {
            pointer = form.PointToScreen(new Point(x, y));
            Invoke(form, "OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, x, y, 0));
        }
        void Leave()
        {
            pointer = outside;
            Invoke(form, "OnMouseLeave", EventArgs.Empty);
        }
        bool Hit(int x, int y) => (bool)Invoke(form, "HitSurface", new Point(x, y))!;
        bool AtRest() => form.Height == layout.Grip.Bottom && opening.Value == 0 && !opening.Moving;
        pointer = outside;
        Console.WriteLine($"Initial window {form.Bounds}, grip {layout.Grip}");
        Check(AtRest() && form.Top == Screen.PrimaryScreen.WorkingArea.Top, "Startup docks immediately without preview");
        Check(Hit(center, 0) && !Hit(center, layout.Grip.Bottom) && !Hit(layout.Grip.Left - 1, 0) &&
            !Hit(center, layout.BarTop + 8), "Hidden island never intercepts title bar clicks");
        Move(center, 0);
        Leave();
        Pump(130);
        Check(AtRest(), "Fast pass over grip cancels reveal");
        Move(layout.Grip.Left - 1, 0);
        Pump(180);
        Check(AtRest(), "Empty edge cannot reveal the island");
        Move(center, 0);
        Pump(900, () => opening.Value == 1);
        Pump(240);
        Check(opening.Value == 1 && form.Height == layout.Height, "Hover at y=0 opens and holds all metrics directly");
        Check(Hit(center, layout.BarTop + 8) && !Hit(0, 0), "Full bar is interactive");
        pointer = form.PointToScreen(new Point(center, layout.BarTop - 1));
        Pump(240);
        Check(opening.Value == 1, "Transparent gap at the grip keeps the bar open");
        cfg.CollapseDelayMs = 250;
        pointer = form.PointToScreen(new Point(layout.Grip.Right + 1, 0));
        Pump(155);
        Check(opening.Target == 1, "Transparent exit respects the configured delay");
        Pump(800, AtRest);
        Check(AtRest(), "Sliding along the top edge hides the island without a mouse leave message");
        cfg.CollapseDelayMs = 80;
        Move(center, 0);
        Pump(900, () => opening.Value == 1);
        Move(center, layout.BarTop + 7);
        Pump(200);
        Check(opening.Value == 1, "Crossing the gap keeps metrics expanded");
        Leave();
        Pump(900, AtRest);
        Check(AtRest(), "Expanded metrics retract directly to the line after leave");
        var click = new MouseEventArgs(MouseButtons.Left, 1, center, 0, 0);
        pointer = form.PointToScreen(new Point(center, 0));
        Invoke(form, "OnMouseDown", click);
        Invoke(form, "OnMouseUp", click);
        Pump(800, () => opening.Value == 1);
        Check(opening.Value == 1, "Clicking the edge goes straight to full metrics");
        cfg.FloatBarAnimations = false;
        cfg.FloatBarPinned = true;
        form.ApplySettingsChange();
        Leave();
        Pump(200);
        Check(opening.Value == 1, "Pinned island stays expanded");
        cfg.FloatBarPinned = false;
        form.ApplySettingsChange();
        Pump(600, AtRest);
        Check(AtRest(), "Unpinning resumes hiding");
        cfg.HideAtEdge = false;
        form.ApplySettingsChange();
        layout = Field<IslandLayout>(form, "_layout");
        Check(AtRest() && layout.Grip.Top > 0 && !Hit(center, 0) && Hit(center, layout.Grip.Top) &&
            !Hit(center, layout.Grip.Bottom), "Turning off edge hiding leaves only a floating line");
        Move(center, layout.Grip.Top);
        Pump(400, () => opening.Value == 1);
        Check(opening.Value == 1, "Floating line also opens all metrics");
        Leave();
        Pump(400, AtRest);
        Check(AtRest(), "Floating line restored");
        cfg.HideAtEdge = true;
        cfg.ExpandDelayMs = cfg.CollapseDelayMs = 0;
        form.ApplySettingsChange();
        layout = Field<IslandLayout>(form, "_layout");
        Check(AtRest(), "Zero delay starts hidden");
        Move(center, 0);
        Check(opening.Value == 1 && form.Height == layout.Height, "Zero delay directly opens full bar");
        Leave();
        Pump(400, AtRest);
        Check(AtRest(), "Zero-delay dismissal");
    }

    private static void Soak()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        var cfg = new Settings { CollapseDelayMs = 5000 };
        using var form = new FloatBarForm(cfg, useShell: false, () => Screen.PrimaryScreen!.WorkingArea.Location);
        _ = form.Handle;
        var sampler = Field<HardwareMonitor>(form, "_monitor");
        SampleFrame? Latest() => Field<SampleFrame?>(form, "_sample");
        Pump(25000, () => Latest()?.Sensors.Ready == true);
        Check(Latest()?.Sensors.Ready == true, "Hardware ready");
        var samples = new List<long>();
        sampler.Sampled += f => { lock (samples) samples.Add(f.Timestamp); };
        using var process = Process.GetCurrentProcess();
        uint baseline = GetGuiResources(process.Handle, 0);
        var watch = Stopwatch.StartNew();
        for (int turn = 0; turn < 12; turn++)
        {
            cfg.FloatBarPinned = turn % 3 != 0;
            cfg.FloatBarScale = new[] { 100, 125, 150, 100 }[turn % 4];
            cfg.FloatBarSingleRow = turn % 2 == 0;
            form.ApplySettingsChange();
            if (!cfg.FloatBarPinned) form.Collapse();
            Pump(400);
            if (turn % 3 == 2) Invoke(form, "ToggleDetail", "CPU.Load");
            Pump(7100);
            if (turn % 4 == 3)
                Console.WriteLine($"Retained managed heap {GC.GetTotalMemory(true) / 1048576d:F2} MiB");
            process.Refresh();
            var latest = Latest()!;
            Check(SamplingClock.Milliseconds - latest.Timestamp < 1000, "UI receives fresh readings");
            Check(latest.Values.Count == 12, "Default keys");
            Console.WriteLine($"t={watch.Elapsed.TotalSeconds,5:F1}s, GDI {GetGuiResources(process.Handle, 0)}, " +
                $"private {process.PrivateMemorySize64 / 1048576d,5:F1} MiB, {latest.Values.Count(v=>v.Value.HasValue)}/12 available");
        }
        var history = Field<Dictionary<string, MetricHistory>>(form, "_history");
        Check(history.Count == 12 && history.Values.All(h => h.Count is > 520 and <= 640), "Rolling minute remains bounded");
        Check(GetGuiResources(process.Handle, 0) <= baseline + 12, "GDI handle count bounded");
        long[] times;
        lock (samples) times = samples.ToArray();
        Stats("Soak interval", times.Zip(times.Skip(1), (a,b) => (double)(b - a)));
        Check(times.Length >= watch.Elapsed.TotalSeconds * 9.5, "Live UI maintains sampling cadence");
    }

    private static void CaptureForm(Form form, string path)
    {
        using var image = new Bitmap(form.Width, form.Height, PixelFormat.Format32bppArgb);
        form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
        image.Save(path, ImageFormat.Png);
    }
}
