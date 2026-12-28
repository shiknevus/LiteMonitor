using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiteMonitor.src.SystemServices;

internal static class Uptime
{
    // QueryUnbiasedInterruptTime excludes sleep. Calibrate once after a fast
    // startup, without enumerating processes on the 100 ms sampling path.
    private static long _offset;

    static Uptime() => _ = Task.Run(Calibrate);

    public static float Seconds => (float)(Math.Max(0, ActiveTicks() - Interlocked.Read(ref _offset)) /
        (double)TimeSpan.TicksPerSecond);

    private static long ActiveTicks() => QueryUnbiasedInterruptTime(out ulong ticks)
        ? (long)ticks : Environment.TickCount64 * TimeSpan.TicksPerMillisecond;

    private static void Calibrate()
    {
        long active = ActiveTicks();
        if (Environment.TickCount64 * TimeSpan.TicksPerMillisecond - active < TimeSpan.FromMinutes(30).Ticks) return;
        long first = long.MaxValue;
        foreach (string name in new[] { "explorer", "sihost", "taskhostw" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try { first = Math.Min(first, process.StartTime.ToUniversalTime().Ticks); }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
        }
        if (first == long.MaxValue) return;
        long session = DateTime.UtcNow.Ticks - first;
        if (session > 0 && session <= TimeSpan.FromMinutes(10).Ticks && active > session)
            Interlocked.Exchange(ref _offset, active - session);
    }

    [DllImport("kernel32.dll")] private static extern bool QueryUnbiasedInterruptTime(out ulong ticks);
}
