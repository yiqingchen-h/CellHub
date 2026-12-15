using CellHub.Core.Models;

namespace CellHub.App.ViewModels;

public sealed record DeviceDraft(string Name, DeviceCategory Category, bool Pinned, bool Hidden,
    bool MuteLow, bool MuteFull, string Threshold, string Group, int Mode);

// 只缓存表单值，不保留窗口、卡片或探针对象。
public sealed class DeviceDraftCache
{
    public string? SelectedId { get; set; }
    public Dictionary<string, DeviceDraft> Items { get; } = new(StringComparer.OrdinalIgnoreCase);
}
