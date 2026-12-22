using System;
using System.Text.RegularExpressions;

namespace W_TB_MS.Models
{
    /// <summary>
    /// W 系列（W1/W135/W180/W260/W300 通用）主控 485 OTA 协议常量与编解码。
    /// 协议来源：4G 固件 app/w/w_ota.c 的 w_ota_upgrade_odu()（ORB Modbus，主机 0x51，从机 0xF1~0xF4）。
    /// 寄存器地址均为总线原始地址（0x7533=30003、0x9E9F=40607）。
    /// </summary>
    public static class OtaProtocol
    {
        // ---- 寄存器地址（raw，直接上总线） ----
        public const ushort RegVersion = 0x7533;   // 30003~30004 FC04：主控当前版本（2 寄存器）
        public const ushort RegReady = 0x7725;     // 30501 FC04：升级就绪标志（要求机组关机才置 1）
        public const ushort RegSeq = 0x7728;       // 30504~30505 FC04：写包序号确认（u32，写成功才 +1）
        public const ushort RegStatus = 0x772A;    // 30506 FC04：主控 OTA 状态诊断
        public const ushort RegEnable = 0x9E99;    // 40601 FC06：写 1 启用升级
        public const ushort RegInfo = 0x9E9A;      // 40602~40606 FC10：升级信息（5 寄存器，写成功顺带清零包序号）
        public const ushort RegData = 0x9E9F;      // 40607~ FC10：固件包（68 寄存器/包）

        // ---- 协议参数（同 w_ota.c） ----
        public const int PackSize = 128;                     // 每包固件数据字节数（末包不足补 0）
        public const int PackRegisters = PackSize / 2 + 4;   // 68 寄存器：序号2 + 包长1 + 数据64 + CRC1
        public const int SeqRetryMax = 3;                    // 同一包最多重写 3 次（外机卡同一序号 30 秒自复位，预算必须 <30s）
        public const int SendRetryCount = 5;                 // 关键读写重发次数（W_OTA_485_SEND_COUNT）
        public const int SendRetryDelayMs = 1000;            // 重发间隔
        public const int AckTimeoutOtaMs = 3000;             // OTA 期间应答超时（主控擦写 Flash 关中断约 300ms，回应答慢）
        public const int AckTimeoutNormalMs = 500;           // 平时轮询应答超时
        public const int ReadyWaitSeconds = 600;             // 等就绪 / 等版本变化最长 10 分钟
        public const int WaitIntervalMs = 1000;

        // 诊断值（30506 读回）
        public const ushort StatusPackCrcError = 5;   // 包 CRC 错
        public const ushort StatusFileCrcError = 6;   // 整文件 CRC 错
        public const ushort StatusFlashError = 7;     // Flash 写错

        /// <summary>
        /// 30003~30004 读回的两个寄存器值转 (H&lt;&lt;24)|(M&lt;&lt;16)|L。
        /// 对照 ver_w_to_u32：H=reg0 低字节、M=reg1 高字节、L=reg1 低字节。
        /// 例 V1.0.48 读回 reg0=0x0001、reg1=0x0030。
        /// </summary>
        public static uint DecodeWVersion(ushort reg0, ushort reg1)
            => ((uint)(reg0 & 0xFF) << 24) | ((uint)(reg1 >> 8) << 16) | (uint)(reg1 & 0xFF);

        /// <summary>版本 u32 转显示文本，例 0x01000030 → "V1.0.48"。</summary>
        public static string FormatVersion(uint version)
            => $"V{(version >> 24) & 0xFF:D1}.{(version >> 16) & 0xFF:D1}.{version & 0xFF:D2}";

        /// <summary>主控支持的版本范围：H 1~9、M=0、L 1~99（40604=(M&lt;&lt;8)|L 的合法值为 1~99）。</summary>
        public static bool IsValidWVersion(byte verH, byte verM, byte verL)
            => verH is >= 1 and <= 9 && verM == 0 && verL is >= 1 and <= 99;

        /// <summary>40602~40606 升级信息 5 寄存器：类型=1、版本H、版本L=(M&lt;&lt;8)|L、文件大小H、文件大小L。</summary>
        public static ushort[] BuildInfoRegisters(byte verH, byte verM, byte verL, int fileSize)
            => new ushort[]
            {
                1,
                verH,
                (ushort)((verM << 8) | verL),
                (ushort)((fileSize >> 16) & 0xFFFF),
                (ushort)(fileSize & 0xFFFF)
            };

