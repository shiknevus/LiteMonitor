using System.Diagnostics;
using System.Net.NetworkInformation;
using LiteMonitor.src.Core;

namespace LiteMonitor.src.SystemServices;

/// <summary>
/// Network speed and daily totals share one native byte counter. A new interface,
/// resume or counter reset establishes a baseline, never a synthetic burst.
/// Only the sampling thread accesses the adapters.
/// </summary>
internal sealed class NetworkManager : IDisposable
{
    private sealed class Adapter(NetworkInterface nic)
    {
        public NetworkInterface Nic { get; } = nic;
        public bool Virtual { get; } = IsVirtual(nic.Description) || IsVirtual(nic.Name);
        public ByteSample? Previous;
        public Transfer Change;
        public double Activity;
    }

    internal readonly record struct ByteSample(long Up, long Down, long Timestamp);
    internal readonly record struct Transfer(long Up, long Down, double Seconds)
    {
        public float UpRate => Seconds > 0 ? (float)(Up / Seconds) : 0;
        public float DownRate => Seconds > 0 ? (float)(Down / Seconds) : 0;
    }

    private Adapter[] _adapters = [];
    private Task<NetworkInterface[]>? _scan;
    private Adapter? _selected;
    private int _invalidated = 1;
    private long _nextScan;
    private long _nextSelection;
    private long _lastRead;
    private (float? Up, float? Down) _lastRates;
    private string _preferred = "";

    public string SelectedName => _selected?.Nic.Name ?? "";
    public string[] Names { get; private set; } = [];

    public NetworkManager() => NetworkChange.NetworkAddressChanged += OnNetworkChanged;

    public void Invalidate() => Interlocked.Exchange(ref _invalidated, 1);
    private void OnNetworkChanged(object? sender, EventArgs args) => Invalidate();

    internal static Transfer Delta(ByteSample? previous, ByteSample current)
    {
        if (previous is not { } before) return default;
        double seconds = Stopwatch.GetElapsedTime(before.Timestamp, current.Timestamp).TotalSeconds;
        if (seconds <= 0 || seconds > 10 || current.Up < before.Up || current.Down < before.Down)
            return default;
        return new Transfer(current.Up - before.Up, current.Down - before.Down, seconds);
    }

    public (float? Up, float? Down) Update(Settings cfg, PerformanceCounterManager counters)
    {
        long timestamp = Stopwatch.GetTimestamp();
        // An edit can request another sample just a few microseconds later.
        // Preserve both the byte baseline and the previously displayed rate.
        if (_lastRead != 0 && Stopwatch.GetElapsedTime(_lastRead, timestamp).TotalMilliseconds < 40 &&
            cfg.PreferredNetwork == _preferred) return _lastRates;
        _lastRead = timestamp;
        return _lastRates = ReadAdapters(cfg, counters);
    }

    private (float? Up, float? Down) ReadAdapters(Settings cfg, PerformanceCounterManager counters)
    {
        long now = Environment.TickCount64;
        UpdateAdapters(cfg, now);

        if (_adapters.Length == 0) return (null, null);
        bool rank = now >= _nextSelection || _selected?.Previous == null;
        foreach (var adapter in _adapters)
        {
            // Read the selected counter at display cadence. Other devices
            // only need a fresh activity estimate when ranking candidates.
            if (adapter != _selected && !rank) continue;
            try
            {
                var stats = adapter.Nic.GetIPStatistics();
                var sample = new ByteSample(stats.BytesSent, stats.BytesReceived, Stopwatch.GetTimestamp());
                var change = Delta(adapter.Previous, sample);
                adapter.Previous = sample;
                adapter.Change = change;
                adapter.Activity += (change.UpRate + change.DownRate - adapter.Activity) *
                    (1 - Math.Exp(-change.Seconds / 1.5));
            }
            catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException)
            {
                adapter.Change = default;
                adapter.Previous = null;
                adapter.Activity = 0;
                _nextScan = Math.Min(_nextScan, now + 1000);
            }
        }

