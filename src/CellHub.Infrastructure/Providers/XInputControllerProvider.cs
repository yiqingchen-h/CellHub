using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Infrastructure.Hardware;

namespace CellHub.Infrastructure.Providers;

/// <summary>
/// 内置驱动：XInput 手柄（基于 Windows 原生 XInput 1.4 API，并结合 HID IG_00 自动识别真实手柄型号，过滤由专属私有协议驱动接管的第三方 2.4G 模拟接收器）
/// </summary>
public sealed class XInputControllerProvider : IDeviceBatteryProvider
{
    private const int FlydigiVid = 0x37D7;
    private readonly IHidTransport? _hid;

    public string Id => "builtin.xinput.xbox";
    public string Name => "XInput 游戏手柄 (Xbox / 兼容)";
    public string Description => "通过 Windows 原生 XInput 1.4 读取无线 Xbox 手柄电量，并自动识别真实硬件名称，避免把第三方私有 2.4G 接收器误报为有线 100%。";
    public string Version => "1.1.0";
    public string Author => "CellHub";
    public ExtensionKind Kind => ExtensionKind.BuiltIn;

    public event EventHandler<BatterySnapshot>? SnapshotPushed
    {
        add { }
        remove { }
    }

    public XInputControllerProvider(IHidTransport? hid = null)
    {
        _hid = hid;
    }

    public Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken)
    {
        var list = new List<BatterySnapshot>();
        var now = DateTimeOffset.UtcNow;

        // 先通过零开销原生 XInput API 检查是否有在线手柄，仅在确实存在连接手柄时才按需枚举 HID 获取真实名称
        var activeSlots = new List<(uint Slot, XInputNative.XInputBatteryInformation Info)>();
        for (uint slot = 0; slot < 4; slot++)
        {
            if (XInputNative.TryGetGamepadBattery(slot, out var info) &&
                info.BatteryType != XInputNative.BatteryTypeDisconnected)
            {
                activeSlots.Add((slot, info));
            }
        }

        if (activeSlots.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<BatterySnapshot>>(list);
        }

        // 读取系统当前所有 XInput HID 端点（DevicePath 含 &ig_），用于获取真实产品名和厂商 VID
        var igControllers = _hid?.EnumerateDevices()
            .Where(d => d.DevicePath.Contains("&ig_", StringComparison.OrdinalIgnoreCase))
            .ToList() ?? new List<HidDeviceDescriptor>();

        foreach (var (slot, info) in activeSlots)
        {

            var isWired = info.BatteryType == XInputNative.BatteryTypeWired;
            var matchedHid = slot < igControllers.Count ? igControllers[(int)slot] : null;

            // 飞智等第三方 2.4G 手柄在 XInput 下会被 Windows 固定伪装成 WIRED + 100%，由专属 Flydigi HID 规则读取真实无线电量，此处跳过以免重复与误导
            if (isWired && matchedHid is not null && matchedHid.VendorId == FlydigiVid)
            {
                continue;
            }

            var resolvedName = ResolveControllerName(matchedHid, slot);
            var percentage = isWired ? 100 : XInputNative.MapBatteryLevelToPercentage(info.BatteryLevel);
            var charging = isWired ? ChargingState.Charging : ChargingState.Discharging;
            var batteryKindName = info.BatteryType switch
            {
                XInputNative.BatteryTypeWired => "有线供电",
                XInputNative.BatteryTypeAlkaline => "干电池",
                XInputNative.BatteryTypeNimh => "充电电池",
                _ => "未知电池"
            };

            list.Add(new BatterySnapshot
            {
                DeviceId = $"xinput:slot-{slot + 1}",
                ProviderId = Id,
                RawName = resolvedName,
                VendorName = string.IsNullOrWhiteSpace(matchedHid?.Manufacturer) ? "Microsoft" : matchedHid!.Manufacturer,
                Category = DeviceCategory.Gamepad,
                Transport = isWired ? TransportType.UsbWired : TransportType.XInput,
                IsOnline = true,
                TimestampUtc = now,
                Metadata = new Dictionary<string, string>
                {
                    ["Slot"] = (slot + 1).ToString(),
                    ["BatteryType"] = batteryKindName,
                    ["VID"] = matchedHid?.VendorIdHex ?? "N/A",
                    ["PID"] = matchedHid?.ProductIdHex ?? "N/A"
                },
                Components = new[]
                {
                    new BatteryComponent
                    {
                        Role = BatteryComponentRole.Main,
                        Label = batteryKindName,
                        Percentage = percentage,
                        ChargingState = charging,
                        IsAvailable = true
                    }
                }
            });
        }

        return Task.FromResult<IReadOnlyList<BatterySnapshot>>(list);
    }

    private static string ResolveControllerName(HidDeviceDescriptor? hid, uint slot)
    {
        if (hid is null || string.IsNullOrWhiteSpace(hid.ProductName))
        {
            return $"Xbox 手柄 #{slot + 1}";
        }

        var name = hid.ProductName.Trim();
        // 清理 Windows 自动包裹的 "Controller (Flydigi APEX5 Wireless)"
        if (name.StartsWith("Controller (", StringComparison.OrdinalIgnoreCase) && name.EndsWith(')'))
        {
            name = name["Controller (".Length..^1].Trim();
        }

        return string.IsNullOrWhiteSpace(name) ? $"Xbox 手柄 #{slot + 1}" : name;
    }

    public void Dispose()
    {
    }
}
