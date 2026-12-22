using System;
using System.Threading;
using System.Threading.Tasks;
using W_TB_MS.Modbus;

namespace W_TB_MS.Models
{
    /// <summary>OTA 进度上报（Percent 按协议粒度：0~3 准备、10~90 传输、99 部署、100 完成）。</summary>
    public sealed class OtaProgress
    {
        public int Percent { get; init; }
        public string Message { get; init; } = "";
    }

    /// <summary>OTA 执行结果。</summary>
    public sealed class OtaResult
    {
        public bool Success { get; init; }
        public uint NewVersion { get; init; }
        public string Message { get; init; } = "";
    }

    /// <summary>
    /// W 系列主控 485 OTA 上传器，流程对照 4G 固件 app/w/w_ota.c 的 w_ota_upgrade_odu()：
    /// 读版本 → 启用升级 → 等就绪 → 写升级信息 → 逐包发送（读序号确认驱动重发）→ 等版本变化。
    /// 调用前由窗体负责：暂停轮询、应答超时切 3000ms；结束后恢复。
    /// </summary>
    public sealed class WOtaUploader
    {
        private readonly ModbusRtuClient _client;
        private readonly Action<string> _log;
        private ushort[] _originalVersionRegs = new ushort[2];   // 升级前版本寄存器原值（等版本变化的比较基准）

        public WOtaUploader(ModbusRtuClient client, Action<string> log)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        /// <summary>读主控当前版本（重发 5 次、间隔 1 秒），同时记录原始寄存器值供等版本变化比较。</summary>
        public async Task<uint> ReadCurrentVersionAsync(CancellationToken ct)
        {
            ushort[] regs = await RetryAsync(
                () => _client.ReadInputRegisters(OtaProtocol.RegVersion, 2),
                OtaProtocol.SendRetryCount, OtaProtocol.SendRetryDelayMs, ct, "读主控当前版本(30003)");
            _originalVersionRegs = new[] { regs[0], regs[1] };
            return OtaProtocol.DecodeWVersion(regs[0], regs[1]);
        }

