using System.Text;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Infrastructure.Hardware;

namespace CellHub.Infrastructure.Providers;

/// <summary>
/// 罗技 HID++ 2.0 报文构造与响应解析纯函数（便于单元测试验证）
/// </summary>
public static class LogitechHidppProtocol
{
    public const int LogitechVid = 0x046D;
    public const byte ShortReportId = 0x10;
    public const byte LongReportId = 0x11;
    public const byte SoftwareId = 0x0A;

    public const ushort FeatureRoot = 0x0000;
    public const ushort FeatureDeviceName = 0x0005;
    public const ushort FeatureBatteryStatus = 0x1000;
    public const ushort FeatureBatteryVoltage = 0x1001;
    public const ushort FeatureUnifiedBattery = 0x1004;

    /// <summary>构造 IRoot.GetFeatureIndex(featureId) 查询报文</summary>
    public static byte[] BuildGetFeatureIndexPacket(byte deviceIndex, ushort featureId, bool useLongReport)
    {
        var packet = new byte[useLongReport ? 20 : 7];
        packet[0] = useLongReport ? LongReportId : ShortReportId;
        packet[1] = deviceIndex;
        packet[2] = 0x00; // IRoot index 恒为 0
        packet[3] = SoftwareId; // function 0 + swId
        packet[4] = (byte)(featureId >> 8);
        packet[5] = (byte)(featureId & 0xFF);
        return packet;
    }

    /// <summary>构造通用 Feature Function 调用报文</summary>
    public static byte[] BuildFeatureCallPacket(byte deviceIndex, byte featureIndex, byte functionId, bool useLongReport, params byte[] args)
    {
        var packet = new byte[useLongReport ? 20 : 7];
        packet[0] = useLongReport ? LongReportId : ShortReportId;
        packet[1] = deviceIndex;
        packet[2] = featureIndex;
        packet[3] = (byte)((functionId << 4) | (SoftwareId & 0x0F));
        for (var i = 0; i < args.Length && (4 + i) < packet.Length; i++)
        {
            packet[4 + i] = args[i];
        }

        return packet;
    }

    /// <summary>判断是否为 HID++ 1.0 (0x8F) 或 HID++ 2.0 (0xFF) 错误回包</summary>
    public static bool IsErrorResponse(byte[]? response)
    {
        if (response is null || response.Length < 7)
        {
            return true;
        }

        // HID++ 2.0 错误帧：byte[2] == 0xFF；HID++ 1.0 错误帧（如接收器拒绝直连查询）：byte[2] == 0x8F
        if (response[2] == 0xFF || response[2] == 0x8F)
        {
            return true;
        }

        return false;
    }

    /// <summary>校验回包的 featureIndex 与 softwareId 是否与请求一致，避免把错误/乱序帧误读为电量</summary>
    public static bool MatchesRequestHeader(byte[]? response, byte expectedSlot, byte expectedFeatureIndex, byte expectedFunctionId)
    {
        if (IsErrorResponse(response) || response is null)
        {
            return false;
        }

        var expectedFuncSw = (byte)((expectedFunctionId << 4) | (SoftwareId & 0x0F));
        return response[1] == expectedSlot &&
               response[2] == expectedFeatureIndex &&
               response[3] == expectedFuncSw;
    }

    /// <summary>解析 0x1004 Unified Battery GetStatus 回包</summary>
    public static BatteryComponent? ParseUnifiedBattery1004(byte[] response)
    {
        if (IsErrorResponse(response) || response.Length < 7)
        {
            return null;
        }

        var pct = response[4];
        var chargingRaw = response[6];

        if (pct > 100)
        {
            // 部分设备只上报 4 档粗略电量（bitmask 在 byte 5）
            pct = MapBatteryLevelMask(response[5]);
        }

        var charging = chargingRaw switch
        {
            0x00 => ChargingState.Discharging,
            0x01 or 0x02 => ChargingState.Charging,
            0x03 => ChargingState.Full,
            _ => ChargingState.Unknown
        };

        return new BatteryComponent
        {
            Role = BatteryComponentRole.Main,
            Label = "主电池",
            Percentage = Math.Clamp((int)pct, 0, 100),
            ChargingState = charging,
            IsAvailable = true
        };
    }

