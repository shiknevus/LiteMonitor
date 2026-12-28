using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LiteMonitor.src.UI;

/// <summary>A top-down DIB shared directly by GDI+ and UpdateLayeredWindow.</summary>
internal sealed class LayeredBuffer : IDisposable
{
    private IntPtr _memDC = IntPtr.Zero;
    private IntPtr _hBmp = IntPtr.Zero;
    private IntPtr _oldBmp = IntPtr.Zero;
    private Bitmap? _buf;
    private int _bufW, _bufH;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int ULW_ALPHA = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; public POINT(int x, int y) { X = x; Y = y; } }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; } }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes;
        public ushort biBitCount; public uint biCompression; public uint biSizeImage;
        public int biXPelsPerMeter; public int biYPelsPerMeter; public uint biClrUsed; public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    private bool EnsureBuffer(int w, int h)
    {
        if (_buf != null && _bufW == w && _bufH == h) return true;
        ReleaseBuffer();

        IntPtr screenDC = GetDC(IntPtr.Zero);
        try
        {
            _memDC = CreateCompatibleDC(screenDC);
            if (_memDC == IntPtr.Zero) return false;
            var bi = new BITMAPINFO();
            bi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
            bi.bmiHeader.biWidth = w;
            bi.bmiHeader.biHeight = -h; // 自上而下
            bi.bmiHeader.biPlanes = 1;
            bi.bmiHeader.biBitCount = 32;

            _hBmp = CreateDIBSection(_memDC, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (_hBmp == IntPtr.Zero || bits == IntPtr.Zero)
            {
                ReleaseBuffer();
                return false;
            }
            _oldBmp = SelectObject(_memDC, _hBmp);
            if (_oldBmp == IntPtr.Zero || _oldBmp == new IntPtr(-1))
            {
                _oldBmp = IntPtr.Zero;
                ReleaseBuffer();
                return false;
            }

            // GDI+ 直接画进 DIB 内存，省去逐帧拷贝
            _buf = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits);
            _buf.SetResolution(96, 96);
            _bufW = w;
            _bufH = h;
            return true;
        }
        finally
        {
            _ = ReleaseDC(IntPtr.Zero, screenDC);
        }
    }

    private void ReleaseBuffer()
    {
        _buf?.Dispose();
        _buf = null;
        if (_hBmp != IntPtr.Zero)
        {
            if (_oldBmp != IntPtr.Zero) SelectObject(_memDC, _oldBmp);
            DeleteObject(_hBmp);
        }
        if (_memDC != IntPtr.Zero) DeleteDC(_memDC);
        _hBmp = _oldBmp = _memDC = IntPtr.Zero;
        _bufW = _bufH = 0;
    }

    public bool Present(IntPtr handle, Rectangle bounds, Action<Graphics> render)
    {
        int w = bounds.Width, h = bounds.Height;
        if (w <= 0 || h <= 0 || !EnsureBuffer(w, h) || _buf == null) return false;
        using (var graphics = Graphics.FromImage(_buf)) render(graphics);
        var dst = new POINT(bounds.Left, bounds.Top);
        var size = new SIZE(w, h);
        var src = new POINT();
        var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
        return UpdateLayeredWindow(handle, IntPtr.Zero, ref dst, ref size, _memDC, ref src, 0, ref blend, ULW_ALPHA);
    }

    public void Dispose() => ReleaseBuffer();
}
