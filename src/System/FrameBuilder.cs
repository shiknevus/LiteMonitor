using System.Diagnostics;

namespace LiteMonitor.src.SystemServices;

internal static class FrameBuilder
{
    // Decide scope once for all disk I/O. A good aggregate read must never be
    // paired with a single-drive write or activity in the same frame.
    internal static SampleFrame Build(SamplingPlan plan, PerformanceCounterManager counters,
        SensorFrame? slow, GpuFrame? gpu, NetworkManager network, (float? Up, float? Down) speed,
        (long up, long down) traffic, bool diskFallback, long now, int revision, long started)
    {
        var cfg = plan.Config;
        var status = slow?.Status ?? SensorStatus.Starting;
        long At(string key) => slow?.TimeOf(key) ?? now;
        float? Sensor(string key) => slow?.Read(key, now);
        GpuReading? Native(string key) => gpu?.Read(key, now);
        bool package = counters.PackagePower.HasValue;
        float? cpuWatts = counters.PackagePower ?? Sensor("CPU.Power");
        float? discrete = status.IsDiscrete ? Native("GPU.Power")?.Value ?? Sensor("GPU.Power") : Sensor("SYS.Discrete");
        var power = plan.TotalPower ? PowerReading.Select(counters.SystemPower, Sensor("BAT.Power"),
            Sensor("CPU.Platform"), cpuWatts, discrete) : default;
        bool aggregate = cfg.UseWinPerCounters && cfg.PreferredDisk.Length == 0 && !diskFallback;
        var values = new Dictionary<string, float?>(plan.Keys.Length, StringComparer.Ordinal);
        var origins = new Dictionary<string, ReadingOrigin>(plan.Keys.Length, StringComparer.Ordinal);

        foreach (string key in plan.Keys)
        {
            float? value;
            long readAt = now;
            var id = new ReadingIdentity(ReadingSource.Windows);
            bool expired = false, cached = false;
            switch (key)
            {
                case "CPU.Load": value = counters.CpuLoad; break;
                case "CPU.Clock" when counters.CpuFrequency.HasValue: value = counters.CpuFrequency; break;
                case "CPU.Power" when package: value = cpuWatts; break;
                case "SYS.Power":
                    value = power.Watts;
                    id = SampleFrame.PowerIdentity(power, package, status);
                    cached = power.Estimated && status.IsDiscrete && Native("GPU.Power")?.Cached == true;
                    readAt = power.Source switch
                    {
                        PowerSource.Battery => At("BAT.Power"),
                        PowerSource.Platform => At("CPU.Platform"),
                        PowerSource.Components => Math.Min(package ? now : At("CPU.Power"),
                            !status.IsDiscrete ? At("SYS.Discrete") :
                            Native("GPU.Power")?.Time ?? At("GPU.Power")),
                        _ => now
                    };
                    break;
                case "MEM.Load" or "MEM.Percent":
                    value = counters.MemoryLoad;
                    id = new(ReadingSource.Windows, TotalGb: counters.RamTotalGb);
                    break;
                case "DISK.Read" or "DISK.Write" or "DISK.Activity" when aggregate:
                    value = key switch
                    {
                        "DISK.Read" => counters.DiskRead,
                        "DISK.Write" => counters.DiskWrite,
                        _ => counters.DiskActivity
                    };
                    id = new(ReadingSource.AllDisks);
                    break;
                case "NET.Down" or "NET.Up":
                    value = key == "NET.Down" ? speed.Down : speed.Up;
                    id = new(ReadingSource.Network, network.SelectedId);
                    break;
                case "DATA.DayDown" or "DATA.DayUp":
                    value = key == "DATA.DayDown" ? traffic.down : traffic.up;
                    id = new(ReadingSource.Daily);
                    break;
                case "DASH.Uptime": value = Uptime.Seconds; break;
                default:
                    bool isGpu = key.StartsWith("GPU.", StringComparison.Ordinal);
                    if (isGpu && Native(key) is GpuReading native)
                    {
                        value = native.Value;
                        readAt = native.Time;
                        cached = native.Cached;
                        id = new(ReadingSource.Nvidia, status.GpuIdentity, key == "GPU.VRAM" ? gpu!.TotalGb : 0);
                    }
                    else
                    {
                        value = Sensor(key);
                        readAt = At(key);
                        expired = slow?.Values.GetValueOrDefault(key) != null && slow.Expired(key, now);
                        if (isGpu && value == null && gpu != null && gpu.Values.TryGetValue(key, out var stale))
                        {
                            expired = true;
                            readAt = stale.Time;
                        }
                        if (key.StartsWith("DISK.", StringComparison.Ordinal))
                            id = new(diskFallback && key != "DISK.Temp" ? ReadingSource.FallbackDrive : ReadingSource.Drive,
                                status.DiskIdentity);
                        else if (isGpu)
                            id = new(ReadingSource.Sensor, status.GpuIdentity, key == "GPU.VRAM" ? slow?.VramGb ?? 0 : 0);
                        else id = new(ReadingSource.Sensor);
                    }
                    break;
            }
            values[key] = value is float reading && float.IsFinite(reading) ? value : null;
            origins[key] = new ReadingOrigin(id, readAt, expired, cached);
        }
        return new SampleFrame(plan, SamplingClock.Milliseconds, values, status,
            network.SelectedName, network.Names, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            slow?.DurationMs ?? 0, power, package)
        {
            CapturedAt = now, Daily = traffic, Origins = origins, NetworkId = network.SelectedId,
            NetworkOptions = network.Options, NetworkStatus = network.Status,
            SmbAvailable = network.SmbAvailable, Revision = revision
        };
    }
}