    /// <summary>解析 0x1000 Battery Status GetBatteryLevelStatus 回包</summary>
    public static BatteryComponent? ParseBatteryStatus1000(byte[] response)
    {
        if (IsErrorResponse(response) || response.Length < 7)
        {
            return null;
        }

        var pct = response[4];
        if (pct > 100)
        {
            return null;
        }

        var status = response[6];
        var charging = status switch
        {
            0x00 => ChargingState.Discharging,
            0x01 or 0x02 => ChargingState.Charging,
            0x03 or 0x04 => ChargingState.Full,
            _ => ChargingState.Unknown
        };

        return new BatteryComponent
        {
            Role = BatteryComponentRole.Main,
            Label = "主电池",
            Percentage = pct,
            ChargingState = charging,
            IsAvailable = true
        };
    }

    /// <summary>解析 0x1001 Battery Voltage GetBatteryVoltage 回包（将锂电毫伏值映射为估算百分比）</summary>
    public static BatteryComponent? ParseBatteryVoltage1001(byte[] response)
    {
        if (IsErrorResponse(response) || response.Length < 7)
        {
            return null;
        }

        var mv = (response[4] << 8) | response[5];
        if (mv < 1000 || mv > 5000)
        {
            return null;
        }

        var flags = response[6];
        var isCharging = (flags & 0x80) != 0;
        var isFull = isCharging && (flags & 0x07) == 0x04;
        var pct = EstimateLiIonPercentage(mv);

        return new BatteryComponent
        {
            Role = BatteryComponentRole.Main,
            Label = "主电池",
            Percentage = pct,
            VoltageMillivolts = mv,
            ChargingState = isFull ? ChargingState.Full : (isCharging ? ChargingState.Charging : ChargingState.Discharging),
            IsAvailable = true
        };
    }

    private static byte MapBatteryLevelMask(byte mask)
    {
        if ((mask & 0x08) != 0) return 100;
        if ((mask & 0x04) != 0) return 60;
        if ((mask & 0x02) != 0) return 30;
        if ((mask & 0x01) != 0) return 10;
        return 0;
    }

    private static int EstimateLiIonPercentage(int millivolts)
    {
        // 典型单节锂电池放电电压拟合曲线（3.4V ~ 4.18V）
        return millivolts switch
        {
            >= 4180 => 100,
            >= 4060 => 90,
            >= 3980 => 80,
            >= 3920 => 70,
            >= 3870 => 60,
            >= 3820 => 50,
            >= 3790 => 40,
            >= 3770 => 30,
            >= 3740 => 20,
            >= 3680 => 10,
            >= 3500 => 5,
            _ => 1
        };
    }
}

/// <summary>
/// 内置驱动：罗技 Logitech HID++ 2.0 外设（支持 Lightspeed / Bolt / Unifying 接收器及有线直连）
/// </summary>
public sealed class LogitechHidppProvider : IDeviceBatteryProvider
{
    private readonly IHidTransport _hid;

    public string Id => "builtin.logitech.hidpp";
    public string Name => "罗技 Logitech (HID++ 2.0)";
    public string Description => "支持罗技 Lightspeed / Bolt / Unifying 无线接收器与有线直连键鼠的精确电量与充电状态读取。";
    public string Version => "1.0.0";
    public string Author => "CellHub";
    public ExtensionKind Kind => ExtensionKind.BuiltIn;

    public event EventHandler<BatterySnapshot>? SnapshotPushed
    {
        add { }
        remove { }
    }

    public LogitechHidppProvider(IHidTransport hid)
    {
        _hid = hid;
    }

