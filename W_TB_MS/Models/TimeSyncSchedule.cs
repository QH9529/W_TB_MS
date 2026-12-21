using System;

namespace W_TB_MS.Models
{
    /// <summary>
    /// 40107~40110「同步时间给热泵主机（4G）」定时下发的纯计算逻辑。
    /// 协议：64 位整型 UNIX 时间戳（单位秒），低地址寄存器保存低 16 位，寄存器内高字节在前。
    /// 例：1697558400 = 0x00000000652EAF80 → AF 80 65 2E 00 00 00 00。
    /// </summary>
    public static class TimeSyncSchedule
    {
        /// <summary>协议要求 4G 模块每分钟写一次；下发间隔以此为基准可调。</summary>
        public const int DefaultSendIntervalMinutes = 1;

        /// <summary>目标时间递增步长：分递增 = 每次下发 +1 分钟。</summary>
        public const int MinuteStepMinutes = 1;

        /// <summary>目标时间递增步长：时递增 = 每次下发 +1 小时。</summary>
        public const int HourStepMinutes = 60;

        /// <summary>起始时间 = 当天日期 + 所选 时:分:00（本地时间）。</summary>
        public static DateTime BuildStartTime(DateTime today, int hour, int minute)
        {
            if (hour is < 0 or > 23)
                throw new ArgumentOutOfRangeException(nameof(hour), "小时必须在 0~23 之间");
            if (minute is < 0 or > 59)
                throw new ArgumentOutOfRangeException(nameof(minute), "分钟必须在 0~59 之间");
            return new DateTime(today.Year, today.Month, today.Day, hour, minute, 0, DateTimeKind.Local);
        }

        /// <summary>第 sendIndex 次下发使用的时间：起始时间 + sendIndex × stepMinutes（跨天自动进位）。</summary>
        public static DateTime GetSendTime(DateTime startTime, int sendIndex, int stepMinutes = MinuteStepMinutes)
        {
            if (sendIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(sendIndex), "下发序号不能为负");
            if (stepMinutes is < 1 or > 1440)
                throw new ArgumentOutOfRangeException(nameof(stepMinutes), "递增步长必须在 1~1440 分钟之间");
            return startTime.AddMinutes((long)sendIndex * stepMinutes);
        }

        /// <summary>本地时间 → 4 个寄存器（低地址存低 16 位）。</summary>
        public static ushort[] EncodeUnix64Words(DateTime localTime)
        {
            return EncodeUnix64Seconds(new DateTimeOffset(localTime).ToUnixTimeSeconds());
        }

        /// <summary>UNIX 秒 → 4 个寄存器（低地址存低 16 位）。</summary>
        public static ushort[] EncodeUnix64Seconds(long unixSeconds)
        {
            if (unixSeconds < 0)
                throw new ArgumentOutOfRangeException(nameof(unixSeconds), "时间戳不能为负值");
            ulong raw = (ulong)unixSeconds;
            ushort[] words = new ushort[4];
            for (int i = 0; i < words.Length; i++)
                words[i] = (ushort)((raw >> (16 * i)) & 0xFFFF);
            return words;
        }

        /// <summary>4 个寄存器 → UNIX 秒（EncodeUnix64Seconds 的逆运算）。</summary>
        public static long DecodeUnix64Seconds(ushort[] words)
        {
            if (words == null || words.Length < 4)
                throw new ArgumentException("需要 4 个寄存器", nameof(words));
            return words[0] | ((long)words[1] << 16) | ((long)words[2] << 32) | ((long)words[3] << 48);
        }
    }
}
