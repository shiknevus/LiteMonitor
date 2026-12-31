using System.Diagnostics;
using System.Text;
using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;

namespace LiteMonitor.Tests;

internal static partial class Program
{
    private static int _checks;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--sensor-reader", var token, var parent] && int.TryParse(parent, out int owner))
            return SensorBridge.ServeAsync(token, owner).GetAwaiter().GetResult();
        Console.OutputEncoding = Encoding.UTF8;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            if (args.Contains("--hardware") || args.Contains("--profile"))
                HardwareTest(args.Length > 1 && int.TryParse(args[1], out int n) ? Math.Clamp(n, 5, 3600) : 15, args.Contains("--profile"));
            else if (args.Length > 1 && args[0] == "--render") Render(args[1]);
            else if (args.Length > 1 && args[0] == "--ui") Interaction(args[1]);
            else if (args.Contains("--soak")) Soak();
            else if (args.Length > 1 && args[0] == "--manifest") PublishedManifest(args[1]);
            else if (args.Length > 1 && args[0] == "--package") PublishedApp(args[1]);
            else if (args.Contains("--switch")) Reconfiguration();
            else if (args.Contains("--reader")) ReaderTest();
            else if (args is ["--writers"]) MultipleWriters();
            else if (args is ["--writer-peer", var id] && Guid.TryParseExact(id, "N", out var peer)) MultipleWriters(peer);
            else { CoreTests(); Regression(); DataIntegrity(); SamplingRegression(); }
            Console.WriteLine($"PASS ({_checks} checks)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException(name);
        _checks++;
    }

    private static void CoreTests()
    {
        var cfg = new Settings { RefreshMs = 1, ExpandDelayMs = -1, FloatBarScale = 300 };
        cfg.Normalize();
        Check(cfg.RefreshMs == 100 && cfg.ExpandDelayMs == 0 && cfg.FloatBarScale == 180, "Bounded configuration");
        Check(cfg.MonitorItems.Count == MetricLabelResolver.Items.Length, "Catalog matches settings");
        Check(ClockDelta(400, 800).UpRate == 4000, "100 ms upload");
        Check(ClockDelta(400, 800).DownRate == 8000, "100 ms download");
        Check(ClockDelta(-1, 100).DownRate == 0, "Counter reset");
        Check(ClockDelta(500, 100, 30000).UpRate == 0, "Resume is not a spike");
        Check(!HardwareRules.IsDiscreteArc("Intel(R) Arc Graphics 140V"), "Integrated Arc");
        Check(HardwareRules.IsDiscreteArc("Intel Arc B580"), "Discrete Arc");
        Check(DiskManager.IsReading("Composite Temperature") && !DiskManager.IsReading("Warning Temperature"),
            "SMART warning limit is not a live temperature");
        Check(MetricUtils.FormatReading("DISK.Activity", 12f, cfg).Unit == "%", "Activity is not throughput");
        Check(MetricUtils.FormatReading("CPU.Temp", float.NaN, cfg) == ("—", ""), "Invalid temperature");
        Check(MetricUtils.FormatReading("DASH.Uptime", 90000f, cfg).Value == "1d 01h", "Uptime format");
    }

    private static NetworkManager.Transfer ClockDelta(int up, int down, int milliseconds = 100) =>
        NetworkManager.Delta(new(100, 100, 0), new(100 + up, 100 + down, Stopwatch.Frequency * milliseconds / 1000));

