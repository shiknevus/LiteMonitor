using System.Collections.Concurrent;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Reflection;
using LibreHardwareMonitor.Hardware;
using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;
using LiteMonitor.src.UI;

namespace LiteMonitor.Tests;

internal static partial class Program
{
    private static void SamplingRegression()
    {
        var history = new MetricHistory();
        for (int t = 0; t < 30_000; t += 100) history.Push(t, 100, 100);
        for (int t = 30_000; t <= 60_000; t += 5000) history.Push(t, 0, 5000);
        Check(history.Summary() == (0f, 100f, 50f), "Mixed cadence weights by elapsed time");
        Check(history.Connected(history.Count - 1), "Historical intervals keep the old cadence");
        history.Push(60_100, 45, 100);
        history.Push(61_100, 55, 100);
        Check(!history.Connected(history.Count - 1) && history.Connected(history.Count - 2),
            "Missed ticks break only the affected interval");
        history = new MetricHistory();
        history.Push(0, 100, 100);
        history.Push(100, 110, 100);
        history.Push(200, null, 100);
        history.Push(300, 10, 100);
        history.Push(400, 40, 100);
        Check(history.Increase() == 40 && history.Summary()!.Value.Average == 55, "Gaps and resets are not zeroes");
        history = new MetricHistory();
        long bytes = 1L << 40;
        history.Push(0, bytes, 100, bytes);
        history.Push(100, bytes + 37, 100, bytes + 37);
        Check(history.Increase() == 37, "Minute increment retains byte precision after a terabyte");
        Check(MetricUtils.GetState("CPU.Clock", 5400, new Settings()) == MetricUtils.INTENSITY_PEAK,
            "Turbo frequency is intensity, not a critical alert");
        Check(BatteryService.SignedWatts("Discharge Rate", 14) == -14 &&
              BatteryService.SignedWatts("Charge Rate", 7) == 7 &&
              BatteryService.SignedWatts("Charge/Discharge Rate", 7) == null &&
              BatteryService.SignedWatts("Charge/Discharge Rate", 0) == 0, "Signed battery watts");
        DeviceChecks();
        ReadingChecks();
        HeightChecks();
        BlockingGpuChecks();
    }

    public class DeviceFixture : DispatchProxy
    {
        private readonly Dictionary<string, object> _fields = new();
        protected override object? Invoke(MethodInfo? method, object?[]? arguments) =>
            _fields.TryGetValue(method!.Name, out object? result) ? result :
            throw new NotSupportedException(method.Name);

        public static T Make<T>(params (string Key, object Value)[] fields) where T : class
        {
            T obj = Create<T, DeviceFixture>();
            foreach (var field in fields) ((DeviceFixture)(object)obj)._fields.Add("get_" + field.Key, field.Value);
            return obj;
        }
    }

    private static void DeviceChecks()
    {
        static IHardware Disk(string id, float temp)
        {
            var sensor = DeviceFixture.Make<ISensor>(("SensorType", SensorType.Temperature),
                ("Name", "Temperature"), ("Value", temp));
            return DeviceFixture.Make<IHardware>(("Name", "Identical"),
                ("Identifier", new Identifier("disk", id)), ("HardwareType", HardwareType.Storage),
                ("Sensors", new[] { sensor }));
        }
        var a = Disk("A", 35);
        var b = Disk("B", 55);
        var disks = new DiskManager();
        var cfg = new Settings { PreferredDisk = "Identical" };
        void Bind(IHardware first, IHardware second) =>
            disks.Bind(DeviceFixture.Make<IComputer>(("Hardware", new[] { first, second })), cfg);
        Bind(a, b);
        Check(disks.GetValue("DISK.Temp") == null && disks.Options[0].Label != disks.Options[1].Label,
            "Ambiguous model names require explicit selection");
        cfg.PreferredDisk = disks.Options[1].Value;
        Bind(a, b);
        Check(disks.GetValue("DISK.Temp") == 55, "Select second disk by ID");
        Bind(b, a);
        Check(disks.GetValue("DISK.Temp") == 55, "Selection survives reversed device order");
        Check(DeviceOption.Resolve([new("GPU", "stable", "GPU", "/gpu/0")], "GPU", out _)?.Value == "stable" &&
              DeviceOption.Resolve([new("GPU", "stable", "GPU", "/gpu/0")], "/gpu/0", out _)?.Value == "stable",
            "Legacy names and IDs resolve consistently");
        Check(DeviceOption.Resolve([new("nic0", "a", "common"), new("nic1", "b", "common")],
            "common", out bool ambiguous) == null && ambiguous, "Do not arbitrarily bind duplicate network descriptions");
    }

