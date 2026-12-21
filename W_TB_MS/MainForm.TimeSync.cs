using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using W_TB_MS.Models;

namespace W_TB_MS
{
    public partial class MainForm
    {
        // ==================== 40107~40110 定时时间下发 ====================

        private TimeSyncForm? _timeSyncForm;

        /// <summary>打开（或激活）40107 定时下发窗口。窗口非模态，可一直开着。</summary>
        private void ShowTimeSyncWindow()
        {
            if (_timeSyncForm is { IsDisposed: false })
            {
                if (_timeSyncForm.WindowState == FormWindowState.Minimized)
                    _timeSyncForm.WindowState = FormWindowState.Normal;
                _timeSyncForm.Activate();
                return;
            }

            _timeSyncForm = new TimeSyncForm(SendTimeSyncAsync);
            _timeSyncForm.FormClosed += (s, e) => _timeSyncForm = null;
            _timeSyncForm.Show(this);
        }

        /// <summary>
        /// 下发一次时间戳（0x10 整段写 40107~40110）。与轮询共用串口锁，发送期间暂停轮询。
        /// <paramref name="manual"/> = 用户点击「下发」或下发中修改时/分触发；false = 60 秒定时触发。
        /// 成功后更新虚拟寄存器 30992：手动=1、自动=0，供状态页 bit 曲线使用。
        /// </summary>
        private async Task<bool> SendTimeSyncAsync(long unixSeconds, bool manual)
        {
            if (!_modbus.IsConnected)
            {
                AppendLog("ERR", $"定时同步时间失败：串口未连接（{unixSeconds}）");
                return false;
            }

            ushort[] words = TimeSyncSchedule.EncodeUnix64Seconds(unixSeconds);
            _writeInProgress = true;
            _pollTimer?.Stop();
            try
            {
                await Task.Run(() => _modbus.WriteMultipleRegisters(RegisterMap.SYNC_TIME_ADDR, words));
                DateTime local = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime;
                AppendLog("OK", $"同步时间（{(manual ? "手动" : "自动")}）：{local:yyyy-MM-dd HH:mm:ss}"
                    + $"（{unixSeconds}，{RegisterMap.SYNC_TIME_ADDR}~{RegisterMap.SYNC_TIME_ADDR + 3}）");
                SetRegisterDisplayValue(RegisterMap.SYNC_TIME_ADDR, local.ToString("yyyy-MM-dd HH:mm:ss"));
                SetSyncTimeSendState(manual);
                if (manual)
                    _lastManualSyncSendTime = local;
                return true;
            }
            catch (Exception ex)
            {
                AppendLog("ERR", $"定时同步时间失败：{ex.Message}");
                return false;
            }
            finally
            {
                _writeInProgress = false;
                if (_isPolling
                    && _pollTimer != null
                    && Volatile.Read(ref _reconnectActive) == 0)
                    _pollTimer.Start();
            }
        }
    }
}