    private static void HardwareTest(int seconds, bool profile)
    {
        var config = new Settings { RefreshMs = 100, IgnoreSmbTraffic = profile };
        if (profile)
        {
            string[] keys = ["DASH.Uptime", "SYS.Power", "CPU.Load", "GPU.Load", "MEM.Percent", "NET.Down",
                "DATA.DayDown", "NET.Up", "DATA.DayUp", "CPU.Temp", "GPU.Temp", "FAN.1", "FAN.2"];
            config.MonitorItems = keys.Select(k => new MonitorItemConfig { Key = k }).ToList();
        }
        config.Normalize();
        var frames = new List<SampleFrame>();
        using var ready = new ManualResetEventSlim();
        using var monitor = new HardwareMonitor(config);
        monitor.Sampled += frame =>
        {
            if (frame.Sensors.Ready) ready.Set();
            lock (frames) frames.Add(frame);
        };
        monitor.Configure(config, inspectAll: !profile);
        Check(ready.Wait(30000), "Opening hardware timed out");
        Thread.Sleep(1200);
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes(true);
        lock (frames) frames.Clear();
        var clock = Stopwatch.StartNew();
        Thread.Sleep(seconds * 1000);
        SampleFrame[] samples;
        lock (frames) samples = frames.ToArray();
        var activity = process.TotalProcessorTime - cpu;
        Console.WriteLine($"{samples.Length} frames in {clock.Elapsed.TotalSeconds:F2}s. CPU {activity.TotalMilliseconds / clock.Elapsed.TotalMilliseconds * 100:F2}% of one logical CPU, {(GC.GetTotalAllocatedBytes(true)-allocated)/Math.Max(samples.Length,1)} allocated bytes/frame");
        Check(samples.Length > 1, "No frames");
        var frame = samples[^1];
        Console.WriteLine($"Power: {frame.Power.Source}, CPU package via Windows: {samples.Count(f => f.NativePackage)}/{samples.Length}");
        Console.WriteLine($"GPU {frame.Sensors.Gpu}, {frame.Sensors.Gpus.Length} GPUs, {frame.Sensors.Disks.Length} disks, {frame.Networks.Length} interfaces. PawnIO {frame.Sensors.PawnIo}, elevated reader {frame.Sensors.Elevated}, error {frame.Sensors.Error}");
        var intervals = samples.Zip(samples.Skip(1), (a, b) => (double)b.Timestamp - a.Timestamp).ToArray();
        Stats("Callback interval", intervals);
        Console.WriteLine($"Intervals over 250ms: {intervals.Count(d => d > 250)}; native GPU frames: " +
            samples.Count(s => s.Identity("GPU.Load").Source == ReadingSource.Nvidia));
        Stats("Windows", samples.Select(s => s.SampleMs));
        Stats("Hardware", samples.Select(s => s.SensorMs));
        foreach (var key in frame.Plan.Keys)
        {
            var (value, unit) = MetricUtils.FormatReading(key, frame.Values[key], config, frame.Power.Estimated, frame.TotalGb(key));
            var available = samples.Count(s => s.Values[key].HasValue);
            var ages = samples.Where(s => s.Values[key].HasValue).Select(f => f.AgeMs(key)).Order().ToArray();
            string age = available == 0 ? "SKIP unavailable" : $"age p95/max {ages[(int)(0.95 * available)]}/{ages[^1]}ms";
            Console.WriteLine($"{key,-16} {available,4} / {samples.Length}    {value,9} {unit,-6} {age} {frame.Problem(key) ?? frame.Source(key)}");
        }
        Console.WriteLine($"Coverage: {frame.Plan.Keys.Count(k => samples.Any(s => s.Values[k].HasValue))}/{frame.Plan.Keys.Length} metrics returned a reading.");
        Check(frame.Sensors.Error == null, "Hardware initialization failed");
        Check(samples.Length >= seconds * 9, "100ms cadence below target");
        Check(samples.All(s => s.Values["CPU.Load"] is >= 0 and <= 100 && s.Values["MEM.Percent"] is >= 0 and <= 100), "CPU/memory");
        if (!profile) Check(samples.All(s => s.Values["MEM.Percent"] == s.Values["MEM.Load"]), "RAM units share one sample");
        Check(samples.All(s => s.Values["SYS.Power"] == s.Power.Watts && s.Power.Watts is null or > 0),
            "System power is valid or unavailable");
        if (!profile) Check(samples.All(s => !s.Power.Estimated || !s.Sensors.IsDiscrete ||
            s.Values["SYS.Power"] == s.Values["CPU.Power"] + s.Values["GPU.Power"]), "Component estimate matches frame");
        if (!profile) Check(samples.All(s => s.Values["DISK.Temp"] is null or (> 0 and < 150)), "Invalid disk temperature");
        Check(samples.All(s => s.Values["CPU.Temp"] is null or (> 0 and < 150)), "Invalid CPU temperature");
    }

    private static void Stats(string label, IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        Console.WriteLine($"{label}: mean {sorted.Average():F3} ms, p95 {sorted[(int)(sorted.Length*.95)]:F3} ms, max {sorted[^1]:F3} ms");
    }
}