    private static void ReadingChecks()
    {
        var cfg = new Settings();
        cfg.Normalize();
        var plan = new SamplingPlan(cfg, true);
        using var counters = new PerformanceCounterManager();
        using var network = new NetworkManager();
        long time = Environment.TickCount64;
        var status = new SensorStatus(true, false, "A", "SSD", [], [], IsDiscrete: true)
        {
            DiskId = "drive", GpuId = "a"
        };
        var slow = new SensorFrame(plan, time, new()
        {
            ["DISK.Read"] = 1048576, ["DISK.Write"] = 3, ["DISK.Activity"] = 12,
            ["CPU.Clock"] = 3200, ["GPU.Load"] = 0, ["GPU.VRAM"] = 50,
            ["CPU.Power"] = 20, ["GPU.Power"] = 70, ["CPU.Temp"] = 42
        }, status, 12) { Times = new() { ["CPU.Temp"] = time - 6000 }, VramGb = 8 };
        SampleFrame Build(bool fallback, SensorFrame sensors) => FrameBuilder.Build(plan, counters, sensors, null,
            network, default, default, fallback, time, 0, Stopwatch.GetTimestamp());
        var first = Build(true, slow);
        Check(first.Source("DISK.Read") == "单盘回退 · SSD" && first.Values["DISK.Read"] == 1048576 &&
            first.Identity("DISK.Read") == first.Identity("DISK.Write") &&
            first.Identity("DISK.Read") == first.Identity("DISK.Activity"), "Consistent single-disk fallback");
        Check(first.Source("CPU.Clock") == "CPU 传感器" && first.Values["CPU.Clock"] == 3200, "Frequency provenance");
        Check(first.Values["CPU.Temp"] == null && first.Problem("CPU.Temp")!.Contains("过期") &&
              first.Values["GPU.Load"] == 0, "Cached sensor time is distinct from snapshot time and zero readings");
        Check(first.Problem("FAN.1")!.Contains("增强读取") && first.Problem("DISK.Temp")!.Contains("未枚举"),
            "Explain missing sensor access without assuming driver failure");
        var elevated = Build(true, slow with { Status = status with { Elevated = true } });
        Check(!elevated.Problem("FAN.1")!.Contains("增强读取") && !elevated.Problem("DISK.Temp")!.Contains("增强读取"),
            "An elevated reader must not suggest requesting permission again");
        var native = new GpuFrame(plan, 0, status.GpuId, time - 700, new()
        {
            ["GPU.Load"] = new(80, time - 700), ["GPU.Power"] = new(33, time - 600)
        }, 8, true, true);
        var cache = native.AsCache();
        Check(native.Covers(true, time) && !cache.Covers(true, time) && !native.Covers(false, time + 2000) &&
            native.Values["GPU.Load"].Cached == false && cache.Read("GPU.Load", time)?.Cached == true,
            "A failed GPU poll permits fallback without modifying the published frame");
        var cached = FrameBuilder.Build(plan, counters, slow, cache, network, default, default, false,
            time, 0, Stopwatch.GetTimestamp());
        Check(cached.Values["GPU.Load"] == 80 && cached.AgeMs("GPU.Load") == 700 &&
              cached.Source("GPU.Load").Contains("缓存") && cached.Source("SYS.Power").Contains("缓存") &&
              cached.Power.Watts == 53 && cached.AgeMs("SYS.Power") == 600,
              "A reused GPU reading preserves its age and the derived power is labelled");
        var partial = FrameBuilder.Build(plan, counters, slow with { Values = [] }, cache, network, default,
            default, false, time + 1350, 0, Stopwatch.GetTimestamp());
        Check(partial.Values["GPU.Load"] == null && partial.Problem("GPU.Load")!.Contains("过期") &&
              partial.Values["GPU.Power"] == 33 && partial.AgeMs("GPU.Power") == 1950,
              "GPU fields expire independently even when the entire query failed");
        var late = FrameBuilder.Build(plan, counters, slow, cache, network, default,
            default, false, time + 2000, 0, Stopwatch.GetTimestamp());
        Check(late.Values["GPU.Load"] == 0 && late.Identity("GPU.Load").Source == ReadingSource.Sensor,
            "An expired native field cannot hide a valid sensor reading");
        var aggregate = Build(false, slow);
        Check(aggregate.Values["DISK.Read"] == null && aggregate.Identity("DISK.Read") != first.Identity("DISK.Read"),
            "Do not label single-disk data as an aggregate while waiting for PDH");
        var second = Build(true, slow with
        {
            Status = status with { Gpu = "B", GpuId = "b" }, VramGb = 16,
            Values = new(slow.Values) { ["GPU.Power"] = 10 }
        });
        Check(first.TotalGb("GPU.VRAM") == 8 && second.TotalGb("GPU.VRAM") == 16 &&
              first.Identity("GPU.VRAM") != second.Identity("GPU.VRAM"), "No cross-frame VRAM denominator");
        var gap = Build(true, slow with
        {
            Status = second.Sensors, Values = new(slow.Values) { ["GPU.Power"] = null }
        });
        Check(first.Power.Watts == 90 && gap.Power.Watts == null && second.Power.Watts == 30, "Estimate transition");
        using var island = new FloatBarForm(cfg, useShell: false);
        foreach (var frame in new[] { first, gap, second }) Invoke(island, "Record", frame);
        var traces = Field<Dictionary<string, MetricHistory>>(island, "_history");
        Check(traces["SYS.Power"].Summary() == (30f, 30f, 30f), "A to unavailable to B resets power history");
        var integrated = status with { IsDiscrete = false, OtherGpuId = "hidden" };
        Check(SampleFrame.PowerIdentity(first.Power, false, integrated).Device == "hidden",
            "Track the discrete GPU that participates in an integrated GPU estimate");
        Console.WriteLine("PASS device identity, sensor freshness, source labels, memory capacity, weighted history and power gaps");
    }

