using System.Diagnostics;
using LiteMonitor.src.SystemServices;

namespace LiteMonitor.Tests;

internal static partial class Program
{
    private static void Reconfiguration()
    {
        var config = Example();
        using var received = new AutoResetEvent(false);
        using var monitor = new HardwareMonitor(config);
        SampleFrame? current = null;
        monitor.Sampled += f => { Interlocked.Exchange(ref current, f); received.Set(); };

        SampleFrame Scan(string phase, bool inspect, bool force = false)
        {
            var old = Volatile.Read(ref current);
            var start = Stopwatch.StartNew();
            if (force) monitor.Refresh();
            else monitor.Configure(config, inspect);
            SampleFrame? first = null;
            while (received.WaitOne(10000))
            {
                var frame = Volatile.Read(ref current)!;
                if (frame != old && frame.Plan.InspectAll == inspect && frame.Sensors.Ready &&
                    (force ? !ReferenceEquals(frame.Sensors, old?.Sensors) : !ReferenceEquals(frame.Plan, old?.Plan)))
                {
                    first ??= frame;
                    if (frame.Timestamp - first.Timestamp is >= 1200)
                    {
                        Console.WriteLine($"{phase}: {start.ElapsedMilliseconds}ms, {frame.Values.Count(p=>p.Value.HasValue)}/{frame.Values.Count}, {frame.Sensors.Gpu}, {frame.Sensors.Gpus.Length} GPUs, {frame.Sensors.Disks.Length} disks, {frame.Sensors.Error}");
                        Console.WriteLine("  " + string.Join(", ", frame.Values.Where(x => !x.Value.HasValue).Select(x => x.Key)));
                        Check(frame.Sensors.Error == null, $"No failure during {phase}");
                        return frame;
                    }
                }
                if (start.ElapsedMilliseconds > 30000) break;
            }
            throw new TimeoutException(phase);
        }

        var normal = Scan("Default metrics", false);
        var all = Scan("Inspect all", true);
        Check(all.Values.Count == 27, "All metrics on settings page");
        if (all.Sensors.Gpus.Length == 0) Console.WriteLine("SKIP GPU selection: no GPU enumerated.");
        foreach (var gpu in all.Sensors.Gpus)
        {
            config.PreferredGpu = gpu.Value;
            var currentGpu = Scan("Selected GPU", true);
            Check(gpu.Label.StartsWith(currentGpu.Sensors.Gpu) && currentGpu.Sensors.Gpu.Length > 0, "Selected GPU identity");
            Console.WriteLine($"  Power source: {currentGpu.Power.Source}, total {currentGpu.Power.Watts:F2} W");
            Console.WriteLine("  " + string.Join(", ", currentGpu.Values.Where(x => x.Key.StartsWith("GPU.")).Select(x => $"{x.Key}={x.Value:F2}")));
        }
        config.PreferredGpu = "";
        if (all.Sensors.Disks.Length > 0)
        {
            config.PreferredDisk = all.Sensors.Disks[0].Value;
            var selected = Scan("Selected disk", true);
            Check(selected.Sensors.DiskId == config.PreferredDisk, "Selected disk identity");
            Console.WriteLine("  " + string.Join(", ", selected.Values.Where(x => x.Key.StartsWith("DISK.")).Select(x => $"{x.Key}={x.Value:F2}")));
            config.PreferredDisk = "";
        }
        else Console.WriteLine("SKIP physical disk selection: no storage devices enumerated.");
        if (all.Networks.Length >= 1)
        {
            config.PreferredNetwork = all.Networks.FirstOrDefault(n => n != all.Network) ?? all.Networks[0];
            var manual = Scan("Selected interface", true);
            Check(manual.Network == config.PreferredNetwork, "Selected interface identity");
            config.PreferredNetwork = "";
        }
        else Console.WriteLine("SKIP adapter selection: offline.");
        var automatic = Scan("Automatic", true);
        var refresh = Scan("Reopen", true, force: true);
        Check(automatic.Sensors.Gpu == all.Sensors.Gpu && automatic.Sensors.Gpu == refresh.Sensors.Gpu, "Automatic GPU restored");
        var closed = Scan("Close settings", false);
        Check(closed.Values.Keys.SequenceEqual(normal.Values.Keys), "Only requested items");
    }
}
