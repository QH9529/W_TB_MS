using System.Text;
using W_TB_MS.Models;
using W_TB_MS.Modbus;
using Xunit;

namespace W_TB_MS.Tests;

public class OtaProtocolTests
{
    // ---- 版本编解码（对照 ver_w_to_u32：V1.0.48 读回 reg0=0x0001、reg1=0x0030）----

    [Fact]
    public void DecodeWVersion_V1_0_48_SampleFromReference()
    {
        uint version = OtaProtocol.DecodeWVersion(0x0001, 0x0030);
        Assert.Equal(0x01000030u, version);
        Assert.Equal("V1.0.48", OtaProtocol.FormatVersion(version));
    }

    [Fact]
    public void DecodeWVersion_V2_0_46()
    {
        // reg0 低字节 = H=2；reg1 = (M<<8)|L = 0x002E(46)
        uint version = OtaProtocol.DecodeWVersion(0x0002, 0x002E);
        Assert.Equal("V2.0.46", OtaProtocol.FormatVersion(version));
    }

    [Fact]
    public void FormatVersion_PadsMinorAndBuild()
    {
        Assert.Equal("V9.0.07", OtaProtocol.FormatVersion(0x09000007u));
    }

    // ---- 版本范围校验（H 1~9、M=0、L 1~99）----

    [Theory]
    [InlineData(1, 0, 1, true)]
    [InlineData(9, 0, 99, true)]
    [InlineData(0, 0, 46, false)]   // H 超下界
    [InlineData(10, 0, 46, false)]  // H 超上界
    [InlineData(2, 1, 46, false)]   // M 必须为 0
    [InlineData(2, 0, 0, false)]    // L 超下界
    [InlineData(2, 0, 100, false)]  // L 超上界
    public void IsValidWVersion_RangeChecks(byte h, byte m, byte l, bool expected)
    {
        Assert.Equal(expected, OtaProtocol.IsValidWVersion(h, m, l));
    }

    // ---- 升级信息寄存器（40602~40606）----

    [Fact]
    public void BuildInfoRegisters_W135_V2_0_46_File122880()
    {
        ushort[] regs = OtaProtocol.BuildInfoRegisters(2, 0, 46, 122880);
        Assert.Equal(new ushort[] { 1, 2, 0x002E, 1, 0xE000 }, regs);
    }

    // ---- 包序号解码（30504~30505，高字在前，实测 W135 写包 0 成功后读回 [0,1]=seq 1）----

    [Fact]
    public void DecodeSeq_HighWordFirst_MatchesMeasuredDevice()
    {
        // 实测：写包 0 成功后设备返回 30504=0、30505=1 → seq=1
        Assert.Equal(1u, OtaProtocol.DecodeSeq(0x0000, 0x0001));
        Assert.Equal(0x0001FFFFu, OtaProtocol.DecodeSeq(0x0001, 0xFFFF));
        Assert.Equal(0u, OtaProtocol.DecodeSeq(0x0000, 0x0000));
    }

    // ---- 固件包组帧（0x9E9F ×68 寄存器）----

    [Fact]
    public void BuildPackRegisters_FirstPack_HeaderAndCrcLayout()
    {
        byte[] file = new byte[128];
        file[0] = 0xAA;
        file[127] = 0x55;

        ushort[] regs = OtaProtocol.BuildPackRegisters(0, file, 0);

        Assert.Equal(68, regs.Length);
        // 序号 BE32 = 00 00 00 00 → regs[0]=regs[1]=0
        Assert.Equal(0x0000, regs[0]);
        Assert.Equal(0x0000, regs[1]);
        // 包长 BE16 = 00 80 → regs[2]
        Assert.Equal(0x0080, regs[2]);
        // 数据区首字节 0xAA 装进 regs[3] 高字节，紧随 payload[6]
        Assert.Equal(0xAA00, regs[3]);
        // 数据区尾字节 0x55 是 payload[133] → regs[66] 低字节
        Assert.Equal(0x0055, regs[66]);
        // CRC 只算 128 字节数据区，低字节在前：regs[67] = (crc_lo<<8)|crc_hi
        ushort crc = ModbusRtuClient.CalculateCrc(file, file.Length);
        Assert.Equal((ushort)(((crc & 0xFF) << 8) | (crc >> 8)), regs[67]);
    }

    [Fact]
    public void BuildPackRegisters_SecondPack_SeqNumberBigEndian()
    {
        byte[] file = new byte[130];
        ushort[] regs = OtaProtocol.BuildPackRegisters(1, file, 128);
        // 序号 BE32 = 00 00 00 01 → regs[0]=0x0000、regs[1]=0x0001
        Assert.Equal(0x0000, regs[0]);
        Assert.Equal(0x0001, regs[1]);
        // 末包只有 2 字节有效数据（payload[6..7]=0），其余补 0
        Assert.Equal(0x0000, regs[3]);
        Assert.Equal(0x0080, regs[2]);
    }

    [Fact]
    public void BuildPackRegisters_OffsetOutOfRange_Throws()
    {
        byte[] file = new byte[10];
        Assert.Throws<ArgumentOutOfRangeException>(() => OtaProtocol.BuildPackRegisters(0, file, 11));
    }

    // ---- 文件名解析 ----

    [Fact]
    public void TryParseOtaFileName_W135_SampleName()
    {
        bool ok = OtaProtocol.TryParseOtaFileName("W135_MCU_V2.0.46_20261221_ota.bin",
            out string model, out byte h, out byte m, out byte l, out string error);
        Assert.True(ok, error);
        Assert.Equal("W135", model);
        Assert.Equal(2, h);
        Assert.Equal(0, m);
        Assert.Equal(46, l);
        Assert.Equal("", error);
    }

    [Theory]
    [InlineData("W180_MCU_V2.1.03.bin")]   // M≠0 主控不支持
    [InlineData("W1_MCU_V12.0.01.bin")]    // H 超范围
    [InlineData("固件包.bin")]              // 无版本号
    [InlineData("")]
    public void TryParseOtaFileName_InvalidInputs_FailWithError(string fileName)
    {
        bool ok = OtaProtocol.TryParseOtaFileName(fileName,
            out _, out _, out _, out _, out string error);
        Assert.False(ok);
        Assert.NotEqual("", error);
    }

    // ---- 诊断值描述 ----

    [Fact]
    public void DescribeStatus_KnownCodes()
    {
        Assert.Equal("（包CRC错）", OtaProtocol.DescribeStatus(5));
        Assert.Equal("（文件CRC错）", OtaProtocol.DescribeStatus(6));
        Assert.Equal("（Flash写错）", OtaProtocol.DescribeStatus(7));
        Assert.Equal("", OtaProtocol.DescribeStatus(0));
    }
}
