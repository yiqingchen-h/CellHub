using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Infrastructure.Hardware;

namespace CellHub.Infrastructure.Providers;

/// <summary>
/// 内置驱动：Windows 标准蓝牙外设（自动融合经典蓝牙 PnP 电量属性与 BLE GATT 0x180F 电池服务）
/// </summary>
public sealed class StandardBluetoothProvider : IDeviceBatteryProvider
{
    private readonly IBluetoothTransport _bluetooth;

    public string Id => "builtin.bluetooth.standard";
    public string Name => "通用蓝牙外设 (BLE / PnP)";
    public string Description => "自动发现所有遵循标准蓝牙协议的鼠标、键盘、耳机、音箱与手柄电量。";
    public string Version => "1.0.0";
    public string Author => "CellHub";
    public ExtensionKind Kind => ExtensionKind.BuiltIn;

    public event EventHandler<BatterySnapshot>? SnapshotPushed
    {
        add { }
        remove { }
    }

    public StandardBluetoothProvider(IBluetoothTransport bluetooth)
    {
        _bluetooth = bluetooth;
    }

    public async Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken)
    {
        var devices = await _bluetooth.EnumerateBluetoothDevicesAsync(cancellationToken);
        var snapshots = new List<BatterySnapshot>();
        var now = DateTimeOffset.UtcNow;

        foreach (var dev in devices)
        {
            if (!dev.BatteryPercentage.HasValue)
            {
                continue;
            }

            var transport = dev.Channel.Contains("BLE", StringComparison.OrdinalIgnoreCase)
                ? TransportType.BluetoothBle
                : TransportType.BluetoothClassic;

            var metadata = new Dictionary<string, string>
            {
                ["ContainerId"] = dev.ContainerId ?? string.Empty,
                ["Channel"] = dev.Channel
            };
            if (!string.IsNullOrWhiteSpace(dev.Address))
            {
                metadata["BluetoothAddress"] = dev.Address;
            }

            // 使用归一化蓝牙名称生成稳定 DeviceId，彻底避免 BLE 随机隐私 MAC 地址切换导致同一设备产生多条历史记录
            var stableKey = DeviceGroupingHelper.NormalizeModelName(dev.Name);
            var deviceId = !string.IsNullOrWhiteSpace(stableKey)
                ? $"bt:name:{stableKey}"
                : $"bt:{(string.IsNullOrWhiteSpace(dev.Address) ? dev.Id : dev.Address)}";

            snapshots.Add(new BatterySnapshot
            {
                DeviceId = deviceId,
                ProviderId = Id,
                RawName = dev.Name,
                Category = DeviceCategoryGuesser.Guess(dev.Name),
                Transport = transport,
                IsOnline = dev.IsConnected,
                TimestampUtc = now,
                Metadata = metadata,
                Components = new[]
                {
                    new BatteryComponent
                    {
                        Role = BatteryComponentRole.Main,
                        Label = "主电池",
                        Percentage = Math.Clamp(dev.BatteryPercentage.Value, 0, 100),
                        ChargingState = ChargingState.Unknown,
                        IsAvailable = true
                    }
                }
            });
        }

        return snapshots;
    }

    public void Dispose()
    {
    }
}
