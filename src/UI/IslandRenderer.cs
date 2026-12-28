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
    private readonly Font _number, _numberSmall, _expandedUnit, _expandedLabel, _unit, _label, _compact, _small, _caption;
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
    private readonly record struct Reading(string Value, string Unit, Color Accent, Color Text);

    private static readonly Color White = Color.FromArgb(247, 249, 252);
    private static readonly Color Muted = Color.FromArgb(184, 193, 205);
    private static readonly Color Quiet = Color.FromArgb(123, 134, 149);
    private static readonly Color Aqua = Color.FromArgb(100, 225, 218);
    private static readonly Color Lilac = Color.FromArgb(182, 158, 255);

    public IslandRenderer(Settings config, IslandLayout layout, Dictionary<string, MetricHistory> history)
    {
        _cfg = config;
        _layout = layout;
        _history = history;
        _number = FontAt("Segoe UI Semibold", 16f * layout.TextScale);
        _numberSmall = FontAt("Segoe UI Semibold", 14f * layout.TextScale);
        _expandedUnit = FontAt("Segoe UI", 12f * layout.TextScale);
        _expandedLabel = FontAt("Microsoft YaHei UI", 12f * layout.TextScale);
        _compact = FontAt("Segoe UI Semibold", 15f);
        _unit = FontAt("Segoe UI", 12f);
        _small = FontAt("Segoe UI Semibold", 11f);
        _label = FontAt("Microsoft YaHei UI", 12f);
        _caption = FontAt("Microsoft YaHei UI", 13f);
        _safe = Settings.ParseColor(config.ColorSafe, Settings.DefaultColorSafe);
        _warn = Settings.ParseColor(config.ColorWarn, Settings.DefaultColorWarn);
        _crit = Settings.ParseColor(config.ColorCrit, Settings.DefaultColorCrit);
    }

    private int Px(float size) => _layout.Px(size);
    private Font FontAt(string family, float size) => new(family, Math.Max(1, Px(size)), FontStyle.Regular, GraphicsUnit.Pixel);

    public bool Apply(SampleFrame? sample, int page, bool expanded)
    {
        _sample = sample;
        bool changed = false;
        if (expanded)
            foreach (var cell in _layout.Pages[page]) changed |= UpdateReading(cell.Key);
        if (!_cfg.FloatBarMinimal)
        {
            changed |= UpdateReading(_cfg.CompactLeft);
            changed |= UpdateReading(_cfg.CompactRight);
        }
        return changed;
    }

    private bool UpdateReading(string key)
    {
        float? value = _sample?.Values.GetValueOrDefault(key);
        var (number, unit) = MetricUtils.FormatReading(key, value, _cfg, _sample?.Power.Estimated == true);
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
        var item = new Reading(number, unit, accent, state != 0 ? accent : value.HasValue ? White : Quiet);
        if (_readings.TryGetValue(key, out var old) && item == old) return false;
        _readings[key] = item;
        return true;
    }

    public string Tooltip(string key)
    {
        if (!_readings.TryGetValue(key, out var reading)) return "";
        string? problem = _sample?.Problem(key);
        string value = problem ?? $"{reading.Value} {reading.Unit}".TrimEnd();
        if (problem == null && key == "SYS.Power" && _sample != null)
        {
            value += "\n" + _sample.Power.Description;
            if (_sample.Power.Estimated) value += "，未计屏幕、风扇等";
        }
        return $"{MetricLabelResolver.GetFriendlyName(key)}  {value}\n单击查看最近 60 秒";
    }

    public Rectangle Bounds(float progress, float detail)
    {
        var compact = _layout.Compact;
        var bar = _layout.Bar;
        int width = Lerp(compact.Width, bar.Width, progress);
        return new Rectangle(Lerp(compact.Left, bar.Left, progress), bar.Top, width,
            Lerp(compact.Height, bar.Height, progress) + (int)Math.Round(_layout.DetailHeight * detail * progress));
    }

    public void Draw(Graphics g, float progress, float detail, int page, IslandHit hover, string? selected,
        float hidden = 0)
    {
        Prepare(g);
        if (hidden == 0)
        {
            DrawCapsule(g, progress, detail, page, hover, selected);
            return;
        }
        if (hidden < 1)
        {
            var state = g.Save();
            g.TranslateTransform(0, -_layout.SlideOffset(hidden));
            DrawCapsule(g, progress, detail, page, hover, selected);
            g.Restore(state);
        }
        else ClearTransition();

        if (hidden <= 0.8f) return;
        var grip = _layout.EdgeGrip;
        float fade = (hidden - 0.8f) * 4;
        using var accent = new LinearGradientBrush(grip, Fade(Aqua, fade), Fade(Lilac, fade), 0f);
        using var shape = Rounded(grip, 0, grip.Height);
        g.FillPath(accent, shape);
    }

    private void DrawCapsule(Graphics g, float progress, float detail, int page, IslandHit hover, string? selected)
    {
        var bounds = Bounds(progress, 0);
        int radius = bounds.Height / 2;
        using var mask = Rounded(bounds, radius, radius);
        using (var brush = new LinearGradientBrush(bounds, Color.FromArgb(253, 23, 26, 32),
                   Color.FromArgb(253, 12, 14, 19), LinearGradientMode.Vertical))
            g.FillPath(brush, mask);
        using (var border = new Pen(Color.FromArgb(58, 150, 163, 181), Math.Max(1f, _layout.Scale)))
            g.DrawPath(border, mask);

        if (progress < 0.38f)
            DrawCompact(g, 1f - progress / 0.38f);
        if (progress == 1f)
        {
            ClearTransition();
            DrawContent(g, page, hover, selected, detail);
        }
        else if (progress > 0.38f)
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
            attributes.SetColorMatrix(new ColorMatrix { Matrix33 = (progress - 0.38f) / 0.62f });
            g.DrawImage(_transition, new Rectangle(0, -Px((1f - progress) * 6), _layout.Width, _layout.Height),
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
        else if (progress <= 0) ClearTransition();
    }

    private static void Prepare(Graphics g)
    {
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.CompositingQuality = CompositingQuality.HighSpeed;
    }

    private void DrawCompact(Graphics g, float alpha)
    {
        var r = _layout.Compact;
        if (_cfg.FloatBarMinimal)
        {
            int h = Math.Max(1, Px(3));
            var line = new Rectangle(r.X + Px(45), r.Y + (r.Height - h) / 2, r.Width - Px(90), h);
            using var accent = new LinearGradientBrush(line, Fade(Aqua, alpha), Fade(Lilac, alpha), 0f);
            using var path = Rounded(line, h / 2, h / 2);
            g.FillPath(accent, path);
            return;
        }
        int split = r.Left + Px(8 + IslandLayout.CompactWidth(_cfg.CompactLeft));
        using var divider = new Pen(Color.FromArgb((int)(50 * alpha), Color.White));
        g.DrawLine(divider, split, r.Top + Px(9), split, r.Bottom - Px(9));
        DrawPair(_cfg.CompactLeft, r.Left + Px(6), split);
        DrawPair(_cfg.CompactRight, split, r.Right - Px(6));

        void DrawPair(string key, int left, int right)
        {
            if (!_readings.TryGetValue(key, out var reading)) return;
            int icon = Px(15), x = left + Px(7);
            IslandIcons.DrawMetricIcon(g, key, new Rectangle(x, r.Y + (r.Height - icon) / 2, icon, icon), Fade(reading.Accent, alpha));
            var area = Rectangle.FromLTRB(x + icon + Px(2), r.Top, right - Px(6), r.Bottom);
            DrawValue(g, area, reading, _compact, _unit, alpha);
        }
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
                DrawValue(g, numberBox, reading, _number, _expandedUnit, 1f);
                g.DrawLine(separator, box.Right, box.Top + Px(9), box.Right, box.Bottom - Px(9));
                continue;
            }

            int glyph = _layout.TextPx(13);
            int top = box.Top + (box.Height - _layout.TextPx(40)) / 2;
            int firstLine = _layout.TextPx(18);
            int space = Math.Max(1, box.Width - Px(10) - glyph - Px(4));
            int labelWidth = Math.Min(space, Measure(g, cell.Label, _expandedLabel) + Px(1));
            int x = box.Left + (box.Width - labelWidth - glyph - Px(4)) / 2;
            var icon = new Rectangle(x, top + (firstLine - glyph) / 2, glyph, glyph);
            IslandIcons.DrawMetricIcon(g, cell.Key, icon, reading.Accent);
            TextAt(g, cell.Label, _expandedLabel, Muted,
                new Rectangle(icon.Right + Px(4), top, labelWidth, firstLine));
            DrawValue(g, new Rectangle(box.Left + Px(3), top + firstLine, box.Width - Px(6), _layout.TextPx(22)),
                reading, _number, _expandedUnit, 1f);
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

    private void DrawValue(Graphics g, Rectangle area, Reading reading, Font digits, Font units, float alpha)
    {
        bool expanded = digits == _number;
        int gap = reading.Unit.Length == 0 ? 0 : expanded ? _layout.TextPx(3) : Px(3);
        int unitWidth = reading.Unit.Length == 0 ? 0 : Measure(g, reading.Unit, units) + Px(1);
        int valueWidth = Measure(g, reading.Value, digits);
        if (valueWidth + unitWidth + gap > area.Width)
        {
            digits = expanded ? _numberSmall : _caption;
            if (!expanded) units = _small;
            unitWidth = reading.Unit.Length == 0 ? 0 : Measure(g, reading.Unit, units) + Px(1);
            valueWidth = Measure(g, reading.Value, digits);
        }
        var total = valueWidth + gap + unitWidth;
        int x = area.Left + Math.Max(0, (area.Width - total) / 2);
        TextAt(g, reading.Value, digits, Fade(reading.Text, alpha),
            new Rectangle(x, area.Y, Math.Min(area.Width - gap - unitWidth, valueWidth + 1), area.Height));
        if (unitWidth > 0)
            TextAt(g, reading.Unit, units, Fade(Muted, alpha), new Rectangle(x + valueWidth + gap,
                area.Y + (expanded ? _layout.TextPx(1.5f) : Px(1.5f)), unitWidth, area.Height));
    }

    private void DrawDetail(Graphics g, string key, Reading reading, float progress)
    {
        var bar = _layout.Bar;
        int height = (int)Math.Round((_layout.DetailHeight - Px(6)) * progress);
        if (height < 3) return;
        var capsule = new Rectangle(bar.Left, bar.Bottom + Px(6), bar.Width, height);
        using var shape = Rounded(capsule, height / 2, height / 2);
        using (var fill = new SolidBrush(Color.FromArgb(250, 16, 19, 25))) g.FillPath(fill, shape);
        using (var edge = new Pen(Color.FromArgb(65, 145, 160, 185))) g.DrawPath(edge, shape);
        if (progress < 0.25f) return;
        var area = Rectangle.FromLTRB(bar.Left + Px(38), capsule.Top + Px(3), bar.Right - Px(38), bar.Bottom + _layout.DetailHeight - Px(12));
        var state = g.Save();
        g.SetClip(shape, CombineMode.Intersect);
        using var separator = new Pen(Color.FromArgb(34, Color.White));
        string caption = MetricLabelResolver.GetFriendlyName(key);
        string? reason = _sample?.Problem(key);
        if (reason == null && key == "SYS.Power" && _sample != null)
            caption += " · " + _sample.Power.Description;
        if (reason != null || !_history.TryGetValue(key, out var history) || history.Summary() is not { } sum)
        {
            TextAt(g, caption, _caption, White, new Rectangle(area.Left, area.Top + Px(8), area.Width, Px(26)));
            TextAt(g, reason ?? "正在采集数据", _label, Muted, new Rectangle(area.Left, area.Top + Px(36), area.Width, Px(29)));
            g.Restore(state);
            return;
        }

        int left = area.Left + Px(5);
        int labelWidth = Math.Min(Px(180), area.Width / 2);
        TextAt(g, caption, _caption, White, new Rectangle(left, area.Top + Px(8), labelWidth, Px(23)));
        TextAt(g, "平均  " + Display(sum.Average), _label, Muted, new Rectangle(left, area.Top + Px(31), labelWidth, Px(21)));
        TextAt(g, "峰值  " + Display(sum.Max), _label, Muted, new Rectangle(left, area.Top + Px(52), labelWidth, Px(21)));
        var chart = Rectangle.FromLTRB(left + labelWidth, area.Top + Px(15), area.Right - Px(6), area.Bottom - Px(18));
        g.DrawLine(separator, chart.Left, chart.Bottom, chart.Right, chart.Bottom);
        DrawGraph(g, key, history, chart, sum.Min, sum.Max, reading.Accent);
        var label = new Rectangle(chart.Left, chart.Bottom + Px(2), chart.Width, Px(17));
        int seconds = Math.Clamp((int)Math.Ceiling((history[history.Count - 1].Time - history[0].Time) / 1000d), 1, 60);
        TextAt(g, $"−{seconds}s", _small, Muted, label);
        label.X = label.Right - Px(35);
        label.Width = Px(35);
        TextAt(g, "现在", _label, Muted, label, true);
        g.Restore(state);

        string Display(float v)
        {
            var parts = MetricUtils.FormatReading(key, v, _cfg, _sample?.Power.Estimated == true);
            return (parts.Value + " " + parts.Unit).TrimEnd();
        }
    }

    private void DrawGraph(Graphics g, string key, MetricHistory history, Rectangle rect, float min, float max, Color accent)
    {
        if (rect.Width < 2 || rect.Height < 2) return;
        bool percentage = MetricUtils.GetType(key) is MetricType.Memory or MetricType.Percent;
        float low = percentage ? 0 : Math.Min(min, Math.Max(0, min - (max - min) * 0.1f));
        float high = percentage ? 100 : Math.Max(low + 1, max + (max - min) * 0.1f);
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
            float y = rect.Bottom - Math.Clamp((point.Value - low) / (high - low), 0, 1) * rect.Height;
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
        using var brush = new SolidBrush(color);
        _format.Alignment = centered ? StringAlignment.Center : StringAlignment.Near;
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
        _compact.Dispose();
        _unit.Dispose();
        _small.Dispose();
        _label.Dispose();
        _caption.Dispose();
        _format.Dispose();
    }
}