        if (rank)
        {
            _nextSelection = now + 1500;
            var preferred = _adapters.FirstOrDefault(a => a.Previous != null && Matches(a.Nic, _preferred));
            var best = preferred ?? _adapters.Where(a => !a.Virtual && a.Previous != null).MaxBy(a => a.Activity)
                ?? _adapters.Where(a => a.Previous != null).MaxBy(a => a.Activity);
            if (best != _selected &&
                (preferred != null || _selected?.Previous == null || _selected.Virtual ||
                 best?.Activity > _selected.Activity * 1.25 + 512))
                _selected = best;
        }

        if (_selected?.Previous == null) return (null, null);
        var delta = _selected.Change;
        if (delta.Seconds <= 0) return (null, null);
        long up = delta.Up, down = delta.Down;
        if (cfg.IgnoreSmbTraffic)
        {
            var smb = counters.GetEstimatedSmbBytes(delta.Seconds);
            up = Math.Max(0, up - smb.UpBytes);
            down = Math.Max(0, down - smb.DownBytes);
        }
        TrafficLogger.Current.AddTraffic(up, down);
        return (delta.UpRate, delta.DownRate);
    }

    private void UpdateAdapters(Settings cfg, long now)
    {
        // Enumerating Windows interfaces can block for tens of milliseconds.
        // Keep using the current counters while one background scan completes.
        if (_scan == null && (Interlocked.Exchange(ref _invalidated, 0) != 0 || now >= _nextScan))
            _scan = Task.Run(() => NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToArray());

        bool changed = _preferred != cfg.PreferredNetwork;
        if (_scan is { IsCompleted: true } scan)
        {
            _scan = null;
            if (scan.IsCompletedSuccessfully)
            {
                var previous = _adapters;
                _adapters = scan.Result.Select(n =>
                {
                    var old = previous.FirstOrDefault(a => a.Nic.Id == n.Id);
                    return new Adapter(n) { Previous = old?.Previous, Activity = old?.Activity ?? 0 };
                }).ToArray();
                var names = _adapters.Select(a => a.Nic.Name).ToArray();
                if (!Names.SequenceEqual(names)) Names = names;
                changed = true;
            }
            else Debug.WriteLine(scan.Exception);
            _nextScan = now + (!scan.IsCompletedSuccessfully || _adapters.Length == 0 ? 3000 : 60000);
        }
        if (!changed) return;
        _preferred = cfg.PreferredNetwork;
        _nextSelection = 0;
        _selected = _adapters.FirstOrDefault(a => Matches(a.Nic, _preferred))
            ?? _adapters.FirstOrDefault(a => !a.Virtual && a.Nic.Id == _selected?.Nic.Id)
            ?? _adapters.FirstOrDefault(a => !a.Virtual && Matches(a.Nic, cfg.LastAutoNetwork))
            ?? _adapters.FirstOrDefault(a => !a.Virtual && HasGateway(a.Nic))
            ?? _adapters.FirstOrDefault(a => !a.Virtual)
            ?? _adapters.FirstOrDefault();
    }

    private static bool HasGateway(NetworkInterface nic)
    {
        try { return nic.GetIPProperties().GatewayAddresses.Count > 0; }
        catch (NetworkInformationException) { return false; }
    }

    private static bool Matches(NetworkInterface nic, string? name) =>
        !string.IsNullOrEmpty(name) && (nic.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
        nic.Description.Equals(name, StringComparison.OrdinalIgnoreCase) || nic.Id.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] VirtualNames =
        ["virtual", "vmware", "hyper-v", "hyper v", "vbox", "loopback", "tunnel", "tap-", "tun", "bluetooth", "zerotier", "tailscale", "wan miniport"];
    private static bool IsVirtual(string name) =>
        VirtualNames.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase));

    public void Dispose() => NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
}
