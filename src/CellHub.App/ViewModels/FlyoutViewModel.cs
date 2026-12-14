using System.Collections.ObjectModel;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Infrastructure.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CellHub.App.ViewModels;

/// <summary>
/// Material 3 托盘快捷弹窗面板 ViewModel（支持在线设备直出 + 休眠/离线设备可折叠收纳）
/// </summary>
public sealed partial class FlyoutViewModel : ObservableObject
{
    private readonly IDeviceRegistry _registry;
    private readonly AppPaths _paths;
    private DateTimeOffset _lastAutoRefreshUtc = DateTimeOffset.MinValue;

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

    public FlyoutViewModel(IDeviceRegistry registry, AppPaths paths)
    {
        _registry = registry;
        _paths = paths;
        FooterText = _paths.IsPortableMode ? "便携模式 · data/" : "AppData 模式";

        _registry.DevicesChanged += (_, _) => System.Windows.Application.Current?.Dispatcher.Invoke(RebuildList);
        _registry.RefreshStateChanged += (_, refreshing) =>
            System.Windows.Application.Current?.Dispatcher.Invoke(() => IsRefreshing = refreshing);

        RebuildList();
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
            var card = new DeviceCardViewModel(dev, threshold, group);
            if (group.IsOnline)
            {
                OnlineDevices.Add(card);
            }
            else
            {
                OfflineDevices.Add(card);
            }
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
        if (IsRefreshing || (now - _lastAutoRefreshUtc) < TimeSpan.FromSeconds(15))
        {
            return;
        }

        _lastAutoRefreshUtc = now;
        _ = _registry.RefreshNowAsync();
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

    private static DevicePreference ClonePreference(DevicePreference src, string deviceId) => new()
    {
        DeviceId = deviceId,
        CustomName = src.CustomName,
        CustomCategory = src.CustomCategory,
        IsPinned = src.IsPinned,
        IsHidden = src.IsHidden,
        LowBatteryThreshold = src.LowBatteryThreshold,
        MuteLowBatteryNotification = src.MuteLowBatteryNotification,
        SortOrder = src.SortOrder,
        DeviceGroupId = src.DeviceGroupId
    };
}
