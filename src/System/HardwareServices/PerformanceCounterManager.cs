using System.Runtime.InteropServices;

namespace LiteMonitor.src.SystemServices;

/// <summary>
/// A single PDH collection per sample instead of re-reading a performance
/// category for every counter. The English API also works on localized Windows.
/// All calls, including Dispose, belong to one sampling worker.
/// </summary>
internal sealed class PerformanceCounterManager : IDisposable
{
    private IntPtr _query, _processorTime, _clockRatio, _clockBase, _read, _write, _idle;
    private IntPtr _smbClientRead, _smbClientWrite, _smbServerRead, _smbServerWrite;
    private IntPtr _package, _systemPower;
    private bool _collected;
    // GetSystemTimes covers one processor group. Use the Windows aggregate
    // counter on larger systems, keeping the same busy-time definition.
    private readonly bool _multipleGroups = GetActiveProcessorGroupCount() > 1;
    private ulong _previousIdle, _previousTotal;
    private long _retryAt;
    private (bool Cpu, bool Clock, bool Disk, bool Smb, bool Package, bool Meter)? _enabled;

    public float? CpuLoad { get; private set; }
    public float? CpuFrequency { get; private set; }
    public float? PackagePower { get; private set; }
    public float? SystemPower { get; private set; }
    public float RamTotalGb { get; private set; }
    public float? MemoryLoad { get; private set; }
    public float? DiskRead { get; private set; }
    public float? DiskWrite { get; private set; }
    public float? DiskActivity { get; private set; }

    public void Configure(bool cpu, bool clock, bool disk, bool smb, bool package, bool meter)
    {
        if (_enabled == (cpu, clock, disk, smb, package, meter)) return;
        Dispose();
        _enabled = (cpu, clock, disk, smb, package, meter);
        _retryAt = 0;
        if (!(cpu && _multipleGroups) && !clock && !disk && !smb && !package && !meter) return;
        if (PdhOpenQueryW(null, 0, out _query) != 0) return;
        if (cpu && _multipleGroups) _processorTime = Add(@"\Processor Information(_Total)\% Processor Time");
        // Both counters report milliwatts. Energy Meter(_Total) includes nested
        // RAPL domains (PKG, PP0 and PP1), so it cannot represent system power.
        if (package) _package = Add(@"\Energy Meter(RAPL_Package0_PKG)\Power");
        if (meter) _systemPower = Add(@"\Power Meter(_Total)\Power");
        if (clock)
        {
            _clockRatio = Add(@"\Processor Information(_Total)\% Processor Performance");
            _clockBase = Add(@"\Processor Information(_Total)\Processor Frequency");
        }
        if (disk)
        {
            _read = Add(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
            _write = Add(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
            _idle = Add(@"\PhysicalDisk(_Total)\% Idle Time");
        }
        if (smb)
        {
            _smbClientRead = Add(@"\SMB Client Shares(_Total)\Read Bytes/sec");
            _smbClientWrite = Add(@"\SMB Client Shares(_Total)\Write Bytes/sec");
            _smbServerRead = Add(@"\SMB Server Shares(_Total)\Received Bytes/sec");
            _smbServerWrite = Add(@"\SMB Server Shares(_Total)\Sent Bytes/sec");
        }
        _ = PdhCollectQueryData(_query);
    }

    public void Update()
    {
        _collected = _query != IntPtr.Zero && Environment.TickCount64 >= _retryAt && PdhCollectQueryData(_query) == 0;
        if (!_collected && Environment.TickCount64 >= _retryAt) _retryAt = Environment.TickCount64 + 5000;
        CpuLoad = Read(_processorTime) is { } busy ? Math.Clamp(busy, 0, 100) : ReadCpuTimes();
        // Registry ~MHz may be a turbo value. Use the nominal frequency from the
        // same group of logical processors that produced the performance ratio.
        float? clock = Read(_clockBase) * Read(_clockRatio, uncapped: true) / 100f;
        CpuFrequency = clock is > 0 and < 12000 ? clock : null;
        PackagePower = Watts(Read(_package, uncapped: true));
        SystemPower = Watts(Read(_systemPower, uncapped: true));
        DiskRead = Read(_read);
        DiskWrite = Read(_write);
        DiskActivity = Read(_idle) is { } idle ? Math.Clamp(100f - idle, 0, 100) : null;

        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        MemoryLoad = null;
        if (GlobalMemoryStatusEx(ref memory) && memory.Total > 0 && memory.Available <= memory.Total)
        {
            RamTotalGb = (float)(memory.Total / 1073741824d);
            MemoryLoad = (float)((memory.Total - memory.Available) * 100d / memory.Total);
        }
    }

    internal static float? Watts(float? milliwatts) =>
        milliwatts is > 0 and <= 4_000_000 ? milliwatts / 1000f : null;

    private float? ReadCpuTimes()
    {
        if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)) return null;
        ulong total = kernel + user;
        float? result = null;
        if (_previousTotal != 0 && total > _previousTotal && idle >= _previousIdle)
            result = BusyPercent(idle - _previousIdle, total - _previousTotal);
        _previousTotal = total;
        _previousIdle = idle;
        return result;
    }

    internal static float? BusyPercent(ulong idle, ulong total) =>
        total == 0 || idle > total ? null : (float)((total - idle) * 100d / total);

    public bool SmbAvailable => _collected && (_smbClientRead != IntPtr.Zero || _smbServerRead != IntPtr.Zero ||
        _smbClientWrite != IntPtr.Zero || _smbServerWrite != IntPtr.Zero);

    public (long UpBytes, long DownBytes) GetEstimatedSmbBytes(double seconds)
    {
        double up = (Read(_smbClientWrite) ?? 0) + (Read(_smbServerWrite) ?? 0);
        double down = (Read(_smbClientRead) ?? 0) + (Read(_smbServerRead) ?? 0);
        return ((long)(up * seconds), (long)(down * seconds));
    }

    private IntPtr Add(string name) => PdhAddEnglishCounterW(_query, name, 0, out var counter) == 0
        ? counter : IntPtr.Zero;

    private float? Read(IntPtr counter, bool uncapped = false)
    {
        const uint formatDouble = 0x200, noCap100 = 0x8000;
        if (!_collected || counter == IntPtr.Zero ||
            PdhGetFormattedCounterValue(counter, formatDouble | (uncapped ? noCap100 : 0), IntPtr.Zero, out var value) != 0 ||
            value.Status > 1 || !double.IsFinite(value.Number) || value.Number < 0) return null;
        return (float)value.Number;
    }

    public void Dispose()
    {
        _enabled = null;
        if (_query != IntPtr.Zero) _ = PdhCloseQuery(_query);
        _query = _processorTime = _clockRatio = _clockBase = _read = _write = _idle = IntPtr.Zero;
        _smbClientRead = _smbClientWrite = _smbServerRead = _smbServerWrite = IntPtr.Zero;
        _package = _systemPower = IntPtr.Zero;
        PackagePower = SystemPower = null;
        _collected = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue { public uint Status; public double Number; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Total, Available, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, Extended;
    }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);
    [DllImport("kernel32.dll")] private static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(string? source, nuint user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, nuint user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format,
        IntPtr type, out CounterValue value);
}