        /// <summary>
        /// 30504~30505 读回的两个寄存器值转包序号 u32。
        /// 实测 W135（V2.0.45）：写包 0 成功后读回 30504=0、30505=1，即高字在前、
        /// 每寄存器大端（BE32 跨两寄存器）：seq = (reg0&lt;&lt;16) | reg1。
        /// 注意：4G 参考实现（ori=0 读回 + SWAP_ENDIAN32）按此实测数据会解出 256，与实机不符，以实测为准。
        /// </summary>
        public static uint DecodeSeq(ushort reg0, ushort reg1)
            => ((uint)reg0 << 16) | reg1;

        /// <summary>
        /// 组一包固件数据（0x9E9F 写 68 寄存器）。
        /// payload = 序号BE32 + 包长BE16(128) + 数据128B（不足补0） + 数据区CRC16（低字节在前，只算 128 字节数据区）。
        /// PC 侧每寄存器装 2 个 payload 字节（高字节在前），总线上字节序即 payload 内存序，
        /// 对应 4G mb 层 hexstr=1 的语义（mb_write_multi_reg 逐寄存器 SWAP_ENDIAN16 后大端上线）。
        /// </summary>
        public static ushort[] BuildPackRegisters(uint seq, byte[] file, int fileOffset)
        {
            if (file == null) throw new ArgumentNullException(nameof(file));
            if (fileOffset < 0 || fileOffset > file.Length)
                throw new ArgumentOutOfRangeException(nameof(fileOffset));

            byte[] payload = new byte[4 + 2 + PackSize + 2];
            payload[0] = (byte)(seq >> 24);
            payload[1] = (byte)(seq >> 16);
            payload[2] = (byte)(seq >> 8);
            payload[3] = (byte)seq;
            payload[4] = 0x00;
            payload[5] = (byte)PackSize;
            int copy = Math.Min(PackSize, file.Length - fileOffset);
            Array.Copy(file, fileOffset, payload, 6, copy);
            byte[] dataArea = new byte[PackSize];
            Array.Copy(payload, 6, dataArea, 0, PackSize);
            ushort crc = Modbus.ModbusRtuClient.CalculateCrc(dataArea, PackSize);
            payload[^2] = (byte)crc;         // CRC 低字节在前（内存小端存放）
            payload[^1] = (byte)(crc >> 8);

            ushort[] regs = new ushort[PackRegisters];
            for (int i = 0; i < PackRegisters; i++)
                regs[i] = (ushort)((payload[2 * i] << 8) | payload[2 * i + 1]);
            return regs;
        }

        private static readonly Regex VersionRegex =
            new(@"V(\d+)\.(\d+)\.(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ModelRegex =
            new(@"^([A-Za-z]+\d+)", RegexOptions.Compiled);

        /// <summary>
        /// 从 OTA 包文件名解析机型与版本，例 "W135_MCU_V2.0.46_20261221_ota.bin" → W135 / 2.0.46。
        /// 版本超出主控支持范围（H 1~9、M=0、L 1~99）时返回失败并给出原因。
        /// </summary>
        public static bool TryParseOtaFileName(string fileName, out string model, out byte verH, out byte verM, out byte verL, out string error)
        {
            model = "W";
            verH = verM = verL = 0;
            error = "";
            if (string.IsNullOrWhiteSpace(fileName))
            {
                error = "文件名为空";
                return false;
            }

            Match verMatch = VersionRegex.Match(fileName);
            if (!verMatch.Success)
            {
                error = "文件名中未找到版本号（形如 V2.0.46）";
                return false;
            }
            if (!int.TryParse(verMatch.Groups[1].Value, out int h)
                || !int.TryParse(verMatch.Groups[2].Value, out int m)
                || !int.TryParse(verMatch.Groups[3].Value, out int l))
            {
                error = "版本号解析失败";
                return false;
            }
            if (!IsValidWVersion((byte)h, (byte)m, (byte)l))
            {
                error = $"版本 V{h}.{m}.{l:D2} 超出主控支持范围（H:1~9，M=0，L:1~99）";
                return false;
            }

            Match modelMatch = ModelRegex.Match(fileName);
            model = modelMatch.Success ? modelMatch.Groups[1].Value : "W";
            verH = (byte)h;
            verM = (byte)m;
            verL = (byte)l;
            return true;
        }

        /// <summary>30506 诊断值转描述文本（读失败返回 0 → 未知）。</summary>
        public static string DescribeStatus(ushort status) => status switch
        {
            StatusPackCrcError => "（包CRC错）",
            StatusFileCrcError => "（文件CRC错）",
            StatusFlashError => "（Flash写错）",
            _ => ""
        };
    }
}
