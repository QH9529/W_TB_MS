using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using W_TB_MS.Models;

namespace W_TB_MS
{
    /// <summary>
    /// 40107~40110「同步时间给热泵主机（4G）」定时下发窗口。
    /// 交互：小时/分钟可选 + 同一行两个互斥按钮「下发」「不下发」。
    /// 点亮「下发」：以「当天日期 + 所选 时:分:00」为基准立刻手动发一次，
    /// 之后自动下发**固定每 1 分钟一次、目标时间每次 +1 分钟**，一直持续（不随其它选项改变）。
    /// 可选「定时手动下发」：勾选后每隔 N 分钟额外触发一次手动下发，
    /// 目标时间每次 +1 小时递增（记入手动下发历史、置虚拟位 30992=1）。
    /// 下发中修改时/分：立刻按新时间手动发一次，并从此刻重新计时；点「不下发」全部停止。
    /// </summary>
    internal sealed class TimeSyncForm : Form
    {
        private readonly Func<long, bool, Task<bool>> _sendAsync;
        private readonly ComboBox _cmbHour = new();
        private readonly ComboBox _cmbMinute = new();
        private readonly CheckBox _chkTimedManual = new();
        private readonly NumericUpDown _numInterval = new();
        private readonly Button _btnStart = new();
        private readonly Button _btnStop = new();
        private readonly Label _lblStatus = new();
        private readonly ListBox _lstHistory = new();
        // 每条历史 = （手动设置的下发时间, UNIX 秒）。记录时间取手动修改的时间，不是电脑当前时间。
        private readonly List<(DateTime SendTime, long UnixSeconds, DateTime SentAt)> _historyRecords = new();
        private readonly System.Windows.Forms.Timer _timer = new();
        // 定时手动下发计时器：与自动下发（每 1 分钟 +1 分）并行的第二条触发链。
        private readonly System.Windows.Forms.Timer _manualTimer = new();

        private const int MaxHistoryRecords = 200;
        private static readonly string HistoryFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "W_TB_MS",
            "sync_time_history.txt");

        private DateTime _startTime;
        private int _nextIndex;          // 自动下发序号（0 = 基准时间，每次 +1 分钟）
        private int _manualHourIndex;    // 定时手动下发序号（下一次 = 基准 + 序号小时）
        private bool _running;
        private bool _sending;
        private bool _suppressTimeChanged;
        private bool _manualSendPending; // 下一次发送是否由用户操作触发（手动下发）
        private string _lastSendText = "尚未下发";

        public bool IsRunning => _running;

