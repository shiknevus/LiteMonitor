using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;

namespace LiteMonitor.src.UI;

/// <summary>
/// Glyphs are rasterized at the destination DPI. Animation changes the mask,
/// position and opacity of the content, never the scale of a text bitmap.
/// </summary>
internal sealed class IslandRenderer : IDisposable
{
    private readonly Settings _cfg;
    private readonly IslandLayout _layout;
    private readonly Font _number, _numberSmall, _expandedUnit, _expandedLabel, _unit;
    private readonly IslandTextMask _textMask = new();
    private readonly StringFormat _format = new(StringFormat.GenericTypographic)
    {
        FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter,
        LineAlignment = StringAlignment.Center
    };
    private readonly Color _safe, _warn, _crit;
    private readonly Dictionary<string, Reading> _readings = new();
    private readonly Dictionary<string, MetricHistory> _history;
    private Bitmap? _transition;
    private SampleFrame? _sample;
    private readonly record struct Reading(string Value, string Unit, Color Accent, Color Text,
        string Minor = "", string MinorUnit = "")
    {
        public override string ToString() => Minor.Length > 0 ? $"{Value}{Unit} {Minor}{MinorUnit}"
            : Unit.Length > 0 ? $"{Value} {Unit}" : Value;
    }

    private static readonly Color White = Color.FromArgb(247, 249, 252);
    private static readonly Color Muted = Color.FromArgb(184, 193, 205);
    private static readonly Color SecondaryText = Color.FromArgb(213, 221, 232);
    private static readonly Color Quiet = Color.FromArgb(123, 134, 149);
    private static readonly Color Aqua = Color.FromArgb(100, 225, 218);
    private static readonly Color Lilac = Color.FromArgb(182, 158, 255);

    public IslandRenderer(Settings config, IslandLayout layout, Dictionary<string, MetricHistory> history)
    {
        _cfg = config;
        _layout = layout;
        _history = history;
        // Segoe UI Bold keeps equal-width digits in GDI+ even at the compact size.
        _number = FontAt("Segoe UI", 16f * layout.TextScale, FontStyle.Bold);
        _numberSmall = FontAt("Segoe UI", Math.Max(11f, 14f * layout.TextScale), FontStyle.Bold);
        float labelSize = Math.Max(11f, 12f * layout.TextScale);
        _expandedUnit = FontAt("Segoe UI Semibold", labelSize);
        _expandedLabel = FontAt("Microsoft YaHei UI", labelSize);
        _unit = FontAt("Segoe UI", 12f);
        _safe = Settings.ParseColor(config.ColorSafe, Settings.DefaultColorSafe);
        _warn = Settings.ParseColor(config.ColorWarn, Settings.DefaultColorWarn);
        _crit = Settings.ParseColor(config.ColorCrit, Settings.DefaultColorCrit);
    }

    private int Px(float size) => _layout.Px(size);
    private Font FontAt(string family, float size, FontStyle style = FontStyle.Regular) =>
        new(family, Math.Max(1, Px(size)), style, GraphicsUnit.Pixel);

    public bool Apply(SampleFrame? sample, int page)
    {
        _sample = sample;
        bool changed = false;
        foreach (var cell in _layout.Pages[page]) changed |= UpdateReading(cell.Key);
        return changed;
    }

    private Reading FormatReading(string key, float? value, Color accent, Color text)
    {
        if (key == "DASH.Uptime" && value is float seconds && float.IsFinite(seconds))
        {
            var time = MetricUtils.UptimeParts(seconds);
            return new(time.Major, time.MajorUnit, accent, text, time.Minor, time.MinorUnit);
        }
        var (number, unit) = MetricUtils.FormatReading(key, value, _cfg, _sample?.Power.Estimated == true);
        return new(number, unit, accent, text);
    }

