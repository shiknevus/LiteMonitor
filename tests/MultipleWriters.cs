using System.Diagnostics;
using LiteMonitor.src.Core;

namespace LiteMonitor.Tests;

internal static partial class Program
{
    private static ProcessStartInfo PeerCommand(params string[] arguments)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "LiteMonitor.Tests.dll"));
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    // Run with the same user and two independent processes. The event lease
    // controls capture. To test file merging, give each writer disjoint deltas.
    private static void MultipleWriters(Guid? peer = null)
    {
        string id = (peer ?? Guid.NewGuid()).ToString("N");
        string folder = Path.Combine(Path.GetTempPath(), "LiteMonitor-Writers-" + id);
        using var loaded = Signal("loaded");
        using var release = Signal("release");
        using var race = Signal("race");
        var log = new TrafficLogger(Path.Combine(folder, "TrafficHistory.json"), new ManualTime());
        var store = new PortableJson<Settings>(Path.Combine(folder, "settings.json"), protectExternalChanges: true);

        if (peer.HasValue)
        {
            log.Load();
            var stale = store.Load()!;
            using var blocked = log.TryClaim();
            Check(blocked == null && log.GetTodayStats() == (100, 200) && stale.RefreshMs == 200, "Child sees initial data and cannot double count");
            loaded.Set();
            Check(release.WaitOne(15000), "Parent release timeout");
            using var owned = log.TryClaim();
            Check(owned != null, "Child can take over after the owner exits");
            stale.RefreshMs = 3000;
            Check(!store.Save(stale), "Reject settings changed while child was waiting");
            race.Set();
            SaveDeltas(7, 11);
            return;
        }

        var dir = Directory.CreateDirectory(folder);
        try
        {
            log.AddTraffic(100, 200);
            Check(log.Save() && store.Save(new Settings { RefreshMs = 200 }), "Initial shared state");
            using var owner = log.TryClaim();
            Check(owner != null, "Parent holds capture lease");
            using var child = Process.Start(PeerCommand("--writer-peer", id))!;
            try
            {
                Check(loaded.WaitOne(15000), "Wait for child to load the original version");
                Check(store.Save(new Settings { RefreshMs = 250 }), "Update parent settings");
                owner!.Dispose();
                release.Set();
                Check(race.WaitOne(15000), "Wait for child to acquire capture and reject stale settings");
                SaveDeltas(3, 5);
                Check(child.WaitForExit(20000) && child.ExitCode == 0, "Independent child writer");
            }
            finally { StopTestProcess(child); }
            log.Load();
            Check(log.GetTodayStats() == (500, 840) && store.Load()!.RefreshMs == 250,
                "All 80 deltas merged exactly once and stale config declined");
            Check(!dir.EnumerateFiles().Any(file => file.Extension is ".tmp" or ".lock"), "No unfinished writes");
            Console.WriteLine("PASS independent processes, capture handoff, 80 saves, 500/840 bytes and settings 250ms");
        }
        finally
        {
            foreach (var file in dir.EnumerateFiles()) file.Delete();
            dir.Delete();
        }

        EventWaitHandle Signal(string phase) => new(false, EventResetMode.ManualReset, @"Local\LiteMonitor." + phase + "." + id);

        void SaveDeltas(long up, long down)
        {
            for (int index = 0; index < 40; index++)
            {
                log.AddTraffic(up, down);
                for (int retry = 0; !log.Save(); retry++)
                {
                    if (retry >= 2000) throw new TimeoutException("Concurrent file lease");
                    Thread.Sleep(1);
                }
                if (index % 3 == 1) Thread.Sleep(1);
            }
        }
    }
}
