using System.Text.Json;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Core.Rules;
using CellHub.Infrastructure.Hardware;

namespace CellHub.Infrastructure.Services;

/// <summary>
/// 内置设备探针服务：枚举本机 HID/蓝牙接口、手工收发十六进制测试报文、一键生成 L1 JSON 规则草稿
/// </summary>
public sealed class DeviceProbeService : IDeviceProbeService
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true
    };

    private readonly IHidTransport _hid;
    private readonly IBluetoothTransport _bluetooth;

    public DeviceProbeService(IHidTransport hid, IBluetoothTransport bluetooth)
    {
        _hid = hid;
        _bluetooth = bluetooth;
    }

    public IReadOnlyList<HidDeviceDescriptor> ScanHidDevices()
    {
        return _hid.EnumerateDevices()
            .OrderByDescending(d => d.CanOpenShared)
            .ThenBy(d => d.VendorId)
            .ThenBy(d => d.ProductId)
            .ToList();
    }

    public Task<IReadOnlyList<BluetoothDeviceDescriptor>> ScanBluetoothDevicesAsync(CancellationToken cancellationToken = default)
    {
        return _bluetooth.EnumerateBluetoothDevicesAsync(cancellationToken);
    }

    public async Task<HidProbeResult> SendHidProbeAsync(HidProbeRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            byte[] payload = Array.Empty<byte>();
            if (!string.IsNullOrWhiteSpace(request.HexPayload))
            {
                payload = HexParser.ParseHexBytes(request.HexPayload);
            }

            byte[]? response = request.Mode.ToUpperInvariant() switch
            {
                "OUTPUTREAD" => payload.Length == 0
                    ? throw new InvalidOperationException("OutputRead 模式必须输入十六进制发送报文（首字节为 Report ID）")
                    : await _hid.SendOutputAndReadAsync(request.DevicePath, payload, request.TimeoutMs, null, 8, cancellationToken),

                "FEATUREGET" => await _hid.GetFeatureReportAsync(
                    request.DevicePath,
                    payload.Length > 0 ? payload[0] : (byte)0x00,
                    0,
                    cancellationToken),

                "FEATURESETTHENGET" => payload.Length == 0
                    ? throw new InvalidOperationException("FeatureSetThenGet 模式必须输入十六进制发送报文")
                    : await _hid.SetAndGetFeatureReportAsync(request.DevicePath, payload, payload[0], 0, 50, cancellationToken),

                "INPUTREADONLY" => await _hid.ReadInputAsync(request.DevicePath, request.TimeoutMs, null, 8, cancellationToken),

                _ => throw new InvalidOperationException($"不支持的探测模式：{request.Mode}")
            };

            if (response is null || response.Length == 0)
            {
                return new HidProbeResult
                {
                    Success = false,
                    Message = "在超时时间内未收到设备回包（可能设备处于休眠、报文格式不匹配或需更换 HID 接口）。"
                };
            }

            return new HidProbeResult
            {
                Success = true,
                Message = $"成功收到 {response.Length} 字节回包。",
                ResponseBytes = response
            };
        }
        catch (Exception ex)
        {
            return new HidProbeResult
            {
                Success = false,
                Message = $"探测失败：{ex.Message}"
            };
        }
    }

    public string GenerateRuleDraftJson(HidDeviceDescriptor device, HidProbeRequest request, HidProbeResult? lastResult)
    {
        var safeName = string.IsNullOrWhiteSpace(device.ProductName)
            ? $"Device_{device.VendorId:X4}_{device.ProductId:X4}"
            : device.ProductName.Trim();

        var ruleId = $"rule.custom.{device.VendorId:x4}.{device.ProductId:x4}";
        var prefixHex = lastResult is { Success: true, ResponseBytes.Length: >= 2 }
            ? HexParser.ToHexString(lastResult.ResponseBytes.AsSpan(0, Math.Min(2, lastResult.ResponseBytes.Length)))
            : null;

        var draft = new HidRuleDefinition
        {
            Schema = "./rule.schema.json",
            Id = ruleId,
            Name = safeName,
            Vendor = string.IsNullOrWhiteSpace(device.Manufacturer) ? "Custom" : device.Manufacturer.Trim(),
            Description = $"由 CellHub 设备探针生成的规则草稿（请根据实测回包调整 batteryByteIndex 与 scaleMax）。",
            Version = "1.0.0",
            Author = Environment.UserName,
            Enabled = true,
            Category = DeviceCategoryGuesser.Guess(safeName, device.UsagePage, device.Usage),
            Transport = TransportType.UsbReceiver24G,
            Match = new HidMatchCriteria
            {
                Vid = device.VendorIdHex,
                Pids = new List<string> { device.ProductIdHex },
                UsagePage = device.UsagePage > 0 ? device.UsagePageHex : null,
                Usage = device.Usage > 0 ? device.UsageHex : null,
                MinInputReportLength = device.MaxInputReportLength > 0 ? device.MaxInputReportLength : null
            },
            Protocol = new HidProtocolSpec
            {
                Mode = request.Mode,
                RequestHex = string.IsNullOrWhiteSpace(request.HexPayload) ? null : request.HexPayload.Trim(),
                ExpectedResponsePrefixHex = prefixHex,
                TimeoutMs = request.TimeoutMs
            },
            Components = new List<HidComponentParserSpec>
            {
                new()
                {
                    Role = BatteryComponentRole.Main,
                    Label = "主电池",
                    BatteryByteIndex = 4,
                    BatteryBitMask = "0xFF",
                    BatteryBitShift = 0,
                    ScaleMax = 100
                }
            }
        };

        return JsonSerializer.Serialize(draft, PrettyJson);
    }
}
