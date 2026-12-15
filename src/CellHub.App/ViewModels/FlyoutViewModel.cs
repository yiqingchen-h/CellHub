using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Extensions.Analytics;
using CellHub.Infrastructure.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CellHub.App.ViewModels;

/// <summary>
/// Material 3 托盘快捷弹窗面板 ViewModel（支持在线设备直出、续航估算摘要、点击直达历史曲线与休眠/离线折叠收纳）
/// </summary>
public sealed partial class FlyoutViewModel : ObservableObject
{
    private readonly IDeviceRegistry _registry;
    private readonly IStorageService _storage;
    private readonly AppPaths _paths;
    private readonly ConcurrentDictionary<string, (string? ShortText, DateTimeOffset ComputedUtc)> _estimateCache = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastAutoRefreshUtc = DateTimeOffset.MinValue;
    private int _rebuildQueued;
    private int _estimateRunning;

    public ObservableCollection<DeviceCardViewModel> OnlineDevices { get; } = new();
    public ObservableCollection<DeviceCardViewModel> OfflineDevices { get; } = new();

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private string _summaryText = "正在探测外设…";

    [ObservableProperty]
    private string _footerText = string.Empty;

    [ObservableProperty]
    private bool _hasAnyDevices;

    [ObservableProperty]
    private bool _hasOnlineDevices;

    [ObservableProperty]
    private bool _hasOfflineDevices;

    [ObservableProperty]
    private bool _isOfflineExpanded;

    [ObservableProperty]
    private string _offlineToggleText = "休眠 / 离线";

    public event EventHandler<int>? RequestOpenManagementTab;
    public event EventHandler<string>? RequestOpenAnalyticsForGroup;

    public FlyoutViewModel(IDeviceRegistry registry, IStorageService storage, AppPaths paths)
    {
        _registry = registry;
        _storage = storage;
        _paths = paths;
        FooterText = _paths.IsPortableMode ? "便携模式 · data/" : "AppData 模式";

        _registry.DevicesChanged += (_, _) => ScheduleRebuild();
        _registry.RefreshStateChanged += (_, refreshing) =>
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => IsRefreshing = refreshing);

