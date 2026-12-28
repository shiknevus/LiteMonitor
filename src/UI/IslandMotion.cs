using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiteMonitor.src.UI;

/// <summary>Elapsed-time animation. Reversing halfway starts at the current position.</summary>
internal sealed class IslandMotion
{
    private double _start, _duration;
    private float _from;

    public float Value { get; private set; }
    public float Target { get; private set; }
    public bool Moving => Value != Target;

    public void Set(bool open, double now, bool animate, int duration)
    {
        float target = open ? 1 : 0;
        if (!animate) { Value = Target = target; return; }
        if (target == Target) return;
        Advance(now);
        _from = Value;
        Target = target;
        _start = now;
        _duration = Math.Max(60, duration * Math.Sqrt(Math.Abs(Target - _from)));
    }

    public void Advance(double now)
    {
        if (!Moving) return;
        float t = (float)Math.Clamp((now - _start) / _duration, 0, 1);
        float remainder = 1 - t;
        // A quick departure followed by a soft landing, with no overshoot.
        float eased = 1 - remainder * remainder * remainder * (1 + 1.5f * t);
        Value = t >= 1 ? Target : Math.Clamp(_from + (Target - _from) * eased, 0, 1);
    }
}

/// <summary>
/// Wait for the compositor off the UI thread. At most one frame can be queued.
/// The worker blocks on an event whenever the island is stationary.
/// </summary>
internal sealed class CompositionClock(Control host, Action draw) : IDisposable
{
    private readonly AutoResetEvent _next = new(false);
    private Thread? _thread;
    private volatile bool _disposed;
    private bool _active;
    private int _scheduled;

    public void Start()
    {
        if (_disposed || _active) return;
        _active = true;
        if (_thread == null)
        {
            _thread = new Thread(WaitForFrame) { IsBackground = true, Name = "LiteMonitor animation" };
            _thread.Start();
        }
        Schedule();
    }

    private void Schedule()
    {
        if (Interlocked.Exchange(ref _scheduled, 1) == 0) _next.Set();
    }

    public void Stop() => _active = false;

    private void WaitForFrame()
    {
        try
        {
            while (true)
            {
                _next.WaitOne();
                if (_disposed) return;
                long start = Stopwatch.GetTimestamp();
                int status;
                try { status = DwmFlush(); }
                catch (DllNotFoundException) { status = -1; }
                // Some remote desktops have no synchronized compositor.
                if (status != 0 || Stopwatch.GetElapsedTime(start).TotalMilliseconds < 0.3)
                    Thread.Sleep(8);
                if (_disposed) return;
                try { host.BeginInvoke(Present); }
                catch (InvalidOperationException)
                {
                    Volatile.Write(ref _scheduled, 0);
                    if (_disposed) return;
                }
            }
        }
        finally { _next.Dispose(); }
    }

    private void Present()
    {
        Volatile.Write(ref _scheduled, 0);
        if (_disposed || !_active) return;
        draw();
        if (_active && !_disposed) Schedule();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _active = false;
        if (_thread == null) _next.Dispose();
        else
        {
            // The worker may have exited between the volatile write and Set.
            try { _next.Set(); } catch (ObjectDisposedException) { }
        }
    }

    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
}
