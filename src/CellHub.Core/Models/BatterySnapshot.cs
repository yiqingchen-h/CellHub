namespace CellHub.Core.Models;

/// <summary>
/// 某次采集到的设备完整电量快照
/// </summary>
public sealed record BatterySnapshot
{
    /// <summary>全局唯一设备标识（建议格式：{provider}:{hardwareId}）</summary>
    public required string DeviceId { get; init; }

    /// <summary>所属采集驱动/规则/插件 ID</summary>
    public required string ProviderId { get; init; }

    /// <summary>采集到的原始设备名称</summary>
    public required string RawName { get; init; }

    /// <summary>厂商名称（可选）</summary>
    public string? VendorName { get; init; }

    /// <summary>设备品类</summary>
    public DeviceCategory Category { get; init; } = DeviceCategory.Unknown;

    /// <summary>传输通道</summary>
    public TransportType Transport { get; init; } = TransportType.Unknown;

    /// <summary>所有电池组件（至少包含 1 个，单电池设备放 Main）</summary>
    public IReadOnlyList<BatteryComponent> Components { get; init; } = Array.Empty<BatteryComponent>();

    /// <summary>采集时间（UTC）</summary>
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>当前是否处于实时在线状态</summary>
    public bool IsOnline { get; init; } = true;

    /// <summary>附加诊断信息（如 VID/PID、蓝牙地址、信号强度等）</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>
    /// 获取代表性的最低有效电量百分比（用于排序、低电量告警与摘要显示）
    /// </summary>
    public int? PrimaryPercentage
    {
        get
        {
            var valid = Components
                .Where(c => c.IsAvailable && c.Percentage.HasValue)
                .Select(c => c.Percentage!.Value)
                .ToList();
            if (valid.Count == 0)
            {
                return null;
            }

            // 优先取非充电盒组件的最低电量；若只有充电盒有效则返回充电盒电量
            var nonCase = Components
                .Where(c => c.Role != BatteryComponentRole.Case && c.IsAvailable && c.Percentage.HasValue)
                .Select(c => c.Percentage!.Value)
                .ToList();
            return nonCase.Count > 0 ? nonCase.Min() : valid.Min();
        }
    }

    /// <summary>
    /// 是否存在任一组件正在充电
    /// </summary>
    public bool IsAnyCharging => Components.Any(c => c.ChargingState == ChargingState.Charging);
}
