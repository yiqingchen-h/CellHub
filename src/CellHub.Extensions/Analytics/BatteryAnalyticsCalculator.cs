using CellHub.Core.Abstractions;
using CellHub.Core.Models;

namespace CellHub.Extensions.Analytics;

/// <summary>
/// 自适应续航估算与充放电统计引擎（纯函数，独立可测）：
/// - 自动剔除充电段、超过 4 小时的休眠/关机长间隙、以及切通道导致的瞬时毛刺跳变
/// - 结合当前放电周期与近 7 天活跃样本做时间衰减加权平滑估算
/// - 充电中自动切换估算距充满剩余时间；样本不足时诚实提示“续航学习中”
/// </summary>
public static class BatteryAnalyticsCalculator
{
    private const double MaxActiveGapHours = 4.0;
    private const double MinDrainTotalPercent = 2.0;
    private const double MinDrainTotalHours = 1.0 / 3.0; // 至少 20 分钟活跃放电样本
    private const double MinChargeTotalPercent = 3.0;
    private const double MinChargeTotalHours = 1.0 / 12.0; // 至少 5 分钟充电样本

    public static BatteryAnalyticsSummary Analyze(
        IReadOnlyList<BatteryHistoryPoint> historyAscending,
        int? currentPercentage,
        bool isCurrentlyCharging,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        if (historyAscending.Count == 0)
        {
            return new BatteryAnalyticsSummary
            {
                HasReliableEstimate = false,
                IsChargingEstimate = isCurrentlyCharging,
                EstimateDisplayText = isCurrentlyCharging ? "充电速率学习中" : "续航学习中",
                SampleCount = 0
            };
        }

        // 只取近 7 天样本参与速率拟合，全部选定区间样本参与统计指标
        var rateCutoff = now.AddDays(-7);

        double weightedDrainDrop = 0;
        double weightedDrainHours = 0;
        double rawDrainDrop = 0;
        double rawDrainHours = 0;

        double weightedChargeGain = 0;
        double weightedChargeHours = 0;
        double rawChargeGain = 0;
        double rawChargeHours = 0;

        int chargeCycles = 0;
        bool inChargeSession = false;
        int chargeSessionGain = 0;
        bool countedThisChargeSession = false;

        DateTimeOffset? lastFullUtc = null;
        int lowestPct = int.MaxValue;

        for (var i = 0; i < historyAscending.Count; i++)
        {
            var pt = historyAscending[i];
            if (pt.Percentage < lowestPct)
            {
                lowestPct = pt.Percentage;
            }

            if (pt.Percentage >= 99 || pt.ChargingState == ChargingState.Full)
            {
                lastFullUtc = pt.TimestampUtc;
            }

            if (i == 0)
            {
                inChargeSession = pt.ChargingState == ChargingState.Charging;
                continue;
            }

            var prev = historyAscending[i - 1];
            var dtHours = (pt.TimestampUtc - prev.TimestampUtc).TotalHours;
            if (dtHours <= 0)
            {
                continue;
            }

            var delta = pt.Percentage - prev.Percentage;

            // 充电周期计数：跨长间隙重置会话；一次充电累计回升 >= 5% 记为一次有效充电
            if (dtHours > MaxActiveGapHours)
            {
                inChargeSession = pt.ChargingState == ChargingState.Charging;
                chargeSessionGain = 0;
                countedThisChargeSession = false;
                continue;
            }

            // 过滤切模式/误报引起的瞬时大幅跳变毛刺（<1 分钟跳变 >25%）
            if (dtHours < (1.0 / 60.0) && Math.Abs(delta) > 25)
            {
                continue;
            }

            var isChargingSegment = pt.ChargingState == ChargingState.Charging ||
                                    prev.ChargingState == ChargingState.Charging ||
                                    (delta >= 3 && pt.ChargingState != ChargingState.Discharging);

            if (isChargingSegment)
            {
                if (!inChargeSession)
                {
                    inChargeSession = true;
                    chargeSessionGain = 0;
                    countedThisChargeSession = false;
                }

                if (delta > 0)
                {
                    chargeSessionGain += delta;
                    if (!countedThisChargeSession && chargeSessionGain >= 5)
                    {
                        chargeCycles++;
                        countedThisChargeSession = true;
                    }
                }
            }
            else if (pt.ChargingState == ChargingState.Discharging || delta < 0)
            {
                inChargeSession = false;
                chargeSessionGain = 0;
                countedThisChargeSession = false;
            }

            // 速率估算仅纳入近 7 天内的连续活跃段
            if (pt.TimestampUtc < rateCutoff)
            {
                continue;
            }

            var ageHours = Math.Max(0, (now - pt.TimestampUtc).TotalHours);
            var weight = Math.Exp(-ageHours / 48.0); // 48 小时半衰期，近期使用权重更高

            if (isChargingSegment)
            {
                if (delta > 0 && pt.Percentage < 100)
                {
                    var instRate = delta / dtHours;
                    if (instRate is >= 1.0 and <= 300.0)
                    {
                        rawChargeGain += delta;
                        rawChargeHours += dtHours;
                        weightedChargeGain += delta * weight;
                        weightedChargeHours += dtHours * weight;
                    }
                }
            }
            else if (delta < 0)
            {
                var drop = -delta;
                var instRate = drop / dtHours;
                if (instRate is >= 0.05 and <= 80.0)
                {
                    rawDrainDrop += drop;
                    rawDrainHours += dtHours;
                    weightedDrainDrop += drop * weight;
                    weightedDrainHours += dtHours * weight;
                }
            }
        }

        double? avgDrainRate = (rawDrainDrop >= MinDrainTotalPercent && rawDrainHours >= MinDrainTotalHours && weightedDrainHours > 0)
            ? Math.Clamp(weightedDrainDrop / weightedDrainHours, 0.15, 60.0)
            : null;

        double? avgChargeRate = (rawChargeGain >= MinChargeTotalPercent && rawChargeHours >= MinChargeTotalHours && weightedChargeHours > 0)
            ? Math.Clamp(weightedChargeGain / weightedChargeHours, 2.0, 240.0)
            : null;

        bool hasReliable = false;
        TimeSpan? estimatedRemaining = null;
        string? shortText = null;
        string displayText;

        if (isCurrentlyCharging)
        {
            if (currentPercentage is >= 100)
            {
                hasReliable = true;
                estimatedRemaining = TimeSpan.Zero;
                shortText = "已充满";
                displayText = "已充满";
            }
            else if (currentPercentage.HasValue && avgChargeRate.HasValue)
            {
                var remainPct = Math.Max(0, 100 - currentPercentage.Value);
                var hours = remainPct / avgChargeRate.Value;
                estimatedRemaining = TimeSpan.FromHours(Math.Clamp(hours, 0.05, 48.0));
                hasReliable = true;
                var fmt = FormatDuration(estimatedRemaining.Value);
                shortText = $"约 {fmt}充满";
                displayText = $"约 {fmt}充满";
            }
            else
            {
                displayText = "充电速率学习中";
            }
        }
        else
        {
            if (currentPercentage.HasValue && currentPercentage.Value > 0 && avgDrainRate.HasValue)
            {
                var hours = currentPercentage.Value / avgDrainRate.Value;
                estimatedRemaining = TimeSpan.FromHours(Math.Clamp(hours, 0.1, 24 * 60.0));
                hasReliable = true;
                var fmt = FormatDuration(estimatedRemaining.Value);
                shortText = $"约剩 {fmt}";
                displayText = $"约剩 {fmt}";
            }
            else
            {
                displayText = "续航学习中";
            }
        }

        return new BatteryAnalyticsSummary
        {
            HasReliableEstimate = hasReliable,
            IsChargingEstimate = isCurrentlyCharging,
            EstimatedRemaining = estimatedRemaining,
            ShortEstimateText = shortText,
            EstimateDisplayText = displayText,
            AverageDrainRatePerHour = avgDrainRate,
            AverageChargeRatePerHour = avgChargeRate,
            LastFullChargeUtc = lastFullUtc,
            ChargeCycleCount = chargeCycles,
            LowestPercentageInRange = lowestPct == int.MaxValue ? null : lowestPct,
            SampleCount = historyAscending.Count
        };
    }

    public static string FormatDuration(TimeSpan span)
    {
        if (span.TotalMinutes < 60)
        {
            var mins = Math.Max(1, (int)Math.Round(span.TotalMinutes));
            return $"{mins} 分钟";
        }

        if (span.TotalHours < 48)
        {
            var hrs = (int)span.TotalHours;
            var mins = span.Minutes;
            return mins >= 15 && hrs < 12 ? $"{hrs} 小时 {mins} 分" : $"{Math.Max(1, (int)Math.Round(span.TotalHours))} 小时";
        }

        var days = (int)span.TotalDays;
        var remHours = span.Hours;
        return remHours >= 2 && days < 7 ? $"{days} 天 {remHours} 小时" : $"{days} 天";
    }
}