    private bool UpdateReading(string key)
    {
        float? value = _sample?.Values.GetValueOrDefault(key);
        int state = value.HasValue && key != "DASH.Uptime" ? MetricUtils.GetState(key, value.Value, _cfg) : 0;
        Color accent = state switch
        {
            MetricUtils.STATE_WARN => _warn,
            MetricUtils.STATE_CRIT => _crit,
            _ when !value.HasValue => Quiet,
            _ when _cfg.ColorSafe != Settings.DefaultColorSafe => _safe,
            _ => key switch
            {
                "NET.Down" or "DATA.DayDown" => Aqua,
                "NET.Up" or "DATA.DayUp" => Lilac,
                "DASH.Uptime" => Muted,
                "SYS.Power" => Color.FromArgb(255, 203, 111),
                "MEM.Percent" => Color.FromArgb(120, 213, 250),
                _ when key.StartsWith("GPU.", StringComparison.Ordinal) => Color.FromArgb(129, 181, 255),
                _ when key.StartsWith("DISK.", StringComparison.Ordinal) => Color.FromArgb(255, 185, 124),
                _ => _safe
            }
        };
        var item = FormatReading(key, value, accent, state != 0 ? accent : value.HasValue ? White : Quiet);
        if (_readings.TryGetValue(key, out var old) && item == old) return false;
        _readings[key] = item;
        return true;
    }

    public string Tooltip(string key)
    {
        if (!_readings.TryGetValue(key, out var reading)) return "";
        string? problem = _sample?.Problem(key);
        string value = problem ?? reading.ToString();
        if (problem == null && key == "SYS.Power" && _sample != null)
        {
            value += "\n" + _sample.Power.Description;
            if (_sample.Power.Estimated) value += "，未计屏幕、风扇等";
        }
        return $"{MetricLabelResolver.GetFriendlyName(key)}  {value}\n单击查看最近 60 秒";
    }

    public Rectangle Bounds(float progress, float detail)
    {
        var grip = _layout.Grip;
        var bar = _layout.Bar;
        // Spread first so the text is already close to its final width as it fades in.
        float spread = 1 - (1 - progress) * (1 - progress);
        return new Rectangle(Lerp(grip.Left, bar.Left, spread), Lerp(grip.Top, bar.Top, progress),
            Lerp(grip.Width, bar.Width, spread),
            Lerp(grip.Height, bar.Height, progress) + (int)Math.Round(_layout.DetailHeight * detail * progress));
    }

    public void Draw(Graphics g, float progress, float detail, int page, IslandHit hover, string? selected)
    {
        Prepare(g);
        if (progress == 0)
        {
            ClearTransition();
            DrawGrip(g, 0.8f);
            return;
        }
        var bounds = Bounds(progress, 0);
        int radius = bounds.Height / 2;
        using var mask = Rounded(bounds, radius, radius);
        using (var brush = new LinearGradientBrush(bounds, Color.FromArgb(253, 23, 26, 32),
                   Color.FromArgb(253, 12, 14, 19), LinearGradientMode.Vertical))
            g.FillPath(brush, mask);
        using (var border = new Pen(Color.FromArgb(58, 150, 163, 181), Math.Max(1f, _layout.Scale)))
            g.DrawPath(border, mask);

        if (progress < 0.25f) DrawGrip(g, 0.8f * (1 - progress / 0.25f));
        float reveal = _layout.SingleRow ? 0.42f : 0.68f;
        if (progress == 1f)
        {
            ClearTransition();
            DrawContent(g, page, hover, selected, detail);
        }
        else if (progress > reveal)
        {
            // Draw expensive vector icons and glyphs just once per transition.
            if (_transition == null)
            {
                _transition = new Bitmap(_layout.Width, _layout.Height, PixelFormat.Format32bppPArgb);
                using var layer = Graphics.FromImage(_transition);
                Prepare(layer);
                DrawContent(layer, page, default, null, 0);
            }
            var st = g.Save();
            g.SetClip(mask, CombineMode.Intersect);
            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(new ColorMatrix { Matrix33 = (progress - reveal) / (1 - reveal) });
            int offsetY = bounds.Top - _layout.BarTop + (bounds.Height - _layout.BarHeight) / 2;
            g.DrawImage(_transition, new Rectangle(0, offsetY, _layout.Width, _layout.Height),
                0, 0, _layout.Width, _layout.Height, GraphicsUnit.Pixel, attributes);
            // Fade the reveal at the curved ends while the capsule grows.
            int edge = Math.Min(bounds.Width / 3, Px(36));
            var shade = Color.FromArgb((int)(255 * Math.Min(1f, (1f - progress) * 20)), 17, 20, 25);
            var left = new Rectangle(bounds.X, bounds.Y, edge, bounds.Height);
            var right = new Rectangle(bounds.Right - edge, bounds.Y, edge, bounds.Height);
            using (var fog = new LinearGradientBrush(left, shade, Color.Transparent, 0f)) g.FillRectangle(fog, left);
            using (var fog = new LinearGradientBrush(right, Color.Transparent, shade, 0f)) g.FillRectangle(fog, right);
            g.Restore(st);
        }
    }

