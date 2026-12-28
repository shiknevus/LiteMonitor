using System.Runtime.InteropServices;
using System.Text;

namespace LiteMonitor.src.SystemServices;

/// <summary>
/// Query only the NVIDIA properties shown in the island. Never guess which
/// board index corresponds to an LHM device on a multi-NVIDIA machine.
/// </summary>
internal sealed class NvidiaReader : IDisposable
{
    private IntPtr _device;
    private bool _initialized;
    private long _retryAt;
    private string? _name;
    public bool IsOpen => _device != IntPtr.Zero;

    public bool TryOpen(string selectedName)
    {
        if (_device != IntPtr.Zero && _name == selectedName) return true;
        if (Environment.TickCount64 < _retryAt) return false;
        _retryAt = Environment.TickCount64 + 60_000;
        Dispose();
        try
        {
            if (nvmlInit_v2() != 0) return false;
            _initialized = true;
            if (nvmlDeviceGetCount_v2(out uint count) != 0 || count != 1 ||
                nvmlDeviceGetHandleByIndex_v2(0, out var device) != 0) return false;
            var buffer = new byte[128];
            if (nvmlDeviceGetName(device, buffer, (uint)buffer.Length) != 0) return false;
            int length = Array.IndexOf(buffer, (byte)0);
            if (length <= 0 || !string.Equals(Encoding.UTF8.GetString(buffer, 0, length).Trim(),
                selectedName.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;

            _device = device;
            _name = selectedName;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
        finally
        {
            if (_device == IntPtr.Zero) Dispose();
        }
    }

    public float? Read(string key)
    {
        if (_device == IntPtr.Zero) return null;
        try
        {
            switch (key)
            {
                case "GPU.Load" when nvmlDeviceGetUtilizationRates(_device, out var usage) == 0:
                    return usage.Gpu <= 100 ? usage.Gpu : null;
                case "GPU.Temp" when nvmlDeviceGetTemperature(_device, 0, out uint temp) == 0:
                    return temp is > 0 and < 150 ? temp : null;
                case "GPU.Power" when nvmlDeviceGetPowerUsage(_device, out uint power) == 0:
                    return power / 1000f;
                case "GPU.Clock" when nvmlDeviceGetClockInfo(_device, 0, out uint clock) == 0:
                    return clock;
                case "GPU.VRAM" when nvmlDeviceGetMemoryInfo(_device, out var mem) == 0:
                    if (mem.Total == 0 || mem.Used > mem.Total) return null;
                    Settings.DetectedGpuVramTotalGB = (float)(mem.Total / 1073741824d);
                    return (float)(mem.Used * 100d / mem.Total);
            }
        }
        catch (EntryPointNotFoundException) { }
        return null;
    }

    public void Reset()
    {
        Dispose();
        _retryAt = 0;
    }

    public void RetryLater()
    {
        Dispose();
        _retryAt = Environment.TickCount64 + 10_000;
    }

    public void Dispose()
    {
        if (_initialized)
        {
            try { _ = nvmlShutdown(); }
            catch (EntryPointNotFoundException) { }
        }
        _initialized = false;
        _device = IntPtr.Zero;
        _name = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo { public ulong Total, Free, Used; }

    private const string Library = "nvml.dll";
    [DllImport(Library)] private static extern int nvmlInit_v2();
    [DllImport(Library)] private static extern int nvmlShutdown();
    [DllImport(Library)] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport(Library)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport(Library, ExactSpelling = true)] private static extern int nvmlDeviceGetName(IntPtr device, [Out] byte[] name, uint length);
    [DllImport(Library)] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization usage);
    [DllImport(Library)] private static extern int nvmlDeviceGetTemperature(IntPtr device, uint type, out uint value);
    [DllImport(Library)] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint value);
    [DllImport(Library)] private static extern int nvmlDeviceGetClockInfo(IntPtr device, uint type, out uint value);
    [DllImport(Library)] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out MemoryInfo value);
}
