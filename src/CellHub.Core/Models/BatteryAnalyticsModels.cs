namespace CellHub.Core.Models;

/// <summary>
/// 电量分析时间跨度
/// </summary>
public enum BatteryChartRange
{
    Last24Hours = 0,
    Last7Days = 1,
    Last30Days = 2
}

/// <summary>
/// 续航 / 充满估算结果与周期统计汇总
/// </summary>
public sealed record BatteryAnalyticsSummary
{
    /// <summary>是否已积累足够样本得出可靠估算</summary>
    public bool HasReliableEstimate { get; init; }

    /// <summary>是否当前处于充电估算模式</summary>
    public bool IsChargingEstimate { get; init; }

    /// <summary>预估剩余使用时间（放电中）或距充满剩余时间（充电中）</summary>
    public TimeSpan? EstimatedRemaining { get; init; }

    /// <summary>快捷弹窗卡片副标题使用的精简文案（如“约剩 18 小时”、“约 35 分钟充满”，样本不足时为 null）</summary>
    public string? ShortEstimateText { get; init; }

    /// <summary>详情页指标卡展示的完整估算文案（样本不足时显示“续航学习中”）</summary>
    public string EstimateDisplayText { get; init; } = "续航学习中";

    /// <summary>活跃平均放电速率（%/小时），null 表示样本不足</summary>
    public double? AverageDrainRatePerHour { get; init; }

    /// <summary>充电平均速率（%/小时），null 表示样本不足</summary>
    public double? AverageChargeRatePerHour { get; init; }

    /// <summary>最近一次达到满电（>=99% 或 Full）的 UTC 时间</summary>
    public DateTimeOffset? LastFullChargeUtc { get; init; }

    /// <summary>选定时间范围内的完整充电次数</summary>
    public int ChargeCycleCount { get; init; }

    /// <summary>选定时间范围内的最低电量记录</summary>
    public int? LowestPercentageInRange { get; init; }

    /// <summary>选定时间范围内的采样点总数</summary>
    public int SampleCount { get; init; }
}