    public async Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken)
    {
        var hidDevices = _hid.EnumerateDevices(LogitechHidppProtocol.LogitechVid);
        // 同一 PID 若同时暴露 20 字节 Long 接口与 7 字节 Short 接口，只选最优 Long 接口，避免重复扫描产生幽灵设备
        var candidates = hidDevices
            .Where(d => d.CanOpenShared && d.UsagePage == 0xFF00 && (d.MaxOutputReportLength >= 20 || d.MaxOutputReportLength >= 7))
            .GroupBy(d => (d.ProductId, d.ContainerId))
            .Select(g => g.OrderByDescending(d => d.MaxOutputReportLength >= 20 && d.MaxInputReportLength >= 20).First())
            .ToList();

        var results = new List<BatterySnapshot>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dev in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var useLong = dev.MaxOutputReportLength >= 20 && dev.MaxInputReportLength >= 20;
            var isReceiver = dev.ProductName.Contains("Receiver", StringComparison.OrdinalIgnoreCase);

            // 无线接收器自身无电池，跳过 0xFF 只扫配对无线槽位 0x01~0x06；有线/直连外设优先查 0xFF
            byte[] slots = isReceiver
                ? new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 }
                : new byte[] { 0xFF, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 };

            foreach (var slot in slots)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var component = await TryReadBatteryForSlotAsync(dev.DevicePath, slot, useLong, cancellationToken);
                if (component is null)
                {
                    continue;
                }

                var realName = await TryReadDeviceNameAsync(dev.DevicePath, slot, useLong, cancellationToken);
                var displayName = !string.IsNullOrWhiteSpace(realName)
                    ? realName
                    : (!string.IsNullOrWhiteSpace(dev.ProductName) ? dev.ProductName : $"Logitech {dev.ProductIdHex}");

                var deviceId = $"logitech:{dev.ProductId:X4}:slot-{slot:X2}";
                if (!seenIds.Add(deviceId + dev.ContainerId))
                {
                    continue;
                }

                results.Add(new BatterySnapshot
                {
                    DeviceId = deviceId,
                    ProviderId = Id,
                    RawName = displayName,
                    VendorName = "Logitech",
                    Category = DeviceCategoryGuesser.Guess(displayName),
                    Transport = slot == 0xFF ? TransportType.UsbWired : TransportType.UsbReceiver24G,
                    IsOnline = true,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    Metadata = new Dictionary<string, string>
                    {
                        ["ContainerId"] = dev.ContainerId ?? string.Empty,
                        ["VID"] = dev.VendorIdHex,
                        ["PID"] = dev.ProductIdHex,
                        ["Slot"] = $"0x{slot:X2}",
                        ["Protocol"] = useLong ? "HID++ 2.0 Long" : "HID++ 2.0 Short"
                    },
                    Components = new[] { component }
                });

                // 如果是直连设备（0xFF）已成功读取，不必再扫描接收器槽位
                if (slot == 0xFF)
                {
                    break;
                }
            }
        }

        return results;
    }

    private async Task<BatteryComponent?> TryReadBatteryForSlotAsync(
        string devicePath,
        byte slot,
        bool useLong,
        CancellationToken cancellationToken)
    {
        // 优先 0x1004 Unified Battery（最新罗技设备主流）
        var idx1004 = await QueryFeatureIndexAsync(devicePath, slot, LogitechHidppProtocol.FeatureUnifiedBattery, useLong, cancellationToken);
        if (idx1004 < 0)
        {
            // 槽位超时无响应或返回 0x8F/0xFF 错误帧，说明该槽位无在线设备，直接跳过后续重试
            return null;
        }

        if (idx1004 > 0)
        {
            var req = LogitechHidppProtocol.BuildFeatureCallPacket(slot, (byte)idx1004, 0x01, useLong);
            var resp = await _hid.SendOutputAndReadAsync(devicePath, req, 220, new[] { req[0], slot }, 6, cancellationToken);
            if (LogitechHidppProtocol.MatchesRequestHeader(resp, slot, (byte)idx1004, 0x01))
            {
                var parsed = LogitechHidppProtocol.ParseUnifiedBattery1004(resp!);
                if (parsed is not null) return parsed;
            }
        }

        // 次选 0x1000 Battery Status
        var idx1000 = await QueryFeatureIndexAsync(devicePath, slot, LogitechHidppProtocol.FeatureBatteryStatus, useLong, cancellationToken);
        if (idx1000 < 0) return null;
        if (idx1000 > 0)
        {
            var req = LogitechHidppProtocol.BuildFeatureCallPacket(slot, (byte)idx1000, 0x00, useLong);
            var resp = await _hid.SendOutputAndReadAsync(devicePath, req, 220, new[] { req[0], slot }, 6, cancellationToken);
            if (LogitechHidppProtocol.MatchesRequestHeader(resp, slot, (byte)idx1000, 0x00))
            {
                var parsed = LogitechHidppProtocol.ParseBatteryStatus1000(resp!);
                if (parsed is not null) return parsed;
            }
        }

        // 兜底 0x1001 Battery Voltage
        var idx1001 = await QueryFeatureIndexAsync(devicePath, slot, LogitechHidppProtocol.FeatureBatteryVoltage, useLong, cancellationToken);
        if (idx1001 > 0)
        {
            var req = LogitechHidppProtocol.BuildFeatureCallPacket(slot, (byte)idx1001, 0x00, useLong);
            var resp = await _hid.SendOutputAndReadAsync(devicePath, req, 220, new[] { req[0], slot }, 6, cancellationToken);
            if (LogitechHidppProtocol.MatchesRequestHeader(resp, slot, (byte)idx1001, 0x00))
            {
                var parsed = LogitechHidppProtocol.ParseBatteryVoltage1001(resp!);
                if (parsed is not null) return parsed;
            }
        }

        return null;
    }

    /// <summary>返回 featureIndex（>0 支持，0 不支持该功能，-1 槽位离线/错误）</summary>
    private async Task<int> QueryFeatureIndexAsync(
        string devicePath,
        byte slot,
        ushort featureId,
        bool useLong,
        CancellationToken cancellationToken)
    {
        var req = LogitechHidppProtocol.BuildGetFeatureIndexPacket(slot, featureId, useLong);
        var resp = await _hid.SendOutputAndReadAsync(devicePath, req, 180, new[] { req[0], slot }, 5, cancellationToken);
        if (resp is null || LogitechHidppProtocol.IsErrorResponse(resp))
        {
            return -1;
        }

        if (!LogitechHidppProtocol.MatchesRequestHeader(resp, slot, 0x00, 0x00) || resp.Length < 5)
        {
            return 0;
        }

        return resp[4];
    }

    private async Task<string?> TryReadDeviceNameAsync(
        string devicePath,
        byte slot,
        bool useLong,
        CancellationToken cancellationToken)
    {
        try
        {
            var nameFeatureIdx = await QueryFeatureIndexAsync(devicePath, slot, LogitechHidppProtocol.FeatureDeviceName, useLong, cancellationToken);
            if (nameFeatureIdx <= 0)
            {
                return null;
            }

            // Function 0: GetCount -> byte 4 为名称总长度
            var lenReq = LogitechHidppProtocol.BuildFeatureCallPacket(slot, (byte)nameFeatureIdx, 0x00, useLong);
            var lenResp = await _hid.SendOutputAndReadAsync(devicePath, lenReq, 220, new[] { lenReq[0], slot }, 5, cancellationToken);
            if (!LogitechHidppProtocol.MatchesRequestHeader(lenResp, slot, (byte)nameFeatureIdx, 0x00) || lenResp is null || lenResp.Length < 5)
            {
                return null;
            }

            var totalLen = Math.Min((int)lenResp[4], 64);
            if (totalLen <= 0)
            {
                return null;
            }

            var sb = new StringBuilder(totalLen);
            var chunkSize = useLong ? 16 : 3;
            for (var offset = 0; offset < totalLen; offset += chunkSize)
            {
                var chunkReq = LogitechHidppProtocol.BuildFeatureCallPacket(slot, (byte)nameFeatureIdx, 0x01, useLong, (byte)offset);
                var chunkResp = await _hid.SendOutputAndReadAsync(devicePath, chunkReq, 220, new[] { chunkReq[0], slot }, 5, cancellationToken);
                if (!LogitechHidppProtocol.MatchesRequestHeader(chunkResp, slot, (byte)nameFeatureIdx, 0x01) || chunkResp is null)
                {
                    break;
                }

                var take = Math.Min(totalLen - offset, chunkResp.Length - 4);
                if (take <= 0)
                {
                    break;
                }

                sb.Append(Encoding.UTF8.GetString(chunkResp, 4, take));
            }

            // 过滤非打印控制字符，确保设备名干净可读
            var cleaned = new string(sb.ToString().Where(c => !char.IsControl(c)).ToArray()).Trim();
            return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
    }
}