        public TimeSyncForm(Func<long, bool, Task<bool>> sendAsync)
        {
            _sendAsync = sendAsync ?? throw new ArgumentNullException(nameof(sendAsync));

            Text = "同步时间给热泵主机（定时下发）";
            ClientSize = new Size(440, 372);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            var lblTitle = new Label
            {
                Text = $"同步时间给热泵主机  [{RegisterMap.SYNC_TIME_ADDR}~{RegisterMap.SYNC_TIME_ADDR + 3}]",
                Location = new Point(16, 14),
                AutoSize = true,
                Font = new Font("Microsoft YaHei", 9, FontStyle.Bold)
            };

            var lblHour = new Label { Text = "小时：", Location = new Point(16, 54), AutoSize = true };
            _cmbHour.Location = new Point(62, 50);
            _cmbHour.Width = 64;
            _cmbHour.DropDownStyle = ComboBoxStyle.DropDownList;
            for (int h = 0; h < 24; h++)
                _cmbHour.Items.Add(h.ToString("00"));

            var lblMinute = new Label { Text = "分钟：", Location = new Point(150, 54), AutoSize = true };
            _cmbMinute.Location = new Point(196, 50);
            _cmbMinute.Width = 64;
            _cmbMinute.DropDownStyle = ComboBoxStyle.DropDownList;
            for (int m = 0; m < 60; m++)
                _cmbMinute.Items.Add(m.ToString("00"));

            // 第二行：定时手动下发（每隔 N 分钟额外手动发一次，目标时间 +1 小时递增）。
            // 自动下发固定每 1 分钟一次 +1 分钟，不在此配置。
            _chkTimedManual.Text = "定时手动下发";
            _chkTimedManual.Location = new Point(16, 94);
            _chkTimedManual.AutoSize = true;

            var lblInterval = new Label { Text = "每隔", Location = new Point(132, 96), AutoSize = true };
            _numInterval.Location = new Point(166, 92);
            _numInterval.Width = 56;
            _numInterval.Minimum = 1;
            _numInterval.Maximum = 1440;
            _numInterval.Value = 4;
            _numInterval.ThousandsSeparator = false;
            _numInterval.TextAlign = HorizontalAlignment.Center;
            var lblIntervalUnit = new Label { Text = "分钟，每次 +1 时", Location = new Point(226, 96), AutoSize = true };

            // 同一行两个互斥按钮：「下发」运行中点亮（绿底白字）；「不下发」停止时点亮（灰底白字）。
            _btnStart.Location = new Point(296, 47);
            _btnStart.Size = new Size(62, 32);
            _btnStart.FlatStyle = FlatStyle.Flat;
            _btnStart.UseVisualStyleBackColor = false;
            _btnStart.Font = new Font("Microsoft YaHei", 9, FontStyle.Bold);
            _btnStart.Text = "下发";

            _btnStop.Location = new Point(362, 47);
            _btnStop.Size = new Size(62, 32);
            _btnStop.FlatStyle = FlatStyle.Flat;
            _btnStop.UseVisualStyleBackColor = false;
            _btnStop.Font = new Font("Microsoft YaHei", 9, FontStyle.Bold);
            _btnStop.Text = "不下发";

            _lblStatus.Location = new Point(16, 130);
            _lblStatus.Size = new Size(408, 62);
            _lblStatus.ForeColor = Color.DimGray;

            var lblHistory = new Label
            {
                Text = "历史下发记录（手动下发）",
                Location = new Point(16, 196),
                AutoSize = true,
                Font = new Font("Microsoft YaHei", 9, FontStyle.Bold)
            };

            _lstHistory.Location = new Point(16, 218);
            _lstHistory.Size = new Size(408, 88);
            _lstHistory.Font = new Font("Consolas", 9);
            _lstHistory.HorizontalScrollbar = true;

            var lblHint = new Label
            {
                Text = "协议：40107~40110 共 4 寄存器，64 位 UNIX 时间戳（秒），低地址存低 16 位。\n"
                    + "点「下发」立即手动发送一次，之后每 1 分钟自动下发（目标时间 +1 分钟）一直持续；\n"
                    + "勾选「定时手动下发」则每隔所设分钟再手动发送一次（目标时间 +1 小时递增）。\n"
                    + "下发中改时/分立即重发并重新计时；点「不下发」停止。",
                Location = new Point(16, 312),
                Size = new Size(408, 52),
                ForeColor = Color.Gray
            };

            Controls.AddRange(new Control[]
            {
                lblTitle, lblHour, _cmbHour, lblMinute, _cmbMinute,
                _chkTimedManual, lblInterval, _numInterval, lblIntervalUnit,
                _btnStart, _btnStop, _lblStatus, lblHistory, _lstHistory, lblHint
            });

            _suppressTimeChanged = true;
            DateTime now = DateTime.Now;
            _cmbHour.SelectedIndex = now.Hour;
            _cmbMinute.SelectedIndex = now.Minute;
            _chkTimedManual.Checked = true;  // 默认启用定时手动下发
            _suppressTimeChanged = false;
            _startTime = BuildStartTimeFromSelection();
            _timer.Interval = 60 * 1000;                 // 自动下发固定每 1 分钟
            _manualTimer.Interval = (int)_numInterval.Value * 60 * 1000;
            LoadHistory();
            UpdateButtonsUi();
            UpdateStatus();

            _cmbHour.SelectedIndexChanged += OnTimeSelectionChanged;
            _cmbMinute.SelectedIndexChanged += OnTimeSelectionChanged;
            _numInterval.ValueChanged += OnIntervalValueChanged;
            _chkTimedManual.CheckedChanged += OnTimedManualCheckedChanged;
            _btnStart.Click += async (s, e) => await RestartScheduleAsync();
            _btnStop.Click += (s, e) => StopSchedule("已手动停止");
            _timer.Tick += async (s, e) => await OnTimerTickAsync();
            _manualTimer.Tick += async (s, e) => await OnManualTimerTickAsync();
        }

