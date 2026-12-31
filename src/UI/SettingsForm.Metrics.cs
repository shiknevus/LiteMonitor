using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;

namespace LiteMonitor.src.UI;

public sealed partial class SettingsForm
{
    private readonly Button _peakButton = ButtonFor("重置参考峰值", 156);
    private bool _resetPeaks;
    private readonly Dictionary<string, long> _availableAt = new();
    private long _surveyStart;
    private readonly MetricGrid _grid = new();
    private readonly Label _count = new();
    private readonly Button _available = ButtonFor("只选可用", 100);
    private readonly Button[] _colors = [new(), new(), new()];
    private readonly NumericUpDown[] _warn = new NumericUpDown[Ranges.Length];
    private readonly NumericUpDown[] _crit = new NumericUpDown[Ranges.Length];

    private static readonly (string Title, Func<ThresholdsSet, ValueRange> Pick)[] Ranges =
    [
        ("占用率及磁盘活动时间 (%)", t => t.Load), ("温度 (°C)", t => t.Temp),
        ("磁盘读写 (MB/s)", t => t.DiskIOMB), ("网络上传 (MB/s)", t => t.NetUpMB),
        ("网络下载 (MB/s)", t => t.NetDownMB), ("今日上传 (MB)", t => t.DataUpMB),
        ("今日下载 (MB)", t => t.DataDownMB)
    ];

    private sealed class MetricGrid : DataGridView
    {
        public MetricGrid() => DoubleBuffered = true;
    }