        RebuildList();
    }

    // 窗口再次打开时主动加载最新数据，隐藏期间跳过列表重建
    internal volatile bool IsWindowVisible;

    private void ScheduleRebuild()
    {
        if (!IsWindowVisible) return;
        if (Interlocked.Exchange(ref _rebuildQueued, 1) != 0)
        {
            return;
        }

        System.Windows.Application.Current?.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _rebuildQueued, 0);
            RebuildList();
        });
    }

    partial void OnIsOfflineExpandedChanged(bool value)
    {
        UpdateOfflineToggleText();
    }

    public void RebuildList()
    {
        var settings = _registry.Settings;
        var allVisible = _registry.Devices
            .Where(d => !d.Preference.IsHidden)
            .ToList();

        var mergedGroups = DeviceGroupingHelper.MergeDevices(allVisible)
            .Where(g => settings.ShowOfflineDevicesInFlyout || g.IsOnline)
            .ToList();

        OnlineDevices.Clear();
        OfflineDevices.Clear();

        foreach (var group in mergedGroups)
        {
            var dev = group.Primary;
            var threshold = dev.Preference.LowBatteryThreshold ?? settings.GlobalLowBatteryThreshold;
            string? cachedEstimate = _estimateCache.TryGetValue(group.GroupKey, out var entry) ? entry.ShortText : null;
            var card = new DeviceCardViewModel(dev, threshold, group, cachedEstimate);
            if (group.IsOnline)
            {
                OnlineDevices.Add(card);
            }
            else
            {
                OfflineDevices.Add(card);
            }
        }

        // 后台节流异步更新在线设备的续航估算摘要（完全在后台线程池执行，绝不阻塞 UI）
        var onlineGroups = mergedGroups.Where(g => g.IsOnline).ToList();
        if (onlineGroups.Count > 0)
        {
            TriggerEstimateUpdateInBackground(onlineGroups);
        }

        HasOnlineDevices = OnlineDevices.Count > 0;
        HasOfflineDevices = OfflineDevices.Count > 0;
        HasAnyDevices = HasOnlineDevices || HasOfflineDevices;

        // 若全部设备都处于休眠状态，自动展开离线区以免出现空面板
        if (!HasOnlineDevices && HasOfflineDevices)
        {
            IsOfflineExpanded = true;
        }

        UpdateOfflineToggleText();

        SummaryText = mergedGroups.Count == 0
            ? "暂未发现支持电量读取的外设"
            : (OfflineDevices.Count > 0
                ? $"{OnlineDevices.Count} 台在线 · {OfflineDevices.Count} 台休眠"
                : $"{OnlineDevices.Count} 台外设在线");
    }

    private void UpdateOfflineToggleText()
    {
        var arrow = IsOfflineExpanded ? "▴" : "▾";
        OfflineToggleText = $"休眠 / 离线 ({OfflineDevices.Count})  {arrow}";
    }

    [RelayCommand]
    private void ToggleOfflineSection()
    {
        IsOfflineExpanded = !IsOfflineExpanded;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        _lastAutoRefreshUtc = DateTimeOffset.UtcNow;
        await _registry.RefreshNowAsync();
    }

    /// <summary>打开快捷面板时若距上次刷新已超过 15 秒，自动后台静默刷新一次</summary>
    public void TriggerAutoRefreshIfStale()
    {
        var now = DateTimeOffset.UtcNow;
        if (_registry.IsRefreshing || now - _registry.LastRefreshUtc < TimeSpan.FromSeconds(15)
            || (now - _lastAutoRefreshUtc) < TimeSpan.FromSeconds(15))
        {
            return;
        }

        _lastAutoRefreshUtc = now;
        _ = Task.Run(() => _registry.RefreshNowAsync());
    }

    [RelayCommand]
    private async Task TogglePinAsync(DeviceCardViewModel? card)
    {
        if (card is null) return;
        var pref = ClonePreference(card.Entity.Preference, card.DeviceId);
        pref.IsPinned = !pref.IsPinned;
        await _registry.UpdateDevicePreferenceAsync(pref);
    }

    [RelayCommand]
    private async Task PinToTrayAsync(DeviceCardViewModel? card)
    {
        if (card is null) return;
        var s = _registry.Settings;
        s.TrayDisplayMode = TrayDisplayMode.PinnedDeviceNumber;
        s.TrayPinnedDeviceId = card.DeviceId;
        await _registry.UpdateSettingsAsync(s);
    }

    [RelayCommand]
    private void OpenManagement(string? tabIndexStr)
    {
        var tab = int.TryParse(tabIndexStr, out var idx) ? idx : 0;
        RequestOpenManagementTab?.Invoke(this, tab);
    }

    [RelayCommand]
    private void OpenAnalytics(DeviceCardViewModel? card)
    {
        if (card is null) return;
        RequestOpenAnalyticsForGroup?.Invoke(this, card.GroupKey);
    }

    private void TriggerEstimateUpdateInBackground(IReadOnlyList<MergedDeviceGroup> onlineGroups)
    {
        var now = DateTimeOffset.UtcNow;
        onlineGroups = onlineGroups.Take(128).ToList();
        var needWork = onlineGroups.Any(g =>
            !_estimateCache.TryGetValue(g.GroupKey, out var prev) || (now - prev.ComputedUtc) >= TimeSpan.FromSeconds(45));
        if (!needWork)
        {
            return;
        }

        // 防止流式刷新期间并发堆叠多个估算任务
        if (Interlocked.CompareExchange(ref _estimateRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var changed = false;
                var ts = DateTimeOffset.UtcNow;

                var due = onlineGroups.Where(g => !_estimateCache.TryGetValue(g.GroupKey, out var old) ||
                    ts - old.ComputedUtc >= TimeSpan.FromSeconds(45)).ToList();
                var ids = due.SelectMany(g => g.Members).Select(m => m.DeviceId).Distinct().ToArray();
                var points = await _storage.QueryHistoryAsync(ids, ts.AddDays(-7)).ConfigureAwait(false);
                var lookup = points.ToLookup(p => p.DeviceId, StringComparer.OrdinalIgnoreCase);
                foreach (var g in due)
                {
                    if (_estimateCache.TryGetValue(g.GroupKey, out var prev) && (ts - prev.ComputedUtc) < TimeSpan.FromSeconds(45))
                    {
                        continue;
                    }

                    try
                    {
                        var history = g.Members.SelectMany(m => lookup[m.DeviceId]).OrderBy(p => p.TimestampUtc).ToList();
                        var summary = BatteryAnalyticsCalculator.Analyze(history, g.Primary.PrimaryPercentage, g.Primary.IsCharging, ts);
                        var nextText = summary.ShortEstimateText;
                        if (!string.Equals(prev.ShortText, nextText, StringComparison.Ordinal))
                        {
                            changed = true;
                        }

                        _estimateCache[g.GroupKey] = (nextText, ts);
                    }
                    catch
                    {
                        // 忽略单个设备的估算异常
                    }
                }

                foreach (var key in _estimateCache.OrderByDescending(p => p.Value.ComputedUtc).Skip(128).Select(p => p.Key))
                    _estimateCache.TryRemove(key, out _);
                if (changed)
                {
                    ScheduleRebuild();
                }
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { /* 后续打开时重试 */ }
            finally
            {
                Interlocked.Exchange(ref _estimateRunning, 0);
            }
        });
    }

    private static DevicePreference ClonePreference(DevicePreference src, string deviceId) => new()
    {
        DeviceId = deviceId,
        CustomName = src.CustomName,
        CustomCategory = src.CustomCategory,
        IsPinned = src.IsPinned,
        IsHidden = src.IsHidden,
        LowBatteryThreshold = src.LowBatteryThreshold,
        MuteLowBatteryNotification = src.MuteLowBatteryNotification,
        MuteFullBatteryNotification = src.MuteFullBatteryNotification,
        SortOrder = src.SortOrder,
        MergeMode = src.MergeMode,
        DeviceGroupId = src.DeviceGroupId
    };
}
