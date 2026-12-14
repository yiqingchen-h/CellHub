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
}

/// <summary>
/// 扩展诊断日志条目
/// </summary>
public sealed record ExtensionLogEntry(
    DateTimeOffset TimestampUtc,
    string SourceId,
    string Level,
    string Message);