    private void BuildMetrics(Panel page)
    {
        var toolbar = new Panel { Dock = DockStyle.Top, Height = 60, AutoScroll = true };
        var up = ButtonFor("上移 ↑", 83);
        var down = ButtonFor("下移 ↓", 83);
        var all = ButtonFor("全选", 71);
        var reset = ButtonFor("恢复默认", 100);
        var clear = ButtonFor("清空", 71);
        Place(toolbar, up, 18, 13);
        Place(toolbar, down, 108, 13);
        Place(toolbar, all, 215, 13);
        Place(toolbar, clear, 293, 13);
        Place(toolbar, _available, 372, 13);
        Place(toolbar, reset, 480, 13);
        _count.Dock = DockStyle.Right;
        _count.Width = 115;
        _count.Padding = new Padding(0, 0, 20, 0);
        _count.TextAlign = ContentAlignment.MiddleRight;
        _count.ForeColor = Secondary;
        up.Click += (_, _) => MoveMetric(-1);
        down.Click += (_, _) => MoveMetric(1);
        all.Click += (_, _) => SetVisibility(_ => true);
        clear.Click += (_, _) => SetVisibility(_ => false);
        _available.Enabled = false;
        _available.Click += (_, _) => SetVisibility(RecentlyAvailable);
        reset.Click += (_, _) =>
        {
            var defaults = new Settings();
            defaults.Normalize();
            SetMetricRows(defaults);
        };
        var hint = new Label
        {
            Dock = DockStyle.Bottom, Height = 43, Padding = new Padding(18, 0, 0, 0), ForeColor = Secondary,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "Ctrl + ↑ / ↓ 调序。「只选可用」参考最近数秒，初次检测时需稍等。"
        };
        hint.Controls.Add(_count);
        _grid.Dock = DockStyle.Fill;
        _grid.BackgroundColor = Color.White;
        _grid.BorderStyle = BorderStyle.None;
        _grid.RowHeadersVisible = false;
        _grid.AllowUserToResizeRows = false;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.MultiSelect = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.EnableHeadersVisualStyles = false;
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _grid.ColumnHeadersHeight = 35;
        _grid.RowTemplate.Height = 32;
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        _grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        _grid.GridColor = Color.FromArgb(234, 238, 244);
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Light;
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = Secondary;
        _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Light;
        _grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = Secondary;
        _grid.DefaultCellStyle.SelectionBackColor = Tint;
        _grid.DefaultCellStyle.SelectionForeColor = Ink;

        _grid.Columns.Add(new DataGridViewCheckBoxColumn
        {
            HeaderText = "显示", Width = 76, HeaderCell = { Style = { Alignment = DataGridViewContentAlignment.MiddleCenter } }
        });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "监控项", MinimumWidth = 128, FillWeight = 28, ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
        });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "实时读数", MinimumWidth = 110, FillWeight = 22, ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
        });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "来源 / 状态", ReadOnly = true, MinimumWidth = 225, FillWeight = 50, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
        });
        foreach (DataGridViewColumn column in _grid.Columns)
            column.SortMode = DataGridViewColumnSortMode.NotSortable;

        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _grid.CellValueChanged += (_, e) => { if (e.ColumnIndex == 0 && e.RowIndex >= 0) RefreshCount(); };
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex > 0)
            {
                var box = _grid.Rows[e.RowIndex].Cells[0];
                box.Value = box.Value is not true;
            }
        };
        _grid.KeyDown += (_, e) =>
        {
            if (!e.Control || e.KeyCode is not (Keys.Up or Keys.Down)) return;
            e.SuppressKeyPress = true;
            MoveMetric(e.KeyCode == Keys.Up ? -1 : 1);
        };
        page.Controls.Add(_grid);
        page.Controls.Add(hint);
        page.Controls.Add(toolbar);
    }

    private void SetMetricRows(Settings settings)
    {
        _grid.Rows.Clear();
        foreach (var item in settings.MonitorItems.OrderBy(x => x.SortIndex))
        {
            var name = string.IsNullOrWhiteSpace(item.UserLabel) ? MetricLabelResolver.GetFriendlyName(item.Key) : item.UserLabel;
            int index = _grid.Rows.Add(item.VisibleInPanel, name, "—", "正在检测…");
            _grid.Rows[index].Tag = item;
            _grid.Rows[index].Cells[1].ToolTipText = item.Key;
        }
        RefreshCount();
        RefreshMetricRows();
    }

    private void SetVisibility(Func<string, bool> choose)
    {
        _grid.EndEdit();
        foreach (DataGridViewRow row in _grid.Rows)
            row.Cells[0].Value = choose(((MonitorItemConfig)row.Tag!).Key);
        RefreshCount();
    }

    private void RefreshCount() =>
        _count.Text = $"已选 {_grid.Rows.Cast<DataGridViewRow>().Count(r => r.Cells[0].Value is true)} 项";

    private void MoveMetric(int offset)
    {
        _grid.EndEdit();
        if (_grid.CurrentRow is not { } row) return;
        int target = row.Index + offset;
        if (target < 0 || target >= _grid.Rows.Count) return;
        _grid.Rows.RemoveAt(row.Index);
        _grid.Rows.Insert(target, row);
        _grid.CurrentCell = row.Cells[1];
        _grid.Focus();
    }

    private List<MonitorItemConfig> DraftItems()
    {
        _grid.EndEdit();
        var items = new List<MonitorItemConfig>();
        foreach (DataGridViewRow row in _grid.Rows)
        {
            var item = (MonitorItemConfig)row.Tag!;
            items.Add(new MonitorItemConfig
            {
                Key = item.Key, UserLabel = item.UserLabel, SortIndex = row.Index + 1,
                VisibleInPanel = row.Cells[0].Value is true
            });
        }
        return items;
    }

    private bool RecentlyAvailable(string key) => _frame != null && _availableAt.TryGetValue(key, out long timestamp)
        && _frame.Timestamp - timestamp <= Math.Max(6000, 3 * _frame.Plan.Config.RefreshMs);

    private void ObserveAvailability(SampleFrame frame)
    {
        if (_frame == null || _frame.Plan != frame.Plan || _frame.Revision != frame.Revision || !_frame.Sensors.Ready)
        {
            _surveyStart = frame.Timestamp;
            _availableAt.Clear();
        }
        else
        {
            foreach (string key in frame.Plan.Keys)
            {
                if (key.StartsWith("GPU.", StringComparison.Ordinal) && _frame.Sensors.GpuIdentity != frame.Sensors.GpuIdentity ||
                    key.StartsWith("DISK.", StringComparison.Ordinal) && _frame.Sensors.DiskIdentity != frame.Sensors.DiskIdentity ||
                    key.StartsWith("NET.", StringComparison.Ordinal) && _frame.NetworkId != frame.NetworkId ||
                    key == "SYS.Power" && _frame.Sensors.DiscreteIdentity != frame.Sensors.DiscreteIdentity)
                    _availableAt.Remove(key);
            }
        }
        foreach (var (key, value) in frame.Values)
            if (value.HasValue) _availableAt[key] = frame.Timestamp - frame.AgeMs(key);
    }

    private void RefreshMetricRows()
    {
        if (_frame == null) return;
        _available.Enabled = _frame.Sensors is { Ready: true, Error: null } &&
            _frame.Timestamp - _surveyStart >= 1000 && RecentlyAvailable("CPU.Load") && RecentlyAvailable("MEM.Percent");
        foreach (DataGridViewRow row in _grid.Rows)
        {
            string key = ((MonitorItemConfig)row.Tag!).Key;
            var value = _frame.Values.GetValueOrDefault(key);
            var (number, unit) = MetricUtils.FormatReading(key, value, _cfg, _frame.Power.Estimated, _frame.TotalGb(key));
            string? issue = _frame.Problem(key);
            string status = issue ?? _frame.Source(key);
            if (issue == null && _frame.AgeMs(key) is >= 1000 and var age) status += $" · {age / 1000} 秒前";
            var cell = row.Cells[2];
            string text = (number + " " + unit).TrimEnd();
            if (!Equals(text, cell.Value)) cell.Value = text;
            var state = row.Cells[3];
            if (!Equals(status, state.Value))
            {
                state.Value = state.ToolTipText = status;
                state.Style.ForeColor = issue == null ? Secondary : Color.FromArgb(162, 82, 14);
            }
        }
    }

    private void BuildThresholds(Panel page)
    {
        LabelAt(page, "指标颜色", 24, 13, 240, heading: true);
        string[] states = ["常规", "警告", "严重"];
        for (int i = 0; i < 3; i++)
        {
            int x = 24 + i * 182;
            LabelAt(page, states[i], x, 55, 54);
            var color = _colors[i];
            color.FlatStyle = FlatStyle.Flat;
            color.FlatAppearance.BorderSize = 0;
            color.AccessibleName = states[i] + "颜色";
            color.Cursor = Cursors.Hand;
            color.Height = 30;
            color.Click += (_, _) =>
            {
                using var dialog = new ColorDialog { Color = color.BackColor, FullOpen = true };
                if (dialog.ShowDialog(this) == DialogResult.OK) color.BackColor = dialog.Color;
            };
            Place(page, color, x + 60, 53, 98);
        }
        var reset = ButtonFor("恢复默认", 117);
        reset.Click += (_, _) => LoadColors(new Settings());
        Place(page, reset, 606, 50);
        LabelAt(page, "默认按类型区分图标颜色。自定义常规色后统一显示，超过阈值时数字也会变色。", 24, 94, 707);
        LabelAt(page, "变色阈值", 24, 134, 300, heading: true);
        LabelAt(page, "警告 ≥", 367, 135, 120);
        LabelAt(page, "严重 ≥", 554, 135, 120);
        for (int i = 0; i < Ranges.Length; i++)
        {
            int y = 174 + i * 37;
            LabelAt(page, Ranges[i].Title, 24, y, 286);
            int maximum = i switch { 0 => 100, 1 => 200, _ => 1_000_000 };
            var warning = _warn[i] = Number(0, maximum, 1);
            var critical = _crit[i] = Number(0, maximum, 1);
            warning.DecimalPlaces = critical.DecimalPlaces = 1;
            warning.AccessibleName = Ranges[i].Title + "警告阈值";
            critical.AccessibleName = Ranges[i].Title + "严重阈值";
            Place(page, warning, 366, y, 135);
            Place(page, critical, 552, y, 135);
        }
        LabelAt(page, "电量 ≤ 60% 提醒，≤ 20% 警告。频率和功耗按峰值的 80% 和 90% 标示强度，颜色不代表故障。", 24, 431, 504, 62);
        _peakButton.Click += (_, _) =>
        {
            _resetPeaks = !_resetPeaks;
            _peakButton.Text = _resetPeaks ? "应用后重置 · 撤销" : "重置参考峰值";
        };
        Place(page, _peakButton, 562, 446);
    }

    private void LoadColors(Settings source)
    {
        _colors[0].BackColor = Settings.ParseColor(source.ColorSafe, Settings.DefaultColorSafe);
        _colors[1].BackColor = Settings.ParseColor(source.ColorWarn, Settings.DefaultColorWarn);
        _colors[2].BackColor = Settings.ParseColor(source.ColorCrit, Settings.DefaultColorCrit);
        for (int i = 0; i < Ranges.Length; i++)
        {
            var range = Ranges[i].Pick(source.Thresholds);
            _warn[i].Value = (decimal)Math.Clamp(range.Warn, 0, 1_000_000);
            _crit[i].Value = (decimal)Math.Clamp(range.Crit, 0, 1_000_000);
        }
    }

    private bool ValidThresholds()
    {
        for (int i = 0; i < Ranges.Length; i++)
        {
            if (_crit[i].Value >= _warn[i].Value) continue;
            SelectPage(3);
            _crit[i].Focus();
            MessageBox.Show(this, Ranges[i].Title + "的严重阈值不能低于警告阈值。", Text);
            return false;
        }
        return true;
    }

    private void SaveColors(Settings target)
    {
        target.ColorSafe = Settings.ToHex(_colors[0].BackColor);
        target.ColorWarn = Settings.ToHex(_colors[1].BackColor);
        target.ColorCrit = Settings.ToHex(_colors[2].BackColor);
        for (int i = 0; i < Ranges.Length; i++)
        {
            var range = Ranges[i].Pick(target.Thresholds);
            range.Warn = (double)_warn[i].Value;
            range.Crit = (double)_crit[i].Value;
        }
    }
}
