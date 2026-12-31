namespace LiteMonitor.src.SystemServices;

internal sealed record SensorStatus(
    bool Ready, bool PawnIo, string Gpu, string Disk, DeviceOption[] Gpus, DeviceOption[] Disks,
    string? Error = null, bool IsNvidia = false, bool IsDiscrete = false)
{
    public static readonly SensorStatus Starting = new(false, false, "", "", [], []);
    public bool Elevated { get; init; }
    public string GpuId { get; init; } = "";
    public string DiskId { get; init; } = "";
    public string OtherGpuId { get; init; } = "";
    public string OtherGpu { get; init; } = "";
    public string GpuIdentity => GpuId.Length > 0 ? GpuId : Gpu;
    public string DiskIdentity => DiskId.Length > 0 ? DiskId : Disk;
    public string GpuLabel => Array.Find(Gpus, d => d.Value == GpuId)?.Label ?? Gpu;
    public string DiscreteIdentity => IsDiscrete || OtherGpuId.Length == 0 ? GpuIdentity : OtherGpuId;
}

internal enum ReadingSource
{
    Windows, Sensor, Nvidia, AllDisks, Drive, FallbackDrive, Network, Daily,
    Meter, Battery, Platform, WindowsEstimate, SensorEstimate
}

internal readonly record struct ReadingIdentity(ReadingSource Source, string Device = "", float TotalGb = 0);
internal readonly record struct ReadingOrigin(ReadingIdentity Identity, long ReadAt, bool Expired = false, bool Cached = false);