        // ==================== 手动下发历史记录 ====================

        private void LoadHistory()
        {
            try
            {
                if (!File.Exists(HistoryFilePath))
                    return;
                string[] lines = File.ReadAllLines(HistoryFilePath, Encoding.UTF8);
                foreach (string line in lines)
                {
                    if (TryParseHistoryLine(line, out DateTime sendTime, out long unixSeconds, out DateTime sentAt))
                        _historyRecords.Add((sendTime, unixSeconds, sentAt));
                }
            }
            catch
            {
                // 历史文件损坏/不可读时忽略，历史从空开始。
            }

            RefreshHistoryList();
        }

        /// <summary>
        /// 历史行格式：下发时间|UNIX秒|发送时刻（下发时间为手动设置的时间，发送时刻为实际发送时的电脑时间）。
        /// 兼容旧格式：
        /// 「下发时间|UNIX秒」（无发送时刻，第三段为空同理）；
        /// 「记录时刻|UNIX秒|下发时间」（旧版三段式，同样显示下发时间）。
        /// 三段式歧义用 UNIX 值比对消解：UNIX 与第 1 段匹配为新格式，与第 3 段匹配为旧格式。
        /// </summary>
        private static bool TryParseHistoryLine(string line, out DateTime sendTime, out long unixSeconds, out DateTime sentAt)
        {
            sendTime = default;
            unixSeconds = 0;
            sentAt = default;
            if (string.IsNullOrWhiteSpace(line))
                return false;
            string[] parts = line.Split('|');
            bool TryParseTime(string text, out DateTime time) =>
                DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out time);
            bool TryParseUnix(string text, out long unix) =>
                long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out unix);
            long UnixOf(DateTime time) => new DateTimeOffset(time).ToUnixTimeSeconds();

            if (parts.Length == 2 && TryParseTime(parts[0], out sendTime) && TryParseUnix(parts[1], out unixSeconds))
                return true;
            if (parts.Length == 3 && TryParseTime(parts[0], out DateTime first) && TryParseUnix(parts[1], out unixSeconds))
            {
                // 第三段为空：仅无发送时刻的新格式
                if (string.IsNullOrWhiteSpace(parts[2]))
                {
                    sendTime = first;
                    return true;
                }
                if (TryParseTime(parts[2], out DateTime third))
                {
                    if (UnixOf(first) == unixSeconds)
                    {
                        // 新格式：下发时间|UNIX秒|发送时刻
                        sendTime = first;
                        sentAt = third;
                        return true;
                    }
                    if (UnixOf(third) == unixSeconds)
                    {
                        // 旧格式：记录时刻|UNIX秒|下发时间
                        sendTime = third;
                        sentAt = first;
                        return true;
                    }
                    // 均不匹配：按新格式尽力解析
                    sendTime = first;
                    sentAt = third;
                    return true;
                }
            }
            return false;
        }

        private static string FormatHistoryEntry(DateTime sendTime, long unixSeconds, DateTime sentAt)
        {
            string target = $"{sendTime:yyyy-MM-dd HH:mm:ss}（{unixSeconds}）";
            return sentAt == default ? target : $"{target} ← {sentAt:HH:mm:ss}发送";
        }

        private void RecordManualSend(DateTime sendTime, long unixSeconds)
        {
            _historyRecords.Add((sendTime, unixSeconds, DateTime.Now));
            if (_historyRecords.Count > MaxHistoryRecords)
                _historyRecords.RemoveRange(0, _historyRecords.Count - MaxHistoryRecords);
            RefreshHistoryList();
            SaveHistory();
        }

        private void RefreshHistoryList()
        {
            _lstHistory.BeginUpdate();
            try
            {
                _lstHistory.Items.Clear();
                // 最新记录在最上面
                for (int i = _historyRecords.Count - 1; i >= 0; i--)
                    _lstHistory.Items.Add(FormatHistoryEntry(_historyRecords[i].SendTime, _historyRecords[i].UnixSeconds, _historyRecords[i].SentAt));
            }
            finally
            {
                _lstHistory.EndUpdate();
            }
        }

        private void SaveHistory()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(HistoryFilePath)!);
                File.WriteAllLines(
                    HistoryFilePath,
                    _historyRecords.Select(item =>
                    {
                        string sentAtText = item.SentAt == default
                            ? string.Empty
                            : item.SentAt.ToString("yyyy-MM-dd HH:mm:ss");
                        return $"{item.SendTime:yyyy-MM-dd HH:mm:ss}|{item.UnixSeconds}|{sentAtText}";
                    }),
                    Encoding.UTF8);
            }
            catch
            {
                // 存档失败不影响下发功能（记录仅保存在内存中）。
            }
        }

        // ==================== 定时下发 ====================

        /// <summary>定时手动下发的触发间隔（分钟，1~1440 自由输入）。</summary>
        private int CurrentIntervalMinutes => (int)_numInterval.Value;

        /// <summary>下发中修改间隔：应用新间隔并重置定时手动下发计时。</summary>
        private void OnIntervalValueChanged(object? sender, EventArgs e)
        {
            _manualTimer.Interval = CurrentIntervalMinutes * 60 * 1000;
            UpdateStatus();
        }

        /// <summary>勾选/取消定时手动下发：运行中立即生效（勾选即从此刻重新计时）。</summary>
        private void OnTimedManualCheckedChanged(object? sender, EventArgs e)
        {
            if (!_running)
            {
                UpdateStatus();
                return;
            }
            if (_chkTimedManual.Checked)
                _manualTimer.Start();
            else
                _manualTimer.Stop();
            UpdateStatus();
        }

        private DateTime BuildStartTimeFromSelection()
        {
            int hour = Math.Max(0, _cmbHour.SelectedIndex);
            int minute = Math.Max(0, _cmbMinute.SelectedIndex);
            return TimeSyncSchedule.BuildStartTime(DateTime.Today, hour, minute);
        }

        private async void OnTimeSelectionChanged(object? sender, EventArgs e)
        {
            if (_suppressTimeChanged)
                return;
            if (!_running)
            {
                _startTime = BuildStartTimeFromSelection();
                _nextIndex = 0;
                UpdateStatus();
                return;
            }
            // 下发中改时间：立刻按新时间手动发一次，并从此刻重新计时
            await RestartScheduleAsync();
        }

        /// <summary>
        /// 按当前所选时/分重置基准时间，立刻手动发一次，然后：
        /// 自动下发固定每 1 分钟一次（+1 分钟）一直持续；若勾选定时手动下发，
        /// 每隔 N 分钟再手动发一次（+1 小时递增）。
        /// </summary>
        private async Task RestartScheduleAsync()
        {
            _timer.Stop();
            _manualTimer.Stop();
            _startTime = BuildStartTimeFromSelection();
            _nextIndex = 0;
            _manualHourIndex = 1;    // 立刻发的这次 = 基准（+0 小时），下一次定时手动 = 基准 +1 小时
            _running = true;
            _manualSendPending = true;
            _manualTimer.Interval = CurrentIntervalMinutes * 60 * 1000;
            UpdateButtonsUi();
            UpdateStatus();
            await SendNextAsync();
            if (_running && !IsDisposed)
            {
                _timer.Start();
                if (_chkTimedManual.Checked)
                    _manualTimer.Start();
            }
        }

        private async Task OnTimerTickAsync()
        {
            _timer.Stop();
            if (!_running)
                return;
            await SendNextAsync();
            if (_running && !IsDisposed)
                _timer.Start();
        }

        /// <summary>定时手动下发触发：发送「基准 + 序号小时」，序号递增，记入手动下发历史。</summary>
        private async Task OnManualTimerTickAsync()
        {
            _manualTimer.Stop();
            if (!_running || !_chkTimedManual.Checked)
                return;
            if (_sending)
            {
                // 与自动下发撞车：本轮跳过，下一轮再发（保持节奏）。
                if (!IsDisposed)
                    _manualTimer.Start();
                return;
            }
            DateTime sendTime = TimeSyncSchedule.GetSendTime(_startTime, _manualHourIndex, TimeSyncSchedule.HourStepMinutes);
            _manualHourIndex++;
            await SendAtAsync(sendTime, manual: true);
            if (_running && !IsDisposed)
                _manualTimer.Start();
        }

        private async Task SendNextAsync()
        {
            if (!_running || _sending)
                return;
            DateTime sendTime = TimeSyncSchedule.GetSendTime(_startTime, _nextIndex);
            _nextIndex++;
            await SendAtAsync(sendTime, manual: _manualSendPending);
            _manualSendPending = false;
        }

        /// <summary>发送一个目标时间并更新状态文本；手动成功写入手动下发历史。</summary>
        private async Task SendAtAsync(DateTime sendTime, bool manual)
        {
            _sending = true;
            try
            {
                long unixSeconds = new DateTimeOffset(sendTime).ToUnixTimeSeconds();
                bool ok = await _sendAsync(unixSeconds, manual);
                if (ok && manual)
                    RecordManualSend(sendTime, unixSeconds);
                _lastSendText = ok
                    ? $"上次已发（{(manual ? "手动" : "自动")}）：{sendTime:yyyy-MM-dd HH:mm:ss}（{unixSeconds}）"
                    : $"上次发送失败：{sendTime:HH:mm:ss}（详见通信日志）";
            }
            catch (Exception ex)
            {
                _lastSendText = $"上次发送失败：{sendTime:HH:mm:ss}（{ex.Message}）";
            }
            finally
            {
                _sending = false;
            }
            if (!IsDisposed)
                UpdateStatus();
        }

        /// <summary>停止定时下发（手动点击、串口断开、连接异常或窗口关闭时调用）。</summary>
        public void StopSchedule(string? reason = null)
        {
            if (IsDisposed)
                return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => StopSchedule(reason)));
                return;
            }
            _timer.Stop();
            _manualTimer.Stop();
            _manualSendPending = false;
            bool wasRunning = _running;
            _running = false;
            if (wasRunning && !string.IsNullOrEmpty(reason))
                _lastSendText = $"{reason}；{_lastSendText}";
            UpdateButtonsUi();
            UpdateStatus();
        }

        private void UpdateButtonsUi()
        {
            // 互斥点亮：「下发」绿底白字，「不下发」灰底白字，同一时刻只有一个是点亮状态。
            if (_running)
            {
                _btnStart.BackColor = Color.FromArgb(40, 167, 69);
                _btnStart.ForeColor = Color.White;
                _btnStop.BackColor = SystemColors.Control;
                _btnStop.ForeColor = SystemColors.ControlText;
            }
            else
            {
                _btnStart.BackColor = SystemColors.Control;
                _btnStart.ForeColor = SystemColors.ControlText;
                _btnStop.BackColor = Color.FromArgb(108, 117, 125);
                _btnStop.ForeColor = Color.White;
            }
        }

        private void UpdateStatus()
        {
            DateTime autoNext = TimeSyncSchedule.GetSendTime(_startTime, _nextIndex);
            if (_running)
            {
                string manualLine = _chkTimedManual.Checked
                    ? $"定时手动：每隔 {_numInterval.Value} 分钟触发一次（每次 +1 小时），" +
                      $"下一次 {TimeSyncSchedule.GetSendTime(_startTime, _manualHourIndex, TimeSyncSchedule.HourStepMinutes):HH:mm:ss}（第 {_manualHourIndex} 次）"
                    : "定时手动：未启用";
                _lblStatus.Text =
                    $"自动下发：每 1 分钟一次（+1 分钟），下一次 {autoNext:HH:mm:ss}（第 {_nextIndex} 次，基准 {_startTime:yyyy-MM-dd HH:mm}）\n"
                    + manualLine + "\n" + _lastSendText;
            }
            else
            {
                _lblStatus.Text =
                    $"未下发：基准时间 {_startTime:yyyy-MM-dd HH:mm}，点「下发」立即手动发送一次\n{_lastSendText}";
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _timer.Stop();
            _manualTimer.Stop();
            _running = false;
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
                _manualTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
