using System.Diagnostics;

namespace LiteMonitor.src.Core;

internal static class AppFiles
{
    public static readonly string UserDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteMonitor");

    // WiX owns this marker. A ZIP remains portable, even on a drive with a custom directory layout.
    public static readonly bool Installed = File.Exists(Path.Combine(AppContext.BaseDirectory, "installed.mode"));
    public static readonly string DirectoryPath = Installed ? UserDirectory : AppContext.BaseDirectory;
    public static string Data(string fileName) => Path.Combine(DirectoryPath, fileName);

    internal static string[] LegacyCandidates(string from, string destination)
    {
        string[] names = ["settings.json", "settings.json.bak", "TrafficHistory.json", "TrafficHistory.json.bak"];
        if (names.Any(name => File.Exists(Path.Combine(destination, name)))) return [];
        return names.Where(name => File.Exists(Path.Combine(from, name))).ToArray();
    }

    public static void OfferLegacyImport()
    {
        if (!Installed) return;
        var sources = LegacyCandidates(AppContext.BaseDirectory, UserDirectory);
        if (sources.Length == 0) return;
        if (MessageBox.Show("检测到旧安装目录中的共享设置或流量记录。是否将它们导入当前用户的个人目录？\n" +
            "仅在确认这些文件属于你时选择“是”。原文件将保留。", "LiteMonitor · 首次使用",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try
        {
            Directory.CreateDirectory(UserDirectory);
            foreach (var name in sources)
                File.Copy(Path.Combine(AppContext.BaseDirectory, name), Data(name), overwrite: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Diagnostics.Report("迁移个人数据", ex, notify: true);
        }
    }
}

/// <summary>Keep repeated driver and storage failures out of the hot path and out of modal dialogs.</summary>
internal static class Diagnostics
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, long> Next = [];
    private static string? _pending;
    public static bool ReaderOnly { get; set; }
    public static event Action<string>? Warning;

    public static string? TakeWarning() => Interlocked.Exchange(ref _pending, null);

    public static void Report(string operation, Exception error, bool notify = false) =>
        Report(operation, error.ToString(), notify ? error.Message : null);

    public static void Storage(string file, LoadState state, string? message)
    {
        if (state is LoadState.Loaded or LoadState.Missing) return;
        string detail = state == LoadState.Recovered ? "主文件缺失或无效，已从备份恢复" :
            $"读取失败，已保留原文件。{message}";
        Report(file, detail, detail);
    }

    public static void SaveFailed(string file, string? message, DateTime? lastSaved)
    {
        string detail = $"无法保存 {file}，请检查目录权限及文件状态。{message}";
        if (lastSaved.HasValue) detail += $" 上次成功保存于 {lastSaved:yyyy-MM-dd HH:mm:ss}。";
        Report("保存 " + file, detail, detail);
    }

    private static void Report(string operation, string detail, string? notice)
    {
        if (ReaderOnly) return;
        lock (Gate)
        {
            long now = Environment.TickCount64;
            if (Next.GetValueOrDefault(operation) > now) return;
            Next[operation] = now + 60_000;
        }
        ThreadPool.QueueUserWorkItem(_ => Write(operation, detail));
        if (notice == null) return;
        if (Warning is { } warn) warn(operation + " · " + notice);
        else Interlocked.Exchange(ref _pending, operation + " · " + notice);
    }

    public static string? Write(string operation, string detail)
    {
        foreach (var dir in new[] { AppFiles.DirectoryPath, AppFiles.UserDirectory })
        {
            try
            {
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "LiteMonitor_Error.log");
                if (File.Exists(file) && new FileInfo(file).Length > 2_000_000)
                    File.Move(file, file + ".old", overwrite: true);
                File.AppendAllText(file, $"[{DateTime.Now:O}] {operation} {detail}\n");
                return file;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { Debug.WriteLine(e); }
        }
        return null;
    }
}
