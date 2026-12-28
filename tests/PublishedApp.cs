using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LiteMonitor.Tests;

internal static partial class Program
{
    private delegate bool EnumWindowsCallback(IntPtr hwnd, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder title, int length);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out WindowBounds bounds);
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowBounds { public int Left, Top, Right, Bottom; }

    private static IntPtr FindIsland(Process app)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint owner);
            if (owner != app.Id) return true;
            var title = new StringBuilder(100);
            GetWindowText(hwnd, title, title.Capacity);
            if (title.ToString() != "LiteMonitor 灵动岛") return true;
            found = hwnd;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    // Exercise the actual bundle in isolation, leaving a user's running copy,
    // settings, autostart and traffic files untouched.
    private static void PublishedApp(string path)
    {
        var source = new FileInfo(path);
        Check(source.Exists && source.Name == "LiteMonitor.exe", "Specify a published LiteMonitor.exe");
        Check(FileVersionInfo.GetVersionInfo(source.FullName).ProductName == "LiteMonitor 胶囊灵动岛", "Expected island build");
        var dir = Directory.CreateTempSubdirectory("LiteMonitor-Bundle-");
        var exe = source.CopyTo(Path.Combine(dir.FullName, source.Name));
        File.WriteAllText(Path.Combine(dir.FullName, "settings.json"), """
            {"FloatBarPosition":"top_left","FloatBarMinimal":false,"CompactLeft":"NET.Down",
             "CompactRight":"NET.Up","FloatBarScale":80,"RefreshMs":100}
            """);
        var info = new ProcessStartInfo(exe.FullName)
        {
            UseShellExecute = false, WorkingDirectory = dir.FullName, WindowStyle = ProcessWindowStyle.Hidden
        };
        using var app = Process.Start(info) ?? throw new InvalidOperationException("Launch failed");
        try
        {
            Check(SpinWait.SpinUntil(() => app.HasExited || FindIsland(app) != IntPtr.Zero, 15000) && !app.HasExited,
                "Main window created");
            Thread.Sleep(250);
            var window = FindIsland(app);
            Check(!app.HasExited && window != IntPtr.Zero && !IsHungAppWindow(window), "Main window responsive");
            Check(GetWindowRect(window, out var idle) && idle.Bottom - idle.Top is >= 2 and <= 12, "Startup immediately displays only the edge grip even with previous settings");
            using var other = Process.Start(info)!;
            Check(other.WaitForExit(5000) && other.ExitCode == 0, "Second launch exits cleanly");
            Check(SpinWait.SpinUntil(() => GetWindowRect(window, out var open) &&
                open.Bottom - open.Top > idle.Bottom - idle.Top, 2000), "Second launch reveals the hidden island");
            Check(!app.HasExited && FindIsland(app) == window && !IsHungAppWindow(window), "Same instance survives activation");
            Check(SpinWait.SpinUntil(() => GetWindowRect(window, out var returned) &&
                returned.Bottom - returned.Top == idle.Bottom - idle.Top, 5500), "After activation the island hides again");
        }
        finally
        {
            var hwnd = FindIsland(app);
            if (hwnd != IntPtr.Zero) PostMessage(hwnd, 16, IntPtr.Zero, IntPtr.Zero);
            Check(app.WaitForExit(15000) && app.ExitCode == 0, $"Application should exit cleanly, process {app.Id}");
        }
        string log = Path.Combine(dir.FullName, "LiteMonitor_Error.log");
        Check(!File.Exists(log), $"Unexpected error report at {log}");
        Check(!dir.EnumerateFiles("*.tmp").Any(), "No unfinished data writes");
        foreach (var file in dir.EnumerateFiles()) file.Delete();
        dir.Delete();
    }
}
