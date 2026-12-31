using System.Diagnostics;
using LiteMonitor.src.SystemServices;

namespace LiteMonitor.Tests;

internal static partial class Program
{
    // Exercise the production transport and child lifetime at the caller's
    // current integrity level. This test never requests a UAC prompt.
    private static void ReaderTest()
    {
        using var child = new Process();
        using (var reader = SensorBridge.ConnectAsync((token, owner) =>
        {
            child.StartInfo = PeerCommand("--sensor-reader", token, owner.ToString());
            child.Start();
            return Process.GetProcessById(child.Id);
        }).GetAwaiter().GetResult())
        {
            var plan = new SamplingPlan(new Settings { MonitorItems = [new() { Key = "BAT.Percent" }] }, false);
            var first = reader.Poll(plan, default);
            Check(first.Plan == plan && first.Status is { Ready: true, Error: null }, "Reader handshake and status");
            var next = reader.Poll(plan, default);
            Check(next.Plan == plan && next.Values.Keys.SequenceEqual(first.Values.Keys), "Reader cached selection");
            Check(ReferenceEquals(first.Status, next.Status), "Unchanged remote devices keep selectors stable");
            reader.ForceRefresh();
            var all = new SamplingPlan(new Settings(), true);
            var full = reader.Poll(all, new SensorDemand { ClockFallback = true });
            Check(full.Plan == all && full.Status is { Ready: true, Error: null }, "Reader reopens and changes selection");
            Check(full.Times.Keys.All(full.Values.ContainsKey), "Reader sample provenance");
            var skipped = reader.Poll(all, new SensorDemand { SkipGpu = true, NativePackage = true, SystemMeter = true });
            Check(!skipped.Values.Keys.Any(k => k.StartsWith("GPU.", StringComparison.Ordinal)) &&
                skipped.Times.Keys.All(skipped.Values.ContainsKey), "Inactive GPU values and sample times are retired together");
            Console.WriteLine($"Reader returned {full.Values.Count} readings, {full.Status.Gpus.Length} GPUs and {full.Status.Disks.Length} disks.");
        }
        Check(child.WaitForExit(5000) && child.ExitCode == 0, "Private reader exits on disconnect");
        Check(SensorBridge.ServeAsync("bad-token", Environment.ProcessId).GetAwaiter().GetResult() != 0,
            "Reject invalid reader startup");
    }
}
