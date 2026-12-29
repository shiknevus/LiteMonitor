using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace LiteMonitor.src.UI;

/// <summary>Sharpen small glyphs without subpixel color fringes on a transparent window.</summary>
internal sealed class IslandTextMask : IDisposable
{
    private readonly Dictionary<int, uint[]> _palettes = new();
    private uint[] _pixels = [];
    private Bitmap? _mask;
    private Graphics? _layer;

    // Each renderer has a fixed set of foreground colors. Build the premultiplied
    // alpha ramp once per color, so only the text needs a contrast adjustment.
    private uint[] Palette(Color color)
    {
        if (_palettes.TryGetValue(color.ToArgb(), out var palette)) return palette;
        palette = new uint[256];
        for (int i = 0; i < palette.Length; i++)
        {
            // Keep the edge antialiased, removing only the faintest fringe.
            float coverage = Math.Clamp((i - 27) * 1.4f, 0, 255);
            int a = (int)Math.Round(coverage * color.A / 255);
            int Channel(int c) => (c * a + 127) / 255;
            palette[i] = (uint)(a << 24 | Channel(color.R) << 16 | Channel(color.G) << 8 | Channel(color.B));
        }
        return _palettes[color.ToArgb()] = palette;
    }

    public void Draw(Graphics target, string text, Font font, Color color, Rectangle area, StringFormat format)
    {
        // Share one scratch surface across all readings and frames. No bitmap scaling.
        if (_mask == null || _mask.Width < area.Width || _mask.Height < area.Height)
        {
            int width = Math.Max(area.Width, _mask?.Width ?? 128);
            int height = Math.Max(area.Height, _mask?.Height ?? 48);
            ReleaseSurface();
            _pixels = GC.AllocateArray<uint>(checked(width * height), pinned: true);
            _mask = new Bitmap(width, height, width * 4, PixelFormat.Format32bppPArgb,
                Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0));
            _layer = Graphics.FromImage(_mask);
            _layer.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            _layer.TextContrast = 2;
        }
        _layer!.Clear(Color.Transparent);
        _layer.DrawString(text, font, Brushes.White, new Rectangle(Point.Empty, area.Size), format);
        _layer.Flush(FlushIntention.Sync);
        var palette = Palette(color);
        int stride = _mask.Width;
        for (int y = 0; y < area.Height; y++)
        {
            var row = _pixels.AsSpan(y * stride, area.Width);
            for (int x = 0; x < row.Length; x++) row[x] = palette[row[x] >> 24];
        }
        target.DrawImage(_mask, area, 0, 0, area.Width, area.Height, GraphicsUnit.Pixel);
        GC.KeepAlive(_pixels);
    }

    private void ReleaseSurface()
    {
        _layer?.Dispose();
        _mask?.Dispose();
        GC.KeepAlive(_pixels);
        _layer = null;
        _mask = null;
        _pixels = [];
    }

    public void Dispose() => ReleaseSurface();
}
