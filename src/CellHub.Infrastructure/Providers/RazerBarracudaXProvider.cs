using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using HidSharp;
using CellHub.Infrastructure.Hardware;

namespace CellHub.Infrastructure.Providers;

/// <summary>
/// 雷蛇 Razer Barracuda X (2022) 2.4G Airoha 协议纯函数封装与流式帧重组器
/// （支持 Macronix 1532:0552 与 YS-Tech 1532:0550 两款接收器）
/// </summary>
public static class RazerBarracudaXProtocol
{
    public const int RazerVid = 0x1532;
    public const int PidMacronix = 0x0552;
    public const int PidYsTech = 0x0550;

    public const byte ReportIdMacronix = 0x01;
    public const byte ReportIdYsTech = 0x02;
    public const int ReportLength = 64;

    public const byte CmdBattery = 0x21;
    public const byte CmdCable = 0x2A;

    /// <summary>从 64 字节 HID Input 报告中提取隧道字节流片段</summary>
    public static byte[] ExtractChunk(byte[] report, byte reportId)
    {
        if (reportId == ReportIdMacronix && report.Length >= 3 && report[0] == ReportIdMacronix && report[1] == 0x80)
        {
            var len = Math.Min((int)report[2], report.Length - 3);
            if (len > 0)
            {
                var slice = new byte[len];
                Array.Copy(report, 3, slice, 0, len);
                return slice;
            }
        }
        else if (reportId == ReportIdYsTech && report.Length >= 2 && report[0] == ReportIdYsTech)
        {
            var len = Math.Min((int)report[1], report.Length - 2);
            if (len > 0)
            {
                var slice = new byte[len];
                Array.Copy(report, 2, slice, 0, len);
                return slice;
            }
        }

        return Array.Empty<byte>();
    }

    /// <summary>构造 Macronix / YS-Tech 64 字节 Output 报告</summary>
    public static byte[] BuildCommandReport(byte reportId, byte group, byte seq, params byte[] body)
    {
        var payload = new byte[4 + body.Length];
        payload[0] = 0x50;
        payload[1] = 0x41;
        payload[2] = group;
        payload[3] = seq;
        Array.Copy(body, 0, payload, 4, body.Length);

        var frame = new byte[ReportLength];
        if (reportId == ReportIdMacronix)
        {
            frame[0] = ReportIdMacronix;
            frame[1] = 0x80;
            frame[2] = (byte)payload.Length;
            Array.Copy(payload, 0, frame, 3, payload.Length);
        }
        else
        {
            frame[0] = ReportIdYsTech;
            frame[1] = 0x80;
            frame[2] = (byte)payload.Length;
            Array.Copy(payload, 0, frame, 5, payload.Length);
            var crc = ComputeCrc16Xmodem(frame);
            frame[3] = (byte)(crc & 0xFF);
            frame[4] = (byte)(crc >> 8);
        }

        return frame;
    }

    public static ushort ComputeCrc16Xmodem(byte[] data)
    {
        ushort crc = 0;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
        }

        return crc;
    }

    /// <summary>解析 Customer-Data GET 响应帧（family 0x08, op 0x01）</summary>
    public static byte? ParseCustomerDataReply(byte[] frame, byte expectedCmd)
    {
        if (frame.Length < 14)
        {
            return null;
        }

        if (frame[0] != 0x50 || frame[1] != 0x49 || frame[2] != 0x08)
        {
            return null;
        }

        if (frame[10] != expectedCmd || frame[11] != 0x01 || frame[12] < 1)
        {
            return null;
        }

        return frame[13];
    }

    public static bool IsRemoteModeAck(byte[] frame, byte seq)
    {
        return frame.Length >= 13 &&
               frame[0] == 0x50 &&
               frame[1] == 0x49 &&
               frame[10] == 0x0E &&
               frame[11] == (byte)(0x80 | seq) &&
               frame[12] == 0x00;
    }
}

/// <summary>
/// Airoha 50 49 流式帧重组器（处理跨报告拆包与单报告多帧）
/// </summary>
public sealed class AirohaFrameAssembler
{
    private readonly List<byte> _buffer = new();

    public IReadOnlyList<byte[]> Feed(byte[] chunk)
    {
        var frames = new List<byte[]>();
        if (chunk.Length == 0)
        {
            return frames;
        }

        _buffer.AddRange(chunk);

        while (true)
        {
            var start = FindHeader(_buffer);
            if (start < 0)
            {
                // 保留末尾可能截断的 0x50
                var keepTail = _buffer.Count > 0 && _buffer[^1] == 0x50;
                _buffer.Clear();
                if (keepTail) _buffer.Add(0x50);
                break;
            }

            if (start > 0)
            {
                _buffer.RemoveRange(0, start);
            }

            if (_buffer.Count < 10)
            {
                break;
            }

            var payloadLen = _buffer[8] | (_buffer[9] << 8);
            var totalLen = 10 + payloadLen;
            if (totalLen < 10 || totalLen > 256)
            {
                _buffer.RemoveRange(0, 2);
                continue;
            }

            if (_buffer.Count < totalLen)
            {
                break;
            }

            frames.Add(_buffer.GetRange(0, totalLen).ToArray());
            _buffer.RemoveRange(0, totalLen);
        }

        return frames;
    }

