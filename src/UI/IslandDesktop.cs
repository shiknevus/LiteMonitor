using System.Runtime.InteropServices;

namespace LiteMonitor.src.UI;

internal static class IslandDesktop
{
    public static Screen ScreenFor(Settings config)
    {
        var displays = Screen.AllScreens;
        var saved = displays.FirstOrDefault(s => s.DeviceName == config.FloatBarScreen);
        return saved ?? Screen.PrimaryScreen ?? displays[0];
    }

    public static int DpiFor(Screen screen, int fallback)
    {
        var bounds = screen.Bounds;
        IntPtr monitor = MonitorFromPoint(new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2), 2);
        return monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0
            ? (int)dpi : fallback;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    public static bool Fullscreen(Screen screen, IntPtr island)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || hwnd == island || hwnd == GetShellWindow() || hwnd == GetDesktopWindow() ||
            IsIconic(hwnd) || !GetWindowRect(hwnd, out var rect)) return false;
        var bounds = screen.Bounds;
        if (rect.Left > bounds.Left || rect.Top > bounds.Top || rect.Right < bounds.Right ||
            rect.Bottom < bounds.Bottom) return false;
        var name = new char[64];
        int length = GetClassName(hwnd, name, name.Length);
        return length > 0 && new string(name, 0, length) is not ("WorkerW" or "Progman" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out WindowRect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] text, int count);
}
