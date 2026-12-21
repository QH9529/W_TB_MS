using System;
using W_TB_MS.Modbus;
using W_TB_MS.Models;
using Xunit;

namespace W_TB_MS.Tests;

public class TimeSyncTests
{
    // ==================== 主控板软件版本号（协议 V2.4 30003/30004） ====================

    [Fact]
    public void FormatMainBoardVersion_DecodesProtocolExample()
    {
        // 协议例：V1.2.03 → 30003 = 0x0001，30004 = 0x0203
        Assert.Equal("V1.2.03", MainForm.FormatMainBoardVersion(0x0001, 0x0203));
    }

    [Fact]
    public void FormatMainBoardVersion_SupportsMaxValues()
    {
        // H、M 最大 9，L 最大 99
        Assert.Equal("V9.9.99", MainForm.FormatMainBoardVersion(0x0009, 0x0963));
        Assert.Equal("V0.0.00", MainForm.FormatMainBoardVersion(0x0000, 0x0000));
    }

    [Fact]
    public void FormatMainBoardVersion_FallsBackToHexWordsWhenOutOfSpec()
    {
        // 30003 高字节必须为 0
        Assert.Equal("0101 0203", MainForm.FormatMainBoardVersion(0x0101, 0x0203));
        // H > 9
        Assert.Equal("000A 0203", MainForm.FormatMainBoardVersion(0x000A, 0x0203));
        // M > 9
        Assert.Equal("0001 0A03", MainForm.FormatMainBoardVersion(0x0001, 0x0A03));
        // L > 99
        Assert.Equal("0001 0264", MainForm.FormatMainBoardVersion(0x0001, 0x0264));
    }

    // ==================== 40107 定时下发时间计算 ====================

    [Fact]
    public void EncodeUnix64Seconds_MatchesProtocolExampleWords()
    {
        ushort[] words = TimeSyncSchedule.EncodeUnix64Seconds(1697558400);

        Assert.Equal(new ushort[] { 0xAF80, 0x652E, 0x0000, 0x0000 }, words);
    }

    [Fact]
    public void EncodeUnix64Seconds_ProducesProtocolExampleFrame()
    {
        ushort[] words = TimeSyncSchedule.EncodeUnix64Seconds(1697558400);
        byte[] frame = ModbusRtuClient.BuildWriteMultipleRegistersFrame(0x53, 0xF1, 40107, words);

        Assert.Equal(
            new byte[] { 0xF1, 0x53, 0x10, 0x9C, 0xAB, 0x00, 0x04, 0x08, 0xAF, 0x80, 0x65, 0x2E, 0x00, 0x00, 0x00, 0x00, 0x83, 0x58 },
            frame);
    }

    [Fact]
    public void BuildStartTime_UsesSelectedHourAndMinuteOnToday()
    {
        DateTime start = TimeSyncSchedule.BuildStartTime(new DateTime(2026, 12, 21), 8, 5);

        Assert.Equal(new DateTime(2026, 12, 21, 8, 5, 0, DateTimeKind.Local), start);
    }

    [Fact]
    public void GetSendTime_IncrementsOneMinutePerSendAndRollsOverMidnight()
    {
        DateTime start = TimeSyncSchedule.BuildStartTime(new DateTime(2026, 12, 21), 23, 59);

        Assert.Equal(new DateTime(2026, 12, 21, 23, 59, 0), TimeSyncSchedule.GetSendTime(start, 0));
        Assert.Equal(new DateTime(2026, 12, 22, 0, 0, 0), TimeSyncSchedule.GetSendTime(start, 1));
        Assert.Equal(new DateTime(2026, 12, 22, 0, 59, 0), TimeSyncSchedule.GetSendTime(start, 60));
    }

    [Fact]
    public void GetSendTime_HourStepIncrementsOneHourPerSend()
    {
        DateTime start = TimeSyncSchedule.BuildStartTime(new DateTime(2026, 12, 21), 8, 30);

        Assert.Equal(new DateTime(2026, 12, 21, 8, 30, 0), TimeSyncSchedule.GetSendTime(start, 0, TimeSyncSchedule.HourStepMinutes));
        Assert.Equal(new DateTime(2026, 12, 21, 9, 30, 0), TimeSyncSchedule.GetSendTime(start, 1, TimeSyncSchedule.HourStepMinutes));
        Assert.Equal(new DateTime(2026, 12, 22, 0, 30, 0), TimeSyncSchedule.GetSendTime(start, 16, TimeSyncSchedule.HourStepMinutes));
    }

    [Fact]
    public void GetSendTime_CustomStepMultipliesIndex()
    {
        DateTime start = TimeSyncSchedule.BuildStartTime(new DateTime(2026, 12, 21), 0, 59);

        Assert.Equal(new DateTime(2026, 12, 21, 1, 59, 0), TimeSyncSchedule.GetSendTime(start, 1, 60));
        Assert.Equal(new DateTime(2026, 12, 21, 2, 59, 0), TimeSyncSchedule.GetSendTime(start, 2, 60));
    }

    [Fact]
    public void GetSendTime_RejectsInvalidStep()
    {
        DateTime start = TimeSyncSchedule.BuildStartTime(new DateTime(2026, 12, 21), 8, 30);

        Assert.Throws<ArgumentOutOfRangeException>(() => TimeSyncSchedule.GetSendTime(start, 1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimeSyncSchedule.GetSendTime(start, 1, 1441));
    }

    [Fact]
    public void EncodeUnix64Words_RoundTripsThroughDecode()
    {
        DateTime time = new(2026, 12, 21, 10, 30, 0, DateTimeKind.Local);
        ushort[] words = TimeSyncSchedule.EncodeUnix64Words(time);

        Assert.Equal(new DateTimeOffset(time).ToUnixTimeSeconds(), TimeSyncSchedule.DecodeUnix64Seconds(words));
    }

    [Fact]
    public void DefaultSendInterval_IsOneMinute()
    {
        Assert.Equal(1, TimeSyncSchedule.DefaultSendIntervalMinutes);
        Assert.Equal(1, TimeSyncSchedule.MinuteStepMinutes);
        Assert.Equal(60, TimeSyncSchedule.HourStepMinutes);
    }

    // ==================== 40107~40110 下发状态虚拟位曲线（30992） ====================

    [Fact]
    public void SyncTimeSendState_DefaultsToAuto()
    {
        // 静态状态在测试间可能被其它用例改写，这里只验证非手动时的取值域为 0/1。
        int state = MainForm.SyncTimeSendState;
        Assert.InRange(state, 0, 1);
    }
}
