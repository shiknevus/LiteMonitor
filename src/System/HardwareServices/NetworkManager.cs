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
    private readonly TrafficLogger _traffic;

    private sealed class Adapter(NetworkInterface nic)
    {
        public NetworkInterface Nic { get; } = nic;
        public bool Virtual { get; } = IsVirtual(nic.Description) || IsVirtual(nic.Name) ||
            (int)nic.NetworkInterfaceType == 53 || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel;
        public ByteSample? Previous;
        public Transfer Change, Counted;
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
    private string _preferred = "", _preferredId = "";
    private string _previousSelection = "";
    private bool _countedLast, _trackRequested, _ambiguous;
    private EventWaitHandle? _capture;
    private long _nextClaim, _nextReadShared;
    private long _smbTime, _smbUp, _smbDown;
    public string SelectedId => _selected?.Nic.Id ?? "";
    private bool SingleAdapter => _adapters.Length == 1;
    public bool SmbAvailable { get; private set; }
    public string? Status { get; private set; }
    public DeviceOption[] Options { get; private set; } = [];

    public string SelectedName => _selected?.Nic.Name ?? "";
    public string[] Names { get; private set; } = [];

    public NetworkManager(TrafficLogger? traffic = null)
    {
        _traffic = traffic ?? TrafficLogger.Current;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }

    public void Invalidate() => Interlocked.Exchange(ref _invalidated, 1);
    private void OnNetworkChanged(object? sender, EventArgs args) => Invalidate();

    internal static Transfer Delta(ByteSample? previous, ByteSample current)
    {
        var change = Countable(previous, current);
        return change.Seconds <= 10 ? change : default;
    }

    internal static Transfer Countable(ByteSample? previous, ByteSample current)
    {
        if (previous is not { } before) return default;
        double seconds = Stopwatch.GetElapsedTime(before.Timestamp, current.Timestamp).TotalSeconds;
        if (seconds <= 0 || current.Up < before.Up || current.Down < before.Down)
            return default;
        return new Transfer(current.Up - before.Up, current.Down - before.Down, seconds);
    }

    public (float? Up, float? Down) Update(Settings cfg, PerformanceCounterManager counters, bool visible = true)
    {
        long timestamp = Stopwatch.GetTimestamp();
        SmbAvailable = SingleAdapter && counters.SmbAvailable;
        if (_smbTime != 0 && cfg.TrackDailyTraffic && cfg.IgnoreSmbTraffic && SmbAvailable)
        {
            double period = Stopwatch.GetElapsedTime(_smbTime, timestamp).TotalSeconds;
            if (period is > 0 and <= 10)
            {
                var estimate = counters.GetEstimatedSmbBytes(period);
                _smbUp += estimate.UpBytes;
                _smbDown += estimate.DownBytes;
            }
        }
        _smbTime = timestamp;
        if (_lastRead != 0 && Stopwatch.GetElapsedTime(_lastRead, timestamp).TotalMilliseconds < (visible ? 40 : 1000)
            && cfg.PreferredNetwork == _preferred && cfg.TrackDailyTraffic == _trackRequested) return _lastRates;
        _trackRequested = cfg.TrackDailyTraffic;
        _lastRead = timestamp;
        try { return _lastRates = ReadAdapters(cfg, timestamp); }
        finally { _smbUp = _smbDown = 0; }
    }

    private bool ClaimTraffic(bool enabled, long now)
    {
        if (!enabled)
        {
            _capture?.Dispose();
            _capture = null;
            _nextClaim = 0;
            return false;
        }
        if (_capture != null) return true;
        if (now < _nextClaim) return false;
        _capture = _traffic.TryClaim();
        if (_capture == null)
        {
            _nextClaim = now + 3000;
            if (now >= _nextReadShared)
            {
                _nextReadShared = now + 60_000;
                ThreadPool.QueueUserWorkItem(_ => _traffic.Load());
            }
        }
        else if (_nextClaim != 0) ThreadPool.QueueUserWorkItem(_ => _traffic.Load());
        return _capture != null;
    }

    public void Pause()
    {
        ClaimTraffic(false, 0);
        _previousSelection = "";
        Status = "累计已暂停";
        _countedLast = false;
        _lastRead = _smbTime = _smbUp = _smbDown = 0;
    }

    // Supply an initial scan in tests without enumerating the machine's adapters.
    internal void AcceptScan(NetworkInterface[] adapters)
    {
        _scan = Task.FromResult(adapters);
        Interlocked.Exchange(ref _invalidated, 0);
    }

    internal (float? Up, float? Down) ReadAdapters(Settings cfg, long timestamp)
    {
        long now = Environment.TickCount64;
        UpdateAdapters(cfg, now);

        if (_adapters.Length == 0 || _ambiguous)
        {
            Pause();
            Status = _ambiguous ? "网卡描述不唯一，请重新选择设备" : "无连接，累计未更新";
            return (null, null);
        }
        bool rank = now >= _nextSelection || _selected?.Previous == null;
        foreach (var adapter in _adapters)
        {
            // Read the selected counter at display cadence. Other devices
            // only need a fresh activity estimate when ranking candidates.
            if (adapter != _selected && !rank) continue;
            try
            {
                var stats = adapter.Nic.GetIPStatistics();
                var sample = new ByteSample(stats.BytesSent, stats.BytesReceived, timestamp);
                adapter.Counted = Countable(adapter.Previous, sample);
                var change = adapter.Counted.Seconds <= 10 ? adapter.Counted : default;
                adapter.Previous = sample;
                adapter.Change = change;
                adapter.Activity += (change.UpRate + change.DownRate - adapter.Activity) *
                    (1 - Math.Exp(-change.Seconds / 1.5));
            }
            catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException)
            {
                adapter.Change = adapter.Counted = default;
                adapter.Previous = null;
                adapter.Activity = 0;
                _nextScan = Math.Min(_nextScan, now + 1000);
            }
        }

        if (rank)
        {
            _nextSelection = now + 1500;
            var preferred = _adapters.FirstOrDefault(a => a.Previous != null && a.Nic.Id == _preferredId);
            var best = preferred ?? _adapters.Where(a => !a.Virtual && a.Previous != null).MaxBy(a => a.Activity)
                ?? _adapters.Where(a => a.Previous != null).MaxBy(a => a.Activity);
            if (best != _selected &&
                (preferred != null || _selected?.Previous == null || _selected.Virtual ||
                 best?.Activity > _selected.Activity * 1.25 + 512))
                _selected = best;
        }

        // Only the adapter selected at the START of the interval may contribute.
        // A newly selected adapter's ranking delta can cover several unrelated seconds.
        string currentId = SelectedId;
        bool switched = _previousSelection != currentId;
        bool recording = ClaimTraffic(cfg.TrackDailyTraffic, now);
        if (_countedLast && recording && _previousSelection.Length != 0)
        {
            var owner = switched ? Array.Find(_adapters, a => a.Nic.Id == _previousSelection) : _selected;
            if (owner?.Counted is { Seconds: > 0 } bytes)
            {
                bool subtract = cfg.IgnoreSmbTraffic && SingleAdapter && SmbAvailable && bytes.Seconds <= 10;
                _traffic.AddTraffic(Math.Max(0, bytes.Up - (subtract ? _smbUp : 0)),
                    Math.Max(0, bytes.Down - (subtract ? _smbDown : 0)), bytes.Seconds);
            }
        }
        Status = !cfg.TrackDailyTraffic ? "累计已暂停" : !recording ? "其他会话负责累计，定期同步" :
            _selected?.Previous == null ? "无连接，累计未更新" :
            switched ? "已切换网卡，重新建立基准" : _selected.Counted.Seconds > 10 ? "长间隔，仅更新累计" :
            _selected.Change.Seconds <= 0 ? "计数器重置，重新建立基准" : null;
        _previousSelection = currentId;
        _countedLast = recording;
        if (switched || _selected?.Previous == null || _selected.Change.Seconds <= 0) return (null, null);
        return (_selected.Change.UpRate, _selected.Change.DownRate);
    }

    private void UpdateAdapters(Settings cfg, long now)
    {
        // Enumerating Windows interfaces can block for tens of milliseconds.
        // Keep using the current counters while one background scan completes.
        if (_scan == null && (Interlocked.Exchange(ref _invalidated, 0) != 0 || now >= _nextScan))
            _scan = Task.Run(() => NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Loopback && HasAddress(n)).ToArray());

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
                var options = _adapters.Select(a => new DeviceOption(a.Nic.Name, a.Nic.Id, a.Nic.Description)).ToArray();
                if (!Options.SequenceEqual(options)) Options = options;
                changed = true;
            }
            else if (scan.Exception != null) Diagnostics.Report("枚举网卡", scan.Exception);
            _nextScan = now + (!scan.IsCompletedSuccessfully || _adapters.Length == 0 ? 3000 : 60000);
        }
        if (!changed) return;
        _preferred = cfg.PreferredNetwork;
        _nextSelection = 0;
        _preferredId = DeviceOption.Resolve(Options, _preferred, out _ambiguous)?.Value ?? "";
        if (_ambiguous) { _selected = null; return; }
        string? last = DeviceOption.Resolve(Options, cfg.LastAutoNetwork, out _)?.Value;
        _selected = _adapters.FirstOrDefault(a => a.Nic.Id == _preferredId)
            ?? _adapters.FirstOrDefault(a => !a.Virtual && a.Nic.Id == _selected?.Nic.Id)
            ?? _adapters.FirstOrDefault(a => !a.Virtual && a.Nic.Id == last)
            ?? _adapters.FirstOrDefault(a => !a.Virtual && HasGateway(a.Nic))
            ?? _adapters.FirstOrDefault(a => !a.Virtual)
            ?? _adapters.FirstOrDefault();
    }

    // .NET 10 also exposes packet filters and intermediate virtual interfaces.
    // Only IP endpoints can own the counters represented by this selection.
    private static bool HasAddress(NetworkInterface nic)
    {
        try { return nic.GetIPProperties().UnicastAddresses.Count > 0; }
        catch (NetworkInformationException) { return false; }
    }

    private static bool HasGateway(NetworkInterface nic)
    {
        try { return nic.GetIPProperties().GatewayAddresses.Count > 0; }
        catch (NetworkInformationException) { return false; }
    }

    private static readonly string[] VirtualNames =
        ["virtual", "vmware", "hyper-v", "hyper v", "vbox", "loopback", "tunnel", "tap-", "tun", "bluetooth", "zerotier", "tailscale", "wan miniport"];
    private static bool IsVirtual(string name) =>
        VirtualNames.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _capture?.Dispose();
    }
}
