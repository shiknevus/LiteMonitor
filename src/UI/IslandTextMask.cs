using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace LiteMonitor.src.UI;

internal enum IslandTextKind { Label, Number, Unit }

/// <summary>Grayscale glyph coverage for a transparent, layered window.</summary>
internal sealed class IslandTextMask : IDisposable
{
    private readonly Dictionary<(int Color, IslandTextKind Kind), uint[]> _palettes = new();
    private readonly Dictionary<(Font Font, char Glyph), float> _advances = new();
    private uint[] _pixels = [];
    private Bitmap? _mask;
    private Graphics? _layer;

    // Each renderer has a fixed set of foreground colors. Build the premultiplied
    // alpha ramp once per color, so only the text needs a contrast adjustment.
    private uint[] Palette(Color color, IslandTextKind kind)
    {
        var key = (color.ToArgb(), kind);
        if (_palettes.TryGetValue(key, out var palette)) return palette;
        palette = new uint[256];
        for (int i = 0; i < palette.Length; i++)
        {
            // Preserve light edges on bright digits. Unit strokes stay lighter
            // and Chinese labels keep their original small-text contrast.
            float coverage = kind switch
            {
                IslandTextKind.Number => MathF.Sqrt(i * 255f),
                IslandTextKind.Unit => 255f * MathF.Pow(i / 255f, 0.65f),
                _ => Math.Clamp((i - 27) * 1.4f, 0, 255)
            };
            int a = (int)Math.Round(coverage * color.A / 255);
            int Channel(int c) => (c * a + 127) / 255;
            palette[i] = (uint)(a << 24 | Channel(color.R) << 16 | Channel(color.G) << 8 | Channel(color.B));
        }
        return _palettes[key] = palette;
    }

    // GDI+ does not expose the OpenType tabular-nums switch. Place digits in
    // cells as wide as '0', keeping the natural advances of decimal points and signs.
    private float Advance(Graphics g, Font font, char glyph, StringFormat format)
    {
        if (_advances.TryGetValue((font, glyph), out float width)) return width;
        return _advances[(font, glyph)] = g.MeasureString(glyph.ToString(), font, PointF.Empty, format).Width;
    }

    public int MeasureNumber(Graphics g, string text, Font font, StringFormat format)
    {
        float width = 0;
        foreach (char c in text) width += Advance(g, font, char.IsAsciiDigit(c) ? '0' : c, format);
        return (int)MathF.Round(width);
    }

    private void DrawNumber(Graphics g, string text, Font font, Size size, StringFormat format)
    {
        float digit = Advance(g, font, '0', format);
        float x = 0;
        for (int i = 0; i < text.Length; i++)
        {
            float natural = Advance(g, font, text[i], format);
            float step = char.IsAsciiDigit(text[i]) ? digit : natural;
            var box = new RectangleF(x + (step - natural) / 2, 0, size.Width, size.Height);
            g.DrawString(text.AsSpan(i, 1), font, Brushes.White, box, format);
            x += step;
        }
    }

    public void Draw(Graphics target, string text, Font font, Color color, Rectangle area, StringFormat format,
        IslandTextKind kind = IslandTextKind.Label)
    {
        if (area.Width <= 0 || area.Height <= 0) return;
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
        }
        _layer!.Clear(Color.Transparent);
        bool label = kind == IslandTextKind.Label;
        _layer.TextRenderingHint = label ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.AntiAlias;
        _layer.TextContrast = label ? 2 : 0;
        if (kind == IslandTextKind.Number && MeasureNumber(_layer, text, font, format) <= area.Width)
            DrawNumber(_layer, text, font, area.Size, format);
        else
            _layer.DrawString(text, font, Brushes.White, new Rectangle(Point.Empty, area.Size), format);
        _layer.Flush(FlushIntention.Sync);
        var palette = Palette(color, kind);
        int stride = _mask.Width;
        for (int y = 0; y < area.Height; y++)
        {
            var row = _pixels.AsSpan(y * stride, area.Width);
            if (label)
            {
                for (int x = 0; x < row.Length; x++) row[x] = palette[row[x] >> 24];
                continue;
            }
            // Light horizontal filtering softens fractional edges without
            // blending adjacent scanlines or introducing coloured fringes.
            int left = 0;
            for (int x = 0; x < row.Length; x++)
            {
                int center = (int)(row[x] >> 24);
                int right = x + 1 < row.Length ? (int)(row[x + 1] >> 24) : 0;
                row[x] = palette[(left + 14 * center + right + 8) / 16];
                left = center;
            }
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
