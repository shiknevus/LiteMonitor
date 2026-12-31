using System.Runtime.InteropServices;

namespace LiteMonitor.src.SystemServices;

internal static class Uptime
{
    // Active system time excludes sleep and hibernation. Signing in or restarting
    // Explorer must never reset it. Report unknown if Windows cannot supply it.
    public static float? Seconds => QueryUnbiasedInterruptTime(out ulong ticks)
        ? (float)(ticks / (double)TimeSpan.TicksPerSecond) : null;

    [DllImport("kernel32.dll")] private static extern bool QueryUnbiasedInterruptTime(out ulong ticks);
}
