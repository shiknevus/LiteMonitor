using Microsoft.Win32;
using LiteMonitor.src.Core;

namespace LiteMonitor.src.SystemServices;

internal enum StartupState { Off, Enabled, Legacy, OtherCopy, Unknown }

/// <summary>New registrations are per-user and run with normal desktop rights.
/// Never replace a registration belonging to another portable copy.</summary>
internal static class AutoStart
{
    private const string TaskName = "LiteMonitor_AutoStart";
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LiteMonitor";
    private static string Executable => Environment.ProcessPath ?? Application.ExecutablePath;

    internal static bool Owns(string? command, string executable)
    {
        if (string.IsNullOrWhiteSpace(command) || !Path.IsPathFullyQualified(executable)) return false;
        string actual = command.Trim();
        if (actual.StartsWith('"') && actual.EndsWith('"') && actual.Length > 1) actual = actual[1..^1];
        return actual.Equals(executable, StringComparison.OrdinalIgnoreCase);
    }

    internal static StartupState Classify(string? run, string? legacy, string executable)
    {
        if (Owns(run, executable)) return StartupState.Enabled;
        if (Owns(legacy, executable)) return StartupState.Legacy;
        return run != null || legacy != null ? StartupState.OtherCopy : StartupState.Off;
    }

    public static StartupState Query()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            string? run = ReadRun(key);
            if (run != null) return Classify(run, null, Executable);
            return Classify(null, LegacyCommand(), Executable);
        }
        catch (Exception ex)
        {
            Diagnostics.Report("检查开机启动", ex);
            return StartupState.Unknown;
        }
    }

    private static string? ReadRun(RegistryKey? key) =>
        key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString();

    // Task Scheduler's typed result distinguishes an absent legacy task from
    // a timeout, permission failure, or a task owned by another installation.
    private static string? LegacyCommand(bool remove = false)
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        dynamic root = service.GetFolder(@"\");
        dynamic task;
        try { task = root.GetTask(TaskName); }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { return null; }
        dynamic actions = task.Definition.Actions;
        if ((int)actions.Count != 1 || (int)actions[1].Type != 0 ||
            !string.IsNullOrWhiteSpace((string?)actions[1].Arguments)) return "<other>";
        string command = actions[1].Path;
        bool enabled = task.Enabled;
        if (remove && Owns(command, Executable)) root.DeleteTask(TaskName, 0);
        return enabled ? command : null;
    }

    public static void Set(bool enabled)
    {
        var state = Query();
        if (state == StartupState.Unknown) throw new InvalidOperationException("无法确认启动项状态，未更改启动项。");
        if (state == StartupState.OtherCopy) throw new InvalidOperationException("启动项属于另一份 LiteMonitor，未更改。");
        if ((state != StartupState.Off) == enabled) return;
        if (!enabled)
        {
            RemoveOwned();
            if (Query() is StartupState.Enabled or StartupState.Legacy or StartupState.Unknown)
                throw new InvalidOperationException("未能关闭启动项，请使用创建旧版任务时的账户和权限重试。");
            return;
        }

        string path = Executable;
        if (new Uri(path).IsUnc || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new InvalidOperationException("开机启动需要本地目录。");
        if (!Path.GetFileName(path).Equals("LiteMonitor.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请直接运行 LiteMonitor.exe 后设置开机启动。");
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        if (ReadRun(key) != null) throw new InvalidOperationException("启动项已发生变化，请重新打开设置。");
        key.SetValue(ValueName, "\"" + path + "\"", RegistryValueKind.String);
        if (!Owns(ReadRun(key), path)) throw new InvalidOperationException("未能写入开机启动项。");
    }

    public static void RemoveOwned()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        if (key != null && Owns(ReadRun(key), Executable)) key.DeleteValue(ValueName, throwOnMissingValue: false);
        _ = LegacyCommand(remove: true);
    }
}