    private static void HeightChecks()
    {
        var cfg = new Settings { FloatBarScale = 180, ExpandedFontSize = 32,
            FloatBarSingleRow = false, MonitorItems = [new() { Key = "SYS.Power" }] };
        foreach (var size in new Size[] { new(1366, 768), new(1280, 635), new(768, 1240), new(1024, 552), new(640, 440) })
            foreach (int dpi in new[] { 96, 120, 144, 192, 240 })
                foreach (bool single in new[] { false, true })
                {
                    cfg.FloatBarSingleRow = single;
                    var layout = new IslandLayout(cfg, size.Width, dpi, size.Height);
                    Check(layout.Height + layout.DetailHeight <= size.Height && layout.Width <= size.Width &&
                          layout.TextScale > 0, $"Detail fits {size} at {dpi}");
                }
        Console.WriteLine("PASS work-area height for large fonts, portrait and reduced-height desktops");
    }

    private sealed class FakeSensors : ISensorProvider
    {
        public void ForceRefresh() { }
        public void Dispose() { }
        public SensorFrame Poll(SamplingPlan plan, SensorDemand demand)
            => new(plan, Environment.TickCount64, new(),
                new SensorStatus(true, false, "NVIDIA", "", [], [], IsNvidia: true, IsDiscrete: true)
                { GpuId = plan.Config.PreferredGpu }, 0);
    }