    private static void Prepare(Graphics g)
    {
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.CompositingQuality = CompositingQuality.HighSpeed;
    }

    private void DrawGrip(Graphics g, float alpha)
    {
        var grip = _layout.Grip;
        using var accent = new LinearGradientBrush(grip, Fade(Aqua, alpha), Fade(Lilac, alpha), 0f);
        using var shape = Rounded(grip, grip.Top == 0 ? 0 : grip.Height / 2, grip.Height);
        g.FillPath(accent, shape);
    }

    private void DrawContent(Graphics g, int page, IslandHit hover, string? selected, float detail)
    {
        var cells = _layout.Pages[page];
        using var separator = new Pen(Color.FromArgb(38, Color.White));
        foreach (var cell in cells)
        {
            if (!_readings.TryGetValue(cell.Key, out var reading)) continue;
            Rectangle box = cell.Bounds;
            bool active = selected == cell.Key;
            if (active || hover.Key == cell.Key)
            {
                var highlight = Rectangle.Inflate(box, -Px(3), 0);
                using var path = Rounded(highlight, Px(12), Px(12));
                using var fill = new SolidBrush(active ? Fade(reading.Accent, 0.13f) : Color.FromArgb(17, Color.White));
                g.FillPath(fill, path);
            }

            if (_layout.SingleRow)
            {
                int size = _layout.TextPx(16);
                int inset = Px(9);
                IslandIcons.DrawMetricIcon(g, cell.Key, new Rectangle(box.Left + inset, box.Top + (box.Height - size) / 2,
                    size, size), reading.Accent);
                var numberBox = Rectangle.FromLTRB(box.Left + inset + size + Px(2), box.Top, box.Right - Px(6), box.Bottom);
                DrawValue(g, numberBox, reading);
                g.DrawLine(separator, box.Right, box.Top + Px(6), box.Right, box.Bottom - Px(6));
                continue;
            }

            int glyph = _layout.TextPx(13);
            int top = box.Top + (box.Height - _layout.TextPx(40)) / 2;
            int firstLine = _layout.TextPx(18);
            int space = box.Width - Px(6) - glyph;
            int labelWidth = Math.Min(space - Px(2), Measure(g, cell.Label, _expandedLabel) + Px(1));
            int gap = Math.Min(Px(4), space - labelWidth);
            int x = box.Left + (box.Width - labelWidth - glyph - gap) / 2;
            var icon = new Rectangle(x, top + (firstLine - glyph) / 2, glyph, glyph);
            IslandIcons.DrawMetricIcon(g, cell.Key, icon, reading.Accent);
            TextAt(g, cell.Label, _expandedLabel, SecondaryText,
                new Rectangle(icon.Right + gap, top, labelWidth, firstLine));
            DrawValue(g, new Rectangle(box.Left + Px(3), top + firstLine, box.Width - Px(6), _layout.TextPx(22)),
                reading);
            g.DrawLine(separator, box.Right, box.Top + Px(11), box.Right, box.Bottom - Px(11));
        }
        foreach (var (action, rect) in _layout.Tools)
        {
            bool hot = hover.Action == action;
            if (action == IslandAction.Pin)
            {
                IslandIcons.DrawPinButton(g, rect, _cfg.FloatBarPinned, hot);
                continue;
            }
            var color = hot ? White : Muted;
            if (hot || action == IslandAction.NextPage)
            {
                using var fill = new SolidBrush(Color.FromArgb(hot ? 34 : 18, Color.White));
                using var path = Rounded(rect, rect.Height / 2, rect.Height / 2);
                g.FillPath(fill, path);
            }
            switch (action)
            {
                case IslandAction.Refresh: IslandIcons.DrawRefreshIcon(g, rect, color); break;
                case IslandAction.Settings: IslandIcons.DrawSettingsIcon(g, rect, color); break;
                case IslandAction.Collapse: IslandIcons.DrawCloseIcon(g, rect, color); break;
                case IslandAction.NextPage:
                    TextAt(g, $"{page + 1}/{_layout.Pages.Length} ›", _unit, color, rect, centered: true);
                    break;
            }
        }
        if (detail > 0 && selected != null && _readings.TryGetValue(selected, out var item))
            DrawDetail(g, selected, item, detail);
    }