    private static int FindHeader(List<byte> buf)
    {
        for (var i = 0; i < buf.Count - 1; i++)
        {
            if (buf[i] == 0x50 && buf[i + 1] == 0x49)
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>
/// 内置驱动：雷蛇 Razer Barracuda X (2022) 2.4G 无线耳机（支持 Macronix 0x0552 与 YS-Tech 0x0550 接收器）
/// </summary>
public sealed class RazerBarracudaXProvider : IDeviceBatteryProvider
{
    private readonly SemaphoreSlim _dongleGate = new(1, 1);
    private byte _seq;

    public string Id => "builtin.razer.barracudax";
    public string Name => "雷蛇 Razer Barracuda X (2.4G)";
    public string Description => "直接通过 2.4GHz 接收器（Macronix 0x0552 / YS-Tech 0x0550）查询 Barracuda X (2022) 精确电量与充电状态，无需雷云。";
    public string Version => "1.0.0";
    public string Author => "CellHub";
    public ExtensionKind Kind => ExtensionKind.BuiltIn;

    public event EventHandler<BatterySnapshot>? SnapshotPushed
    {
        add { }
        remove { }
    }

    public async Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken)
    {
        await _dongleGate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run<IReadOnlyList<BatterySnapshot>>(() => PollInternal(cancellationToken), cancellationToken);
        }
        finally
        {
            _dongleGate.Release();
        }
    }

    private IReadOnlyList<BatterySnapshot> PollInternal(CancellationToken cancellationToken)
    {
        var results = new List<BatterySnapshot>();
        var targets = HidTransport.GetDevices(RazerBarracudaXProtocol.RazerVid)
            .Where(d => (d.ProductID == RazerBarracudaXProtocol.PidMacronix || d.ProductID == RazerBarracudaXProtocol.PidYsTech) &&
                SafeGetMaxOut(d) == RazerBarracudaXProtocol.ReportLength &&
                SafeGetMaxIn(d) == RazerBarracudaXProtocol.ReportLength)
            .GroupBy(d => (d.ProductID, Container: DeviceContainer.FromHid(d.DevicePath)));
        foreach (var group in targets)
            results.AddRange(PollReceiver(group.First(), group.Key.Container, cancellationToken));
        return results;
    }

    private IReadOnlyList<BatterySnapshot> PollReceiver(HidDevice target, string? container, CancellationToken cancellationToken)
    {
        var results = new List<BatterySnapshot>();
        var reportId = target.ProductID == RazerBarracudaXProtocol.PidMacronix
            ? RazerBarracudaXProtocol.ReportIdMacronix
            : RazerBarracudaXProtocol.ReportIdYsTech;

        var openCfg = new OpenConfiguration();
        openCfg.SetOption(OpenOption.Exclusive, false);
        openCfg.SetOption(OpenOption.Priority, OpenPriority.Normal);

        if (!target.TryOpen(openCfg, out var stream) || stream is null)
        {
            return results;
        }

        using (stream)
        {
            stream.ReadTimeout = 450;
            stream.WriteTimeout = 500;
            var assembler = new AirohaFrameAssembler();

            // 1) Macronix 接收器执行 App Mode 握手
            if (reportId == RazerBarracudaXProtocol.ReportIdMacronix)
            {
                var hs = new byte[RazerBarracudaXProtocol.ReportLength];
                hs[0] = RazerBarracudaXProtocol.ReportIdMacronix;
                hs[1] = 0x40;
                stream.Write(hs, 0, hs.Length);
                TryDrainUntil(stream, 450, r => r.Length >= 4 && r[0] == 0x01 && r[1] == 0x40);
            }

            // 2) 开启 Remote Mode（将命令路由给耳机）
            var seqOn = NextSeq();
            var rmOn = RazerBarracudaXProtocol.BuildCommandReport(reportId, 0x0E, seqOn, 0x02, 0xE1, 0x01);
            stream.Write(rmOn, 0, rmOn.Length);
            var ackOn = WaitForFrame(stream, assembler, reportId, 900, f => RazerBarracudaXProtocol.IsRemoteModeAck(f, seqOn), cancellationToken);
            if (ackOn is null)
            {
                // 耳机已关机、休眠或切到蓝牙模式
                return results;
            }

            try
            {
                // 3) 查询实时电量（cmd = 0x21）
                var seqBat = NextSeq();
                var batReq = RazerBarracudaXProtocol.BuildCommandReport(reportId, 0x08, seqBat, 0x03, RazerBarracudaXProtocol.CmdBattery, 0x00, 0x00);
                stream.Write(batReq, 0, batReq.Length);
                var batFrame = WaitForFrame(stream, assembler, reportId, 1400, f => RazerBarracudaXProtocol.ParseCustomerDataReply(f, RazerBarracudaXProtocol.CmdBattery).HasValue, cancellationToken);
                var pct = batFrame is not null ? RazerBarracudaXProtocol.ParseCustomerDataReply(batFrame, RazerBarracudaXProtocol.CmdBattery) : null;

                if (!pct.HasValue || pct.Value > 100)
                {
                    return results;
                }

                // 4) 查询充电线状态（cmd = 0x2A）
                var seqCable = NextSeq();
                var cableReq = RazerBarracudaXProtocol.BuildCommandReport(reportId, 0x08, seqCable, 0x03, RazerBarracudaXProtocol.CmdCable, 0x00, 0x00);
                stream.Write(cableReq, 0, cableReq.Length);
                var cableFrame = WaitForFrame(stream, assembler, reportId, 1200, f => RazerBarracudaXProtocol.ParseCustomerDataReply(f, RazerBarracudaXProtocol.CmdCable).HasValue, cancellationToken);
                var cableVal = cableFrame is not null ? RazerBarracudaXProtocol.ParseCustomerDataReply(cableFrame, RazerBarracudaXProtocol.CmdCable) : null;

                var charging = cableVal switch
                {
                    0x01 => pct.Value >= 100 ? ChargingState.Full : ChargingState.Charging,
                    0x00 => ChargingState.Discharging,
                    _ => ChargingState.Unknown
                };

                var productName = SafeReadName(target);
                results.Add(new BatterySnapshot
                {
                    DeviceId = $"razer:barracudax:{target.ProductID:X4}",
                    ProviderId = Id,
                    RawName = string.IsNullOrWhiteSpace(productName) ? "Razer Barracuda X 2.4" : productName,
                    VendorName = "Razer",
                    Category = DeviceCategory.Headset,
                    Transport = TransportType.UsbReceiver24G,
                    IsOnline = true,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    Metadata = new Dictionary<string, string>
                    {
                        ["ContainerId"] = container ?? string.Empty,
                        ["VID"] = $"0x{target.VendorID:X4}",
                        ["PID"] = $"0x{target.ProductID:X4}",
                        ["Bridge"] = reportId == RazerBarracudaXProtocol.ReportIdMacronix ? "Macronix" : "YS-Tech"
                    },
                    Components = new[]
                    {
                        new BatteryComponent
                        {
                            Role = BatteryComponentRole.Main,
                            Label = "耳机电池",
                            Percentage = pct.Value,
                            ChargingState = charging,
                            IsAvailable = true
                        }
                    }
                });
            }
            finally
            {
                // 5) 始终关闭 Remote Mode，恢复接收器正常状态
                try
                {
                    var seqOff = NextSeq();
                    var rmOff = RazerBarracudaXProtocol.BuildCommandReport(reportId, 0x0E, seqOff, 0x02, 0xE1, 0x00);
                    stream.Write(rmOff, 0, rmOff.Length);
                    _ = WaitForFrame(stream, assembler, reportId, 450, f => RazerBarracudaXProtocol.IsRemoteModeAck(f, seqOff), CancellationToken.None);
                }
                catch
                {
                    // 忽略恢复阶段的超时异常
                }
            }
        }

        return results;
    }

    private byte NextSeq()
    {
        _seq = (byte)((_seq % 127) + 1);
        return _seq;
    }

    private static byte[]? WaitForFrame(
        HidStream stream,
        AirohaFrameAssembler assembler,
        byte reportId,
        int timeoutMs,
        Func<byte[], bool> predicate,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var buf = new byte[RazerBarracudaXProtocol.ReportLength];

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var n = stream.Read(buf, 0, buf.Length);
                if (n <= 0) continue;

                var chunk = RazerBarracudaXProtocol.ExtractChunk(buf, reportId);
                foreach (var frame in assembler.Feed(chunk))
                {
                    if (predicate(frame))
                    {
                        return frame;
                    }
                }
            }
            catch (TimeoutException)
            {
                // 单次 ReadTimeout 到期后继续检查是否超过总 deadline
            }
        }

        return null;
    }

    private static void TryDrainUntil(HidStream stream, int timeoutMs, Func<byte[], bool> stopCondition)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var buf = new byte[RazerBarracudaXProtocol.ReportLength];
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var n = stream.Read(buf, 0, buf.Length);
                if (n > 0 && stopCondition(buf))
                {
                    return;
                }
            }
            catch (TimeoutException)
            {
                return;
            }
        }
    }

    private static int SafeGetMaxOut(HidDevice d) { try { return d.GetMaxOutputReportLength(); } catch { return 0; } }
    private static int SafeGetMaxIn(HidDevice d) { try { return d.GetMaxInputReportLength(); } catch { return 0; } }
    private static string SafeReadName(HidDevice d) { try { return d.GetProductName(); } catch { return string.Empty; } }

    public void Dispose()
    {
        _dongleGate.Dispose();
    }
}
