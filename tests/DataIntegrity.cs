using System.Diagnostics;
using System.Net.NetworkInformation;
using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;

namespace LiteMonitor.Tests;

internal static partial class Program
{
    private static void DataIntegrity()
    {
        var dir = Directory.CreateTempSubdirectory("LiteMonitor-integrity-");
        try
        {
            var clock = new ManualTime();
            string file = Path.Combine(dir.FullName, "TrafficHistory.json");
            var log = new TrafficLogger(file, clock);
            const string valid = """{"History":{"2025-12-31":{"Upload":100,"Download":200}}}""";
            File.WriteAllText(file + ".bak", valid);
            foreach (string input in new[]
            {
                """{"History":null}""", """{"History":{"2025-12-31":null}}""",
                """{"History":{"2025-12-31":{"Upload":-50,"Download":20}}}""",
                """{"History":{"broken":{"Upload":50,"Download":20}}}""",
                """{"History":{"2025-12-31":{"Upload":50}}}"""
            })
            {
                File.WriteAllText(file, input);
                log.Load();
                Check(log.GetTodayStats() == (100, 200), "Read a validated history backup");
                log.AddTraffic(3, 4);
                Check(log.Save(), "Repair a semantically invalid primary");
                log.Load();
                Check(log.GetTodayStats() == (103, 204) && File.ReadAllText(file + ".bak") == valid,
                    "Keep the only valid backup and apply each delta once");
            }

            var peer = new TrafficLogger(file, clock);
            peer.Load();
            using (var owner = log.TryClaim())
            {
                Check(owner != null && peer.TryClaim() == null, "Same-path sessions cannot count the same adapter twice");
            }
            using (var nextOwner = peer.TryClaim()) Check(nextOwner != null, "Recorder ownership transfers after exit");
            log.AddTraffic(10, 0);
            peer.AddTraffic(0, 20);
            Check(log.Save() && peer.Save(), "Sequential independent saves");
            log.Load();
            Check(log.GetTodayStats() == (113, 224), "Independent writers merge their increments");
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                log.AddTraffic(1, 1);
                Check(!log.Save(), "Locked primary must not be overwritten with stale backup");
            }
            Check(log.Save() && log.Save(), "Retry failed save without duplicating bytes");
            peer.Load();
            Check(peer.GetTodayStats() == (114, 225), "All committed bytes survived");
            File.WriteAllText(file, "invalid");
            File.WriteAllText(file + ".bak", "also invalid");
            log.AddTraffic(2, 2);
            Check(!log.Save() && File.ReadAllText(file) == "invalid" && File.ReadAllText(file + ".bak") == "also invalid",
                "Never overwrite two unreadable copies");
            File.WriteAllText(file, valid);
            Check(log.Save() && log.GetTodayStats() == (102, 202), "Retry after manual primary recovery");

            clock.Now = clock.Now.AddSeconds(11);
            log.AddTraffic(300, 120, 3);
            Check(log.GetTodayStats() == (100, 40), "Only one second of traffic belongs to the next day");
            clock.Now = clock.Now.AddSeconds(-2);
            Check(log.GetTodayStats() == (302, 282), "Prior day receives the remaining bytes");

            string path = Path.Combine(dir.FullName, "settings.json");
            var storage = new PortableJson<Settings>(path);
            Check(storage.Load(out var missing) == null && missing == LoadState.Missing, "First launch is distinct from errors");
            File.WriteAllText(path + ".bak", """{"RefreshMs":250}""");
            File.WriteAllText(path, """{"RecordedMaxCpuPower":1e39}""");
            var restored = storage.Load(out var recovered)!;
            Check(recovered == LoadState.Recovered && new SamplingPlan(restored, false).Config.RefreshMs == 250,
                "Overflow cannot prevent plan creation");
            File.WriteAllText(path, """
                {"Thresholds":{"Load":{"Warn":60},"Temp":{"Warn":80,"Crit":25},"NetUpMB":{"Warn":-2,"Crit":4}},
                 "PeakGpuId":null, "RecordedMaxGpuClock":-100}
                """);
            var normalized = storage.Load()!;
            Check(normalized.Normalize() && !normalized.Normalize(), "Report repairs once and keep them stable");
            Check(normalized.Thresholds.Load is { Warn: 60, Crit: 85 } &&
                MetricUtils.GetState("CPU.Load", 1, normalized) == MetricUtils.STATE_SAFE, "Missing critical threshold");
            Check(normalized.Thresholds.Temp is { Warn: 50, Crit: 70 } && normalized.Thresholds.NetUpMB.Warn == 1,
                "Reversed and negative thresholds");
            var clone = normalized.DeepClone();
            clone.Thresholds.Load.Warn = 1;
            clone.MonitorItems[0].UserLabel = "changed";
            Check(normalized.Thresholds.Load.Warn == 60 && normalized.MonitorItems[0].UserLabel == "", "Independent draft");
            normalized.BindGpuPeaks("first");
            normalized.UpdateMaxRecord("GPU.Clock", 2400);
            normalized.BindGpuPeaks("second");
            Check(normalized.RecordedMaxGpuClock == 1800, "Device-specific peak reset");
            var writer = new PortableJson<Settings>(path, protectExternalChanges: true);
            var peerSettings = new PortableJson<Settings>(path, protectExternalChanges: true);
            var draft = writer.Load()!;
            var stale = peerSettings.Load()!;
            draft.Normalize();
            stale.Normalize();
            draft.RefreshMs = 750;
            Check(writer.Save(draft) && writer.LastSaved.HasValue && writer.Save(draft),
                "A single session can keep saving its own revisions");
            stale.RefreshMs = 1000;
            Check(!peerSettings.Save(stale) && storage.Load()!.RefreshMs == 750,
                "A second session cannot silently replace newer settings");
            var locked = new PortableJson<Settings>(path, protectExternalChanges: true);
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                _ = locked.Load(out var unavailable);
                Check(unavailable == LoadState.Unreadable, "Unreadable primary has priority over an accessible backup");
            }
            Check(!locked.Save(new Settings()) && storage.Load()!.RefreshMs == 750,
                "Unlocking a primary does not authorize an automatic write of defaults");
            Check(locked.Load()!.RefreshMs == 750 && locked.Save(draft), "A fresh read accepts the latest revision");
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(!locked.Save(draft), "A transient save conflict is reported");
            Check(locked.Save(draft), "A transient save can be retried unchanged");

