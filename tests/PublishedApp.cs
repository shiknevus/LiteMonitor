using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr FindResourceW(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32.dll")] private static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] private static extern IntPtr LockResource(IntPtr resource);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);

    // Inspect the final PE resource. A correct intermediate XML and file
    // version are both possible when the SDK embeds its generic manifest.
    private static void PublishedManifest(string path)
    {
        var file = new FileInfo(path);
        const uint dataFile = 2, imageResource = 32;
        var module = LoadLibraryExW(file.FullName, IntPtr.Zero, dataFile | imageResource);
        Check(module != IntPtr.Zero, "Open executable as data");
        try
        {
            var resource = FindResourceW(module, 1, 24);
            Check(resource != IntPtr.Zero, "Embedded application manifest");
            uint size = SizeofResource(module, resource);
            var pointer = LockResource(LoadResource(module, resource));
            Check(size is > 0 and < 1_048_576 && pointer != IntPtr.Zero, "Manifest data");
            var bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            using var input = new MemoryStream(bytes);
            var xml = XDocument.Load(input);
            var identity = xml.Descendants(XName.Get("assemblyIdentity", "urn:schemas-microsoft-com:asm.v1")).Single();
            var privileges = xml.Descendants(XName.Get("requestedExecutionLevel", "urn:schemas-microsoft-com:asm.v3")).Single();
            var version = FileVersionInfo.GetVersionInfo(file.FullName).FileVersion;
            Check((string?)identity.Attribute("name") == "LiteMonitor.app" &&
                (string?)identity.Attribute("version") == version, "Embedded identity matches executable version");
            Check((string?)privileges.Attribute("level") == "asInvoker" &&
                (string?)privileges.Attribute("uiAccess") == "false", "No automatic elevation or UI access");
            Console.WriteLine($"Embedded manifest {version}, asInvoker, uiAccess=false");
        }
        finally { FreeLibrary(module); }
    }

    // Exercise the actual bundle in isolation, leaving a user's running copy,
    // settings, autostart and traffic files untouched.
    private static void PublishedApp(string path)
    {
        var source = new FileInfo(path);
        Check(source.Exists && source.Name == "LiteMonitor.exe", "Specify a published LiteMonitor.exe");
        Check(FileVersionInfo.GetVersionInfo(source.FullName).ProductName == "LiteMonitor 胶囊灵动岛", "Expected island build");
        var dir = Directory.CreateTempSubdirectory("LiteMonitor-Bundle-");
        string log = Path.Combine(dir.FullName, "LiteMonitor_Error.log");
        try
        {
            var exe = source.CopyTo(Path.Combine(dir.FullName, source.Name));
            // Keep the temporary panel away from the actual pointer. A hovered
            // island is supposed to stay open after activation.
            var area = Screen.PrimaryScreen!.WorkingArea;
            string side = Cursor.Position.X < area.Left + area.Width / 2 ? "top_right" : "top_left";
            File.WriteAllText(Path.Combine(dir.FullName, "settings.json"), $$"""
                {"FloatBarPosition":"{{side}}","FloatBarMinimal":false,"CompactLeft":"NET.Down",
                 "CompactRight":"NET.Up","FloatBarScale":80,"RefreshMs":100,
                 "MonitorItems":[{"Key":"CPU.Load"},{"Key":"MEM.Percent"}],"TrackDailyTraffic":false}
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
                using var other = Process.Start(info) ?? throw new InvalidOperationException("Activation failed");
                try { Check(other.WaitForExit(5000) && other.ExitCode == 0, "Second launch exits cleanly"); }
                finally { StopTestProcess(other); }
                Check(SpinWait.SpinUntil(() => GetWindowRect(window, out var open) &&
                    open.Bottom - open.Top > idle.Bottom - idle.Top, 2000), "Second launch reveals the hidden island");
                Check(!app.HasExited && FindIsland(app) == window && !IsHungAppWindow(window), "Same instance survives activation");
                Check(SpinWait.SpinUntil(() => GetWindowRect(window, out var returned) &&
                    returned.Bottom - returned.Top == idle.Bottom - idle.Top, 5500), "After activation the island hides again");
            }
            finally
            {
                try
                {
                    var hwnd = FindIsland(app);
                    if (hwnd != IntPtr.Zero) PostMessage(hwnd, 16, IntPtr.Zero, IntPtr.Zero);
                    Check(app.WaitForExit(15000) && app.ExitCode == 0, $"Application should exit cleanly, process {app.Id}");
                }
                finally { StopTestProcess(app); }
            }
            Check(!File.Exists(log) || !File.ReadAllText(log).Split('\n').Any(line =>
                line.Contains("] Startup ") || line.Contains("] UI ") || line.Contains("] Worker ")), "Unexpected application crash");
            Check(!dir.EnumerateFiles("*.tmp").Any(), "No unfinished data writes");
        }
        finally
        {
            if (File.Exists(log)) Console.Error.WriteLine(File.ReadAllText(log));
            // The only target is the private directory created above, even if
            // Process.Start or an assertion failed before a window appeared.
            foreach (var file in dir.EnumerateFiles()) file.Delete();
            dir.Delete();
        }
    }

    private static void StopTestProcess(Process process)
    {
        if (process.HasExited) return;
        process.Kill();
        process.WaitForExit(5000);
    }
}