    // The island and trend view share typography and spacing. Only alignment differs.
    private void DrawValue(Graphics g, Rectangle area, Reading reading, bool centered = true)
    {
        var digits = _number;
        var unit = _expandedUnit;
        bool time = reading.Minor.Length > 0;
        int gap = Math.Max(Px(3), _layout.TextPx(3));
        if (time) gap = Px(1);
        if (reading.Unit.Length == 0) gap = 0;
        int unitWidth = reading.Unit.Length == 0 ? 0 : Measure(g, reading.Unit, unit) + Px(1);
        int minorUnitWidth = time ? Measure(g, reading.MinorUnit, unit) + Px(1) : 0;
        int fixedWidth = gap + unitWidth + (time ? Px(4) + gap + minorUnitWidth : 0);
        int valueWidth = Measure(g, reading.Value, digits);
        int minorWidth = time ? Measure(g, reading.Minor, digits) : 0;
        // Use the spare gap before shrinking a long reading such as a fan speed.
        int overflow = valueWidth + minorWidth + fixedWidth - area.Width;
        if (overflow > 0 && !time && gap > Px(1))
        {
            int saved = Math.Min(overflow, gap - Px(1));
            gap -= saved;
            fixedWidth -= saved;
        }
        if (valueWidth + minorWidth + fixedWidth > area.Width)
        {
            digits = _numberSmall;
            valueWidth = Measure(g, reading.Value, digits);
            if (time) minorWidth = Measure(g, reading.Minor, digits);
        }
        int available = Math.Max(0, area.Width - fixedWidth - minorWidth);
        int x = area.Left + (centered ? Math.Max(0, (available - valueWidth) / 2) : 0);
        int offset = (int)Math.Round((digits.Size - unit.Size) * 0.4f);
        DrawPart(reading.Value, Math.Min(available, valueWidth), reading.Unit, unitWidth);
        if (time)
        {
            x += Px(4);
            DrawPart(reading.Minor, minorWidth, reading.MinorUnit, minorUnitWidth);
        }

        void DrawPart(string number, int width, string suffix, int suffixWidth)
        {
            TextAt(g, number, digits, reading.Text, new Rectangle(x, area.Y, width + 1, area.Height));
            x += width + gap;
            if (suffixWidth == 0) return;
            TextAt(g, suffix, unit, SecondaryText, new Rectangle(x, area.Y + offset, suffixWidth, area.Height));
            x += suffixWidth;
        }
    }

