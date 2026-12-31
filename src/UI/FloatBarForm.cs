using System.Diagnostics;
using System.Runtime.InteropServices;
using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace LiteMonitor.src.UI;

public sealed class FloatBarForm : Form
{
    public static FloatBarForm? Instance { get; private set; }
    private readonly Settings _cfg;
    private readonly HardwareMonitor _monitor;
    private readonly LayeredBuffer _buffer = new();
    private readonly NotifyIcon _tray = new();
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolTip _tip = new() { InitialDelay = 450, ReshowDelay = 100, AutoPopDelay = 5000 };
    private readonly Timer _expandDelay = new(), _collapseDelay = new(), _fullscreen = new() { Interval = 750 };
    private readonly Timer _fontSave = new() { Interval = 400 };
    private readonly CompositionClock _clock;
    private readonly IslandMotion _opening = new(), _details = new();
    private readonly Dictionary<string, MetricHistory> _history = new();
    private readonly bool _useShell;
    private readonly Func<Point> _pointer;
    private readonly Action<Graphics> _draw;
    private IslandRenderer _renderer = null!;
    private IslandLayout _layout = null!;
    private SettingsForm? _settings;
    private Screen _screen;
    private SampleFrame? _sample;
    private readonly Queue<SampleFrame> _pending = new();
    private readonly Dictionary<string, ReadingIdentity> _sources = new();
    private bool _posted;
    private long _nextTooltip;
    private bool _started, _disposed, _inLayout, _suppressOpen, _hiddenByFullscreen, _watchingGap;
    private long _keepOpenUntil;
    private int _page;
    private IslandHit _hover, _pressed;
    private string? _detailKey;
    private Point _downPoint;
    private double _grabRatio;
    private bool _dragging, _mouseDown, _grabbedGrip;
    private bool Expanded => _opening.Target == 1;
    private bool Moving => _opening.Moving || _details.Moving;
    private bool Pinned => _cfg.FloatBarPinned;
    private bool Animate => _cfg.FloatBarAnimations && SystemInformation.IsMenuAnimationEnabled;
    private static double Now => Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;
    private const int WmNcHitTest = 0x0084;

    public FloatBarForm(Settings? cfg = null) : this(cfg ?? SettingsHelper.Load(), true) { }

    internal FloatBarForm(Settings cfg, bool useShell, Func<Point>? pointer = null)
    {
        Instance = this;
        _useShell = useShell;
        _pointer = pointer ?? (() => Cursor.Position);
        _cfg = cfg;
        _cfg.Normalize();
        _screen = IslandDesktop.ScreenFor(cfg);
        _clock = new CompositionClock(this, Advance);
        _monitor = new HardwareMonitor(cfg);
        _monitor.Sampled += PostSample;
        _draw = Draw;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Text = "LiteMonitor 灵动岛";
        _opening.Set(Pinned, Now, false, 0);
        Reflow();
        _expandDelay.Tick += (_, _) =>
        {
            _expandDelay.Stop();
            if (!Expanded && !_suppressOpen && !_mouseDown && !_menu.Visible && Inside()) Expand();
        };
        _collapseDelay.Tick += (_, _) =>
        {
            _collapseDelay.Stop();
            if (!CanCollapse) return;
            long remaining = _keepOpenUntil - Environment.TickCount64;
            if (remaining > 0)
            {
                ArmCollapse((int)remaining);
                return;
            }
            if (Inside() && !_suppressOpen)
            {
                if (_hover.Action == IslandAction.None) ArmCollapse();
                return;
            }
            if (_watchingGap && _cfg.CollapseDelayMs > 0)
            {
                // The gap is transparent, so the OS cannot notify us when the
                // pointer leaves it. Start the normal delay upon detecting exit.
                ArmCollapse();
                return;
            }
            Collapse();
        };
        _fullscreen.Tick += (_, _) => CheckFullscreen();
        _fontSave.Tick += (_, _) =>
        {
            _fontSave.Stop();
            _ = _cfg.SaveAsync();
        };
        if (_useShell)
        {
            SetupTray();
            Diagnostics.Warning += Warn;
            Shown += (_, _) => { if (Diagnostics.TakeWarning() is { } message) Warn(message); };
            _fullscreen.Enabled = cfg.HideInFullscreen;
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            SystemEvents.PowerModeChanged += PowerChanged;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // Layered tool window: no taskbar button, no focus theft.
            cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000 | 0x00000008;
            return cp;
        }
    }

