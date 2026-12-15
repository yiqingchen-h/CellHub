using System.Collections.Concurrent;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;

namespace CellHub.Infrastructure.Providers;

/// <summary>
/// Apple Proximity Pairing BLE 广播包纯函数解析器（支持 AirPods 全系与 Beats 系列左/右耳/充电盒电量）
/// </summary>
public static class AirPodsPacketParser
{
    public const ushort AppleCompanyId = 0x004C;

    public sealed record ParsedAirPodsBattery(
        string ModelName,
        string ModelCodeHex,
        DeviceCategory Category,
        IReadOnlyList<BatteryComponent> Components);

    public static ParsedAirPodsBattery? TryParse(byte[] manufacturerData)
    {
        // Apple Proximity Pairing 帧：长度通常为 27 字节，byte[0] == 0x07，byte[1] == 0x19
        if (manufacturerData.Length < 10 || manufacturerData[0] != 0x07 || manufacturerData[1] != 0x19)
        {
            return null;
        }

        var modelCode = (ushort)((manufacturerData[3] << 8) | manufacturerData[4]);
        var (modelName, category, isSingleHeadphone) = IdentifyModel(modelCode);

        var statusByte = manufacturerData[5];
        var isFlipped = (statusByte & 0x02) == 0;

        var leftRaw = (manufacturerData[6] >> 4) & 0x0F;
        var rightRaw = manufacturerData[6] & 0x0F;
        var caseRaw = manufacturerData[7] & 0x0F;
        var chargeFlags = (manufacturerData[7] >> 4) & 0x0F;

        if (isFlipped)
        {
            (leftRaw, rightRaw) = (rightRaw, leftRaw);
        }

        var leftCharging = isFlipped ? (chargeFlags & 0x02) != 0 : (chargeFlags & 0x01) != 0;
        var rightCharging = isFlipped ? (chargeFlags & 0x01) != 0 : (chargeFlags & 0x02) != 0;
        var caseCharging = (chargeFlags & 0x04) != 0;

        var components = new List<BatteryComponent>();

        if (isSingleHeadphone)
        {
            var mainRaw = leftRaw <= 10 ? leftRaw : rightRaw;
            var mainCharging = leftCharging || rightCharging;
            if (mainRaw <= 10)
            {
                components.Add(new BatteryComponent
                {
                    Role = BatteryComponentRole.Main,
                    Label = "头戴本体",
                    Percentage = MapNibbleToPercent(mainRaw),
                    ChargingState = mainCharging ? ChargingState.Charging : ChargingState.Discharging,
                    IsAvailable = true
                });
            }
        }
        else
        {
            components.Add(BuildComponent(BatteryComponentRole.Left, "左耳", leftRaw, leftCharging));
            components.Add(BuildComponent(BatteryComponentRole.Right, "右耳", rightRaw, rightCharging));
            components.Add(BuildComponent(BatteryComponentRole.Case, "充电盒", caseRaw, caseCharging));
        }

        if (!components.Any(c => c.IsAvailable))
        {
            return null;
        }

        return new ParsedAirPodsBattery(modelName, $"0x{modelCode:X4}", category, components);
    }

    private static BatteryComponent BuildComponent(BatteryComponentRole role, string label, int rawNibble, bool isCharging)
    {
        var available = rawNibble <= 10;
        return new BatteryComponent
        {
            Role = role,
            Label = label,
            Percentage = available ? MapNibbleToPercent(rawNibble) : null,
            ChargingState = !available
                ? ChargingState.Unknown
                : (isCharging ? ChargingState.Charging : ChargingState.Discharging),
            IsAvailable = available
        };
    }

    private static int MapNibbleToPercent(int raw) => Math.Clamp(raw * 10, 0, 100);

    private static (string Name, DeviceCategory Category, bool IsSingleHeadphone) IdentifyModel(ushort code) => code switch
    {
        0x0220 => ("AirPods (第 1 代)", DeviceCategory.Earbuds, false),
        0x0F20 => ("AirPods (第 2 代)", DeviceCategory.Earbuds, false),
        0x1320 => ("AirPods (第 3 代)", DeviceCategory.Earbuds, false),
        0x1920 => ("AirPods (第 4 代)", DeviceCategory.Earbuds, false),
        0x1B20 => ("AirPods 4 (主动降噪)", DeviceCategory.Earbuds, false),
        0x0E20 => ("AirPods Pro", DeviceCategory.Earbuds, false),
        0x1420 => ("AirPods Pro (第 2 代)", DeviceCategory.Earbuds, false),
        0x2420 => ("AirPods Pro 2 (USB-C)", DeviceCategory.Earbuds, false),
        0x0A20 => ("AirPods Max", DeviceCategory.Headset, true),
        0x1F20 => ("AirPods Max (USB-C)", DeviceCategory.Headset, true),
        0x0B20 => ("Powerbeats Pro", DeviceCategory.Earbuds, false),
        0x1120 => ("Beats Studio Buds", DeviceCategory.Earbuds, false),
        0x1220 => ("Beats Fit Pro", DeviceCategory.Earbuds, false),
        _ => ($"Apple 无线耳机 (0x{code:X4})", DeviceCategory.Earbuds, false)
    };
}