    private void DrawDetail(Graphics g, string key, Reading reading, float progress)
    {
        var bar = _layout.Bar;
        int height = (int)Math.Round((_layout.DetailHeight - Px(6)) * progress);
        if (height < 3) return;
        var capsule = new Rectangle(bar.Left, bar.Bottom + Px(6), bar.Width, height);
        int radius = Math.Min(height / 2, Px(47));
        using var shape = Rounded(capsule, radius, radius);
        using (var fill = new SolidBrush(Color.FromArgb(250, 16, 19, 25))) g.FillPath(fill, shape);
        using (var edge = new Pen(Color.FromArgb(65, 145, 160, 185))) g.DrawPath(edge, shape);
        if (progress < 0.25f) return;
        int rowHeight = _layout.DetailRowHeight;
        int left = bar.Left + Px(43);
        int right = bar.Right - Px(44);
        int top = capsule.Top + Px(11);
        var state = g.Save();
        g.SetClip(shape, CombineMode.Intersect);
        using var separator = new Pen(Color.FromArgb(34, Color.White));
        string caption = MetricLabelResolver.GetFriendlyName(key);
        string? reason = _sample?.Problem(key);
        if (reason != null || !_history.TryGetValue(key, out var history) || history.Summary() is not { } sum)
        {
            TextAt(g, caption, _expandedLabel, White, new Rectangle(left, top, right - left, rowHeight));
            TextAt(g, reason ?? "正在采集数据", _expandedLabel, SecondaryText,
                new Rectangle(left, top + rowHeight, right - left, rowHeight));
            g.Restore(state);
            return;
        }

        int axisWidth = _layout.TextPx(42);
        int labelWidth = _layout.StackDetail ? right - left :
            Math.Min(Math.Max(Px(180), _layout.TextPx(128)), right - left - 2 * axisWidth);
        int titleWidth = Measure(g, "平均", _expandedLabel) + Px(8);
        TextAt(g, caption, _expandedLabel, White, new Rectangle(left, top, labelWidth, rowHeight));
        DrawStat("平均", sum.Average, top + rowHeight);
        DrawStat("峰值", sum.Max, top + 2 * rowHeight);
        int chartLeft = _layout.StackDetail ? left : left + labelWidth;
        int chartTop = _layout.StackDetail ? top + 3 * rowHeight + Px(4) : top + Px(7);
        int chartBottom = bar.Bottom + _layout.DetailHeight - Px(8) - rowHeight;
        var chart = Rectangle.FromLTRB(chartLeft, chartTop, right, chartBottom);
        g.DrawLine(separator, chart.Left, chart.Bottom, chart.Right, chart.Bottom);
        DrawGraph(g, key, history, chart, sum.Min, sum.Max, reading.Accent);
        var label = new Rectangle(chart.Left, chart.Bottom, axisWidth, rowHeight);
        int seconds = Math.Clamp((int)Math.Ceiling((history[history.Count - 1].Time - history[0].Time) / 1000d), 1, 60);
        DrawValue(g, label, new Reading($"−{seconds}", "s", reading.Accent, SecondaryText), centered: false);
        label.X = chart.Right - label.Width;
        TextAt(g, "现在", _expandedLabel, SecondaryText, label, true);
        g.Restore(state);

        void DrawStat(string title, float value, int y)
        {
            var row = new Rectangle(left, y, titleWidth, rowHeight);
            TextAt(g, title, _expandedLabel, SecondaryText, row);
            var valueBox = new Rectangle(row.Right, y, labelWidth - row.Width - Px(4), rowHeight);
            DrawValue(g, valueBox, FormatReading(key, value, reading.Accent, White), centered: false);
        }
    }