    protected override void CreateHandle()
    {
        // WinForms can restore its minimum creation height after OnHandleCreated.
        // Present the actual grip size once the native window has been created.
        base.CreateHandle();
        if (_disposed || _renderer == null) return;
        Reflow();
        if (_started) return;
        _started = true;
        _monitor.Configure(_cfg);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (_disposed || !IsHandleCreated) return;
        // Let WM_DPICHANGED finish applying its suggested rectangle first.
        BeginInvoke(() =>
        {
            if (_disposed) return;
            Reflow();
            if (_dragging) MoveWithPointer(_pointer());
        });
    }

    private void DisplayChanged(object? sender, EventArgs e) => PostToUi(() =>
    {
        _screen = IslandDesktop.ScreenFor(_cfg);
        Reflow();
    });

    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            PostToUi(() =>
            {
                _screen = IslandDesktop.ScreenFor(_cfg);
                Reflow();
                _monitor.Refresh();
            });
    }

    private void PostToUi(Action callback)
    {
        if (!IsHandleCreated || _disposed) return;
        try { BeginInvoke(() => { if (!_disposed) callback(); }); }
        catch (InvalidOperationException) { }
    }

    private void Warn(string message) => PostToUi(() =>
        _tray.ShowBalloonTip(6000, "LiteMonitor", message, ToolTipIcon.Warning));

    private void Reflow(string? focus = null)
    {
        if (_disposed || _inLayout) return;
        _inLayout = true;
        try
        {
            _renderer?.Dispose();
            if (_hover.ChartX.HasValue) ClearHover();
            _layout = new IslandLayout(_cfg, _screen.WorkingArea.Width, DeviceDpi, _screen.WorkingArea.Height);
            _renderer = new IslandRenderer(_cfg, _layout, _history);
            _page = Math.Clamp(_page, 0, _layout.Pages.Length - 1);
            if (focus != null)
            {
                int page = Array.FindIndex(_layout.Pages, cells => cells.Any(cell => cell.Key == focus));
                if (page >= 0) _page = page;
            }
            if (!_layout.Pages[_page].Any(c => c.Key == _detailKey)) ResetDetail();
            if (_opening.Value > 0 || Expanded) _renderer.Apply(_sample, _page);
            var position = _layout.Arrange(_cfg, _screen.WorkingArea);
            Bounds = new Rectangle(position, BufferSize());
            Redraw();
        }
        finally { _inLayout = false; }
    }

    private Size BufferSize() => new(_layout.Width, _opening.Value == 0 ? _layout.Grip.Bottom
        : _layout.Height + (_detailKey == null ? 0 : _layout.DetailHeight));

    public void ApplySettingsChange()
    {
        if (_disposed) return;
        _cfg.Normalize();
        _screen = IslandDesktop.ScreenFor(_cfg);
        _suppressOpen = false;
        _expandDelay.Stop();
        _collapseDelay.Stop();
        _page = 0;
        ResetDetail();
        _fullscreen.Enabled = _useShell && _cfg.HideInFullscreen;
        if (!_cfg.HideInFullscreen && _hiddenByFullscreen) Reveal();
        ClearHover();
        Reflow();
        _monitor.Configure(_cfg, _settings != null);
        if (Pinned) Expand();
        else ArmCollapse();
    }

    // A single UI notification may cover many observations. Retain a bounded
    // minute for trends and peaks, and paint only the newest complete frame.
    private void PostSample(SampleFrame sample)
    {
        if (_disposed || !IsHandleCreated) return;
        lock (_pending)
        {
            if (_pending.Count >= 640) _pending.Dequeue();
            _pending.Enqueue(sample);
            if (_posted) return;
            _posted = true;
        }
        try { BeginInvoke(ConsumeSample); }
        catch (InvalidOperationException) { lock (_pending) _posted = false; }
    }

    private void ConsumeSample()
    {
        if (_disposed) return;
        SampleFrame? sample = null;
        while (true)
        {
            SampleFrame next;
            lock (_pending)
            {
                if (_pending.Count == 0) { _posted = false; break; }
                next = _pending.Dequeue();
            }
            if (!_monitor.IsCurrent(next)) continue;
            Record(next);
            sample = next;
        }
        if (sample == null) return;
        _sample = sample;
        _settings?.UpdateReadings(sample);
        if (_hiddenByFullscreen) return;
        if (_suppressOpen && !Inside()) _suppressOpen = false;
        if (!Expanded) ArmExpand();
        if (Moving || !Expanded) return;
        bool changed = _renderer.Apply(sample, _page);
        if (_hover.Key is { } key && Environment.TickCount64 >= _nextTooltip)
        {
            RefreshTooltip(key);
            _nextTooltip = Environment.TickCount64 + 500;
        }
        if (changed || _detailKey != null) Redraw();
    }

    private void Record(SampleFrame sample)
    {
        CheckSources(sample);
        if (sample.Plan.Gpu && sample.Sensors.Ready) _cfg.BindGpuPeaks(sample.Sensors.GpuIdentity);
        foreach (var pair in sample.Values)
        {
            if (!_history.TryGetValue(pair.Key, out var history)) _history[pair.Key] = history = new();
            history.Push(sample.Timestamp, pair.Value, sample.Plan.Config.RefreshMs, sample.Counter(pair.Key));
            if (pair.Value.HasValue) _cfg.UpdateMaxRecord(pair.Key, pair.Value.Value);
        }
    }

    private void CheckSources(SampleFrame sample)
    {
        // Keep the last *valid* identity through detection gaps. In particular,
        // a missing power sample is not a change of the GPU used in the sum.
        foreach (var (key, value) in sample.Values)
        {
            if (!value.HasValue) continue;
            var identity = sample.Identity(key);
            if (_sources.TryGetValue(key, out var before) && identity != before) _history.Remove(key);
            _sources[key] = identity;
        }
    }

    private void Draw(Graphics g) =>
        _renderer.Draw(g, _opening.Value, _details.Value, _page, _hover, _detailKey);

    private void Redraw()
    {
        if (_disposed || !IsHandleCreated || _hiddenByFullscreen || _renderer == null) return;
        if (Size != BufferSize()) Size = BufferSize();
        if (!_buffer.Present(Handle, Bounds, _draw)) Debug.WriteLine($"UpdateLayeredWindow: {Marshal.GetLastWin32Error()}");
    }

    private void ArmExpand()
    {
        if (_suppressOpen || _expandDelay.Enabled || _menu.Visible || Expanded || _mouseDown || _hiddenByFullscreen) return;
        if (!Inside()) return;
        if (_cfg.ExpandDelayMs == 0) { Expand(); return; }
        _expandDelay.Interval = _cfg.ExpandDelayMs;
        _expandDelay.Start();
    }

    private bool CanCollapse => Expanded && !Pinned && !_mouseDown && !_menu.Visible && !_hiddenByFullscreen;

    private void ArmCollapse(int? overrideMs = null)
    {
        if (!CanCollapse) return;
        _collapseDelay.Stop();
        _watchingGap = !overrideMs.HasValue && !_suppressOpen && _hover.Action == IslandAction.None && Inside();
        _collapseDelay.Interval = _watchingGap ? 60 : Math.Max(1, overrideMs ?? _cfg.CollapseDelayMs);
        _collapseDelay.Start();
    }

    public void Expand()
    {
        if (_disposed) return;
        _expandDelay.Stop();
        _collapseDelay.Stop();
        _suppressOpen = false;
        _renderer.Apply(_sample, _page);
        _opening.Set(true, Now, Animate, 220);
        RunMotion();
        ArmCollapse();
    }

    public void Collapse()
    {
        if (_disposed || Pinned) return;
        _expandDelay.Stop();
        _collapseDelay.Stop();
        ClearHover();
        ResetDetail();
        _opening.Set(false, Now, Animate, 175);
        RunMotion();
    }

    private void RunMotion()
    {
        if (Moving) _clock.Start();
        else Advance();
    }

    private void Advance()
    {
        double now = Now;
        _opening.Advance(now);
        _details.Advance(now);
        if (!Moving)
        {
            _clock.Stop();
            if (_details.Value == 0) _detailKey = null;
            if (Expanded) _renderer.Apply(_sample, _page);
            if (Expanded && !_mouseDown && Visible) HoverAt(PointToClient(_pointer()), redraw: false);
        }
        Redraw();
    }

    private void ToggleDetail(string? key)
    {
        bool show = key != null && (key != _detailKey || _details.Target == 0);
        if (show) _detailKey = key;
        _details.Set(show, Now, Animate, 180);
        _tip.Hide(this);
        RunMotion();
    }

    private void ResetDetail()
    {
        if (_hover.Action == IslandAction.Detail) ClearHover();
        _details.Set(false, Now, false, 0);
        _detailKey = null;
    }

    private void TurnPage(int direction)
    {
        if (_layout.Pages.Length <= 1) return;
        _page = (_page + direction + _layout.Pages.Length) % _layout.Pages.Length;
        ResetDetail();
        ClearHover();
        _renderer.Apply(_sample, _page);
        Redraw();
    }

    private bool Inside()
    {
        if (!IsHandleCreated) return false;
        var p = PointToClient(_pointer());
        var grip = _layout.Grip;
        if (!Expanded) return grip.Contains(p);
        var rect = _renderer.Bounds(1, _details.Value);
        // Bridge the gap to the bar only above the grip. Moving sideways along
        // the screen edge should let the user reach the title bar underneath.
        if (p.Y < rect.Top) return p.Y >= grip.Top && p.X >= grip.Left && p.X < grip.Right;
        return p.X >= rect.Left && p.X < rect.Right && p.Y < rect.Bottom + _layout.Px(3);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmNcHitTest && _renderer != null)
        {
            long data = m.LParam.ToInt64();
            var p = PointToClient(new Point((short)data, (short)(data >> 16)));
            m.Result = (IntPtr)(HitSurface(p) ? 1 : -1);
            return;
        }
        base.WndProc(ref m);
    }

    private bool HitSurface(Point p) => _renderer.Bounds(_opening.Value, _details.Value).Contains(p);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_mouseDown)
        {
            var cursor = _pointer();
            if (!_dragging && Math.Abs(cursor.X - _downPoint.X) < _layout.Px(4) &&
                Math.Abs(cursor.Y - _downPoint.Y) < _layout.Px(5)) return;
            if (_pressed.Action is not (IslandAction.Body or IslandAction.Metric)) return;
            _dragging = true;
            ClearHover();
            MoveWithPointer(cursor);
            return;
        }

        if (!Expanded) ArmExpand();
        else if (!Moving) HoverAt(e.Location);
    }

    private void MoveWithPointer(Point cursor)
    {
        var display = Screen.FromPoint(cursor);
        if (display.DeviceName != _screen.DeviceName)
        {
            _screen = display;
            Reflow();
        }
        var area = _screen.WorkingArea;
        int center = cursor.X - (int)Math.Round((_grabRatio - 0.5) * _layout.Grip.Width);
        int left = _grabbedGrip ? center - Width / 2 : (int)Math.Round(cursor.X - _grabRatio * Width);
        Location = new Point(Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - Width)), area.Top);
        if (_grabbedGrip)
        {
            int before = _layout.Grip.Left;
            _layout.AlignGrip(center - Left);
            if (before != _layout.Grip.Left) Redraw();
        }
    }

    private void RefreshTooltip(string key)
    {
        var text = _renderer.Tooltip(key);
        if (text != _tip.GetToolTip(this)) _tip.SetToolTip(this, text);
    }

    private void HoverAt(Point point, bool redraw = true)
    {
        var hit = _renderer.Bounds(_opening.Value, _details.Value).Contains(point)
            ? _layout.Hit(point, _page, Expanded, _detailKey != null) : default;
        // Keep the cursor out of click identity: a few pixels of movement
        // between mouse down and mouse up must still close the detail panel.
        if (hit.Action == IslandAction.Detail && _renderer.PlotArea.Contains(point))
            hit = hit with { ChartX = point.X };
        if (hit == _hover)
        {
            if (hit.Key is { } key && Environment.TickCount64 >= _nextTooltip) RefreshTooltip(key);
            return;
        }
        if (hit.ChartX.HasValue && _hover.ChartX.HasValue)
        {
            _hover = hit;
            // Coalesce fast pointer movement into the next compositor frame.
            if (redraw) _clock.Start();
            return;
        }
        _hover = hit;
        string text = hit.Action switch
        {
            IslandAction.Metric => _renderer.Tooltip(hit.Key!),
            IslandAction.Pin => Pinned ? "取消固定" : "固定展开",
            IslandAction.Refresh => "刷新并重新检测传感器",
            IslandAction.Settings => "灵动岛设置",
            IslandAction.Collapse => Pinned ? "取消固定并收起" : "收起",
            IslandAction.NextPage => "下一页 · 也可用滚轮翻页",
            _ => ""
        };
        _tip.SetToolTip(this, text);
        Cursor = hit.ChartX.HasValue ? Cursors.Cross :
            hit.Action is IslandAction.Body or IslandAction.None ? Cursors.Default : Cursors.Hand;
        if (redraw) Redraw();
    }

    private void ClearHover()
    {
        if (_hover == default) return;
        _hover = default;
        _tip.SetToolTip(this, null);
        Cursor = Cursors.Default;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _expandDelay.Stop();
        if (_mouseDown || _disposed) return;
        bool changed = _hover != default;
        ClearHover();
        if (!Inside()) _suppressOpen = false;
        if (changed) Redraw();
        ArmCollapse();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right)
        {
            _menu.Show(_pointer());
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        _collapseDelay.Stop();
        _expandDelay.Stop();
        _mouseDown = true;
        _dragging = false;
        _downPoint = _pointer();
        _grabbedGrip = !Expanded;
        _grabRatio = _grabbedGrip
            ? (e.X - _layout.Grip.Left) / (double)Math.Max(1, _layout.Grip.Width)
            : e.X / (double)Math.Max(1, Width);
        _pressed = !Expanded ? new(IslandAction.Body) :
            _layout.Hit(e.Location, _page, !Moving, _detailKey != null);
        Capture = true;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_mouseDown || e.Button != MouseButtons.Left) return;
        _mouseDown = false;
        Capture = false;
        if (_dragging)
        {
            _dragging = false;
            _suppressOpen = _grabbedGrip;
            SavePosition();
        }
        else if (!Expanded) Expand();
        else if (_pressed == _layout.Hit(e.Location, _page, Expanded, _detailKey != null))
        {
            switch (_pressed.Action)
            {
                case IslandAction.Refresh: _monitor.Refresh(); break;
                case IslandAction.Pin: TogglePin(); break;
                case IslandAction.Settings: OpenSettingsWindow(); break;
                case IslandAction.Collapse: ManualCollapse(); break;
                case IslandAction.NextPage: TurnPage(1); break;
                case IslandAction.Metric: ToggleDetail(_pressed.Key); break;
                case IslandAction.Detail: ToggleDetail(null); break;
            }
        }
        if (!Inside()) ArmCollapse();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture || !_mouseDown || _disposed) return;
        _mouseDown = _dragging = false;
        _screen = IslandDesktop.ScreenFor(_cfg);
        Reflow();
        ArmCollapse();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!Expanded || Moving || _mouseDown || e.Delta == 0) return;
        if ((ModifierKeys & Keys.Control) != 0) AdjustFont(Math.Sign(e.Delta));
        else TurnPage(e.Delta < 0 ? 1 : -1);
    }

    private void AdjustFont(int step)
    {
        int next = Math.Clamp(_cfg.ExpandedFontSize + step, Settings.MinExpandedFont, Settings.MaxExpandedFont);
        if (next == _cfg.ExpandedFontSize) return;
        // Keep the item under inspection on screen if the new width changes page count.
        string focus = _detailKey ?? _hover.Key ?? _layout.Pages[_page][0].Key;
        _cfg.ExpandedFontSize = next;
        ClearHover();
        Reflow(focus);
        _settings?.SyncFontSize();
        _fontSave.Stop();
        _fontSave.Start();
        ArmCollapse();
    }

    private void SavePosition()
    {
        var area = _screen.WorkingArea;
        _cfg.FloatBarScreen = _screen.DeviceName;
        var shape = _grabbedGrip ? _layout.Grip : _layout.Bar;
        int center = Left + shape.Left + shape.Width / 2;
        _cfg.FloatBarPosition = Math.Abs(center - area.Left - area.Width / 2) <= _layout.Px(24) ? "top_center"
            : Left + shape.Left - area.Left <= _layout.Px(24) ? "top_left"
            : area.Right - Left - shape.Right <= _layout.Px(24) ? "top_right" : "custom";
        _cfg.FloatBarAnchorX = center;
        _cfg.FloatBarCustomX = Left;
        _ = _cfg.SaveAsync();
        Reflow();
        _settings?.SyncPosition();
    }

    private void ManualCollapse()
    {
        if (Pinned)
        {
            _cfg.FloatBarPinned = false;
            _ = _cfg.SaveAsync();
            _settings?.SyncPosition();
        }
        _suppressOpen = true;
        Collapse();
    }

    private void TogglePin()
    {
        _cfg.FloatBarPinned = !Pinned;
        _ = _cfg.SaveAsync();
        _settings?.SyncPosition();
        ClearHover();
        if (Pinned) Expand();
        else ArmCollapse();
        Redraw();
    }

    private void CheckFullscreen()
    {
        bool hide = _cfg.HideInFullscreen && !_menu.Visible && !_mouseDown && _settings == null &&
            Environment.TickCount64 >= _keepOpenUntil && IslandDesktop.Fullscreen(_screen, Handle);
        if (hide == _hiddenByFullscreen) return;
        if (hide)
        {
            _hiddenByFullscreen = true;
            _clock.Stop();
            _expandDelay.Stop();
            _collapseDelay.Stop();
            Hide();
        }
        else Reveal();
    }

    private void Reveal()
    {
        _hiddenByFullscreen = false;
        ResetDetail();
        _opening.Set(Pinned, Now, false, 0);
        if (Pinned) _renderer.Apply(_sample, _page);
        Show();
        Redraw();
    }

    internal void RequestActivation() => PostToUi(ShowAndExpand);

    private void ShowAndExpand()
    {
        _keepOpenUntil = Environment.TickCount64 + 2400;
        if (_hiddenByFullscreen || !Visible) Reveal();
        Expand();
        BringToFront();
    }

    public void OpenSettingsWindow()
    {
        if (_settings != null)
        {
            _settings.WindowState = FormWindowState.Normal;
            _settings.Activate();
            return;
        }
        _settings = new SettingsForm(_cfg);
        _settings.FormClosed += (_, _) =>
        {
            _settings = null;
            if (!_disposed) _monitor.Configure(_cfg);
        };
        _monitor.Configure(_cfg, inspectAll: true);
        _settings.Show();
        _settings.Activate();
    }

    internal bool Enhanced => _monitor.Enhanced;
    internal void SetReader(SensorBridge? reader) => _monitor.SetReader(reader);
    internal void RefreshHardware() => _monitor.Refresh();

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.CloseReason == CloseReason.UserClosing && _settings?.Saving == true) e.Cancel = true;
    }

    private void SetupTray()
    {
        _tray.Icon = Program.AppIcon;
        _tray.Text = "LiteMonitor 灵动岛";
        _tray.DoubleClick += (_, _) => ShowAndExpand();
        _tray.ContextMenuStrip = _menu;
        _tray.Visible = true;
        var pin = new ToolStripMenuItem("固定展开");
        pin.Click += (_, _) => TogglePin();
        _menu.Items.Add(pin);
        _menu.Items.Add("移回主屏幕顶部居中", null, (_, _) =>
        {
            _cfg.FloatBarPosition = "top_center";
            _cfg.FloatBarScreen = "";
            _screen = IslandDesktop.ScreenFor(_cfg);
            _ = _cfg.SaveAsync();
            _settings?.SyncPosition();
            Reflow();
            ShowAndExpand();
        });
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("灵动岛设置…", null, (_, _) => OpenSettingsWindow());
        _menu.Items.Add("重新检测硬件", null, (_, _) => _monitor.Refresh());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("退出 LiteMonitor", null, (_, _) => Close());
        _menu.Opening += (_, _) =>
        {
            _expandDelay.Stop();
            _collapseDelay.Stop();
            pin.Checked = Pinned;
        };
        _menu.Closed += (_, _) => { if (!_disposed) ArmCollapse(); };
    }

    internal void WaitForShutdown() => _monitor.Dispose();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (_useShell)
            {
                Diagnostics.Warning -= Warn;
                SystemEvents.DisplaySettingsChanged -= DisplayChanged;
                SystemEvents.PowerModeChanged -= PowerChanged;
            }
            _monitor.Sampled -= PostSample;
            _ = _monitor.StopAsync();
            _clock.Dispose();
            if (_fontSave.Enabled) _ = _cfg.SaveAsync();
            _fontSave.Dispose();
            _expandDelay.Dispose();
            _collapseDelay.Dispose();
            _fullscreen.Dispose();
            _tip.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _menu.Dispose();
            _settings?.Dispose();
            _renderer.Dispose();
            _buffer.Dispose();
            lock (_pending) _pending.Clear();
            if (Instance == this) Instance = null;
        }
        base.Dispose(disposing);
    }
}