    private sealed class SlowGpu : IGpuReader
    {
        internal readonly ManualResetEventSlim Entered = new(), Release = new();
        internal int Calls, Owner, Concurrent;
        internal bool Disposed;
        public float TotalGb => 8;
        public bool TryOpen(string name) => true;
        public float? Read(string key)
        {
            if (Interlocked.Increment(ref Concurrent) != 1) throw new InvalidOperationException("Concurrent reads");
            Owner = Environment.CurrentManagedThreadId;
            int count = Interlocked.Increment(ref Calls);
            Entered.Set();
            Release.Wait(5000);
            Interlocked.Decrement(ref Concurrent);
            return count == 1 ? 91 : 31;
        }
        public void Reset() { }
        public void RetryLater() { }
        public void Dispose() => Disposed = true;
    }

    private static void BlockingGpuChecks()
    {
        var fake = new SlowGpu();
        var cfg = new Settings { TrackDailyTraffic = false, PreferredGpu = "A", PreferredNetwork = "A", RefreshMs = 100,
            MonitorItems = [new() { Key = "CPU.Load" }, new() { Key = "MEM.Percent" }, new() { Key = "GPU.Load" }, new() { Key = "NET.Down" }] };
        var frames = new ConcurrentQueue<SampleFrame>();
        using var monitor = new HardwareMonitor(cfg, fake, new FakeSensors());
        Field<NetworkManager>(monitor, "_network").AcceptScan([new Link("A")]);
        int windowsOwner = 0;
        monitor.Sampled += frame => { windowsOwner = Environment.CurrentManagedThreadId; frames.Enqueue(frame); };
        try
        {
            monitor.Configure(cfg);
            Check(fake.Entered.Wait(5000), "GPU worker started");
            int start = frames.Count;
            Thread.Sleep(620);
            var during = frames.Skip(start).ToArray();
            Check(fake.Calls == 1 && fake.Owner != windowsOwner && during.Length >= 4 &&
                during.All(f => f.Values["MEM.Percent"].HasValue) &&
                during.Count(f => f.Values["CPU.Load"].HasValue && f.Values["NET.Down"].HasValue) >= 3,
                "CPU, RAM and network continue while GPU is blocked");
            cfg.PreferredGpu = "B";
            monitor.Configure(cfg);
            monitor.Refresh();
            Check(SpinWait.SpinUntil(() => frames.Any(f => f.Sensors.GpuId == "B"), 3000), "New sensor revision");
            fake.Release.Set();
            Check(SpinWait.SpinUntil(() => frames.Any(f => f.Values["GPU.Load"] == 31), 4000) &&
                !frames.Any(f => f.Sensors.GpuId == "B" && f.Values["GPU.Load"] == 91), "Discard late request from A");
            fake.Entered.Reset();
            fake.Release.Reset();
            Check(fake.Entered.Wait(2000), "Second GPU stall");
            var stop = monitor.StopAsync();
            Check(!stop.IsCompleted && !fake.Disposed && monitor.PendingShutdownSteps.Contains("NVML"),
                "Shutdown reports an in-flight driver and defers handle disposal");
            fake.Release.Set();
            Check(stop.Wait(3000) && fake.Disposed && monitor.PendingShutdownSteps.Length == 0, "Dispose only after read completes");
            Console.WriteLine($"PASS blocked GPU 620 ms, {during.Length} independent Windows samples, late results and shutdown");
        }
        finally
        {
            fake.Release.Set();
            monitor.StopAsync().Wait(3000);
            fake.Entered.Dispose();
            fake.Release.Dispose();
        }
    }
}
