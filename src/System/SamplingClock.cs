using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LiteMonitor.src.SystemServices;

/// <summary>
/// Wait on absolute stopwatch deadlines using relative, one-shot Windows timers.
/// No spin wait, global timer resolution change or queued catch-up callbacks.
/// </summary>
internal sealed class SamplingClock(Action sample) : IDisposable
{
    private readonly AutoResetEvent _changed = new(false);
    private Thread? _thread;
    private volatile int _milliseconds;
    private volatile bool _disposed;

    public static long Milliseconds => Stopwatch.GetElapsedTime(0).Ticks / TimeSpan.TicksPerMillisecond;

    // The owner starts, changes and stops this clock on the UI thread.
    public void Change(int milliseconds)
    {
        if (_disposed) return;
        _milliseconds = milliseconds;
        if (_thread == null)
        {
            _thread = new Thread(Run) { Name = "LiteMonitor sampling", IsBackground = true };
            _thread.Start();
        }
        else _changed.Set();
    }

    private void Run()
    {
        using var timer = new DeadlineTimer();
        WaitHandle[] signals = [_changed, timer];
        long next = Stopwatch.GetTimestamp();
        while (!_disposed)
        {
            int ms = _milliseconds;
            long period = Stopwatch.Frequency * ms / 1000;
            sample();
            if (_disposed) break;
            next += period;
            long now = Stopwatch.GetTimestamp();
            if (next <= now) next = now + period;
            var remaining = Stopwatch.GetElapsedTime(now, next);
            bool changed = ms <= 250 && timer.Set(remaining.Ticks)
                ? WaitHandle.WaitAny(signals) == 0
                : _changed.WaitOne((int)Math.Ceiling(remaining.TotalMilliseconds));
            if (changed) next = Stopwatch.GetTimestamp();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _changed.Set();
        _thread?.Join();
        _changed.Dispose();
    }

    private sealed class DeadlineTimer : WaitHandle
    {
        public DeadlineTimer()
        {
            const uint highResolution = 0x2, synchronizeAndModify = 0x100002;
            SafeWaitHandle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, highResolution, synchronizeAndModify);
        }

        public bool Set(long ticks)
        {
            long due = -Math.Max(ticks, 1);
            return !SafeWaitHandle.IsInvalid && SetWaitableTimer(SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr callback,
            IntPtr context, bool resume);
    }
}
