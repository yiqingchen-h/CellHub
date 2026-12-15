namespace CellHub.Core.Models;

public enum MergeMode { Automatic, Named, Independent }

/// <summary>
/// 单设备的个性化配置（持久化）
/// </summary>
public sealed class DevicePreference
{
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>用户自定义别名</summary>
    public string? CustomName { get; set; }

    /// <summary>用户手动覆盖的设备分类图标</summary>
    public DeviceCategory? CustomCategory { get; set; }

    /// <summary>是否置顶</summary>
    public bool IsPinned { get; set; }

    /// <summary>是否隐藏（如不想看到的内建/无关蓝牙设备）</summary>
    public bool IsHidden { get; set; }

    /// <summary>单设备独立低电量告警阈值（null 表示使用全局阈值）</summary>
    public int? LowBatteryThreshold { get; set; }

    /// <summary>是否关闭此设备的低电量提醒</summary>
    public bool MuteLowBatteryNotification { get; set; }

    /// <summary>是否关闭此设备的满电提醒（适合长期插着充电线的设备）</summary>
    public bool MuteFullBatteryNotification { get; set; }

    /// <summary>排序权重（越小越靠前）</summary>
    public int SortOrder { get; set; } = 100;

    /// <summary>逻辑设备组 ID（用于指定分组）</summary>
    public string? DeviceGroupId { get; set; }
    public MergeMode MergeMode { get; set; }
}

/// <summary>
/// 聚合后的设备实体（融合最新/历史记忆快照与用户个性化设置）
/// </summary>
public sealed class DeviceEntity
{
    public required string DeviceId { get; init; }
    public required string ProviderId { get; set; }
    public required string RawName { get; set; }
    public string? VendorName { get; set; }
    public DeviceCategory DetectedCategory { get; set; } = DeviceCategory.Unknown;
    public TransportType Transport { get; set; } = TransportType.Unknown;
    public IReadOnlyList<BatteryComponent> Components { get; set; } = Array.Empty<BatteryComponent>();
    public bool IsOnline { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUpdatedUtc { get; set; }
    public IReadOnlyDictionary<string, string>? Metadata { get; set; }
    public DevicePreference Preference { get; set; } = new();

    /// <summary>最终展示名称</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Preference.CustomName) ? RawName : Preference.CustomName!;

    /// <summary>最终展示分类</summary>
    public DeviceCategory DisplayCategory => Preference.CustomCategory ?? DetectedCategory;

    /// <summary>逻辑设备组 ID</summary>
    public string? DeviceGroupId => Preference.DeviceGroupId;

    /// <summary>主要电量（取活跃非盒组件的最低值）</summary>
    public int? PrimaryPercentage
    {
        get
        {
            var nonCase = Components
                .Where(c => c.Role != BatteryComponentRole.Case && c.IsAvailable && c.Percentage.HasValue)
                .Select(c => c.Percentage!.Value)
                .ToList();
            if (nonCase.Count > 0)
            {
                return nonCase.Min();
            }

            var any = Components
                .Where(c => c.IsAvailable && c.Percentage.HasValue)
                .Select(c => c.Percentage!.Value)
                .ToList();
            return any.Count > 0 ? any.Min() : null;
        }
    }

    /// <summary>是否正在充电</summary>
    public bool IsCharging => Components.Any(c => c.ChargingState == ChargingState.Charging);

    /// <summary>是否已充满</summary>
    public bool IsFull => Components.Count > 0 && Components.All(c => !c.IsAvailable || c.ChargingState == ChargingState.Full || c.Percentage == 100);
}
