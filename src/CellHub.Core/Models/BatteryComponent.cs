namespace CellHub.Core.Models;

/// <summary>
/// 单个电池组件（如主电池、左耳、右耳、充电盒、充电底座）
/// </summary>
public sealed record BatteryComponent
{
    /// <summary>组件角色</summary>
    public BatteryComponentRole Role { get; init; } = BatteryComponentRole.Main;

    /// <summary>组件显示标签（如“主电池”、“左耳”、“右耳”、“充电盒”）</summary>
    public string Label { get; init; } = "电量";

    /// <summary>电量百分比（0~100），null 表示当前离线或未知</summary>
    public int? Percentage { get; init; }

    /// <summary>电压（毫伏，可选）</summary>
    public int? VoltageMillivolts { get; init; }

    /// <summary>充电状态</summary>
    public ChargingState ChargingState { get; init; } = ChargingState.Unknown;

    /// <summary>该子组件当前是否在线/可检测</summary>
    public bool IsAvailable { get; init; } = true;
}