/// <summary>
/// 内置驱动：AirPods / Beats BLE 被动广播监听（解析左耳、右耳、充电盒独立电量）
/// </summary>
public sealed class AirPodsBleProvider : IDeviceBatteryProvider
{
    private readonly IBluetoothTransport _bluetooth;
    private readonly Func<int> _minRssiGetter;
    private readonly ConcurrentDictionary<string, BatterySnapshot> _latestByModel = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastPush = new(StringComparer.OrdinalIgnoreCase);
    private bool _listening;

    public string Id => "builtin.apple.airpods";
    public string Name => "Apple AirPods / Beats (BLE 广播)";
    public string Description => "被动监听 Apple BLE 广播帧，实时解析 AirPods 左耳、右耳与充电盒独立电量及充电状态。";
    public string Version => "1.0.0";
    public string Author => "CellHub";
    public ExtensionKind Kind => ExtensionKind.BuiltIn;
    public bool SupportsPushEvents => true;

    public event EventHandler<BatterySnapshot>? SnapshotPushed;

    public AirPodsBleProvider(IBluetoothTransport bluetooth, Func<int>? minRssiGetter = null)
    {
        _bluetooth = bluetooth;
        _minRssiGetter = minRssiGetter ?? (() => -75);
    }

    public Task StartListeningAsync(CancellationToken cancellationToken)
    {
        if (_listening)
        {
            return Task.CompletedTask;
        }

        _listening = true;
        _bluetooth.AdvertisementReceived += OnAdvertisementReceived;
        _bluetooth.StartAdvertisementWatcher();
        return Task.CompletedTask;
    }

    public Task StopListeningAsync()
    {
        if (!_listening)
        {
            return Task.CompletedTask;
        }

        _listening = false;
        _bluetooth.AdvertisementReceived -= OnAdvertisementReceived;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-3);
        var active = _latestByModel.Values
            .Where(s => s.TimestampUtc >= cutoff)
            .ToList();

        return Task.FromResult<IReadOnlyList<BatterySnapshot>>(active);
    }

    private void OnAdvertisementReceived(object? sender, BleAdvertisementFrame frame)
    {
        if (frame.CompanyId != AirPodsPacketParser.AppleCompanyId)
        {
            return;
        }

        if (frame.Rssi < _minRssiGetter())
        {
            return;
        }

        var parsed = AirPodsPacketParser.TryParse(frame.ManufacturerData);
        if (parsed is null)
        {
            return;
        }

        // Apple BLE 会周期性随机化 MAC 地址，因此用型号码作为稳定逻辑 ID（单用户场景）
        var deviceId = $"airpods:{parsed.ModelCodeHex}";
        var snapshot = new BatterySnapshot
        {
            DeviceId = deviceId,
            ProviderId = Id,
            RawName = parsed.ModelName,
            VendorName = "Apple",
            Category = parsed.Category,
            Transport = TransportType.BluetoothBroadcast,
            IsOnline = true,
            TimestampUtc = frame.TimestampUtc,
            Metadata = new Dictionary<string, string>
            {
                ["ModelCode"] = parsed.ModelCodeHex,
                ["RSSI"] = $"{frame.Rssi} dBm"
            },
            Components = parsed.Components
        };

        // 过滤短时间内的重复广播，电量变化立即通知，稳定时最多每分钟推送一次。
        _latestByModel.TryGetValue(deviceId, out var last);
        _latestByModel[deviceId] = snapshot;
        if (last is not null && _lastPush.TryGetValue(deviceId, out var pushed) &&
            snapshot.TimestampUtc - pushed < TimeSpan.FromMinutes(1) &&
            last.Components.SequenceEqual(snapshot.Components)) return;
        _lastPush[deviceId] = snapshot.TimestampUtc;
        SnapshotPushed?.Invoke(this, snapshot);
    }

    public void Dispose()
    {
        if (_listening)
        {
            _bluetooth.AdvertisementReceived -= OnAdvertisementReceived;
            _listening = false;
        }
    }
}