    private void DrawGraph(Graphics g, string key, MetricHistory history, Rectangle rect, float min, float max, Color accent)
    {
        if (rect.Width < 2 || rect.Height < 2) return;
        bool percentage = MetricUtils.GetType(key) is MetricType.Memory or MetricType.Percent;
        float low = percentage ? 0 : Math.Min(min, Math.Max(0, min - (max - min) * 0.1f));
        // Clamp the range itself. On a flat byte counter, low + 1 can round back to low.
        float range = percentage ? 100 : Math.Max(1, max + (max - min) * 0.1f - low);
        long end = history[history.Count - 1].Time;
        float duration = Math.Max(1000, end - history[0].Time);
        using var line = new Pen(accent, Math.Max(1.4f, _layout.Scale * 1.6f)) { LineJoin = LineJoin.Round };
        using var fill = new LinearGradientBrush(rect, Fade(accent, 0.23f), Fade(accent, 0.015f), 90f);
        using var path = new GraphicsPath();
        PointF? last = null;
        float? firstX = null;
        long previous = 0;
        for (int i = 0; i < history.Count; i++)
        {
            var point = history[i];
            if (!float.IsFinite(point.Value) || previous != 0 && point.Time - previous > _cfg.RefreshMs * 3L)
            {
                Flush();
                if (!float.IsFinite(point.Value)) continue;
            }
            previous = point.Time;
            float x = rect.Right - (end - point.Time) / duration * rect.Width;
            float y = rect.Bottom - Math.Clamp((point.Value - low) / range, 0, 1) * rect.Height;
            var pos = new PointF(x, y);
            if (last is PointF p) path.AddLine(p, pos);
            firstX ??= x;
            last = pos;
        }
        Flush();

        void Flush()
        {
            if (last is PointF p && firstX is float start && path.PointCount > 1)
            {
                g.DrawPath(line, path);
                path.AddLine(p, new PointF(p.X, rect.Bottom));
                path.AddLine(p.X, rect.Bottom, start, rect.Bottom);
                path.CloseFigure();
                g.FillPath(fill, path);
                path.Reset();
            }
            firstX = null;
            last = null;
        }
    }

    private int Measure(Graphics g, string text, Font font) =>
        (int)Math.Ceiling(g.MeasureString(text, font, PointF.Empty, _format).Width);

    private void TextAt(Graphics g, string text, Font font, Color color, Rectangle area, bool centered = false)
    {
        if (area.Width <= 0 || area.Height <= 0) return;
        _format.Alignment = centered ? StringAlignment.Center : StringAlignment.Near;
        if (font.Size <= 16)
        {
            _textMask.Draw(g, text, font, color, area, _format);
            return;
        }
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, area, _format);
    }

    private static GraphicsPath Rounded(Rectangle rect, int top, int bottom)
    {
        var path = new GraphicsPath();
        int x = rect.Left, y = rect.Top, w = rect.Width - 1, h = rect.Height - 1;
        top = Math.Clamp(top, 0, Math.Max(0, Math.Min(w / 2, h / 2)));
        bottom = Math.Clamp(bottom, 0, Math.Max(0, Math.Min(w / 2, h - top)));
        if (top > 0) path.AddArc(x, y, top * 2, top * 2, 180, 90);
        path.AddLine(x + top, y, x + w - top, y);
        if (top > 0) path.AddArc(x + w - top * 2, y, top * 2, top * 2, 270, 90);
        if (bottom > 0) path.AddArc(x + w - bottom * 2, y + h - bottom * 2, bottom * 2, bottom * 2, 0, 90);
        path.AddLine(x + w - bottom, y + h, x + bottom, y + h);
        if (bottom > 0) path.AddArc(x, y + h - bottom * 2, bottom * 2, bottom * 2, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Color Fade(Color color, float alpha) => Color.FromArgb(Math.Clamp((int)(alpha * color.A), 0, 255), color);
    private static int Lerp(int a, int b, float p) => (int)Math.Round(a + (b - a) * p);

    private void ClearTransition()
    {
        _transition?.Dispose();
        _transition = null;
    }

    public void Dispose()
    {
        ClearTransition();
        _number.Dispose();
        _numberSmall.Dispose();
        _expandedUnit.Dispose();
        _expandedLabel.Dispose();
        _unit.Dispose();
        _textMask.Dispose();
        _format.Dispose();
    }
}
