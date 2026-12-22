using System;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using W_TB_MS.Models;
using W_TB_MS.Modbus;

namespace W_TB_MS
{
    /// <summary>
    /// W 系列主控 OTA 升级窗口：加载 OTA 包（.bin）→ 485 直升主控（不经云端）。
    /// 交互：选包自动解析机型/版本（可手改）→「开始升级」跑完整流程 → 进度条 + 日志 + 历史记录。
    /// 升级期间由主窗体暂停轮询、应答超时切 3000ms，结束自动恢复。
    /// </summary>
    internal sealed class OtaForm : Form
    {
        private readonly ModbusRtuClient _modbus;
        private readonly Func<bool> _isConnected;
        private readonly Func<bool> _isReconnecting;
        private readonly Action _beginBusSession;          // 暂停轮询 + 应答超时切 OTA（3000ms）
        private readonly Action _endBusSession;            // 恢复轮询 + 应答超时
        private readonly Action<string, string> _mainLog;  // (级别 SYS/ERR, 消息) 写主界面通信日志

        private readonly TextBox _txtFile = new();
        private readonly Button _btnBrowse = new();
        private readonly Label _lblFileInfo = new();
        private readonly TextBox _txtVersion = new();
        private readonly Label _lblCurrentVer = new();
        private readonly Button _btnStart = new();
        private readonly Button _btnCancel = new();
        private readonly ProgressBar _progress = new();
        private readonly Label _lblStage = new();
        private readonly ListBox _lstOtaLog = new();
        private readonly ListBox _lstHistory = new();

        private CancellationTokenSource? _cts;
        private bool _running;
        private byte[]? _fileBytes;
        private string _model = "W";

        private const int MaxHistoryRecords = 200;
        private static readonly string HistoryFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "W_TB_MS",
            "ota_history.txt");
        private readonly List<string> _historyRecords = new();

        public bool IsOtaRunning => _running;