        /// <summary>执行启用之后的完整升级流程（含逐包发送与等版本变化），成功返回新版本。</summary>
        public async Task<OtaResult> UpgradeAsync(byte[] file, byte verH, byte verM, byte verL,
            IProgress<OtaProgress> progress, CancellationToken ct)
        {
            try
            {
                return await UpgradeCoreAsync(file, verH, verM, verL, progress, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log($"OTA 失败：{ex.Message}");
                return new OtaResult { Success = false, Message = ex.Message };
            }
        }

        private async Task<OtaResult> UpgradeCoreAsync(byte[] file, byte verH, byte verM, byte verL,
            IProgress<OtaProgress> progress, CancellationToken ct)
        {
            int fileSize = file.Length;
            if (fileSize <= 0)
                throw new InvalidOperationException("OTA 包为空");

            // 1、启用新的升级（0x9E99=1）
            Report(progress, 0, "下发启用升级命令（0x9E99=1）…");
            await RetryAsync(
                () => { _client.WriteSingleRegister(OtaProtocol.RegEnable, 1); return true; },
                OtaProtocol.SendRetryCount, OtaProtocol.SendRetryDelayMs, ct, "启用升级(40601)");

            // 2、等待主控就绪（要求机组处于关机状态才会置 1），1 秒 1 次，最长 10 分钟
            Report(progress, 1, "等待主控就绪（要求机组关机，最长 10 分钟）…");
            bool ready = false;
            for (int i = 0; i < OtaProtocol.ReadyWaitSeconds; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    ushort[] regs = _client.ReadInputRegisters(OtaProtocol.RegReady, 1);
                    if (regs[0] == 1)
                    {
                        ready = true;
                        break;
                    }
                    if (i % 30 == 0)
                        _log($"等待主控就绪… {i + 1}/{OtaProtocol.ReadyWaitSeconds} 秒");
                }
                catch (Exception ex)
                {
                    if (i % 30 == 0)
                        _log($"读就绪标志无应答（{i + 1}/{OtaProtocol.ReadyWaitSeconds}）：{ex.Message}");
                }
                await Task.Delay(OtaProtocol.WaitIntervalMs, ct);
            }
            if (!ready)
                throw new TimeoutException("等待主控就绪超时（10 分钟）：请确认机组已关机、串口通信正常");
            _log("主控已就绪，开始传输固件");
            Report(progress, 2, "主控已就绪，下发升级信息…");

            // 3、升级信息（类型=1、版本H、版本L=(M<<8)|L、文件大小H/L；主控顺带清零包序号）
            ushort[] infoRegs = OtaProtocol.BuildInfoRegisters(verH, verM, verL, fileSize);
            await RetryAsync(
                () => { _client.WriteMultipleRegisters(OtaProtocol.RegInfo, infoRegs); return true; },
                OtaProtocol.SendRetryCount, OtaProtocol.SendRetryDelayMs, ct, "升级信息(40602~40606)");
            Report(progress, 3, "升级信息已下发，开始传输固件…");

            // 4、逐包发送：写包只发 1 次 → 读序号确认（+1=成功 / 原值=重写≤3次 / 其他=主控已复位判失败）。
            //    ACK 不可信（主控写 Flash 失败也回正常 ACK），序号寄存器才是唯一可靠判据。
            int totalPacks = (fileSize + OtaProtocol.PackSize - 1) / OtaProtocol.PackSize;
            _log($"固件共 {fileSize} 字节 / {totalPacks} 包（每包 {OtaProtocol.PackSize} 字节）");
            int seq = 0;
            int retryCnt = 0;
            int lastPostedProgress = 0;
            while (seq < totalPacks)
            {
                ct.ThrowIfCancellationRequested();
                bool isLastPack = seq + 1 >= totalPacks;
                ushort[] packRegs = OtaProtocol.BuildPackRegisters((uint)seq, file, seq * OtaProtocol.PackSize);

                // 最后一包：主控写成功后进部署、不再回序号确认 → 连发 5 次（间隔 1 秒）提高送达率，
                // ACK 成败都不判死（无法区分「请求丢了」和「已进部署无应答」），由等版本变化兜底
                if (isLastPack)
                {
                    for (int i = 0; i < OtaProtocol.SendRetryCount; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            await Task.Run(() => _client.WriteMultipleRegisters(OtaProtocol.RegData, packRegs), ct);
                        }
                        catch (Exception ex)
                        {
                            _log($"最后一包第 {i + 1}/{OtaProtocol.SendRetryCount} 次发送无应答（可能已进部署）：{ex.Message}");
                        }
                        if (i < OtaProtocol.SendRetryCount - 1)
                            await Task.Delay(OtaProtocol.SendRetryDelayMs, ct);
                    }
                    _log($"固件发送完成，共 {totalPacks} 包");
                    break;
                }

                // 普通包：只写 1 次；ACK 失败不能立即判死（可能只是 ACK 丢了），由读序号见分晓
                try
                {
                    await Task.Run(() => _client.WriteMultipleRegisters(OtaProtocol.RegData, packRegs), ct);
                }
                catch (Exception ex)
                {
                    _log($"包 {seq} 写入无应答（由读序号确认）：{ex.Message}");
                }

                ushort[] seqRegs = await RetryAsync(
                    () => _client.ReadInputRegisters(OtaProtocol.RegSeq, 2),
                    OtaProtocol.SendRetryCount, OtaProtocol.SendRetryDelayMs, ct, $"读包序号(30504, 包{seq})");
                uint recvSeq = OtaProtocol.DecodeSeq(seqRegs[0], seqRegs[1]);

                if (recvSeq == seq + 1)
                {
                    // 本包写 Flash 成功
                    retryCnt = 0;
                    seq++;
                    int percent = seq * 100 / totalPacks;
                    int postProgress = Math.Min(percent / 10 * 10, 90);
                    if (postProgress >= 10 && postProgress != lastPostedProgress)
                    {
                        lastPostedProgress = postProgress;
                        Report(progress, postProgress, $"传输中：{seq}/{totalPacks} 包");
                    }
                }
                else if (recvSeq == (uint)seq)
                {
                    // 原值：包没写进去（包CRC错/擦写失败/没送到），重写本包
                    retryCnt++;
                    ushort status = TryReadStatus();
                    _log($"包 {seq} 未写入，重写（{retryCnt}/{OtaProtocol.SeqRetryMax}），主控诊断 30506={status}{OtaProtocol.DescribeStatus(status)}");
                    if (retryCnt > OtaProtocol.SeqRetryMax)
                        throw new InvalidOperationException($"包 {seq} 连续重写超限（{OtaProtocol.SeqRetryMax} 次），终止升级");
                }
                else
                {
                    // 回退/乱值：主控已复位（RAM 清零，升级类型寄存器已丢），继续写必被拒
                    throw new InvalidOperationException($"包序号异常（期望 {seq + 1}，读到 {recvSeq}），主控可能已复位，终止升级");
                }
            }
            Report(progress, 99, "固件发送完成，等待主控校验并切换新固件（最长 10 分钟）…");

