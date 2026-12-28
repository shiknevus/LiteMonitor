using System.Drawing.Drawing2D;

namespace LiteMonitor.src.UI;

internal static class IslandIcons
{
    private const float BTN_SIZE = 28f;
    private const float BTN_ICON = 16f;

    // 图标在 12x12 设计空间内绘制，再按实际尺寸缩放
    public static void DrawMetricIcon(Graphics g, string k, RectangleF r, Color color)
    {
        var state = g.Save();
        g.TranslateTransform(r.X, r.Y);
        g.ScaleTransform(r.Width / 12f, r.Height / 12f);

        using var p = new Pen(color, 1.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var b = new SolidBrush(color);

        if (k == "DASH.Uptime")
        {
            g.DrawEllipse(p, 1f, 1f, 10f, 10f);
            g.DrawLines(p, new[] { new PointF(6f, 3.4f), new PointF(6f, 6f), new PointF(8.2f, 7.2f) });
        }
        else if (k == "SYS.Power")
        {
            g.DrawPolygon(p, new[] { P(7.4f, 0.8f), P(2.1f, 6.8f), P(5.7f, 6.8f),
                P(4.8f, 11.2f), P(10f, 5f), P(6.3f, 5f) });
        }
        else if (k == "MEM.Percent")
        {
            g.DrawEllipse(p, 1.2f, 1.2f, 9.6f, 9.6f);
            g.DrawLines(p, new[] { P(6f, 1.2f), P(6f, 6f), P(10.5f, 7.7f) });
        }
        else if (k.StartsWith("DATA.", StringComparison.Ordinal))
        {
            bool down = k.EndsWith("Down", StringComparison.Ordinal);
            float trayY = down ? 10.6f : 1.4f;
            g.DrawLine(p, 2f, trayY, 10f, trayY);
            if (down)
            {
                g.DrawLine(p, 6f, 1.4f, 6f, 7.6f);
                g.DrawLines(p, new[] { new PointF(3.4f, 5.2f), new PointF(6f, 7.8f), new PointF(8.6f, 5.2f) });
            }
            else
            {
                g.DrawLine(p, 6f, 10.6f, 6f, 4.4f);
                g.DrawLines(p, new[] { new PointF(3.4f, 6.8f), new PointF(6f, 4.2f), new PointF(8.6f, 6.8f) });
            }
        }
        else if (k.StartsWith("NET.", StringComparison.Ordinal))
        {
            if (k.EndsWith("Down", StringComparison.Ordinal))
            {
                g.DrawLine(p, 6f, 1.5f, 6f, 10.5f);
                g.DrawLines(p, new[] { new PointF(2.8f, 7.3f), new PointF(6f, 10.5f), new PointF(9.2f, 7.3f) });
            }
            else
            {
                g.DrawLine(p, 6f, 10.5f, 6f, 1.5f);
                g.DrawLines(p, new[] { new PointF(2.8f, 4.7f), new PointF(6f, 1.5f), new PointF(9.2f, 4.7f) });
            }
        }
        else if (k is "FAN.1" or "FAN.2")
        {
            var fan = g.Save();
            g.TranslateTransform(-0.2f, 1.55f);
            g.ScaleTransform(0.74f, 0.74f);
            p.Width = 1.3f;
            g.DrawEllipse(p, 4.6f, 4.6f, 2.8f, 2.8f);
            for (int i = 0; i < 4; i++)
            {
                g.DrawBezier(p, 6f, 4.5f, 2f, 1f, 8f, -1f, 8.5f, 2.5f);
                g.TranslateTransform(6, 6);
                g.RotateTransform(90);
                g.TranslateTransform(-6, -6);
            }
            g.Restore(fan);
            p.Width = 1.05f;
            if (k == "FAN.1")
                g.DrawLines(p, new[] { P(9.4f, 4.8f), P(10.7f, 3.6f), P(10.7f, 8.4f) });
            else
            {
                g.DrawBezier(p, 9.1f, 4.6f, 9.8f, 2.4f, 12.7f, 3.6f, 11f, 6f);
                g.DrawLines(p, new[] { P(11, 6), P(9.1f, 8.4f), P(11.5f, 8.4f) });
            }
        }
        else if (k.StartsWith("CPU", StringComparison.Ordinal))
        {
            g.DrawRectangle(p, 2.5f, 2.5f, 7f, 7f);
            g.FillRectangle(b, 4.6f, 4.6f, 2.8f, 2.8f);
            foreach (float t in new[] { 4.5f, 7.5f })
            {
                g.DrawLine(p, t, 0.6f, t, 2.5f);
                g.DrawLine(p, t, 9.5f, t, 11.4f);
                g.DrawLine(p, 0.6f, t, 2.5f, t);
                g.DrawLine(p, 9.5f, t, 11.4f, t);
            }
        }
        else if (k.StartsWith("GPU", StringComparison.Ordinal))
        {
            g.DrawRectangle(p, 1f, 2.8f, 10f, 6.4f);
            if (k == "GPU.VRAM")
            {
                g.FillRectangle(b, 3, 4.7f, 2.3f, 2.6f);
                g.FillRectangle(b, 6.7f, 4.7f, 2.3f, 2.6f);
            }
            else g.DrawEllipse(p, 4f, 4.2f, 3.6f, 3.6f);
            g.DrawLine(p, 3f, 9.2f, 3f, 11f);
            g.DrawLine(p, 9f, 9.2f, 9f, 11f);
        }
        else if (k.StartsWith("MEM", StringComparison.Ordinal))
        {
            g.DrawRectangle(p, 1f, 3f, 10f, 5f);
            g.FillRectangle(b, 2.8f, 4.6f, 1.6f, 1.8f);
            g.FillRectangle(b, 5.2f, 4.6f, 1.6f, 1.8f);
            g.FillRectangle(b, 7.6f, 4.6f, 1.6f, 1.8f);
            for (float t = 2.5f; t <= 9.6f; t += 2.35f) g.DrawLine(p, t, 8f, t, 9.8f);
        }
        else if (k is "DISK.Read" or "DISK.Write")
        {
            g.DrawRectangle(p, 1, 7.5f, 10, 3);
            g.FillEllipse(b, 8.3f, 8.4f, 1.2f, 1.2f);
            bool read = k == "DISK.Read";
            float tip = read ? 1 : 5.6f;
            g.DrawLine(p, 6, 1, 6, 5.6f);
            g.DrawLines(p, new[] { P(3.7f, 3.3f), P(6, tip), P(8.3f, 3.3f) });
        }
        else if (k.StartsWith("DISK", StringComparison.Ordinal))
        {
            g.DrawRectangle(p, 1.2f, 2.5f, 9.6f, 7f);
            g.DrawLine(p, 1.2f, 6.8f, 10.8f, 6.8f);
            g.FillEllipse(b, 8.2f, 7.6f, 1.4f, 1.4f);
        }
        else if (k.StartsWith("BAT", StringComparison.Ordinal))
        {
            g.DrawRectangle(p, 1f, 3.2f, 9f, 5.6f);
            g.DrawLine(p, 11.2f, 5f, 11.2f, 7f);
            g.FillRectangle(b, 2.4f, 4.6f, 4.4f, 2.8f);
        }
        else if (k == "MOBO.Temp")
        {
            g.DrawLine(p, 5f, 1.2f, 5f, 7f);
            g.DrawEllipse(p, 2.8f, 6.8f, 4.4f, 4.4f);
            g.FillEllipse(b, 3.9f, 7.9f, 2.2f, 2.2f);
            g.DrawLine(p, 8f, 2f, 10f, 2f);
            g.DrawLine(p, 8f, 4.5f, 9f, 4.5f);
        }

        g.Restore(state);
    }
    // Lucide 图标：24 单位坐标映射到按钮中心 BTN_ICON 大小，线宽 2
    private static GraphicsState BeginLucide(Graphics g, RectangleF btn)
    {
        var st = g.Save();
        float s = btn.Width / BTN_SIZE * BTN_ICON / 24f;
        g.TranslateTransform(btn.X + btn.Width / 2f, btn.Y + btn.Height / 2f);
        g.ScaleTransform(s, s);
        g.TranslateTransform(-12f, -12f);
        return st;
    }

    private static Pen LucidePen(Color c) =>
        new Pen(c, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

    private static PointF P(float x, float y) => new(x, y);

    public static void DrawPinButton(Graphics g, RectangleF rect, bool pinned, bool isHover)
    {
        if (isHover || pinned)
        {
            Color pinBg = pinned
                ? Color.FromArgb(51, 168, 85, 247)
                : Color.FromArgb(26, 255, 255, 255);
            using var hBrush = new SolidBrush(pinBg);
            g.FillEllipse(hBrush, rect);
        }

        Color iconColor = pinned
            ? Color.FromArgb(255, 192, 132, 252)
            : (isHover ? Color.FromArgb(255, 244, 244, 245) : Color.FromArgb(255, 161, 161, 170));

        var st = BeginLucide(g, rect);
        using var pen = LucidePen(iconColor);
        g.DrawLine(pen, 12f, 17f, 12f, 22f);

        if (pinned)
        {
            using var body = new GraphicsPath();
            body.AddLines(new[] { P(9, 7), P(9, 10.76f), P(7.89f, 12.55f), P(6.11f, 13.45f), P(5, 15.24f), P(5, 17),
                                  P(19, 17), P(19, 15.24f), P(17.89f, 13.45f), P(16.11f, 12.55f), P(15, 10.76f), P(15, 7), P(16, 6) });
            body.AddArc(14, 2, 4, 4, 90, -180);
            body.AddLine(16, 2, 8, 2);
            body.AddArc(6, 2, 4, 4, 270, -180);
            body.CloseFigure();
            g.DrawPath(pen, body);
        }
        else
        {
            using var top = new GraphicsPath();
            top.AddLines(new[] { P(15, 9.34f), P(15, 7), P(16, 6) });
            top.AddArc(14, 2, 4, 4, 90, -180);
            top.AddLine(16, 2, 7.89f, 2);
            g.DrawPath(pen, top);
            g.DrawLines(pen, new[] { P(9, 9), P(9, 10.76f), P(7.89f, 12.55f), P(6.11f, 13.45f), P(5, 15.24f), P(5, 17), P(17, 17) });
            g.DrawLine(pen, 2f, 2f, 22f, 22f);
        }
        g.Restore(st);
    }

    // lucide refresh-cw
    public static void DrawRefreshIcon(Graphics g, RectangleF rect, Color color)
    {
        var st = BeginLucide(g, rect);
        using var pen = LucidePen(color);
        g.DrawArc(pen, 3, 3, 18, 18, 180, 150);
        g.DrawLines(pen, new[] { P(21, 3), P(21, 8), P(16, 8) });
        g.DrawArc(pen, 3, 3, 18, 18, 0, 150);
        g.DrawLines(pen, new[] { P(8, 16), P(3, 16), P(3, 21) });
        g.Restore(st);
    }

    // lucide sliders-horizontal
    public static void DrawSettingsIcon(Graphics g, RectangleF rect, Color color)
    {
        var st = BeginLucide(g, rect);
        using var pen = LucidePen(color);
        g.DrawLine(pen, 21, 4, 14, 4); g.DrawLine(pen, 10, 4, 3, 4);
        g.DrawLine(pen, 21, 12, 12, 12); g.DrawLine(pen, 8, 12, 3, 12);
        g.DrawLine(pen, 21, 20, 16, 20); g.DrawLine(pen, 12, 20, 3, 20);
        g.DrawLine(pen, 14, 2, 14, 6); g.DrawLine(pen, 8, 10, 8, 14); g.DrawLine(pen, 16, 18, 16, 22);
        g.Restore(st);
    }

    // lucide chevron-up (收起)
    public static void DrawCloseIcon(Graphics g, RectangleF rect, Color color)
    {
        var st = BeginLucide(g, rect);
        using var pen = LucidePen(color);
        g.DrawLines(pen, new[] { P(6, 15), P(12, 9), P(18, 15) });
        g.Restore(st);
    }
}