        public OtaForm(ModbusRtuClient modbus, Func<bool> isConnected, Func<bool> isReconnecting,
            Action beginBusSession, Action endBusSession, Action<string, string> mainLog)
        {
            _modbus = modbus ?? throw new ArgumentNullException(nameof(modbus));
            _isConnected = isConnected;
            _isReconnecting = isReconnecting;
            _beginBusSession = beginBusSession;
            _endBusSession = endBusSession;
            _mainLog = mainLog;

            Text = "主控升级（OTA · W 系列）";
            ClientSize = new Size(480, 640);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            var lblTitle = new Label
            {
                Text = "OTA 升级包（.bin）",
                Location = new Point(16, 14),
                AutoSize = true,
                Font = new Font("Microsoft YaHei", 9, FontStyle.Bold)
            };
            _txtFile.Location = new Point(16, 38);
            _txtFile.Size = new Size(366, 23);
            _txtFile.ReadOnly = true;
            _btnBrowse.Text = "浏览…";
            _btnBrowse.Location = new Point(390, 37);
            _btnBrowse.Size = new Size(74, 25);

            _lblFileInfo.Location = new Point(16, 68);
            _lblFileInfo.Size = new Size(448, 54);
            _lblFileInfo.ForeColor = Color.DimGray;

            var lblVersion = new Label { Text = "固件版本：", Location = new Point(16, 130), AutoSize = true };
            _txtVersion.Location = new Point(92, 126);
            _txtVersion.Width = 90;
            var lblVersionHint = new Label
            {
                Text = "格式 V?.?.??（H:1~9，M=0，L:1~99），可手改",
                Location = new Point(190, 130),
                AutoSize = true,
                ForeColor = Color.Gray
            };

            _lblCurrentVer.Location = new Point(16, 156);
            _lblCurrentVer.Size = new Size(448, 20);
            _lblCurrentVer.Text = "主控当前版本：未读取（点「开始升级」后自动读取）";
            _lblCurrentVer.ForeColor = Color.DimGray;

            _btnStart.Text = "开始升级";
            _btnStart.Location = new Point(16, 186);
            _btnStart.Size = new Size(100, 34);
            _btnStart.FlatStyle = FlatStyle.Flat;
            _btnStart.UseVisualStyleBackColor = false;
            _btnStart.Font = new Font("Microsoft YaHei", 9, FontStyle.Bold);
            _btnCancel.Text = "取消";
            _btnCancel.Location = new Point(124, 186);
            _btnCancel.Size = new Size(90, 34);
            _btnCancel.FlatStyle = FlatStyle.Flat;
            _btnCancel.Enabled = false;

            _progress.Location = new Point(16, 232);
            _progress.Size = new Size(448, 20);
            _lblStage.Location = new Point(16, 256);
            _lblStage.Size = new Size(448, 22);
            _lblStage.ForeColor = Color.DimGray;

            var lblOtaLog = new Label
            {
                Text = "升级日志",
                Location = new Point(16, 284),
                AutoSize = true,
                Font = new Font("Microsoft YaHei", 9, FontStyle.Bold)
            };
            _lstOtaLog.Location = new Point(16, 306);
            _lstOtaLog.Size = new Size(448, 118);
            _lstOtaLog.Font = new Font("Consolas", 9);
            _lstOtaLog.HorizontalScrollbar = true;

            var lblHistory = new Label
            {
                Text = "升级历史记录",
                Location = new Point(16, 428),
                AutoSize = true,
                Font = new Font("Microsoft YaHei", 9, FontStyle.Bold)
            };
            _lstHistory.Location = new Point(16, 450);
            _lstHistory.Size = new Size(448, 104);
            _lstHistory.Font = new Font("Consolas", 9);
            _lstHistory.HorizontalScrollbar = true;

            var lblHint = new Label
            {
                Text = "协议：W 系列主控统一 485 OTA（W1/W135/W180/W260/W300 通用），从机地址取主界面当前所选。\n"
                    + "升级要求：机组处于关机状态；升级中不得断电/拔串口；同一 485 总线上不要有其他主机同时轮询该外机。\n"
                    + "全程约 5~20 分钟（传输约 3~5 分钟 + 等就绪/部署各最长 10 分钟），升级中主界面轮询会自动暂停。",
                Location = new Point(16, 560),
                Size = new Size(448, 66),
                ForeColor = Color.Gray
            };

            Controls.AddRange(new Control[]
            {
                lblTitle, _txtFile, _btnBrowse, _lblFileInfo,
                lblVersion, _txtVersion, lblVersionHint, _lblCurrentVer,
                _btnStart, _btnCancel, _progress, _lblStage,
                lblOtaLog, _lstOtaLog, lblHistory, _lstHistory, lblHint
            });

            LoadHistory();
            _btnBrowse.Click += (s, e) => BrowseFile();
            _btnStart.Click += async (s, e) => await StartUpgradeAsync();
            _btnCancel.Click += (s, e) =>
            {
                _cts?.Cancel();
                AppendOtaLog("正在取消（等待当前 485 事务结束）…");
            };
        }

        // ==================== 选包 ====================