            // 5、等版本变化：1 秒 1 次，最长 10 分钟。设备重启/部署过程中会读出过渡值
            //    （实测升级完成后先读到 0x00FF/0x00FF，之后才出真实版本），因此全 0 或
            //    非法版本（H>9、M≠0、L>99）都视为过渡值继续等，且要求连续两次读到
            //    相同的有效版本才判成功，避免把重启中的过渡值当成新版本。
            ushort[]? stableCandidate = null;
            for (int i = 0; i < OtaProtocol.ReadyWaitSeconds; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // 等待期间轮询升级诊断（每 5 秒一次，协议表状态码：包CRC错/文件CRC错/Flash写错），
                    // 主控报错时立即给出精确原因，不用干等 10 分钟超时
                    if (i % 5 == 0)
                    {
                        try
                        {
                            ushort status = TryReadStatus();
                            if (status >= OtaProtocol.StatusPackCrcError && status <= OtaProtocol.StatusFlashError)
                                throw new InvalidOperationException(
                                    $"主控升级失败{OtaProtocol.DescribeStatus(status)}（诊断码 {status}），新固件未生效");
                        }
                        catch (InvalidOperationException) { throw; }
                        catch { /* 主控部署/重启期间无应答属正常，忽略 */ }
                    }

                    ushort[] regs = _client.ReadInputRegisters(OtaProtocol.RegVersion, 2);
                    bool changed = regs[0] != _originalVersionRegs[0] || regs[1] != _originalVersionRegs[1];
                    uint candidate = OtaProtocol.DecodeWVersion(regs[0], regs[1]);
                    bool valid = changed
                        && !(regs[0] == 0 && regs[1] == 0)
                        && OtaProtocol.IsValidWVersion(
                            (byte)(candidate >> 24),
                            (byte)((candidate >> 16) & 0xFF),
                            (byte)(candidate & 0xFF));

                    if (!valid)
                    {
                        stableCandidate = null;
                        if (changed && i % 30 == 0)
                            _log($"读到过渡版本值 {regs[0]:X4}/{regs[1]:X4}（设备可能仍在重启），继续等待…");
                    }
                    else if (stableCandidate != null && stableCandidate[0] == regs[0] && stableCandidate[1] == regs[1])
                    {
                        // 连续两次读到相同的有效版本，确认升级成功
                        _log($"主控版本已变化并稳定：{OtaProtocol.FormatVersion(candidate)}，升级成功");
                        Report(progress, 100, $"升级成功：{OtaProtocol.FormatVersion(candidate)}");
                        return new OtaResult
                        {
                            Success = true,
                            NewVersion = candidate,
                            Message = $"升级成功，当前版本 {OtaProtocol.FormatVersion(candidate)}"
                        };
                    }
                    else
                    {
                        stableCandidate = new[] { regs[0], regs[1] };
                        _log($"读到新版本 {OtaProtocol.FormatVersion(candidate)}，待下次确认…");
                    }
                }
                catch (Exception ex)
                {
                    // 主控部署期间无应答属正常，继续等
                    stableCandidate = null;
                    if (i % 30 == 0)
                        _log($"读版本无应答（{i + 1}/{OtaProtocol.ReadyWaitSeconds}，主控可能部署中）：{ex.Message}");
                }
                await Task.Delay(OtaProtocol.WaitIntervalMs, ct);
            }
            throw new TimeoutException("等待主控版本变化超时（10 分钟）：升级结果未知，请给主控重新上电后核对新版本");
        }

        // ==================== 辅助 ====================

        private ushort TryReadStatus()
        {
            try
            {
                return _client.ReadInputRegisters(OtaProtocol.RegStatus, 1)[0];
            }
            catch
            {
                return 0;   // 诊断读失败不影响流程（同 4G 固件）
            }
        }

        private void Report(IProgress<OtaProgress> progress, int percent, string message)
        {
            _log(message);
            progress?.Report(new OtaProgress { Percent = percent, Message = message });
        }

        /// <summary>带重发的 485 事务：每次失败记日志，全部失败抛出携带原因的 TimeoutException。</summary>
        private async Task<T> RetryAsync<T>(Func<T> action, int count, int delayMs, CancellationToken ct, string what)
        {
            Exception last = new TimeoutException("无应答");
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    return await Task.Run(action, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;
                    _log($"{what} 第 {i + 1}/{count} 次失败：{ex.Message}");
                    if (i < count - 1)
                        await Task.Delay(delayMs, ct);
                }
            }
            throw new TimeoutException($"{what} 连续 {count} 次失败：{last.Message}");
        }
    }
}