            var target = dir.CreateSubdirectory("personal");
            Check(AppFiles.LegacyCandidates(dir.FullName, target.FullName).Length == 4,
                "An empty user profile may import the originals and their backups");
            foreach (var name in new[] { "settings.json", "settings.json.bak", "TrafficHistory.json", "TrafficHistory.json.bak" })
            {
                var existing = Path.Combine(target.FullName, name);
                File.WriteAllText(existing, "personal");
                Check(AppFiles.LegacyCandidates(dir.FullName, target.FullName).Length == 0,
                    "Any existing user file suppresses automatic migration");
                File.Delete(existing);
            }
            target.Delete();
            AdapterChecks(dir.FullName);
        }
        finally
        {
            foreach (var file in dir.EnumerateFiles()) file.Delete();
            foreach (var subdir in dir.EnumerateDirectories())
            {
                foreach (var file in subdir.EnumerateFiles()) file.Delete();
                subdir.Delete();
            }
            dir.Delete();
        }

        const string exe = @"D:\local copy\LiteMonitor.exe";
        const string other = @"D:\other\LiteMonitor.exe";
        Check(AutoStart.Classify(null, null, exe) == StartupState.Off, "No startup entries");
        Check(AutoStart.Classify("\"" + exe + "\"", null, exe) == StartupState.Enabled, "Quoted startup path");
        Check(AutoStart.Classify(null, exe, exe) == StartupState.Legacy, "Owned legacy startup");
        Check(AutoStart.Classify(other, null, exe) == StartupState.OtherCopy &&
              AutoStart.Classify(null, other, exe) == StartupState.OtherCopy &&
              !AutoStart.Owns("\"" + exe + "\" --foreign", exe), "Leave foreign commands untouched");
        Console.WriteLine("PASS storage recovery, multi-writer merge, midnight, device accounting and startup ownership");
    }

    private static void AdapterChecks(string root)
    {
        var a = new Link("A");
        var b = new Link("B");
        var log = new TrafficLogger(Path.Combine(root, "simulated.json"), new ManualTime());
        using var network = new NetworkManager(log);
        network.AcceptScan([a, b]);
        var cfg = new Settings { PreferredNetwork = "A" };
        long time = Stopwatch.Frequency;
        (float? Up, float? Down) Tick(int seconds = 1) =>
            network.ReadAdapters(cfg, time += seconds * Stopwatch.Frequency);
        Check(Tick().Up == null, "First adapter establishes a baseline");
        a.Upload += 100;
        b.Upload += 1500;
        Check(Tick().Up == 100 && log.GetTodayStats().up == 100, "Count only the selected adapter");
        cfg.PreferredNetwork = b.Id;
        a.Upload += 10;
        Check(Tick().Up == null && log.GetTodayStats().up == 110, "Settle A and discard B's ranking period");
        b.Upload += 80;
        Check(Tick().Up == 80 && log.GetTodayStats().up == 190, "Count 80 not 1580");
        b.Upload += 4096;
        Check(Tick(11).Up == null && log.GetTodayStats().up == 4286, "Long gap suppresses rate but retains valid bytes");
        b.Upload = 4;
        Check(Tick().Up == null && log.GetTodayStats().up == 4286, "Reset counters are not traffic");
        cfg.TrackDailyTraffic = false;
        b.Upload += 200;
        Check(Tick().Up == 200 && log.GetTodayStats().up == 4286, "Live rate with accounting paused");
        var hidden = new Settings { MonitorItems = [new() { Key = "CPU.Load" }] };
        Check(new SamplingPlan(hidden, false) is { Network: false, TrackNetwork: true }, "Hidden accounting defaults on");
        hidden.TrackDailyTraffic = false;
        Check(!new SamplingPlan(hidden, false).TrackNetwork && new SamplingPlan(hidden, true) is
            { TrackNetwork: true, Config.TrackDailyTraffic: false }, "Inspection never enables accounting");
        cfg.TrackDailyTraffic = true;
        b.Upload += 1000;
        Tick();
        b.Upload += 25;
        Tick();
        Check(log.GetTodayStats().up == 4311, "Resume skips all unmonitored bytes");
        cfg.PreferredNetwork = "Lab adapter";
        Check(Tick().Up == null && network.SelectedId.Length == 0 && network.Status!.Contains("不唯一"),
            "Ambiguous adapter descriptions require reselection");
    }

    private sealed class Link(string name) : NetworkInterface
    {
        public long Upload { get; set; }
        public override NetworkInterfaceType NetworkInterfaceType => NetworkInterfaceType.Ethernet;
        public override string Name => name;
        public override string Description => "Lab adapter";
        public override string Id => "id-" + name;
        public override IPInterfaceStatistics GetIPStatistics() => new Counts(Upload);
    }

    private sealed class Counts(long sent) : IPInterfaceStatistics
    {
        public override long BytesSent => sent;
        public override long BytesReceived => 0;
        public override long IncomingPacketsDiscarded => 0;
        public override long IncomingPacketsWithErrors => 0;
        public override long IncomingUnknownProtocolPackets => 0;
        public override long NonUnicastPacketsReceived => 0;
        public override long NonUnicastPacketsSent => 0;
        public override long OutgoingPacketsDiscarded => 0;
        public override long OutgoingPacketsWithErrors => 0;
        public override long OutputQueueLength => 0;
        public override long UnicastPacketsReceived => 0;
        public override long UnicastPacketsSent => 0;
    }
}
