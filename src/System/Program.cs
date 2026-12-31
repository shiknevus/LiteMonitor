using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI;
using LiteMonitor.src.SystemServices;

// All direct native calls in this assembly target Windows or the installed display driver.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace LiteMonitor;

internal static class Program
{
    internal static readonly Icon AppIcon = new(typeof(Program), "app.ico");

    // Separate portable copies must not wake each other's windows or change
    // each other's startup entry.
    private static readonly string InstanceKey = @"Local\LiteMonitor_Show_" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(AppContext.BaseDirectory.ToUpperInvariant())))[..24];

    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--sensor-reader", var token, var parent])
        {
            Environment.ExitCode = int.TryParse(parent, out int owner)
                ? SensorBridge.ServeAsync(token, owner).GetAwaiter().GetResult() : 2;
            return;
        }
        if (args is ["--remove-autostart"])
        {
            if (!AppFiles.Installed) return;
            try { AutoStart.RemoveOwned(); }
            catch (Exception ex)
            {
                Diagnostics.Write("卸载时清理启动项", ex.Message);
                Environment.ExitCode = 1;
            }
            return;
        }
        // A borderless tool window may not receive HWND_BROADCAST. An auto-reset
        // event both owns the instance and retains an early activation until Shown.
        try
        {
            using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceKey, out bool first);
            if (!first) { activation.Set(); return; }
            RunDesktop(activation);
        }
        catch (UnauthorizedAccessException ex)
        {
            Environment.ExitCode = 1;
            LogCrash(new InvalidOperationException("无法访问运行实例。若同目录的旧版正在以管理员身份运行，请先从托盘退出旧版。", ex), "启动");
        }
        catch (Exception ex)
        {
            Environment.ExitCode = 1;
            LogCrash(ex, "启动或退出");
        }
    }

    private static void RunDesktop(EventWaitHandle activation)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => LogCrash(e.Exception, "UI");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception, "Worker");
        try
        {
            ApplicationConfiguration.Initialize();
            AppFiles.OfferLegacyImport();
            TrafficLogger.Current.Load();
            using var island = new FloatBarForm();
            RegisteredWaitHandle? wait = null;
            island.Shown += (_, _) => wait ??= ThreadPool.RegisterWaitForSingleObject(activation,
                static (state, _) => ((FloatBarForm)state!).RequestActivation(), island, Timeout.Infinite, false);
            try { Application.Run(island); }
            finally
            {
                wait?.Unregister(null);
                island.Dispose();
                island.WaitForShutdown();
            }
        }
        catch (Exception ex)
        {
            Environment.ExitCode = 1;
            LogCrash(ex, "Startup");
        }
        finally
        {
            var settings = SettingsHelper.Retry();
            var traffic = Task.Run(TrafficLogger.Current.Save);
            if (!Task.WhenAll(settings, traffic).Wait(TimeSpan.FromSeconds(3)) || !settings.Result || !traffic.Result)
            {
                var path = Diagnostics.Write("退出", "配置或流量未能及时保存，原文件已保留。");
                MessageBox.Show("本次设置或新增流量可能未保存。请检查数据目录的权限与文件状态。\n" +
                    (path ?? AppFiles.DirectoryPath), "LiteMonitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    private static int _reporting;
    private static void LogCrash(Exception? ex, string source)
    {
        if (ex == null || Interlocked.Exchange(ref _reporting, 1) != 0) return;
        try
        {
            string? path = Diagnostics.Write(source, ex.ToString());
            string detail = path != null ? $"详情已记录到 {path}" : "无法写入错误日志";
            MessageBox.Show($"发生异常，{detail}\n\n{ex.Message}", "LiteMonitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { Volatile.Write(ref _reporting, 0); }
    }
}
