namespace CellHub.Core.Models;

/// <summary>
/// 已加载的驱动/规则/插件元信息与运行诊断状态
/// </summary>
public sealed class ExtensionInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public string Version { get; init; } = "1.0.0";
    public string Author { get; init; } = "CellHub";
    public ExtensionKind Kind { get; init; }
    public string? SourcePath { get; init; }
    public bool IsEnabled { get; set; } = true;
    public bool HasError { get; set; }
    public string? LastError { get; set; }
    public int MatchedDeviceCount { get; set; }
    public DateTimeOffset? LastRunUtc { get; set; }
    public DriverStats Stats { get; set; } = new();
}

public sealed class DriverStats
{
    private readonly Queue<double> _samples = new();
    public int Total { get; private set; }
    public int Successes { get; private set; }
    public int FailuresInRow { get; private set; }
    public double LastMs { get; private set; }
    public double AverageMs { get; private set; }
    public DateTimeOffset? LastSuccess { get; private set; }
    public string State { get; set; } = "尚未采集";

    public void Record(double milliseconds, bool success)
    {
        lock (_samples)
        {
            if (_samples.Count == 64) _samples.Dequeue();
            _samples.Enqueue(milliseconds);
            LastMs = milliseconds;
            AverageMs = _samples.Average();
            Total++;
            if (success)
            {
                Successes++;
                LastSuccess = DateTimeOffset.UtcNow;
                FailuresInRow = 0;
            }
            else FailuresInRow++;
            State = success ? "正常" : "等待重试";
        }
    }

    public string Summary()
    {
        lock (_samples)
        {
            if (Total == 0) return State;
            return $"{State} · 最近 {LastMs:F0} / 均值 {AverageMs:F0} ms\n" +
                $"共 {Total} 次 · 成功 {100.0 * Successes / Total:F1}% · 连续失败 {FailuresInRow} 次\n" +
                $"上次成功 {LastSuccess?.ToLocalTime().ToString("MM-dd HH:mm:ss") ?? "暂无"}";
        }
    }
}

/// <summary>
/// 扩展诊断日志条目
/// </summary>
public sealed record ExtensionLogEntry(
    DateTimeOffset TimestampUtc,
    string SourceId,
    string Level,
    string Message);