/// <summary>Each published reading travels with the device and units used for
/// this observation. Equally named devices and different scopes stay distinct.</summary>
internal sealed record SampleFrame(SamplingPlan Plan, long Timestamp, Dictionary<string, float?> Values,
    SensorStatus Sensors, string Network, string[] Networks, double SampleMs, double SensorMs,
    PowerReading Power = default, bool NativePackage = false)
{
    public Dictionary<string, ReadingOrigin> Origins { get; init; } = [];
    public DeviceOption[] NetworkOptions { get; init; } = [];
    public string NetworkId { get; init; } = "";
    public (long Up, long Down)? Daily { get; init; }
    public long? Counter(string key) => key switch
    {
        "DATA.DayUp" => Daily?.Up,
        "DATA.DayDown" => Daily?.Down,
        _ => null
    };
    public string? NetworkStatus { get; init; }
    public bool SmbAvailable { get; init; }
    public int Revision { get; init; }
    public long CapturedAt { get; init; } = Environment.TickCount64;
    // Pair the monotonic graph timestamp with a wall clock at capture, not repaint.
    public DateTimeOffset SampledAt { get; init; } = DateTimeOffset.UtcNow;

    public ReadingIdentity Identity(string key)
    {
        if (Origins.TryGetValue(key, out var origin)) return origin.Identity;
        if (key == "SYS.Power") return PowerIdentity(Power, NativePackage, Sensors);
        if (key.StartsWith("GPU.", StringComparison.Ordinal)) return new(ReadingSource.Sensor, Sensors.GpuIdentity);
        if (key.StartsWith("DISK.", StringComparison.Ordinal)) return new(ReadingSource.Drive, Sensors.DiskIdentity);
        if (key.StartsWith("NET.", StringComparison.Ordinal)) return new(ReadingSource.Network, Network);
        return new(ReadingSource.Windows);
    }

    internal static ReadingIdentity PowerIdentity(PowerReading power, bool native, SensorStatus status) =>
        power.Source switch
        {
            PowerSource.Components => new(native ? ReadingSource.WindowsEstimate : ReadingSource.SensorEstimate,
                status.DiscreteIdentity),
            PowerSource.Battery => new(ReadingSource.Battery),
            PowerSource.Platform => new(ReadingSource.Platform),
            PowerSource.Meter => new(ReadingSource.Meter),
            _ => default
        };

    public long AgeMs(string key) => Origins.TryGetValue(key, out var origin)
        ? Math.Max(0, CapturedAt - origin.ReadAt) : 0;
    public float TotalGb(string key) => Origins.GetValueOrDefault(key).Identity.TotalGb;

    public string Source(string key)
    {
        string label = DescribeSource(key);
        var cfg = Plan.Config;
        if (key.StartsWith("GPU.", StringComparison.Ordinal) && Offline(Sensors.Gpus, cfg.PreferredGpu) ||
            key.StartsWith("NET.", StringComparison.Ordinal) && Offline(NetworkOptions, cfg.PreferredNetwork) ||
            key.StartsWith("DISK.", StringComparison.Ordinal) && Offline(Sensors.Disks, cfg.PreferredDisk))
            return "偏好离线，当前 · " + label;
        return label;

        static bool Offline(DeviceOption[] devices, string preferred) =>
            preferred.Length != 0 && DeviceOption.Resolve(devices, preferred, out _) == null;
    }

    private string DescribeSource(string key)
    {
        var source = Identity(key).Source;
        return key switch
        {
            "CPU.Load" => "Windows · 处理器非空闲时间占比",
            "DASH.Uptime" => "Windows · 系统活动时间（不含睡眠）",
            "MEM.Load" or "MEM.Percent" => "Windows · 物理内存",
            "SYS.Power" when Power.Estimated => "估算 · CPU 封装 + " +
                (Sensors.IsDiscrete || Sensors.OtherGpu.Length == 0 ? Sensors.GpuLabel : Sensors.OtherGpu) +
                (Origins.GetValueOrDefault(key).Cached ? "（显卡缓存）" : ""),
            "SYS.Power" => Power.Description,
            "CPU.Clock" when source == ReadingSource.Windows => "Windows · 处理器性能计数器",
            "CPU.Power" when NativePackage => "Windows · CPU 封装能耗计",
            "CPU.Temp" or "CPU.Power" or "CPU.Clock" => "CPU 传感器",
            "MOBO.Temp" => "主板传感器",
            "FAN.1" or "FAN.2" => "固件 / 硬件传感器",
            _ when source == ReadingSource.AllDisks => "Windows · 所有磁盘",
            _ when source == ReadingSource.FallbackDrive => "单盘回退 · " + Sensors.Disk,
            _ when source == ReadingSource.Drive => "单盘 · " + Sensors.Disk,
            _ when key.StartsWith("GPU.", StringComparison.Ordinal) =>
                (source == ReadingSource.Nvidia ? Origins.GetValueOrDefault(key).Cached ? "NVML 缓存 · " : "NVML · " : "显卡传感器 · ") + Sensors.GpuLabel,
            _ when key.StartsWith("NET.", StringComparison.Ordinal) => Network,
            _ when key.StartsWith("DATA.", StringComparison.Ordinal) =>
                !Plan.Config.TrackDailyTraffic ? "累计已暂停" : NetworkStatus != null ? NetworkStatus : Network.Length == 0 ? "暂无连接，累计未更新" :
                Network + (Plan.Config.IgnoreSmbTraffic && SmbAvailable ? " · 估算扣除 SMB" : " · 原始流量"),
            _ when key.StartsWith("BAT.", StringComparison.Ordinal) => "系统电池",
            _ => "硬件传感器"
        };
    }

    public string? Problem(string key)
    {
        if (Values.GetValueOrDefault(key) is float v && float.IsFinite(v)) return null;
        if (Origins.GetValueOrDefault(key).Expired) return "读数已过期，等待设备响应";
        if (key.StartsWith("NET.", StringComparison.Ordinal)) return Network.Length == 0 ? NetworkStatus ?? "没有已连接的网卡" : "正在建立网速采样基准";
        if (key is "CPU.Load" or "MEM.Load" or "MEM.Percent" or "DASH.Uptime") return "正在读取系统计数器";
        if (!Sensors.Ready) return "正在检测硬件";
        if (Sensors.Error != null) return Sensors.Error;
        if (key == "SYS.Power") return Power.Description;
        if (key is "CPU.Temp" or "CPU.Power" or "MOBO.Temp" && !Sensors.PawnIo)
            return "未检测到 PawnIO，当前传感器无读数";
        if (!Sensors.Elevated && key is "CPU.Temp" or "CPU.Power" or "FAN.1" or "FAN.2" or "MOBO.Temp")
            return "普通权限未取得读数，可尝试增强读取";
        if (key.StartsWith("FAN.", StringComparison.Ordinal)) return "固件未提供此风扇的转速";
        if (key.StartsWith("BAT.", StringComparison.Ordinal)) return "电池未提供此读数或充放电方向未知";
        if (key.StartsWith("GPU.", StringComparison.Ordinal)) return Sensors.Gpu.Length == 0 ? "未检测到显卡或旧名称不唯一" : "所选显卡未提供此读数";
        if (key.StartsWith("DISK.", StringComparison.Ordinal) && Sensors.Disk.Length == 0 && Sensors.Disks.Length > 0)
            return "磁盘名称不唯一，请重新选择设备";
        if (key.StartsWith("DISK.", StringComparison.Ordinal) && Sensors.Disks.Length == 0 &&
            Identity(key).Source != ReadingSource.AllDisks)
            return Sensors.Elevated ? "硬件库未枚举到磁盘" : "普通权限下未枚举到磁盘，可尝试增强读取";
        if (key == "DISK.Temp") return "所选磁盘未提供有效温度";
        if (key == "MOBO.Temp") return "主板固件未提供可用的温度传感器";
        return "设备或驱动未提供有效读数";
    }
}