        private void BrowseFile()
        {
            using var dialog = new OpenFileDialog
            {
                Title = "选择 OTA 升级包",
                Filter = "OTA 升级包 (*.bin)|*.bin|所有文件 (*.*)|*.*"
            };
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;

            try
            {
                byte[] bytes = File.ReadAllBytes(dialog.FileName);
                if (bytes.Length == 0)
                {
                    MessageBox.Show("文件内容为空。", "无效文件", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _fileBytes = bytes;
                _txtFile.Text = dialog.FileName;

                string md5 = Convert.ToHexString(MD5.HashData(bytes));
                int totalPacks = (bytes.Length + OtaProtocol.PackSize - 1) / OtaProtocol.PackSize;
                string modelText = "";
                if (OtaProtocol.TryParseOtaFileName(Path.GetFileName(dialog.FileName),
                        out string model, out byte h, out byte m, out byte l, out string _))
                {
                    _model = model;
                    _txtVersion.Text = $"V{h}.{m}.{l:D2}";
                    modelText = $"机型：{model}（按文件名解析）\n";
                }
                else
                {
                    _model = "W";
                    _txtVersion.Text = "";
                    modelText = "机型：未能从文件名解析，请手填版本\n";
                }
                _lblFileInfo.Text = $"{modelText}大小：{bytes.Length:N0} 字节 / {totalPacks} 包    MD5：{md5}";
                AppendOtaLog($"已加载 {dialog.FileName}");
                UpdateStartButton();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"读取文件失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>校验并解析手填版本文本（V?.?.??），失败返回 false 并提示。</summary>
        private bool TryGetFirmwareVersion(out byte verH, out byte verM, out byte verL, out string error)
        {
            verH = verM = verL = 0;
            error = "";
            string text = _txtVersion.Text.Trim();
            if (OtaProtocol.TryParseOtaFileName(text, out _, out verH, out verM, out verL, out error))
                return true;
            error = string.IsNullOrEmpty(error) ? "版本格式无效" : error;
            return false;
        }

        // ==================== 升级执行 ====================

        private async Task StartUpgradeAsync()
        {
            if (_running)
                return;
            if (_fileBytes is null || _fileBytes.Length == 0)
            {
                MessageBox.Show("请先选择 OTA 升级包。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!TryGetFirmwareVersion(out byte verH, out byte verM, out byte verL, out string verError))
            {
                MessageBox.Show(verError, "版本无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!_isConnected())
            {
                MessageBox.Show("请先在主界面连接串口。", "未连接", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_isReconnecting())
            {
                MessageBox.Show("串口正在自动重连，请等重连成功后再升级。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _running = true;
            _cts = new CancellationTokenSource();
            SetRunningUi(true);
            _progress.Value = 0;
            SetStage("准备升级…", Color.DimGray);
            _beginBusSession();
            CancellationToken ct = _cts.Token;

            try
            {
                var uploader = new WOtaUploader(_modbus,
                    msg => AppendOtaLog(msg));
                var progress = new Progress<OtaProgress>(p =>
                {
                    if (IsDisposed)
                        return;
                    _progress.Value = Math.Min(Math.Max(p.Percent, 0), 100);
                    SetStage(p.Message, Color.DimGray);
                });

                // 读主控当前版本（版本预检）
                uint curVersion;
                try
                {
                    curVersion = await Task.Run(() => uploader.ReadCurrentVersionAsync(ct), ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    FinishOta(false, $"读取主控当前版本失败：{ex.Message}");
                    return;
                }
                if (!IsDisposed)
                {
                    _lblCurrentVer.Text = $"主控当前版本：{OtaProtocol.FormatVersion(curVersion)}";
                }

                uint newVersion = ((uint)verH << 24) | ((uint)verM << 16) | verL;
                string oldVerText = OtaProtocol.FormatVersion(curVersion);
                if (curVersion == newVersion)
                {
                    if (MessageBox.Show($"主控当前版本已是 {oldVerText}（与升级包相同），仍要继续升级吗？",
                            "版本相同", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                            MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    {
                        FinishOta(false, "已取消：主控版本与升级包相同");
                        return;
                    }
                }
                else if (newVersion < curVersion)
                {
                    if (MessageBox.Show($"升级包版本 {OtaProtocol.FormatVersion(newVersion)} 低于主控当前版本 {oldVerText}（降级）。\n确定继续吗？",
                            "降级警告", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                            MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    {
                        FinishOta(false, "已取消：降级未获确认");
                        return;
                    }
                }

                OtaResult result = await uploader.UpgradeAsync(_fileBytes, verH, verM, verL, progress, ct);
                if (result.Success)
                {
                    SetStage(result.Message, Color.Green);
                    RecordHistory($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}|{_model}|{oldVerText}|{OtaProtocol.FormatVersion(result.NewVersion)}|成功");
                    _mainLog("SYS", $"主控 OTA 成功：{_model} {oldVerText} → {OtaProtocol.FormatVersion(result.NewVersion)}");
                }
                else
                {
                    SetStage($"升级失败：{result.Message}", Color.Red);
                    RecordHistory($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}|{_model}|{oldVerText}|{OtaProtocol.FormatVersion(newVersion)}|失败：{result.Message}");
                    _mainLog("ERR", $"主控 OTA 失败：{result.Message}");
                }
            }
            catch (OperationCanceledException)
            {
                SetStage("升级已取消", Color.Orange);
                RecordHistory($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}|{_model}|--|--|取消");
                _mainLog("SYS", "主控 OTA 已取消");
            }
            catch (Exception ex)
            {
                SetStage($"升级异常：{ex.Message}", Color.Red);
                RecordHistory($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}|{_model}|--|--|异常：{ex.Message}");
                _mainLog("ERR", $"主控 OTA 异常：{ex.Message}");
            }
            finally
            {
                _endBusSession();
                _running = false;
                if (!IsDisposed)
                    SetRunningUi(false);
                _cts?.Dispose();
                _cts = null;
            }
        }

        /// <summary>升级结束（成功/失败/取消）统一收尾：写一条日志并恢复按钮状态。</summary>
        private void FinishOta(bool success, string message)
        {
            SetStage(message, success ? Color.Green : Color.Red);
            AppendOtaLog(message);
            _mainLog(success ? "SYS" : "ERR", $"主控 OTA：{message}");
        }

        private void SetRunningUi(bool running)
        {
            _btnStart.Enabled = !running && _fileBytes is not null;
            _btnCancel.Enabled = running;
            _btnBrowse.Enabled = !running;
            _txtVersion.Enabled = !running;
        }

        private void UpdateStartButton() => SetRunningUi(_running);

        private void SetStage(string text, Color color)
        {
            if (IsDisposed)
                return;
            _lblStage.Text = text;
            _lblStage.ForeColor = color;
        }

        private void AppendOtaLog(string message)
        {
            if (IsDisposed || Disposing)
                return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => AppendOtaLog(message)));
                return;
            }
            _lstOtaLog.Items.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
            while (_lstOtaLog.Items.Count > 300)
                _lstOtaLog.Items.RemoveAt(0);
            _lstOtaLog.TopIndex = _lstOtaLog.Items.Count - 1;
        }

        // ==================== 历史记录 ====================

        private void LoadHistory()
        {
            try
            {
                if (File.Exists(HistoryFilePath))
                {
                    _historyRecords.AddRange(File.ReadAllLines(HistoryFilePath, Encoding.UTF8)
                        .Where(line => !string.IsNullOrWhiteSpace(line)));
                }
            }
            catch
            {
                // 历史文件损坏/不可读时忽略，历史从空开始。
            }
            RefreshHistoryList();
        }

        private void RecordHistory(string line)
        {
            _historyRecords.Add(line);
            if (_historyRecords.Count > MaxHistoryRecords)
                _historyRecords.RemoveRange(0, _historyRecords.Count - MaxHistoryRecords);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(HistoryFilePath)!);
                File.WriteAllLines(HistoryFilePath, _historyRecords, Encoding.UTF8);
            }
            catch
            {
                // 存档失败不影响升级功能（记录仅保存在内存中）。
            }
            if (!IsDisposed && !Disposing)
                RefreshHistoryList();
        }

        private void RefreshHistoryList()
        {
            _lstHistory.BeginUpdate();
            try
            {
                _lstHistory.Items.Clear();
                // 最新记录在最上面，行格式：时间|机型|旧版本|新版本|结果
                for (int i = _historyRecords.Count - 1; i >= 0; i--)
                    _lstHistory.Items.Add(_historyRecords[i].Replace("|", "  "));
            }
            finally
            {
                _lstHistory.EndUpdate();
            }
        }

        // ==================== 窗口关闭 ====================

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_running)
            {
                DialogResult choice = MessageBox.Show(
                    "主控升级正在进行中，关闭窗口将中断升级（主控可能停留在等待状态）。\n确定要关闭并取消升级吗？",
                    "升级进行中",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (choice != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                _cts?.Cancel();
            }
            base.OnFormClosing(e);
        }
    }
}
