using System.Globalization;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Core.Rules;

namespace CellHub.Extensions.Rules;

/// <summary>
/// L1 JSON HID 规则报文解析纯函数（独立可测）
/// </summary>
public static class HidRuleParser
{
    public static bool Matches(HidRuleDefinition rule, HidDeviceDescriptor device)
    {
        if (!device.CanOpenShared)
        {
            return false;
        }

        if (!HexParser.TryParseNumber(rule.Match.Vid, out var vid) || device.VendorId != vid)
        {
            return false;
        }

        var pidMatched = false;
        foreach (var pidText in rule.Match.Pids)
        {
            if (HexParser.TryParseNumber(pidText, out var pid) && device.ProductId == pid)
            {
                pidMatched = true;
                break;
            }
        }

        if (!pidMatched)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.Match.UsagePage) &&
            HexParser.TryParseNumber(rule.Match.UsagePage, out var usagePage) &&
            device.UsagePage != usagePage)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.Match.Usage) &&
            HexParser.TryParseNumber(rule.Match.Usage, out var usage) &&
            device.Usage != usage)
        {
            return false;
        }

        if (rule.Match.MinInputReportLength.HasValue && device.MaxInputReportLength < rule.Match.MinInputReportLength.Value)
        {
            return false;
        }

        if (rule.Match.MinOutputReportLength.HasValue && device.MaxOutputReportLength < rule.Match.MinOutputReportLength.Value)
        {
            return false;
        }

        if (rule.Match.MinFeatureReportLength.HasValue && device.MaxFeatureReportLength < rule.Match.MinFeatureReportLength.Value)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.Match.ProductNameContains) &&
            !device.ProductName.Contains(rule.Match.ProductNameContains, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static IReadOnlyList<BatteryComponent> ParseComponents(HidRuleDefinition rule, byte[] packet)
    {
        var results = new List<BatteryComponent>();

        foreach (var spec in rule.Components)
        {
            if (spec.BatteryByteIndex < 0 || spec.BatteryByteIndex >= packet.Length)
            {
                continue;
            }

            var mask = HexParser.TryParseNumber(spec.BatteryBitMask, out var parsedMask) ? parsedMask : 0xFF;
            var rawVal = (packet[spec.BatteryByteIndex] & mask) >> Math.Max(0, spec.BatteryBitShift);

            if (!string.IsNullOrWhiteSpace(spec.OfflineRawValue) &&
                HexParser.TryParseNumber(spec.OfflineRawValue, out var offlineVal) &&
                rawVal == offlineVal)
            {
                results.Add(new BatteryComponent
                {
                    Role = spec.Role,
                    Label = spec.Label,
                    Percentage = null,
                    ChargingState = ChargingState.Unknown,
                    IsAvailable = false
                });
                continue;
            }

            var pct = (int)Math.Round((rawVal + spec.Offset) * 100.0 / spec.ScaleMax, MidpointRounding.AwayFromZero);
            pct = Math.Clamp(pct, 0, 100);

            var chargingState = ParseChargingState(spec, packet);

            results.Add(new BatteryComponent
            {
                Role = spec.Role,
                Label = spec.Label,
                Percentage = pct,
                ChargingState = chargingState,
                IsAvailable = true
            });
        }

        return results;
    }

    private static ChargingState ParseChargingState(HidComponentParserSpec spec, byte[] packet)
    {
        if (!spec.ChargingByteIndex.HasValue)
        {
            return ChargingState.Unknown;
        }

        var idx = spec.ChargingByteIndex.Value;
        if (idx < 0 || idx >= packet.Length)
        {
            return ChargingState.Unknown;
        }

        var mask = HexParser.TryParseNumber(spec.ChargingBitMask, out var m) ? m : 0xFF;
        var raw = (packet[idx] & mask) >> Math.Max(0, spec.ChargingBitShift);

        if (!string.IsNullOrWhiteSpace(spec.FullEquals) &&
            HexParser.TryParseNumber(spec.FullEquals, out var fullVal) &&
            raw == fullVal)
        {
            return ChargingState.Full;
        }

        if (!string.IsNullOrWhiteSpace(spec.ChargingEquals) &&
            HexParser.TryParseNumber(spec.ChargingEquals, out var chargingVal))
        {
            return raw == chargingVal ? ChargingState.Charging : ChargingState.Discharging;
        }

        return raw != 0 ? ChargingState.Charging : ChargingState.Discharging;
    }
}

/// <summary>
/// 单个 L1 声明式 JSON 规则对应的采集驱动实例
/// </summary>
public sealed class JsonRuleDeviceProvider : IDeviceBatteryProvider
{
    private readonly HidRuleDefinition _rule;
    private readonly IHidTransport _hid;

