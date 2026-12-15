using System.Windows.Media;
using CellHub.Core.Models;

namespace CellHub.App.ViewModels;

/// <summary>
/// 单个电池子组件展示模型（如左耳、右耳、充电盒）
/// </summary>
public sealed class ComponentBadgeViewModel
{
    public string Label { get; init; } = string.Empty;
    public string PercentageText { get; init; } = "--";
    public bool IsCharging { get; init; }
    public bool IsAvailable { get; init; }
    public Brush AccentBrush { get; init; } = Brushes.Gray;
}

/// <summary>
/// 快捷弹窗与管理页共用的外设电量卡片 ViewModel
/// </summary>
public sealed class DeviceCardViewModel
{
    public DeviceEntity Entity { get; }
    public MergedDeviceGroup? Group { get; }
    public string DeviceId => Entity.DeviceId;
    public string DisplayName => Group?.DisplayName ?? Entity.DisplayName;
    public string RawName => Entity.RawName;
    public string ProviderId => Entity.ProviderId;
    public bool IsOnline => Group?.IsOnline ?? Entity.IsOnline;
    public bool IsPinned => Group?.IsPinned ?? Entity.Preference.IsPinned;
    public bool IsHidden => Entity.Preference.IsHidden;
    public bool IsCharging => Entity.IsCharging;
    public double CardOpacity => IsOnline ? 1.0 : 0.58;
    public string? GroupTag => Entity.Preference.MergeMode == MergeMode.Independent ? "独立" : string.IsNullOrWhiteSpace(Entity.Preference.DeviceGroupId) ? null : $"[组: {Entity.Preference.DeviceGroupId}]";
    public bool HasGroupTag => !string.IsNullOrWhiteSpace(GroupTag);
    public string? ShortEstimateText { get; }
    public string GroupKey => Group?.GroupKey ?? DeviceGroupingHelper.ResolveGroupKey(Entity);

    public int PrimaryPercentageValue => Entity.PrimaryPercentage ?? 0;
    public string PercentageText => Entity.PrimaryPercentage.HasValue ? $"{Entity.PrimaryPercentage.Value}%" : "--";

    public string CategoryGlyph => (Group?.ResolvedCategory is DeviceCategory c && c != DeviceCategory.Unknown ? c : Entity.DisplayCategory) switch
    {
        DeviceCategory.Mouse => "\uE962",
        DeviceCategory.Keyboard => "\uE765",
        DeviceCategory.Headset => "\uE7F6",
        DeviceCategory.Earbuds => "\uED31",
        DeviceCategory.Gamepad => "\uE7FC",
        DeviceCategory.Speaker => "\uE7F5",
        DeviceCategory.Trackpad => "\uEFA5",
        DeviceCategory.Stylus => "\uED5F",
        _ => "\uEBA7"
    };

    public string TransportBadge => FormatTransport(Entity.Transport);

    public string StatusSubtitle
    {
        get
        {
            var rel = FormatRelativeTime(Entity.LastSeenUtc);
            var baseText = !Entity.IsOnline
                ? $"休眠 / 离线 · 上次更新 {rel}"
                : (Entity.IsCharging
                    ? $"充电中 · {rel}"
                    : (Entity.IsFull ? $"已充满 · {rel}" : $"在线 · {rel}"));

            if (Entity.IsOnline && !string.IsNullOrWhiteSpace(ShortEstimateText) && !baseText.Contains(ShortEstimateText))
            {
                baseText = $"{baseText} · {ShortEstimateText}";
            }

            if (Group is { ChannelCount: > 1 })
            {
                var channels = string.Join(" / ", Group.Members.Select(m => FormatTransport(m.Transport)).Distinct());
                return $"{baseText} · {Group.ChannelCount}通道({channels})";
            }

            if (Group is null && Entity.Metadata?.GetValueOrDefault("ContainerId") is { Length: >= 6 } container)
                return $"{baseText} · 设备 {container[^6..]}";
            return baseText;
        }
    }

    public Brush BatteryBrush { get; }
    public bool HasMultipleComponents => Components.Count > 1;
    public IReadOnlyList<ComponentBadgeViewModel> Components { get; }

    public DeviceCardViewModel(DeviceEntity entity, int effectiveLowThreshold, MergedDeviceGroup? group = null, string? shortEstimateText = null)
    {
        Entity = entity;
        Group = group;
        ShortEstimateText = shortEstimateText;
        BatteryBrush = ResolveBatteryBrush(entity.PrimaryPercentage, entity.IsOnline, entity.IsCharging, effectiveLowThreshold);

        Components = entity.Components.Select(c => new ComponentBadgeViewModel
        {
            Label = c.Label,
            PercentageText = c.IsAvailable && c.Percentage.HasValue ? $"{c.Percentage.Value}%" : "离线",
            IsCharging = c.ChargingState == ChargingState.Charging,
            IsAvailable = c.IsAvailable,
            AccentBrush = ResolveBatteryBrush(c.Percentage, entity.IsOnline && c.IsAvailable, c.ChargingState == ChargingState.Charging, effectiveLowThreshold)
        }).ToList();
    }

    public static string FormatTransport(TransportType transport) => transport switch
    {
        TransportType.BluetoothBle => "BLE",
        TransportType.BluetoothClassic => "蓝牙",
        TransportType.BluetoothBroadcast => "BLE 广播",
        TransportType.UsbReceiver24G => "2.4G",
        TransportType.UsbWired => "USB 有线",
        TransportType.XInput => "XInput",
        _ => "外设"
    };

    private static Brush ResolveBatteryBrush(int? pct, bool isOnline, bool isCharging, int lowThreshold)
    {
        if (!isOnline || !pct.HasValue)
        {
            return new SolidColorBrush(Color.FromRgb(148, 163, 184));
        }

        if (isCharging)
        {
            return new SolidColorBrush(Color.FromRgb(16, 185, 129));
        }

        if (pct.Value <= lowThreshold)
        {
            return new SolidColorBrush(Color.FromRgb(239, 68, 68));
        }

        if (pct.Value <= 45)
        {
            return new SolidColorBrush(Color.FromRgb(245, 158, 11));
        }

        return new SolidColorBrush(Color.FromRgb(34, 197, 94));
    }

    private static string FormatRelativeTime(DateTimeOffset utc)
    {
        var diff = DateTimeOffset.UtcNow - utc;
        if (diff.TotalSeconds < 45) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} 分钟前";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours} 小时前";
        return $"{(int)diff.TotalDays} 天前";
    }
}
