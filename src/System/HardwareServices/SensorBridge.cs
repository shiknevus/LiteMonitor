using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using LiteMonitor.src.Core;
using Microsoft.Win32.SafeHandles;

namespace LiteMonitor.src.SystemServices;

/// <summary>One optional, session-only reader. The elevated endpoint can only
/// select a subset of the built-in sensors. No paths, commands or settings files
/// are exchanged. Both endpoints check the peer process before accepting data.</summary>
internal sealed class SensorBridge : ISensorProvider
{
    private const string Prefix = "LiteMonitor.Sensors.";
    private const int MaxMessage = 128 * 1024;
    private readonly NamedPipeServerStream _pipe;
    private readonly Process _child;
    private SamplingPlan? _previous;
    private SensorStatus? _status;
    private int _force;

    private sealed record Selection(string[] Keys, string Gpu, string Disk, string LastDisk, int Interval, bool Counters)
    {
        public SamplingPlan Plan()
        {
            if (Keys == null || Keys.Length is < 1 or > 27 ||
                Gpu is not { Length: <= 512 } || Disk is not { Length: <= 512 } || LastDisk is not { Length: <= 512 } ||
                Keys.Any(k => !MetricLabelResolver.Items.Any(item => item.Key == k)))
                throw new InvalidDataException("无效的传感器选择。");
            return new SamplingPlan(new Settings
            {
                MonitorItems = Keys.Select(k => new MonitorItemConfig { Key = k }).ToList(),
                PreferredGpu = Gpu, PreferredDisk = Disk, LastAutoDisk = LastDisk, RefreshMs = Interval,
                UseWinPerCounters = Counters, TrackDailyTraffic = false
            }, false);
        }
    }

    private sealed record Request(Selection? Selection, bool Refresh, SensorDemand Demand);
    private sealed record Reply(long Finished, SensorStatus Status, Dictionary<string, float?> Values,
        Dictionary<string, long> Times, float VramGb, double DurationMs);

    private SensorBridge(NamedPipeServerStream pipe, Process child) => (_pipe, _child) = (pipe, child);

    public static bool IsAdministrator
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static Task<SensorBridge> StartAsync()
    {
        string path = Environment.ProcessPath ?? "";
        if (!Path.GetFileName(path).Equals("LiteMonitor.exe", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(path) || new Uri(path).IsUnc ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new InvalidOperationException("请从本地目录运行 LiteMonitor.exe。");
        return ConnectAsync((token, owner) =>
        {
            var info = new ProcessStartInfo(path)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory
            };
            info.ArgumentList.Add("--sensor-reader");
            info.ArgumentList.Add(token);
            info.ArgumentList.Add(owner.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Process.Start(info) ?? throw new InvalidOperationException("无法启动传感器读取进程。");
        });
    }

    internal static async Task<SensorBridge> ConnectAsync(Func<string, int, Process> launch)
    {
        string token = Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new PipeSecurity();
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        var pipe = NamedPipeServerStreamAcl.Create(Prefix + token, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 8192, 8192, acl);
        Process? child = null;
        try
        {
            child = launch(token, Environment.ProcessId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            if (child.HasExited || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != child.Id)
                throw new IOException("无法验证传感器读取进程。");
            return new SensorBridge(pipe, child);
        }
        catch
        {
            pipe.Dispose();
            child?.Dispose();
            throw;
        }
    }

    public void ForceRefresh() => Interlocked.Exchange(ref _force, 1);

    public SensorFrame Poll(SamplingPlan plan, SensorDemand demand)
    {
        var cfg = plan.Config;
        var selection = plan == _previous ? null : new Selection(plan.Keys, cfg.PreferredGpu, cfg.PreferredDisk,
            cfg.LastAutoDisk, cfg.RefreshMs, cfg.UseWinPerCounters);
        var request = new Request(selection, Interlocked.Exchange(ref _force, 0) != 0, demand);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Send(_pipe, request, timeout.Token).GetAwaiter().GetResult();
        var reply = Receive<Reply>(_pipe, timeout.Token).GetAwaiter().GetResult();
        // JSON constructs fresh arrays for every poll. Keep the visible device
        // list stable so an open selector is not repopulated every 100 ms.
        var status = reply.Status;
        if (_previous == plan && !request.Refresh && _status is { } last &&
            last.Gpus.SequenceEqual(status.Gpus) && last.Disks.SequenceEqual(status.Disks))
        {
            status = status with { Gpus = last.Gpus, Disks = last.Disks };
            if (status == last) status = last;
        }
        _previous = plan;
        _status = status;
        return new SensorFrame(plan, reply.Finished, reply.Values, status, reply.DurationMs)
            { Times = reply.Times, VramGb = reply.VramGb };
    }

    // Entered before the desktop singleton, settings, autostart and traffic initialization.
    internal static async Task<int> ServeAsync(string token, int owner)
    {
        if (!Guid.TryParseExact(token, "N", out _) || owner <= 0 || owner == Environment.ProcessId) return 2;
        Diagnostics.ReaderOnly = true;
        try
        {
            using var parent = Process.GetProcessById(owner);
            using var current = Process.GetCurrentProcess();
            if (parent.SessionId != current.SessionId ||
                !string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                return 2;
            using var pipe = new NamedPipeClientStream(".", Prefix + token, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            await pipe.ConnectAsync(10_000).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != owner || parent.HasExited)
                return 2;
            using var stop = new CancellationTokenSource();
            var work = Task.Run(() => ReadSensors(pipe, stop.Token));
            var exited = parent.WaitForExitAsync(stop.Token);
            var finished = await Task.WhenAny(work, exited).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            if (finished == work) await work.ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is EndOfStreamException or OperationCanceledException) { return 0; }
        catch (Exception) { return 1; }
    }

    private static async Task ReadSensors(PipeStream pipe, CancellationToken stop)
    {
        using var provider = new HardwareValueProvider();
        SamplingPlan? plan = null;
        while (!stop.IsCancellationRequested)
        {
            var request = await Receive<Request>(pipe, stop).ConfigureAwait(false);
            plan = request.Selection?.Plan() ?? plan ?? throw new InvalidDataException();
            if (request.Refresh) provider.ForceRefresh();
            var frame = provider.Poll(plan, request.Demand);
            await Send(pipe, new Reply(frame.Finished, frame.Status, frame.Values, frame.Times,
                frame.VramGb, frame.DurationMs), stop).ConfigureAwait(false);
        }
    }

    private static async Task Send<T>(PipeStream pipe, T message, CancellationToken stop)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        if (body.Length > MaxMessage) throw new InvalidDataException();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await pipe.WriteAsync(header, stop).ConfigureAwait(false);
        await pipe.WriteAsync(body, stop).ConfigureAwait(false);
    }

    private static async Task<T> Receive<T>(PipeStream pipe, CancellationToken stop) where T : class
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, stop).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaxMessage) throw new InvalidDataException();
        var body = new byte[length];
        await pipe.ReadExactlyAsync(body, stop).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(body) ?? throw new InvalidDataException();
    }

    public void Dispose()
    {
        _pipe.Dispose();
        _child.Dispose();
    }

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
}
