using System.Globalization;
using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;

namespace LiteMonitor.src.UI;

/// <summary>Edits a private draft. Only Apply/OK publish a new sampling plan.</summary>
public sealed partial class SettingsForm : Form
{
    private static readonly int[] Intervals = [100, 200, 250, 500, 1000, 1500, 2000, 5000];
    private static readonly Color Ink = Color.FromArgb(30, 39, 56);
    private static readonly Color Secondary = Color.FromArgb(80, 98, 119);
    private static readonly Color Link = Color.FromArgb(31, 85, 196);
    private static readonly Color Tint = Color.FromArgb(230, 238, 255);
    private static readonly Color Light = Color.FromArgb(243, 246, 250);
    private readonly Settings _cfg;
    private readonly Panel[] _pages = new Panel[4];
    private readonly Button[] _navigation = new Button[4];
    private readonly Label _status = new();
    private readonly Button _ok = ButtonFor("确定", 88, primary: true);
    private readonly Button _apply = ButtonFor("应用", 88);
    private readonly Button _cancel = ButtonFor("取消", 88);
    private readonly CheckBox _pin = Check("固定展开");
    private readonly CheckBox _animate = Check("平滑动画");
    private readonly CheckBox _edge = Check("收起为贴边细线");
    private readonly CheckBox _hide = Check("全屏时隐藏");
    private readonly CheckBox _boot = Check("开机启动此版本");
    private readonly CheckBox _track = Check("持续统计今日流量");
    private readonly CheckBox _smb = Check("仅单网卡时估算扣除 SMB 传输");
    private readonly Label _trafficHint = new() { ForeColor = Secondary };
    private bool _knownPin;
    private int _knownPosition, _knownFont;
    private string _knownDisplay = "";
    internal bool Saving => _saving;
    private readonly ComboBox _style = Combo();
    private readonly ComboBox _position = Combo(), _display = Combo(), _memory = Combo(), _interval = Combo();
    private readonly ComboBox _gpu = Combo(), _disk = Combo(), _network = Combo();
    private readonly NumericUpDown _scale = Number(80, 180, 5);
    private readonly NumericUpDown _fontSize = Number(Settings.MinExpandedFont, Settings.MaxExpandedFont, 1);
    private readonly NumericUpDown _enter = Number(0, 1500, 20);
    private readonly NumericUpDown _leave = Number(0, 5000, 50);
    private readonly Label _hardware = new();
    private readonly Button _enhance = ButtonFor("授权增强读取…", 174);
    private readonly bool _administrator = SensorBridge.IsAdministrator;
    private readonly Panel _preview = new PreviewPanel();
    private SampleFrame? _frame;
    private SensorStatus? _lastStatus;
    private DeviceOption[]? _networks;
    private string? _selectedNetwork;
    private bool _bootInitial, _saving, _loading;
    private int _activePage, _previewPage;
    private long _lastDraw;
    private IslandLayout? _previewLayout;
    private IslandRenderer? _previewRenderer;
    private Bitmap? _previewImage;
    private readonly record struct Option(string Text, string Value)
    {
        public override string ToString() => Text;
    }

    public SettingsForm(Settings config)
    {
        _cfg = config;
        _loading = true;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        Text = "LiteMonitor  ·  胶囊灵动岛";
        Icon = Program.AppIcon;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(762, 632);
        MinimumSize = new Size(640, 480);
        BackColor = Color.White;
        ForeColor = Ink;

        var nav = new Panel { Dock = DockStyle.Top, Width = ClientSize.Width, Height = 58, BackColor = Light };
        string[] titles = ["灵动岛", "监控项", "硬件来源", "颜色与阈值"];
        for (int i = 0; i < titles.Length; i++)
        {
            int index = i;
            var button = _navigation[i] = ButtonFor(titles[i], 102);
            button.Location = new Point(14 + i * 108, 12);
            button.Click += (_, _) => SelectPage(index);
            nav.Controls.Add(button);

            var page = _pages[i] = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Visible = false };
            Controls.Add(page);
        }
        _status.TextAlign = ContentAlignment.MiddleRight;
        _status.ForeColor = Secondary;
        _status.Text = "正在检测硬件…";
        _status.SetBounds(445, 12, nav.Width - 463, 34);
        _status.Anchor = AnchorStyles.Top | AnchorStyles.Right | AnchorStyles.Left;
        _status.AutoEllipsis = true;
        nav.Controls.Add(_status);

