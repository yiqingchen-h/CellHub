using CellHub.Core.Models;
using CellHub.Infrastructure.Providers;
using Xunit;

namespace CellHub.Tests;

public sealed class ProtocolParserTests
{
    [Fact]
    public void Logitech_1004_UnifiedBattery_ParsesPercentageAndCharging()
    {
        // ReportId=0x11, Slot=0x01, FeatureIdx=0x06, Func=0x1A, Pct=78%, LevelMask=0x04, Status=0x01(Charging)
        byte[] resp = { 0x11, 0x01, 0x06, 0x1A, 78, 0x04, 0x01 };

        var comp = LogitechHidppProtocol.ParseUnifiedBattery1004(resp);

        Assert.NotNull(comp);
        Assert.Equal(78, comp!.Percentage);
        Assert.Equal(ChargingState.Charging, comp.ChargingState);
        Assert.True(comp.IsAvailable);
    }

    [Fact]
    public void Logitech_1001_Voltage_EstimatesPercentage()
    {
        // 4065 mV = 0x0FE1, flags = 0x00 (Discharging)
        byte[] resp = { 0x10, 0x01, 0x04, 0x0A, 0x0F, 0xE1, 0x00 };

        var comp = LogitechHidppProtocol.ParseBatteryVoltage1001(resp);

        Assert.NotNull(comp);
        Assert.Equal(90, comp!.Percentage);
        Assert.Equal(4065, comp.VoltageMillivolts);
        Assert.Equal(ChargingState.Discharging, comp.ChargingState);
    }

    [Fact]
    public void Logitech_ErrorPacket_ReturnsNull()
    {
        byte[] errResp20 = { 0x10, 0x01, 0xFF, 0x00, 0x00, 0x08, 0x00 };
        byte[] errResp10 = { 0x10, 0xFF, 0x8F, 0x00, 0x1A, 0x01, 0x00 };
        Assert.Null(LogitechHidppProtocol.ParseUnifiedBattery1004(errResp20));
        Assert.Null(LogitechHidppProtocol.ParseUnifiedBattery1004(errResp10));
        Assert.False(LogitechHidppProtocol.MatchesRequestHeader(errResp10, 0xFF, 0x00, 0x00));
    }

    [Fact]
    public void AirPods_Pro2_ProximityPacket_ParsesLeftRightCase()
    {
        // Type=0x07, Len=0x19, Model=0x2420 (AirPods Pro 2 USB-C)
        // StatusByte=0x02 (not flipped), byte6: left=0x8(80%), right=0x9(90%)
        // byte7: chargeFlags=0x5 (left charging + case charging), case=0x6(60%)
        byte[] data = new byte[27];
        data[0] = 0x07;
        data[1] = 0x19;
        data[2] = 0x01;
        data[3] = 0x24;
        data[4] = 0x20;
        data[5] = 0x02;
        data[6] = 0x89;
        data[7] = 0x56;

        var parsed = AirPodsPacketParser.TryParse(data);

        Assert.NotNull(parsed);
        Assert.Equal("AirPods Pro 2 (USB-C)", parsed!.ModelName);
        Assert.Equal(3, parsed.Components.Count);

        var left = parsed.Components.Single(c => c.Role == BatteryComponentRole.Left);
        var right = parsed.Components.Single(c => c.Role == BatteryComponentRole.Right);
        var box = parsed.Components.Single(c => c.Role == BatteryComponentRole.Case);

        Assert.Equal(80, left.Percentage);
        Assert.Equal(ChargingState.Charging, left.ChargingState);
        Assert.Equal(90, right.Percentage);
        Assert.Equal(ChargingState.Discharging, right.ChargingState);
        Assert.Equal(60, box.Percentage);
        Assert.Equal(ChargingState.Charging, box.ChargingState);
    }

    [Fact]
    public void AirPods_MissingCaseNibble_MarksUnavailable()
    {
        byte[] data = new byte[27];
        data[0] = 0x07;
        data[1] = 0x19;
        data[3] = 0x0E;
        data[4] = 0x20;
        data[5] = 0x02;
        data[6] = 0x5F; // left=50%, right=0xF(离线)
        data[7] = 0x0F; // case=0xF(离线)

        var parsed = AirPodsPacketParser.TryParse(data);

        Assert.NotNull(parsed);
        Assert.Equal(50, parsed!.Components.Single(c => c.Role == BatteryComponentRole.Left).Percentage);
        Assert.False(parsed.Components.Single(c => c.Role == BatteryComponentRole.Right).IsAvailable);
        Assert.False(parsed.Components.Single(c => c.Role == BatteryComponentRole.Case).IsAvailable);
    }

    [Fact]
    public void RazerBarracudaX_Macronix_AssemblesAndParsesSampleBatteryAndCableFrames()
    {
        Assert.Equal((ushort)0x31C3, RazerBarracudaXProtocol.ComputeCrc16Xmodem(System.Text.Encoding.ASCII.GetBytes("123456789")));

        var assembler = new AirohaFrameAssembler();
        // 构造协议解析需要的最小报文，不包含真实设备的采集记录。
        var batReport = CellHub.Core.Rules.HexParser.ParseHexBytes("01 80 0E 50 49 08 00 00 00 07 00 04 00 21 01 01 32");
        var cableReport = CellHub.Core.Rules.HexParser.ParseHexBytes("01 80 0E 50 49 08 00 00 00 07 00 04 00 2A 01 01 00");

        var batFrames = assembler.Feed(RazerBarracudaXProtocol.ExtractChunk(batReport, RazerBarracudaXProtocol.ReportIdMacronix));
        Assert.Single(batFrames);
        Assert.Equal((byte)50, RazerBarracudaXProtocol.ParseCustomerDataReply(batFrames[0], RazerBarracudaXProtocol.CmdBattery));

        var cableFrames = assembler.Feed(RazerBarracudaXProtocol.ExtractChunk(cableReport, RazerBarracudaXProtocol.ReportIdMacronix));
        Assert.Single(cableFrames);
        Assert.Equal((byte)0, RazerBarracudaXProtocol.ParseCustomerDataReply(cableFrames[0], RazerBarracudaXProtocol.CmdCable));
    }
}
