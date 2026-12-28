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
    private readonly IslandMotion _opening = new(), _details = new(), _dock = new();
    private readonly Dictionary<string, MetricHistory> _history = new();
    private readonly bool _useShell;
    private readonly Func<Point> _pointer;
    private readonly Action<Graphics> _draw;
    private IslandRenderer _renderer = null!;
    private IslandLayout _layout = null!;
    private SettingsForm? _settings;
    private Screen _screen;
    private SampleFrame? _sample, _pending;
    private (string Name, string Selection)? _gpuSource, _diskSource;
    private string? _networkSource;
    private PowerSource _powerSource;
    private int _posted;
    private bool _started, _disposed, _inLayout, _suppressOpen, _hiddenByFullscreen;
    private long _keepOpenUntil;
    private int _page;
    private IslandHit _hover, _pressed;
    private string? _detailKey;
    private Point _downPoint;
    private double _grabRatio;
    private bool _dragging, _mouseDown, _grabbedCompact;
    private bool Expanded => _opening.Target == 1;
    private bool Docked => _dock.Target == 1;
    private bool Moving => _opening.Moving || _details.Moving || _dock.Moving;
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
            if (!Expanded && !_suppressOpen && !_mouseDown && !_menu.Visible && Inside()) RevealAtPointer();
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
                // Transparent pixels above the pill never send WM_MOUSELEAVE.
                if (!Expanded || _hover.Action == IslandAction.None)
                    ArmCollapse(120);
                return;
            }
            Collapse();
        };
        _fullscreen.Tick += (_, _) => CheckFullscreen();
        _fontSave.Tick += (_, _) =>
        {
            _fontSave.Stop();
            _cfg.Save();
        };
        if (_useShell)
        {
            SetupTray();
            _fullscreen.Enabled = cfg.HideInFullscreen;
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            SystemEvents.PowerModeChanged += PowerChanged;
        }
    }

    protected override bool ShowWithoutActivation => true;
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // Briefly show the compact readings to make the wake position discoverable.
        if (_cfg.HideAtEdge && !Pinned) ArmCollapse(1100);
    }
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

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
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

    private void Reflow(string? focus = null)
    {
        if (_disposed || _inLayout) return;
        _inLayout = true;
        try
        {
            _renderer?.Dispose();
            _layout = new IslandLayout(_cfg, _screen.WorkingArea.Width, DeviceDpi);
            _renderer = new IslandRenderer(_cfg, _layout, _history);
            _page = Math.Clamp(_page, 0, _layout.Pages.Length - 1);
            if (focus != null)
            {
                int page = Array.FindIndex(_layout.Pages, cells => cells.Any(cell => cell.Key == focus));
                if (page >= 0) _page = page;
            }
            if (!_layout.Pages[_page].Any(c => c.Key == _detailKey)) ResetDetail();
            _renderer.Apply(_sample, _page, true);
            var position = _layout.Arrange(_cfg, _screen.WorkingArea);
            Bounds = new Rectangle(position, BufferSize());
            Redraw();
        }
        finally { _inLayout = false; }
    }

    private Size BufferSize() => new(_layout.Width, _dock.Value == 1 ? _layout.EdgeGrip.Height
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
        if (!_cfg.HideAtEdge || Pinned) _dock.Set(false, Now, false, 0);
        _fullscreen.Enabled = _useShell && _cfg.HideInFullscreen;
        if (!_cfg.HideInFullscreen && _hiddenByFullscreen) Reveal();
        ClearHover();
        Reflow();
        _monitor.Configure(_cfg, _settings != null);
        if (Pinned) Expand();
        else ArmCollapse();
    }

    // Coalesce pending notifications instead of building a UI queue while the
    // desktop is locked or a modal dialog is open.
    private void PostSample(SampleFrame sample)
    {
        if (_disposed || !IsHandleCreated) return;
        Interlocked.Exchange(ref _pending, sample);
        if (Interlocked.Exchange(ref _posted, 1) != 0) return;
        try { BeginInvoke(ConsumeSample); }
        catch (InvalidOperationException) { Volatile.Write(ref _posted, 0); }
    }

    private void ConsumeSample()
    {
        Volatile.Write(ref _posted, 0);
        var sample = Interlocked.Exchange(ref _pending, null);
        if (sample == null || _disposed) return;
        CheckSources(sample);
        _sample = sample;
        foreach (var pair in sample.Values)
        {
            if (!_history.TryGetValue(pair.Key, out var history)) _history[pair.Key] = history = new();
            history.Push(sample.Timestamp, pair.Value);
            if (pair.Value.HasValue) _cfg.UpdateMaxRecord(pair.Key, pair.Value.Value);
        }
        _settings?.UpdateReadings(sample);
        if (_hiddenByFullscreen) return;
        if (_suppressOpen && !Inside()) _suppressOpen = false;
        if (!Expanded && !_suppressOpen && !_mouseDown && !_expandDelay.Enabled && !_menu.Visible && Inside())
            ArmExpand();
        // Keep history and traffic up to date without repainting a stationary edge grip.
        if (Moving || Docked) return;
        bool changed = _renderer.Apply(sample, _page, Expanded);
        if (changed || _detailKey != null) Redraw();
    }

    private void CheckSources(SampleFrame sample)
    {
        if (sample.Power.Source != PowerSource.None && _powerSource != sample.Power.Source)
        {
            _history.Remove("SYS.Power");
            _powerSource = sample.Power.Source;
        }
        if (sample.Sensors.Ready)
        {
            if (sample.Plan.Gpu)
            {
                var gpu = (sample.Sensors.Gpu, sample.Plan.Config.PreferredGpu);
                if (_gpuSource != gpu)
                {
                    ResetHistory("GPU.");
                    if (sample.Power.Estimated) _history.Remove("SYS.Power");
                }
                _gpuSource = gpu;
            }
            if (sample.Plan.DiskIO || sample.Plan.Has("DISK.Temp"))
            {
                var disk = (sample.Sensors.Disk, sample.Plan.Config.PreferredDisk);
                if (_diskSource != disk) ResetHistory("DISK.");
                _diskSource = disk;
            }
        }
        if (sample.Plan.Network && _networkSource != sample.Network)
        {
            ResetHistory("NET.");
            _networkSource = sample.Network;
        }
    }

    private void ResetHistory(string prefix)
    {
        foreach (var definition in MetricLabelResolver.Items)
            if (definition.Key.StartsWith(prefix, StringComparison.Ordinal)) _history.Remove(definition.Key);
    }

    private void Draw(Graphics g) =>
        _renderer.Draw(g, _opening.Value, _details.Value, _page, _hover, _detailKey, _dock.Value);

    private void Redraw()
    {
        if (_disposed || !IsHandleCreated || _hiddenByFullscreen || _renderer == null) return;
        if (Size != BufferSize()) Size = BufferSize();
        if (!_buffer.Present(Handle, Bounds, _draw)) Debug.WriteLine($"UpdateLayeredWindow: {Marshal.GetLastWin32Error()}");
    }

    private void ArmExpand()
    {
        if (_suppressOpen || _expandDelay.Enabled || _menu.Visible || Expanded || _mouseDown || _hiddenByFullscreen) return;
        if (Docked && !Inside()) return;
        if (_cfg.HideAtEdge && !Docked && PointToClient(_pointer()).Y < _layout.BarTop) return;
        if (_cfg.ExpandDelayMs == 0) { RevealAtPointer(); return; }
        _expandDelay.Interval = _cfg.ExpandDelayMs;
        _expandDelay.Start();
    }

    private void RevealAtPointer()
    {
        if (_cfg.HideAtEdge && PointToClient(_pointer()).Y < _layout.BarTop)
        {
            if (Docked) Peek();
            return;
        }
        Expand();
    }

    private void Peek()
    {
        _renderer.Apply(_sample, _page, false);
        _dock.Set(false, Now, Animate, 155);
        RunMotion();
        ArmCollapse();
    }

    private bool CanCollapse => !Pinned && !_mouseDown && !_menu.Visible && !_hiddenByFullscreen &&
        (Expanded || (_cfg.HideAtEdge && !Docked));

    private void ArmCollapse(int? overrideMs = null)
    {
        if (!CanCollapse) return;
        _collapseDelay.Stop();
        _collapseDelay.Interval = Math.Max(1, overrideMs ?? _cfg.CollapseDelayMs);
        _collapseDelay.Start();
    }

    public void Expand()
    {
        if (_disposed) return;
        _expandDelay.Stop();
        _collapseDelay.Stop();
        _suppressOpen = false;
        _renderer.Apply(_sample, _page, true);
        _dock.Set(false, Now, Animate, 155);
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
        _renderer.Apply(_sample, _page, false);
        _opening.Set(false, Now, Animate, 175);
        _dock.Set(_cfg.HideAtEdge, Now, Animate, 215);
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
        _dock.Advance(now);
        if (!Moving)
        {
            _clock.Stop();
            if (_details.Value == 0) _detailKey = null;
            _renderer.Apply(_sample, _page, Expanded);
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
        _details.Set(false, Now, false, 0);
        _detailKey = null;
    }

    private void TurnPage(int direction)
    {
        if (_layout.Pages.Length <= 1) return;
        _page = (_page + direction + _layout.Pages.Length) % _layout.Pages.Length;
        ResetDetail();
        ClearHover();
        _renderer.Apply(_sample, _page, true);
        Redraw();
    }

    private bool Inside()
    {
        if (!IsHandleCreated) return false;
        var p = PointToClient(_pointer());
        if (Docked) return _layout.EdgeZone.Contains(p);
        var rect = Expanded ? _renderer.Bounds(1, _details.Value) : _layout.Compact;
        return p.X >= rect.Left && p.X < rect.Right && p.Y >= 0 && p.Y < rect.Bottom + _layout.Px(3);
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

    private bool HitSurface(Point p)
    {
        if (_dock.Value >= 0.8f && _layout.EdgeGrip.Contains(p)) return true;
        if (_dock.Value == 1) return false;
        p.Y += _layout.SlideOffset(_dock.Value);
        return _renderer.Bounds(_opening.Value, _details.Value).Contains(p);
    }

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
        int center = cursor.X - (int)Math.Round((_grabRatio - 0.5) * _layout.Compact.Width);
        int left = _grabbedCompact ? center - Width / 2 : (int)Math.Round(cursor.X - _grabRatio * Width);
        Location = new Point(Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - Width)), area.Top);
        if (_grabbedCompact)
        {
            int before = _layout.Compact.Left;
            _layout.AlignCompact(center - Left);
            if (before != _layout.Compact.Left) Redraw();
        }
    }

    private void HoverAt(Point point, bool redraw = true)
    {
        var hit = _renderer.Bounds(_opening.Value, _details.Value).Contains(point)
            ? _layout.Hit(point, _page, Expanded, _detailKey != null) : default;
        if (hit == _hover) return;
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
        Cursor = hit.Action is IslandAction.Body or IslandAction.None ? Cursors.Default : Cursors.Hand;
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
        if (Docked) Peek();
        _downPoint = _pointer();
        _grabbedCompact = !Expanded;
        _grabRatio = _grabbedCompact
            ? (e.X - _layout.Compact.Left) / (double)Math.Max(1, _layout.Compact.Width)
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
        if (!Expanded || !Inside()) ArmCollapse();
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
        var shape = _grabbedCompact ? _layout.Compact : _layout.Bar;
        int center = Left + shape.Left + shape.Width / 2;
        _cfg.FloatBarPosition = Math.Abs(center - area.Left - area.Width / 2) <= _layout.Px(24) ? "top_center"
            : Left + shape.Left - area.Left <= _layout.Px(24) ? "top_left"
            : area.Right - Left - shape.Right <= _layout.Px(24) ? "top_right" : "custom";
        _cfg.FloatBarAnchorX = center;
        _cfg.FloatBarCustomX = Left;
        _cfg.Save();
        Reflow();
        _settings?.SyncPosition();
    }

    private void ManualCollapse()
    {
        if (Pinned)
        {
            _cfg.FloatBarPinned = false;
            _cfg.Save();
            _settings?.SyncPosition();
        }
        _suppressOpen = true;
        Collapse();
    }

    private void TogglePin()
    {
        _cfg.FloatBarPinned = !Pinned;
        _cfg.Save();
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
        _dock.Set(_cfg.HideAtEdge && !Pinned, Now, false, 0);
        _renderer.Apply(_sample, _page, true);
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

    internal void RefreshHardware() => _monitor.Refresh();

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
            _cfg.Save();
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

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (_useShell)
            {
                SystemEvents.DisplaySettingsChanged -= DisplayChanged;
                SystemEvents.PowerModeChanged -= PowerChanged;
            }
            _monitor.Sampled -= PostSample;
            _clock.Dispose();
            if (_fontSave.Enabled) _cfg.Save();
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
            _monitor.Dispose();
            if (Instance == this) Instance = null;
        }
        base.Dispose(disposing);
    }
}
