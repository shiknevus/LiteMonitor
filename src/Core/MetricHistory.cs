namespace LiteMonitor.src.Core;

/// <summary>One minute of observations. Missing values and unobserved intervals
/// do not contribute zeroes. Each point retains the interval in force at the time.</summary>
internal sealed class MetricHistory
{
    internal readonly record struct Sample(long Time, float Value, int PeriodMs, long? Counter);
    private const int Capacity = 640;
    private readonly Sample[] _samples = new Sample[Capacity];
    private int _start;
    public int Count { get; private set; }
    public Sample this[int index] => _samples[(_start + index) % Capacity];

    public void Push(long timestamp, float? value, int periodMs = 0, long? counter = null)
    {
        if (Count > 0 && timestamp < this[Count - 1].Time) Count = 0;
        long cutoff = timestamp - 60_000;
        while (Count > 0 && (Count == Capacity || this[0].Time < cutoff))
        {
            // Clip the partially covered first interval instead of dropping it
            // every time the cadence changes from coarse to fine.
            if (Count < Capacity && Count > 1 && this[1].Time > cutoff && Connected(1))
            {
                _samples[_start] = this[0] with { Time = cutoff };
                break;
            }
            _start = (_start + 1) % Capacity;
            Count--;
        }
        _samples[(_start + Count) % Capacity] = new Sample(timestamp, value ?? float.NaN, periodMs, counter);
        Count++;
    }

    public bool Connected(int index)
    {
        if (index <= 0 || index >= Count) return false;
        var before = this[index - 1];
        var current = this[index];
        long period = Math.Max(before.PeriodMs, current.PeriodMs);
        return float.IsFinite(before.Value) && float.IsFinite(current.Value) &&
            current.Time - before.Time <= (period > 0 ? 3 * period : 15_000);
    }

    // X is elapsed time, not sample index. Snap within a continuous segment,
    // but never bridge a data gap unless a real point is under the cursor.
    public Sample? Nearest(long time, long toleranceMs)
    {
        if (Count == 0) return null;
        int lo = 0, hi = Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (this[mid].Time <= time) lo = mid + 1;
            else hi = mid;
        }
        int index = lo;
        if (lo == Count || lo > 0 && time - this[lo - 1].Time < this[lo].Time - time) index--;
        var sample = this[index];
        if (!float.IsFinite(sample.Value)) return null;
        return Math.Abs(sample.Time - time) <= toleranceMs || Connected(lo) ? sample : null;
    }

    public (float Min, float Max, float Average)? Summary()
    {
        float min = float.PositiveInfinity, max = float.NegativeInfinity, latest = float.NaN;
        long duration = 0;
        double integral = 0;
        for (int i = 0; i < Count; i++)
        {
            var point = this[i];
            if (!float.IsFinite(point.Value)) continue;
            latest = point.Value;
            min = Math.Min(min, latest);
            max = Math.Max(max, latest);
            if (!Connected(i + 1)) continue;
            long elapsed = this[i + 1].Time - point.Time;
            integral += (double)latest * elapsed;
            duration += elapsed;
        }
        return float.IsNaN(latest) ? null : (min, max, duration == 0 ? latest : (float)(integral / duration));
    }

    // Sum only positive differences within continuous segments. Midnight and
    // counter resets must not create a negative daily increment.
    public float Increase()
    {
        double total = 0;
        for (int i = 1; i < Count; i++)
        {
            if (!Connected(i)) continue;
            total += this[i].Counter is long current && this[i - 1].Counter is long previous
                ? Math.Max(0, current - previous) : Math.Max(0, (double)this[i].Value - this[i - 1].Value);
        }
        return (float)total;
    }
}