        BuildIsland(_pages[0]);
        BuildMetrics(_pages[1]);
        BuildDevices(_pages[2]);
        BuildThresholds(_pages[3]);
        foreach (int i in new[] { 0, 2, 3 }) FitColumns(_pages[i]);

        var bottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 62,
            BackColor = Light, Padding = new Padding(16, 11, 16, 8)
        };
        bottom.Controls.AddRange([_ok, _cancel, _apply]);
        _ok.Click += async (_, _) => await SaveAsync(close: true);
        _apply.Click += async (_, _) => await SaveAsync(close: false);
        _cancel.Click += (_, _) => Close();
        AcceptButton = _ok;
        CancelButton = _cancel;
        Controls.Add(nav);
        Controls.Add(bottom);
        LoadDraft();
        _loading = false;
        SelectPage(0);
        ResumeLayout(true);
        Shown += async (_, _) =>
        {
            var state = await Task.Run(AutoStart.Query);
            if (IsDisposed) return;
            _boot.Checked = _bootInitial = state is StartupState.Enabled or StartupState.Legacy;
            _boot.Enabled = state is not (StartupState.Unknown or StartupState.OtherCopy);
            _boot.Text = state switch
            {
                StartupState.Unknown => "自启状态未知，请检查权限",
                StartupState.OtherCopy => "自启项属于其他副本",
                StartupState.Legacy => "开机启动（旧版计划任务）",
                _ => "登录时启动此版本"
            };
        };
    }

    private void SelectPage(int index)
    {
        _activePage = index;
        for (int i = 0; i < _pages.Length; i++)
        {
            bool active = index == i;
            _pages[i].Visible = active;
            var nav = _navigation[i];
            nav.BackColor = active ? Tint : Light;
            nav.ForeColor = active ? Link : Secondary;
            nav.FlatAppearance.BorderSize = 0;
        }
        if (index == 1) RefreshMetricRows();
        if (index == 0) RebuildPreview();
    }

    // Horizontal measures are fractions of the design viewport. Keep the
    // native DPI-scaled height, font and checkboxes when the window narrows.
    private void FitColumns(Panel page)
    {
        var columns = page.Controls.Cast<Control>().Select(c => (Control: c, c.Left, c.Width)).ToArray();
        bool fitting = false;
        void Fit(object? sender, EventArgs e)
        {
            if (_loading || fitting || !page.Visible || page.ClientSize.Width < 300) return;
            fitting = true;
            int oldWidth = _preview.Width;
            page.SuspendLayout();
            try
            {
                float factor = page.ClientSize.Width / 762f;
                foreach (var (control, left, width) in columns)
                {
                    control.Left = (int)Math.Round(left * factor);
                    if (control is not CheckBox) control.Width = (int)Math.Round(width * factor);
                }
            }
            finally
            {
                page.ResumeLayout(true);
                fitting = false;
            }
            if (page.HorizontalScroll.Visible)
                page.BeginInvoke(() => { if (!page.IsDisposed) page.PerformLayout(); });
            if (oldWidth != _preview.Width) RebuildPreview();
        }
        page.ClientSizeChanged += Fit;
        page.VisibleChanged += Fit;
    }

    private static Button ButtonFor(string text, int width, bool primary = false)
    {
        var button = new Button
        {
            Text = text, Size = new Size(width, 34), FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Link : Color.White, ForeColor = primary ? Color.White : Ink,
            Cursor = Cursors.Hand, UseVisualStyleBackColor = false
        };
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Color.FromArgb(207, 216, 228);
        return button;
    }

    private static CheckBox Check(string text) => new() { Text = text, AutoSize = true, Cursor = Cursors.Hand };
    private static ComboBox Combo() => new() { DropDownStyle = ComboBoxStyle.DropDownList, IntegralHeight = false, DropDownHeight = 310 };
    private static NumericUpDown Number(decimal low, decimal high, decimal increment) =>
        new() { Minimum = low, Maximum = high, Increment = increment, TextAlign = HorizontalAlignment.Center };

    private static Label LabelAt(Control parent, string text, int x, int y, int width, int height = 28, bool heading = false)
    {
        var label = new Label
        {
            Text = text, ForeColor = heading ? Ink : Secondary, TextAlign = ContentAlignment.MiddleLeft,
            Location = new Point(x, y), Size = new Size(width, height)
        };
        if (heading) label.Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
        parent.Controls.Add(label);
        return label;
    }

    private static void Place(Control parent, Control control, int x, int y, int width = 0)
    {
        control.Location = new Point(x, y);
        if (width > 0) control.Width = width;
        parent.Controls.Add(control);
    }

    private static void Row(Control page, string name, Control field, int x, int y, int width = 218)
    {
        LabelAt(page, name, x, y - 2, 119);
        field.AccessibleName = name;
        Place(page, field, x + 120, y, width);
    }

    private void BuildIsland(Panel page)
    {
        _preview.SetBounds(22, 14, 714, 112);
        _preview.BackColor = Color.FromArgb(228, 235, 244);
        _preview.Paint += DrawPreview;
        _preview.Cursor = Cursors.Hand;
        _preview.Click += (_, _) =>
        {
            if (_previewLayout == null) return;
            _previewPage = (_previewPage + 1) % _previewLayout.Pages.Length;
            _preview.Invalidate();
        };
        page.Controls.Add(_preview);
        _style.Items.AddRange(["单行胶囊", "双行胶囊 · 显示名称"]);
        _position.Items.AddRange(["顶部居中", "顶部靠左", "顶部靠右"]);
        _memory.Items.AddRange(["百分比", "已用容量"]);
        foreach (int ms in Intervals.Append(_cfg.RefreshMs).Distinct().Order())
            _interval.Items.Add(new Option(ms + (ms == 100 ? " ms · 实时" : " ms"), ms.ToString(CultureInfo.InvariantCulture)));

        LabelAt(page, "胶囊外观", 24, 133, 100, heading: true);
        LabelAt(page, "按目标屏幕等比预览，单击翻页", 144, 133, 250);
        Row(page, "展开样式", _style, 24, 167);
        Row(page, "展开字号 (px)", _fontSize, 24, 212);
        Row(page, "界面缩放 (%)", _scale, 24, 257);
        Row(page, "显存格式", _memory, 24, 302);
        Row(page, "刷新间隔", _interval, 24, 347);
        Place(page, _animate, 24, 399);
        Place(page, _hide, 188, 399);
        LabelAt(page, "展开后按 Ctrl + 滚轮可调字号", 24, 440, 344, 40);

        LabelAt(page, "显示与交互", 397, 133, 300, heading: true);
        Row(page, "显示器", _display, 397, 167);
        Row(page, "停靠位置", _position, 397, 212);
        Row(page, "悬停展开 (ms)", _enter, 397, 257);
        Row(page, "离开收起 (ms)", _leave, 397, 302);
        Place(page, _pin, 397, 350);
        Place(page, _edge, 548, 350);
        _boot.Enabled = false;
        Place(page, _boot, 397, 399);
        LabelAt(page, "不固定时移开即收起，可选贴边细线或悬浮短条", 397, 440, 344, 40);

        _display.SelectedIndexChanged += (_, _) => RebuildPreview();
        _style.SelectedIndexChanged += (_, _) => RebuildPreview();
        _fontSize.ValueChanged += (_, _) => RebuildPreview();
        _scale.ValueChanged += (_, _) => RebuildPreview();
        _memory.SelectedIndexChanged += (_, _) => RebuildPreview();
        _pin.CheckedChanged += (_, _) =>
        {
            _edge.Enabled = _enter.Enabled = _leave.Enabled = !_pin.Checked;
            RebuildPreview();
        };
    }

    private void BuildDevices(Panel page)
    {
        LabelAt(page, "数据来源", 24, 16, 300, heading: true);
        _hardware.SetBounds(24, 47, 706, 72);
        _hardware.AutoEllipsis = true;
        _hardware.ForeColor = Secondary;
        _hardware.Text = "正在检测传感器…";
        page.Controls.Add(_hardware);
        Row(page, "显卡", _gpu, 24, 124, 569);
        Row(page, "网卡", _network, 24, 172, 569);
        Row(page, "磁盘", _disk, 24, 220, 569);
        Place(page, _track, 24, 269);
        Place(page, _smb, 294, 269);
        _track.CheckedChanged += (_, _) => { _smb.Enabled = _track.Checked; TrafficHint(); };
        _smb.CheckedChanged += (_, _) => TrafficHint();
        _trafficHint.SetBounds(24, 301, 704, 48);
        page.Controls.Add(_trafficHint);
        LabelAt(page, "自动模式优先显示所有磁盘的读写，回退到单盘时会注明。温度始终来自一块磁盘。", 24, 349, 700, 42);
        LabelAt(page, "部分温度和风扇需要额外权限或驱动。缺失原因可在“监控项”查看。", 24, 391, 700, 38);
        var refresh = ButtonFor("重新检测硬件", 158);
        refresh.Click += (_, _) =>
        {
            _hardware.Text = "正在重新检测硬件…";
            _lastStatus = null;
            FloatBarForm.Instance?.RefreshHardware();
        };
        Place(page, refresh, 24, 438);
        Place(page, _enhance, 196, 438);
        _enhance.Click += async (_, _) => await ToggleReaderAsync();
        SetReaderCaption();
        LabelAt(page, "只对本次运行授权，退出时停止", 381, 440, 346, 32);
    }

    private void SetReaderCaption()
    {
        _enhance.Text = _administrator ? "已是管理员" :
            FloatBarForm.Instance?.Enhanced == true ? "停止增强读取" : "授权增强读取…";
        _enhance.Enabled = !_administrator && FloatBarForm.Instance != null;
    }

    private async Task ToggleReaderAsync()
    {
        if (FloatBarForm.Instance is not { } island || _administrator) return;
        _enhance.Enabled = false;
        try
        {
            if (island.Enhanced) island.SetReader(null);
            else
            {
                var reader = await Task.Run(SensorBridge.StartAsync);
                if (IsDisposed || island.IsDisposed) reader.Dispose();
                else island.SetReader(reader);
            }
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
        catch (Exception ex)
        {
            if (!IsDisposed) MessageBox.Show(this, "无法启用增强读取，仍在使用普通权限。\n" + ex.Message,
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally { if (!IsDisposed) SetReaderCaption(); }
    }

    private void TrafficHint()
    {
        _trafficHint.Text = !_track.Checked
            ? "暂停累计后仍可查看已有记录和实时网速。打开设置不会恢复累计。"
            : "只累计当前选中网卡。隐藏网络指标时仍会定期统计。\n" +
                (!_smb.Checked ? "使用网卡原始字节数，包含局域网流量。" :
                 _frame?.SmbAvailable == true ? "已提供 SMB 计数器，扣除值为估算。" :
                 "多网卡或缺少 SMB 计数器时，使用原始字节数。");
    }

    private void LoadDraft()
    {
        _style.SelectedIndex = _cfg.FloatBarSingleRow ? 0 : 1;
        Choose(_interval, _cfg.RefreshMs.ToString(CultureInfo.InvariantCulture));
        _scale.Value = _cfg.FloatBarScale;
        _fontSize.Value = _knownFont = _cfg.ExpandedFontSize;
        _enter.Value = _cfg.ExpandDelayMs;
        _leave.Value = _cfg.CollapseDelayMs;
        _memory.SelectedIndex = _cfg.MemoryDisplayMode == 1 ? 1 : 0;
        _animate.Checked = _cfg.FloatBarAnimations;
        _edge.Checked = _cfg.HideAtEdge;
        _hide.Checked = _cfg.HideInFullscreen;
        _track.Checked = _cfg.TrackDailyTraffic;
        _smb.Enabled = _track.Checked;
        _smb.Checked = _cfg.IgnoreSmbTraffic;
        TrafficHint();
        SyncPosition();
        BindDevices(_gpu, [], _cfg.PreferredGpu);
        BindDevices(_network, [], _cfg.PreferredNetwork);
        BindDevices(_disk, [], _cfg.PreferredDisk);
        SetMetricRows(_cfg);
        LoadColors(_cfg);
    }

    internal void SyncFontSize()
    {
        if (!_saving && _fontSize.Value == _knownFont) _fontSize.Value = _cfg.ExpandedFontSize;
        _knownFont = _cfg.ExpandedFontSize;
    }

    internal void SyncPosition()
    {
        if (_saving) return;
        if (_loading || _pin.Checked == _knownPin) _pin.Checked = _cfg.FloatBarPinned;
        _knownPin = _cfg.FloatBarPinned;
        int draft = _position.SelectedIndex;
        bool preserveDock = !_loading && draft != _knownPosition;
        string display = ValueOf(_display);
        bool preserveDisplay = !_loading && display != _knownDisplay;
        if (_cfg.FloatBarPosition == "custom" && _position.Items.Count == 3) _position.Items.Add("保留拖动位置");
        if (_cfg.FloatBarPosition != "custom" && _position.Items.Count == 4 && !(preserveDock && draft == 3)) _position.Items.RemoveAt(3);
        _knownPosition = _cfg.FloatBarPosition switch
        {
            "top_left" => 1, "top_right" => 2, "custom" => 3, _ => 0
        };
        _position.SelectedIndex = preserveDock ? draft : _knownPosition;
        _display.Items.Clear();
        int index = 1;
        foreach (var screen in Screen.AllScreens)
        {
            string name = $"{index++} · {screen.Bounds.Width} × {screen.Bounds.Height}" + (screen.Primary ? " 主屏" : "");
            _display.Items.Add(new Option(name, screen.DeviceName));
        }
        _knownDisplay = IslandDesktop.ScreenFor(_cfg).DeviceName;
        if (!preserveDisplay || !Choose(_display, display)) Choose(_display, _knownDisplay);
    }

    internal void UpdateReadings(SampleFrame frame)
    {
        if (!frame.Plan.InspectAll || IsDisposed) return;
        ObserveAvailability(frame);
        _frame = frame;
        if (frame.Timestamp - _lastDraw < 450 && _lastStatus == frame.Sensors) return;
        _lastDraw = frame.Timestamp;
        TrafficHint();
        int valid = frame.Values.Count(x => x.Value.HasValue);
        _status.Text = $"{frame.Plan.Config.RefreshMs} ms  ·  {valid}/{frame.Values.Count} 可用";
        if (_activePage == 0) _preview.Invalidate();
        if (_activePage == 1) RefreshMetricRows();
        if (_saving) return;
        if (_lastStatus == frame.Sensors && _networks == frame.NetworkOptions && _selectedNetwork == frame.NetworkId) return;
        _lastStatus = frame.Sensors;
        _networks = frame.NetworkOptions;
        _selectedNetwork = frame.NetworkId;
        if (_enhance.Enabled) SetReaderCaption();
        var info = frame.Sensors;
        _hardware.Text = info.Error ?? (info.Ready
            ? $"PawnIO  {(info.PawnIo ? "已安装" : "未检测到")}     ·     {info.Gpus.Length} 张显卡     ·     {info.Disks.Length} 块磁盘     ·     {frame.Networks.Length} 张在线网卡\n当前显卡    {Dash(info.GpuLabel)}\n当前网卡    {Dash(frame.Network)}    ·    当前磁盘    {Dash(info.Disk)}"
            : "正在检测硬件…");
        if (info.Ready)
        {
            BindDevices(_gpu, info.Gpus, ValueOf(_gpu));
            BindDevices(_disk, info.Disks, ValueOf(_disk));
        }
        BindDevices(_network, frame.NetworkOptions, ValueOf(_network));
    }

    private static string Dash(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
    private static string ValueOf(ComboBox box) => box.SelectedItem is Option option ? option.Value : "";

    private static void BindDevices(ComboBox box, DeviceOption[] options, string preferred)
    {
        box.BeginUpdate();
        box.Items.Clear();
        box.Items.Add(new Option("自动选择", ""));
        foreach (var option in options) box.Items.Add(new Option(option.Label, option.Value));
        var match = DeviceOption.Resolve(options, preferred, out bool ambiguous);
        if (!Choose(box, match?.Value ?? preferred))
        {
            int index = box.Items.Add(new Option(preferred + (ambiguous ? "（同名设备，请重新选择）" : "（离线，暂用自动选择）"), preferred));
            box.SelectedIndex = index;
        }
        box.EndUpdate();
    }

    private static bool Choose(ComboBox box, string value)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is not Option option || !option.Value.Equals(value, StringComparison.OrdinalIgnoreCase)) continue;
            box.SelectedIndex = i;
            return true;
        }
        box.SelectedIndex = box.Items.Count == 0 ? -1 : 0;
        return false;
    }

    private void RebuildPreview()
    {
        if (_loading || IsDisposed) return;
        var draft = _cfg.DeepClone();
        draft.FloatBarScale = (int)_scale.Value;
        draft.ExpandedFontSize = (int)_fontSize.Value;
        draft.MemoryDisplayMode = _memory.SelectedIndex;
        draft.FloatBarPinned = _pin.Checked;
        draft.FloatBarSingleRow = _style.SelectedIndex == 0;
        draft.MonitorItems = DraftItems();
        SaveColors(draft);
        _previewPage = 0;
        _previewRenderer?.Dispose();
        _previewImage?.Dispose();
        draft.FloatBarScreen = ValueOf(_display);
        var screen = IslandDesktop.ScreenFor(draft);
        var area = screen.WorkingArea;
        _previewLayout = new IslandLayout(draft, area.Width, IslandDesktop.DpiFor(screen, DeviceDpi), area.Height);
        _previewRenderer = new IslandRenderer(draft, _previewLayout, new());
        _previewImage = new Bitmap(_previewLayout.Width, _previewLayout.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        _preview.Invalidate();
    }

    private void DrawPreview(object? sender, PaintEventArgs e)
    {
        if (_previewRenderer == null || _previewLayout == null || _previewImage == null) return;
        _previewRenderer.Apply(_frame, _previewPage);
        using (var g = Graphics.FromImage(_previewImage))
            _previewRenderer.Draw(g, 1, 0, _previewPage, default, null);
        float fit = Math.Min(1, Math.Min((_preview.Width - 8f) / _previewLayout.Width,
            (_preview.Height - 8f) / _previewLayout.Height));
        if (fit <= 0) return;
        int w = (int)Math.Round(_previewLayout.Width * fit), h = (int)Math.Round(_previewLayout.Height * fit);
        e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        e.Graphics.DrawImage(_previewImage, new Rectangle((_preview.Width - w) / 2, (_preview.Height - h) / 2, w, h),
            0, 0, _previewImage.Width, _previewImage.Height, GraphicsUnit.Pixel);
    }

    private async Task SaveAsync(bool close)
    {
        if (_saving) return;
        var items = DraftItems();
        if (!items.Any(item => item.VisibleInPanel))
        {
            SelectPage(1);
            MessageBox.Show(this, "请至少选择一项展开时显示的指标。", Text);
            return;
        }
        if (!ValidThresholds()) return;
        // Read every control before the first await. Edits made from the island
        // while a write is in flight are queued as a later, separate snapshot.
        bool changeStartup = _boot.Enabled && _boot.Checked != _bootInitial;
        bool startup = _boot.Checked;
        _saving = true;
        EnableDraft(false);
        bool success = false;
        try
        {
            _cfg.MonitorItems = items;
            _cfg.FloatBarPinned = _pin.Checked;
            _cfg.FloatBarSingleRow = _style.SelectedIndex == 0;
            _cfg.FloatBarScale = (int)_scale.Value;
            _cfg.ExpandedFontSize = (int)_fontSize.Value;
            _cfg.ExpandDelayMs = (int)_enter.Value;
            _cfg.CollapseDelayMs = (int)_leave.Value;
            _cfg.FloatBarAnimations = _animate.Checked;
            _cfg.HideAtEdge = _edge.Checked;
            _cfg.HideInFullscreen = _hide.Checked;
            _cfg.MemoryDisplayMode = _memory.SelectedIndex;
            _cfg.RefreshMs = int.Parse(ValueOf(_interval), CultureInfo.InvariantCulture);
            _cfg.FloatBarPosition = _position.SelectedIndex switch
            {
                1 => "top_left", 2 => "top_right", 3 => "custom", _ => "top_center"
            };
            _cfg.FloatBarScreen = ValueOf(_display);
            _cfg.PreferredGpu = ValueOf(_gpu);
            _cfg.PreferredNetwork = ValueOf(_network);
            _cfg.PreferredDisk = ValueOf(_disk);
            _cfg.TrackDailyTraffic = _track.Checked;
            _cfg.IgnoreSmbTraffic = _smb.Checked;
            SaveColors(_cfg);
            if (_resetPeaks)
            {
                _cfg.ResetPeaks();
                _resetPeaks = false;
                _peakButton.Text = "重置参考峰值";
            }
            _knownFont = _cfg.ExpandedFontSize;
            _knownPin = _cfg.FloatBarPinned;
            _knownDisplay = _cfg.FloatBarScreen;
            _knownPosition = _position.SelectedIndex;
            _cfg.Normalize();
            var persisted = _cfg.SaveAsync();
            FloatBarForm.Instance?.ApplySettingsChange();
            string? startupError = null;
            if (changeStartup)
            {
                try
                {
                    await Task.Run(() => AutoStart.Set(startup));
                    _bootInitial = startup;
                    if (!IsDisposed) _boot.Text = "登录时启动此版本";
                }
                catch (Exception ex) { startupError = ex.Message; }
            }
            bool saved = await persisted;
            if (IsDisposed) return;
            success = saved && startupError == null;
            if (!success)
            {
                string message = saved ? "设置已保存。" : $"设置已生效，写入失败，将自动重试。\n{SettingsHelper.LastError}\n{AppFiles.DirectoryPath}";
                if (changeStartup) message += startupError == null ? "\n启动项已更新。" : "\n启动项未更新。" + startupError;
                MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) MessageBox.Show(this, ex.Message, "无法应用设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _saving = false;
            if (!IsDisposed) EnableDraft(true);
        }
        if (success && close && !IsDisposed) Close();
    }

    private void EnableDraft(bool enabled)
    {
        _apply.Enabled = _ok.Enabled = _cancel.Enabled = enabled;
        foreach (var page in _pages) page.Enabled = enabled;
        foreach (var button in _navigation) button.Enabled = enabled;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_saving && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        RebuildPreview();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _previewRenderer?.Dispose();
            _previewImage?.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class PreviewPanel : Panel
    {
        public PreviewPanel() => DoubleBuffered = true;
    }
}