    public string Id => _rule.Id;
    public bool HasHardware(Func<int, IReadOnlyCollection<int>, bool> present)
    {
        if (!HexParser.TryParseNumber(_rule.Match.Vid, out var vid)) return true;
        var ids = _rule.Match.Pids.Select(p => HexParser.TryParseNumber(p, out var id) ? id : -1).ToArray();
        return present(vid, ids);
    }
    public string Name => _rule.Name;
    public string Description => _rule.Description;
    public string Version => _rule.Version;
    public string Author => _rule.Author;
    public ExtensionKind Kind => ExtensionKind.JsonRule;
    public string SourceFilePath { get; }

    public event EventHandler<BatterySnapshot>? SnapshotPushed
    {
        add { }
        remove { }
    }

    public JsonRuleDeviceProvider(HidRuleDefinition rule, string sourceFilePath, IHidTransport hid)
    {
        _rule = rule;
        SourceFilePath = sourceFilePath;
        _hid = hid;
    }

    public async Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken)
    {
        if (!HexParser.TryParseNumber(_rule.Match.Vid, out var vid))
        {
            return Array.Empty<BatterySnapshot>();
        }

        var candidates = _hid.EnumerateDevices(vid)
            .Where(d => HidRuleParser.Matches(_rule, d))
            .ToList();

        var snapshots = new List<BatterySnapshot>();
        var seenHardwareKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dev in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();


            var packet = await QueryDeviceAsync(dev, cancellationToken);
            if (packet is null || packet.Length == 0)
            {
                continue;
            }

            var components = HidRuleParser.ParseComponents(_rule, packet);
            if (components.Count == 0)
            {
                continue;
            }

            var dedupKey = $"{_rule.Id}:{dev.VendorId:X4}:{dev.ProductId:X4}";
            if (!seenHardwareKeys.Add(dedupKey + dev.ContainerId))
            {
                continue;
            }

            var displayName = !string.IsNullOrWhiteSpace(dev.ProductName)
                ? dev.ProductName
                : _rule.Name;

            snapshots.Add(new BatterySnapshot
            {
                DeviceId = $"rule:{_rule.Id}:{dev.VendorId:X4}:{dev.ProductId:X4}",
                ProviderId = Id,
                RawName = displayName,
                VendorName = string.IsNullOrWhiteSpace(_rule.Vendor) ? dev.Manufacturer : _rule.Vendor,
                Category = _rule.Category,
                Transport = _rule.Transport,
                IsOnline = true,
                TimestampUtc = DateTimeOffset.UtcNow,
                Metadata = new Dictionary<string, string>
                {
                    ["ContainerId"] = dev.ContainerId ?? string.Empty,
                    ["VID"] = dev.VendorIdHex,
                    ["PID"] = dev.ProductIdHex,
                    ["RuleFile"] = Path.GetFileName(SourceFilePath),
                    ["LastPacketHex"] = HexParser.ToHexString(packet.AsSpan(0, Math.Min(16, packet.Length)))
                },
                Components = components
            });
        }

        return snapshots;
    }

    private async Task<byte[]?> QueryDeviceAsync(HidDeviceDescriptor dev, CancellationToken cancellationToken)
    {
        var proto = _rule.Protocol;
        var expectedPrefix = string.IsNullOrWhiteSpace(proto.ExpectedResponsePrefixHex)
            ? null
            : HexParser.ParseHexBytes(proto.ExpectedResponsePrefixHex);

        switch (proto.Mode.ToUpperInvariant())
        {
            case "OUTPUTREAD":
            {
                var req = HexParser.ParseHexBytes(proto.RequestHex);
                return await _hid.SendOutputAndReadAsync(dev.DevicePath, req, proto.TimeoutMs, expectedPrefix, 8, cancellationToken);
            }

            case "INPUTREADONLY":
            {
                return await _hid.ReadInputAsync(dev.DevicePath, proto.TimeoutMs, expectedPrefix, 8, cancellationToken);
            }

            case "FEATUREGET":
            {
                var reportId = HexParser.TryParseNumber(proto.FeatureReportId, out var rid) ? (byte)rid : (byte)0x00;
                return await _hid.GetFeatureReportAsync(dev.DevicePath, reportId, proto.FeatureReportLength, cancellationToken);
            }

            case "FEATURESETTHENGET":
            {
                var req = HexParser.ParseHexBytes(proto.RequestHex);
                var getReportId = HexParser.TryParseNumber(proto.FeatureReportId, out var rid)
                    ? (byte)rid
                    : (req.Length > 0 ? req[0] : (byte)0x00);
                return await _hid.SetAndGetFeatureReportAsync(
                    dev.DevicePath,
                    req,
                    getReportId,
                    proto.FeatureReportLength,
                    proto.DelayMs,
                    cancellationToken);
            }

            default:
                return null;
        }
    }

    public void Dispose()
    {
    }
}
