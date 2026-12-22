using System;
using System.Windows.Forms;
using W_TB_MS.Models;

namespace W_TB_MS
{
    public partial class MainForm
    {
        // ==================== W 系列主控 OTA 升级 ====================

        private OtaForm? _otaForm;

        /// <summary>打开（或激活）主控 OTA 升级窗口。窗口非模态；升级期间禁止断开串口。</summary>
        private void ShowOtaWindow()
        {
            if (_otaForm is { IsDisposed: false })
            {
                if (_otaForm.WindowState == FormWindowState.Minimized)
                    _otaForm.WindowState = FormWindowState.Normal;
                _otaForm.Activate();
                return;
            }

            _otaForm = new OtaForm(
                _modbus,
                isConnected: () => _modbus.IsConnected,
                isReconnecting: () => Volatile.Read(ref _reconnectActive) != 0,
                beginBusSession: BeginOtaBusSession,
                endBusSession: EndOtaBusSession,
                mainLog: (level, message) => AppendLog(level, message));
            _otaForm.FormClosed += (s, e) => _otaForm = null;
            _otaForm.Show(this);
        }

        /// <summary>
        /// OTA 开始：暂停轮询（复用「写进行中」机制）、停掉后台重连、应答超时切 3000ms
        /// （主控擦写 Flash 关中断约 300ms，回应答慢，500ms 会误判超时）。
        /// </summary>
        private void BeginOtaBusSession()
        {
            StopBackgroundReconnect();
            _pollTimer?.Stop();
            _writeInProgress = true;
            _modbus.ReadTimeout = OtaProtocol.AckTimeoutOtaMs;
            AppendLog("SYS", $"主控 OTA 开始：轮询已暂停，应答超时 {OtaProtocol.AckTimeoutOtaMs}ms");
        }

        /// <summary>OTA 结束（成功/失败/取消）：恢复应答超时与轮询。</summary>
        private void EndOtaBusSession()
        {
            _modbus.ReadTimeout = OtaProtocol.AckTimeoutNormalMs;
            _writeInProgress = false;
            if (_isPolling
                && _pollTimer != null
                && Volatile.Read(ref _reconnectActive) == 0)
                _pollTimer.Start();
            AppendLog("SYS", "主控 OTA 结束：应答超时与轮询已恢复");
        }
    }
}
