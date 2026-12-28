using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI;

// All direct native calls in this assembly target Windows or the installed display driver.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace LiteMonitor;

internal static class Program
{
    internal static readonly Icon AppIcon = new(typeof(Program), "app.ico");

    // Separate portable copies must not wake each other's windows or change
    // each other's scheduled startup task.
    private static readonly string InstanceKey = @"Local\LiteMonitor_Show_" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(AppContext.BaseDirectory.ToUpperInvariant())))[..24];

    [STAThread]
    private static void Main()
    {
        // A borderless tool window may not receive HWND_BROADCAST. An auto-reset
        // event both owns the instance and retains an early activation until Shown.
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceKey, out bool first);
        if (!first)
        {
            activation.Set();
            return;
        }

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => LogCrash(e.Exception, "UI");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception, "Worker");
        try
        {
            ApplicationConfiguration.Initialize();
            TrafficLogger.Current.Load();
            using var island = new FloatBarForm();
            RegisteredWaitHandle? wait = null;
            island.Shown += (_, _) => wait ??= ThreadPool.RegisterWaitForSingleObject(activation,
                static (state, _) => ((FloatBarForm)state!).RequestActivation(), island, Timeout.Infinite, false);
            try { Application.Run(island); }
            finally { wait?.Unregister(null); }
        }
        catch (Exception ex) { LogCrash(ex, "Startup"); }
        finally { TrafficLogger.Current.Save(); }
    }

    private static int _reporting;
    private static void LogCrash(Exception? ex, string source)
    {
        if (ex == null || Interlocked.Exchange(ref _reporting, 1) != 0) return;
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "LiteMonitor_Error.log");
            File.AppendAllText(path, $"[{DateTime.Now:O}] {source} {ex}\n");
            MessageBox.Show($"发生异常，详情已记录到 {path}\n\n{ex.Message}", "LiteMonitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { Volatile.Write(ref _reporting, 0); }
    }
}
