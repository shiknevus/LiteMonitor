namespace LiteMonitor.src.Core;

/// <summary>A bounded minute of timestamped samples. Missing readings break the line.</summary>
internal sealed class MetricHistory
{
    internal readonly record struct Sample(long Time, float Value);

    private const int Capacity = 640;
    private readonly Sample[] _samples = new Sample[Capacity];
    private int _start;
    public int Count { get; private set; }
    public Sample this[int index] => _samples[(_start + index) % Capacity];

    public void Push(long timestamp, float? value)
    {
        while (Count > 0 && (Count >= Capacity || timestamp - this[0].Time > 60_000))
        {
            _start = (_start + 1) % Capacity;
            Count--;
        }
        _samples[(_start + Count) % Capacity] = new Sample(timestamp, value ?? float.NaN);
        Count++;
    }

    public (float Min, float Max, float Average)? Summary()
    {
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        int valid = 0;
        double sum = 0;
        for (int i = 0; i < Count; i++)
        {
            float v = this[i].Value;
            if (!float.IsFinite(v)) continue;
            min = Math.Min(min, v);
            max = Math.Max(max, v);
            sum += v;
            valid++;
        }
        return valid == 0 ? null : (min, max, (float)(sum / valid));
    }
}
