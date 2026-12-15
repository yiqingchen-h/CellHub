using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Extensions.Analytics;
using CellHub.Infrastructure.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CellHub.App.ViewModels;

/// <summary>
/// 电量分析页下拉列表中的逻辑设备选项（按三模合并后的设备展示）
/// </summary>
public sealed class AnalyticsDeviceOption
{
    public required MergedDeviceGroup Group { get; init; }
    public string GroupKey => Group.GroupKey;
    public string DisplayName => Group.DisplayName;
    public string SummaryLabel => $"{Group.DisplayName} ({(Group.Primary.PrimaryPercentage.HasValue ? $"{Group.Primary.PrimaryPercentage}%" : "--")})";
    public override string ToString() => SummaryLabel;
}

/// <summary>
/// 扩展中心条目展示模型
/// </summary>
public sealed partial class ExtensionItemViewModel : ObservableObject
{
    public ExtensionInfo Info { get; }
    public string Id => Info.Id;
    public string Name => Info.Name;
    public string Description => Info.Description;
    public string Version => Info.Version;
    public string Author => Info.Author;
    public string KindLabel => Info.Kind switch
    {
        ExtensionKind.BuiltIn => "内置驱动",
        ExtensionKind.JsonRule => "JSON 规则",
        ExtensionKind.JsPlugin => "JS 插件",
        ExtensionKind.DotNetPlugin => ".NET 插件",
        _ => "扩展"
    };
    public string StatusText => !Info.IsEnabled && !Info.HasError ? "已禁用" : Info.Stats.Summary() +
        (Info.HasError ? $"\n异常：{Info.LastError}" : $" · 匹配 {Info.MatchedDeviceCount} 台");
    public void UpdateStatus() => OnPropertyChanged(nameof(StatusText));
    public bool HasError => Info.HasError;
    public string? SourcePath => Info.SourcePath;

    [ObservableProperty]
    private bool _isEnabled;

    public ExtensionItemViewModel(ExtensionInfo info)
    {
        Info = info;
        _isEnabled = info.IsEnabled;
    }
}

/// <summary>
/// 管理中心总 ViewModel（包含：设备个性化管理、扩展与规则中心、内置设备探针、常规设置）
/// </summary>
public sealed partial class ManagementViewModel : ObservableObject
{
    private readonly IDeviceRegistry _registry;
    private readonly IExtensionManager _extensions;
    private readonly IDeviceProbeService _probe;
    private readonly IStorageService _storage;
    private readonly AppPaths _paths;
    private int _deviceRefreshQueued;
    private int _extRefreshQueued;
    private CancellationTokenSource? _analyticsCts;
    private bool _suppressAnalyticsAutoLoad;

    #region 导航与状态

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private string _statusMessage = "就绪";

    #endregion

    #region Tab 0: 设备个性化管理

    public ObservableCollection<DeviceCardViewModel> AllDevices { get; } = new();

    [ObservableProperty]
    private DeviceCardViewModel? _selectedDevice;

    [ObservableProperty]
    private string _editCustomName = string.Empty;

    [ObservableProperty]
    private DeviceCategory _editCategory = DeviceCategory.Unknown;

    [ObservableProperty]
    private bool _editIsPinned;

    [ObservableProperty]
    private bool _editIsHidden;

    [ObservableProperty]
    private bool _editMuteNotification;

    [ObservableProperty]
    private bool _editMuteFullNotification;

    [ObservableProperty]
    private string _editThresholdText = string.Empty;

    [ObservableProperty]
    private string _editDeviceGroupId = string.Empty;

    public ObservableCollection<string> SuggestedGroupNames { get; } = new();

    public IReadOnlyList<DeviceCategory> AllCategories { get; } = Enum.GetValues<DeviceCategory>();

    #endregion

    #region Tab 1: 扩展与规则

    public ObservableCollection<ExtensionItemViewModel> ExtensionItems { get; } = new();
    public ObservableCollection<ExtensionLogEntry> ExtensionLogs { get; } = new();

    public string RulesDirectory => _extensions.RulesDirectory;
    public string PluginsDirectory => _extensions.PluginsDirectory;

    #endregion

    #region Tab 2: 设备探针与抓包助手

    public ObservableCollection<HidDeviceDescriptor> HidDevices { get; } = new();
    public ObservableCollection<BluetoothDeviceDescriptor> BluetoothDevices { get; } = new();

    [ObservableProperty]
    private bool _probeOnlyVendorPeripherals = true;

    [ObservableProperty]
    private string _probeFilterText = string.Empty;

    [ObservableProperty]
    private string _probeCountSummary = string.Empty;

    [ObservableProperty]
    private HidDeviceDescriptor? _selectedHidDevice;

    [ObservableProperty]
    private BluetoothDeviceDescriptor? _selectedBluetoothDevice;

    public string SelectedHidSummary => SelectedHidDevice is null
        ? "尚未选中 HID 接口：请在上方左侧列表中单击一行（建议选择 UsagePage 为 0xFFxx 的供应商接口）"
        : $"已选中：{(string.IsNullOrWhiteSpace(SelectedHidDevice.ProductName) ? "(无名接口)" : SelectedHidDevice.ProductName)}  |  {SelectedHidDevice.VendorIdHex}:{SelectedHidDevice.ProductIdHex}  |  UP={SelectedHidDevice.UsagePageHex} U={SelectedHidDevice.UsageHex}  |  In/Out/Feat={SelectedHidDevice.MaxInputReportLength}/{SelectedHidDevice.MaxOutputReportLength}/{SelectedHidDevice.MaxFeatureReportLength}";

    [ObservableProperty]
    private string _probeMode = "OutputRead";

    [ObservableProperty]
    private string _probeHexPayload = "00 00 00 00";

    [ObservableProperty]
    private int _probeTimeoutMs = 600;

    [ObservableProperty]
    private string _probeOutputText = "选择一个可共享打开的 USB HID 接口后，点击“发送探测”即可查看原始十六进制回包。";

    [ObservableProperty]
    private string _generatedRuleDraft = string.Empty;

    [ObservableProperty]
    private bool _isProbing;

    private IReadOnlyList<HidDeviceDescriptor> _rawHidCache = Array.Empty<HidDeviceDescriptor>();
    private HidProbeResult? _lastProbeResult;

    public IReadOnlyList<string> ProbeModes { get; } = new[]
    {
        "OutputRead",
        "FeatureGet",
        "FeatureSetThenGet",
        "InputReadOnly"
    };

    #endregion

    #region Tab 3: 常规设置

    [ObservableProperty]
    private bool _enableLowBatteryNotifications;

    [ObservableProperty]
    private bool _enableFullBatteryNotifications;

    [ObservableProperty]
    private int _globalLowBatteryThreshold;

    [ObservableProperty]
    private int _notificationCooldownMinutes;

    [ObservableProperty]
    private int _pollingIntervalSeconds;

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private TrayDisplayMode _trayDisplayMode;

    [ObservableProperty]
    private bool _showOfflineDevicesInFlyout;

    [ObservableProperty]
    private int _bleBroadcastMinRssi;

    [ObservableProperty]
    private string _selectedTheme = "System";

    public string DataDirectoryInfo => $"{(_paths.IsPortableMode ? "便携模式" : "AppData 模式")}：{_paths.DataDirectory}";
    public IReadOnlyList<TrayDisplayMode> TrayDisplayModes { get; } = Enum.GetValues<TrayDisplayMode>();
    public IReadOnlyList<string> ThemeOptions { get; } = new[] { "System", "Light", "Dark" };

    #endregion

    #region Tab 4: 电量历史曲线与续航分析 (V1.1)

    public ObservableCollection<AnalyticsDeviceOption> AnalyticsDevices { get; } = new();

    [ObservableProperty]
    private AnalyticsDeviceOption? _selectedAnalyticsDevice;

    [ObservableProperty]
    private BatteryChartRange _selectedAnalyticsRange = BatteryChartRange.Last24Hours;

    [ObservableProperty]
    private IReadOnlyList<BatteryHistoryPoint> _analyticsHistoryPoints = Array.Empty<BatteryHistoryPoint>();

    [ObservableProperty]
    private int _analyticsLowThreshold = 20;

    [ObservableProperty]
    private string _analyticsEstimateTitle = "预估剩余续航";

    [ObservableProperty]
    private string _analyticsEstimateValue = "续航学习中";

    [ObservableProperty]
    private string _analyticsDrainRateText = "--";

    [ObservableProperty]
    private string _analyticsLastFullText = "暂无记录";

    [ObservableProperty]
    private string _analyticsCyclesAndMinText = "0 次 · 最低 --";

    [ObservableProperty]
    private string _analyticsSampleCaption = "选择任意设备查看充放电历史曲线与耗电统计";

    #endregion

    public event EventHandler<string>? ThemeApplyRequested;

    public ManagementViewModel(
        IDeviceRegistry registry,
        IExtensionManager extensions,
        IDeviceProbeService probe,
        IStorageService storage,
        AppPaths paths, DeviceDraftCache drafts)
    {
        _registry = registry;
        _extensions = extensions;
        _probe = probe;
        _storage = storage;
        _paths = paths;

        _drafts = drafts;
        _statusTimer.Tick += (_, _) =>
        {
            foreach (var item in ExtensionItems) item.UpdateStatus();
        };
        _registry.DevicesChanged += DevicesUpdated;
        _extensions.ExtensionsChanged += ExtensionsUpdated;

        LoadSettingsIntoForm();
        RefreshDeviceList();
        SelectedDevice = AllDevices.FirstOrDefault(d => d.DeviceId == drafts.SelectedId);
    }

    // 窗口再次打开时主动加载最新数据，隐藏期间跳过列表重建
    internal volatile bool IsWindowVisible;

    private void ScheduleDeviceRefresh()
    {
        if (!IsWindowVisible) return;
        if (Interlocked.Exchange(ref _deviceRefreshQueued, 1) != 0)
        {
            return;
        }

        System.Windows.Application.Current?.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _deviceRefreshQueued, 0);
            RefreshDeviceList();
        });
    }

    private void ScheduleExtensionsRefresh()
    {
        if (Interlocked.Exchange(ref _extRefreshQueued, 1) != 0)
        {
            return;
        }

        System.Windows.Application.Current?.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _extRefreshQueued, 0);
            RefreshExtensionsList();
        });
    }

    private readonly System.Windows.Threading.DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DeviceDraftCache _drafts;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _restoringSelection;
    [ObservableProperty] private int _editMergeMode;
    public bool CanEditGroup => EditMergeMode == 1;
    partial void OnEditMergeModeChanged(int value) => OnPropertyChanged(nameof(CanEditGroup));

    private void DevicesUpdated(object? sender, EventArgs e) => ScheduleDeviceRefresh();
    private void ExtensionsUpdated(object? sender, EventArgs e)
    {
        if (IsWindowVisible && SelectedTabIndex == 1) ScheduleExtensionsRefresh();
    }

    private DeviceDraft Capture() => new(EditCustomName, EditCategory, EditIsPinned, EditIsHidden,
        EditMuteNotification, EditMuteFullNotification, EditThresholdText, EditDeviceGroupId, EditMergeMode);
    private DeviceDraft? _baseline;
    private void Remember(DeviceCardViewModel? card)
    {
        if (card is null || _restoringSelection) return;
        var current = Capture();
        if (current != _baseline) _drafts.Items[card.DeviceId] = current;
        else _drafts.Items.Remove(card.DeviceId);
    }
    partial void OnSelectedDeviceChanging(DeviceCardViewModel? value) => Remember(SelectedDevice);

    [RelayCommand]
    private void CancelEdit()
    {
        if (SelectedDevice is null) return;
        _drafts.Items.Remove(SelectedDevice.DeviceId);
        OnSelectedDeviceChanged(SelectedDevice);
    }

    public void Release()
    {
        _drafts.SelectedId = SelectedDevice?.DeviceId;
        Remember(SelectedDevice);
        _registry.DevicesChanged -= DevicesUpdated;
        _extensions.ExtensionsChanged -= ExtensionsUpdated;
        _analyticsCts?.Cancel();
        _analyticsCts?.Dispose();
        _analyticsCts = null;
        _statusTimer.Stop();
        _lifetime.Cancel();
        _rawHidCache = Array.Empty<HidDeviceDescriptor>();
        HidDevices.Clear();
        BluetoothDevices.Clear();
        ExtensionItems.Clear();
        ExtensionLogs.Clear();
    }

    partial void OnSelectedDeviceChanged(DeviceCardViewModel? value)
    {
        if (_restoringSelection) return;
        if (value is null)
        {
            EditMergeMode = 0;
            EditCustomName = string.Empty;
            EditCategory = DeviceCategory.Unknown;
            EditIsPinned = false;
            EditIsHidden = false;
            EditMuteNotification = false;
            EditMuteFullNotification = false;
            EditThresholdText = string.Empty;
            EditDeviceGroupId = string.Empty;
            return;
        }

        var p = value.Entity.Preference;
        EditCustomName = p.CustomName ?? string.Empty;
        EditCategory = p.CustomCategory ?? value.Entity.DetectedCategory;
        EditIsPinned = p.IsPinned;
        EditIsHidden = p.IsHidden;
        EditMuteNotification = p.MuteLowBatteryNotification;
        EditMuteFullNotification = p.MuteFullBatteryNotification;
        EditThresholdText = p.LowBatteryThreshold?.ToString() ?? string.Empty;
        EditDeviceGroupId = p.DeviceGroupId ?? string.Empty;
        EditMergeMode = (int)p.MergeMode;
        _baseline = Capture();
        if (_drafts.Items.TryGetValue(value.DeviceId, out var draft))
            (EditCustomName, EditCategory, EditIsPinned, EditIsHidden, EditMuteNotification,
                EditMuteFullNotification, EditThresholdText, EditDeviceGroupId, EditMergeMode) =
                (draft.Name, draft.Category, draft.Pinned, draft.Hidden, draft.MuteLow,
                draft.MuteFull, draft.Threshold, draft.Group, draft.Mode);
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        _statusTimer.IsEnabled = value == 1;
        if (value == 1) RefreshExtensionsList();
        // 首次切到“设备探针”页时自动执行一次硬件扫描，避免空列表困惑
        if (value == 2 && _rawHidCache.Count == 0 && !IsProbing)
        {
            _ = ScanHardwareProbeCommand.ExecuteAsync(null);
        }

        // 切到“电量分析”页时加载当前选中设备的历史曲线与统计
        if (value == 4 && !_suppressAnalyticsAutoLoad)
        {
            _ = LoadAnalyticsAsync();
        }
    }

    partial void OnSelectedAnalyticsDeviceChanged(AnalyticsDeviceOption? value)
    {
        if (SelectedTabIndex == 4 && value is not null && !_suppressAnalyticsAutoLoad)
        {
            _ = LoadAnalyticsAsync();
        }
    }

    partial void OnSelectedAnalyticsRangeChanged(BatteryChartRange value)
    {
        if (SelectedTabIndex == 4 && !_suppressAnalyticsAutoLoad)
        {
            _ = LoadAnalyticsAsync();
        }
    }

    partial void OnSelectedHidDeviceChanged(HidDeviceDescriptor? value)
    {
        OnPropertyChanged(nameof(SelectedHidSummary));
        _lastProbeResult = null;
        if (value is null)
        {
            return;
        }

        // 根据该接口实际支持的报告长度自动选择最合理的默认探测模式
        if (value.MaxOutputReportLength > 0 && value.MaxInputReportLength > 0)
        {
            ProbeMode = "OutputRead";
        }
        else if (value.MaxInputReportLength > 0)
        {
            ProbeMode = "InputReadOnly";
            ProbeTimeoutMs = 6000;
        }
        else if (value.MaxFeatureReportLength > 0)
        {
            ProbeMode = "FeatureGet";
        }

        StatusMessage = $"已选中 HID 接口：{value.ProductName} ({value.VendorIdHex}:{value.ProductIdHex} UP={value.UsagePageHex})";
    }

    partial void OnSelectedBluetoothDeviceChanged(BluetoothDeviceDescriptor? value)
    {
        if (value is null) return;
        StatusMessage = $"蓝牙设备“{value.Name}”已由内置通用蓝牙驱动自动监控（当前电量：{value.BatteryPercentage?.ToString() ?? "未知"}%，通道：{value.Channel}），无需手动添加规则。";
    }

    partial void OnProbeOnlyVendorPeripheralsChanged(bool value) => ApplyHidFilter();
    partial void OnProbeFilterTextChanged(string value) => ApplyHidFilter();

    public void RefreshDeviceList()
    {
        var currentSelectedId = SelectedDevice?.DeviceId;
        var globalThreshold = _registry.Settings.GlobalLowBatteryThreshold;

        // 重建列表时保留同一设备的未保存输入
        var groupText = EditDeviceGroupId;
        _restoringSelection = currentSelectedId is not null;
        try
        {
            RebuildCards(currentSelectedId, globalThreshold);
            if (SelectedDevice is not null) EditDeviceGroupId = groupText;
        }
        finally
        {
            _restoringSelection = false;
        }
        if (currentSelectedId is not null && SelectedDevice is null) OnSelectedDeviceChanged(null);

        RefreshAnalyticsDevices();
    }

    private void RebuildCards(string? currentSelectedId, int globalThreshold)
    {
        AllDevices.Clear();
        var groupCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dev in _registry.Devices)
        {
            var t = dev.Preference.LowBatteryThreshold ?? globalThreshold;
            AllDevices.Add(new DeviceCardViewModel(dev, t));
            if (!string.IsNullOrWhiteSpace(dev.Preference.DeviceGroupId))
                groupCandidates.Add(dev.Preference.DeviceGroupId!);
            if (!string.IsNullOrWhiteSpace(dev.DisplayName))
                groupCandidates.Add(dev.DisplayName);
        }

        SuggestedGroupNames.Clear();
        foreach (var g in groupCandidates.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            SuggestedGroupNames.Add(g);
        }

        if (!string.IsNullOrWhiteSpace(currentSelectedId))
        {
            SelectedDevice = AllDevices.FirstOrDefault(d => d.DeviceId == currentSelectedId);
        }
    }

    private void RefreshAnalyticsDevices()
    {
        // 同步刷新电量分析页的逻辑合并设备列表（刷新列表本身不触发高频查库，仅保持选中项）
        var currentGroupKey = SelectedAnalyticsDevice?.GroupKey;
        var mergedGroups = DeviceGroupingHelper.MergeDevices(_registry.Devices.Where(d => !d.Preference.IsHidden));
        _suppressAnalyticsAutoLoad = true;
        try
        {
            AnalyticsDevices.Clear();
            foreach (var g in mergedGroups)
            {
                AnalyticsDevices.Add(new AnalyticsDeviceOption { Group = g });
            }

            SelectedAnalyticsDevice = (!string.IsNullOrWhiteSpace(currentGroupKey)
                    ? AnalyticsDevices.FirstOrDefault(a => string.Equals(a.GroupKey, currentGroupKey, StringComparison.OrdinalIgnoreCase))
                    : null)
                ?? AnalyticsDevices.FirstOrDefault();
        }
        finally
        {
            _suppressAnalyticsAutoLoad = false;
        }
    }

    public void SelectAnalyticsGroupAndOpen(string groupKey)
    {
        _suppressAnalyticsAutoLoad = true;
        try
        {
            var match = AnalyticsDevices.FirstOrDefault(a => string.Equals(a.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase))
                ?? AnalyticsDevices.FirstOrDefault();
            if (match is not null)
            {
                SelectedAnalyticsDevice = match;
            }

            SelectedTabIndex = 4;
        }
        finally
        {
            _suppressAnalyticsAutoLoad = false;
        }

        _ = LoadAnalyticsAsync();
    }

    [RelayCommand]
    private void SetAnalyticsRange(string? rangeName)
    {
        if (Enum.TryParse<BatteryChartRange>(rangeName, true, out var parsed))
        {
            SelectedAnalyticsRange = parsed;
        }
    }

    [RelayCommand]
    public async Task LoadAnalyticsAsync()
    {
        var option = SelectedAnalyticsDevice ?? AnalyticsDevices.FirstOrDefault();
        if (option is null)
        {
            AnalyticsHistoryPoints = Array.Empty<BatteryHistoryPoint>();
            AnalyticsEstimateValue = "暂无设备";
            AnalyticsDrainRateText = "--";
            AnalyticsLastFullText = "暂无记录";
            AnalyticsCyclesAndMinText = "0 次 · 最低 --";
            AnalyticsSampleCaption = "连接外设后将自动积累电量历史曲线";
            return;
        }

        if (SelectedAnalyticsDevice is null)
        {
            _suppressAnalyticsAutoLoad = true;
            SelectedAnalyticsDevice = option;
            _suppressAnalyticsAutoLoad = false;
        }

        // 取消前一次尚未完成的分析查询，防止快速切换引发叠加卡顿
        _analyticsCts?.Cancel();
        _analyticsCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _analyticsCts = cts;
        var ct = cts.Token;

        var range = SelectedAnalyticsRange;
        var now = DateTimeOffset.UtcNow;
        var rangeSpan = range switch
        {
            BatteryChartRange.Last7Days => TimeSpan.FromDays(7),
            BatteryChartRange.Last30Days => TimeSpan.FromDays(30),
            _ => TimeSpan.FromHours(24)
        };

        var memberIds = option.Group.Members.Select(m => m.DeviceId).ToList();
        var primary = option.Group.Primary;
        var primaryPct = primary.PrimaryPercentage;
        var isCharging = primary.IsCharging;
        var lowThreshold = primary.Preference.LowBatteryThreshold ?? _registry.Settings.GlobalLowBatteryThreshold;

        try
        {
            var computed = await Task.Run(async () =>
            {
                var rangePoints = await _storage.QueryHistoryAsync(memberIds, now - rangeSpan, ct).ConfigureAwait(false);
                var estimatePoints = range == BatteryChartRange.Last24Hours
                    ? await _storage.QueryHistoryAsync(memberIds, now.AddDays(-7), ct).ConfigureAwait(false)
                    : rangePoints;

                var summary = BatteryAnalyticsCalculator.Analyze(estimatePoints, primaryPct, isCharging, now);
                var rangeSummary = BatteryAnalyticsCalculator.Analyze(rangePoints, primaryPct, isCharging, now);
                return (rangePoints, summary, rangeSummary);
            }, ct);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            AnalyticsHistoryPoints = computed.rangePoints;
            AnalyticsLowThreshold = lowThreshold;
            AnalyticsEstimateTitle = computed.summary.IsChargingEstimate ? "预估充满时间" : "预估剩余续航";
            AnalyticsEstimateValue = computed.summary.EstimateDisplayText;
            AnalyticsDrainRateText = computed.summary.AverageDrainRatePerHour.HasValue
                ? $"{computed.summary.AverageDrainRatePerHour.Value:F1}% / 小时"
                : "样本积累中";

            var fullUtc = computed.rangeSummary.LastFullChargeUtc ?? computed.summary.LastFullChargeUtc;
            AnalyticsLastFullText = fullUtc.HasValue
                ? FormatRelativeAgo(fullUtc.Value)
                : "近期未满电";

            var minStr = computed.rangeSummary.LowestPercentageInRange.HasValue ? $"{computed.rangeSummary.LowestPercentageInRange.Value}%" : "--";
            AnalyticsCyclesAndMinText = $"{computed.rangeSummary.ChargeCycleCount} 次 · 最低 {minStr}";
            AnalyticsSampleCaption = $"{option.DisplayName} · 当前时间范围内共记录 {computed.rangePoints.Count} 个历史采样点（悬停曲线可查看精确时刻）";
        }
        catch (OperationCanceledException)
        {
            // 被新请求取消，静默忽略
        }
        catch (Exception ex)
        {
            AnalyticsSampleCaption = $"加载历史电量失败：{ex.Message}";
        }
    }

    private static string FormatRelativeAgo(DateTimeOffset utc)
    {
        var diff = DateTimeOffset.UtcNow - utc;
        if (diff.TotalMinutes < 2) return "刚刚充满";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} 分钟前";
        if (diff.TotalHours < 48) return $"{(int)diff.TotalHours} 小时前";
        return $"{(int)diff.TotalDays} 天前";
    }

    public void RefreshExtensionsList()
    {
        ExtensionItems.Clear();
        foreach (var ext in _extensions.Extensions)
        {
            ExtensionItems.Add(new ExtensionItemViewModel(ext));
        }

        ExtensionLogs.Clear();
        foreach (var log in _extensions.RecentLogs.Take(100))
        {
            ExtensionLogs.Add(log);
        }
    }

    private void LoadSettingsIntoForm()
    {
        var s = _registry.Settings;
        EnableLowBatteryNotifications = s.EnableLowBatteryNotifications;
        EnableFullBatteryNotifications = s.EnableFullBatteryNotifications;
        GlobalLowBatteryThreshold = s.GlobalLowBatteryThreshold;
        NotificationCooldownMinutes = s.NotificationCooldownMinutes;
        PollingIntervalSeconds = s.PollingIntervalSeconds;
        StartWithWindows = s.StartWithWindows;
        TrayDisplayMode = s.TrayDisplayMode;
        ShowOfflineDevicesInFlyout = s.ShowOfflineDevicesInFlyout;
        BleBroadcastMinRssi = s.BleBroadcastMinRssi;
        SelectedTheme = s.Theme;
    }

    [RelayCommand]
    private async Task SaveSelectedDevicePreferenceAsync()
    {
        if (SelectedDevice is null) return;

        int? threshold = null;
        if (int.TryParse(EditThresholdText.Trim(), out var parsed) && parsed is >= 1 and <= 99)
        {
            threshold = parsed;
        }

        if (CanEditGroup && string.IsNullOrWhiteSpace(EditDeviceGroupId))
        {
            StatusMessage = "请输入分组名称。";
            return;
        }
        var savedDraft = Capture();
        var pref = new DevicePreference
        {
            DeviceId = SelectedDevice.DeviceId,
            CustomName = string.IsNullOrWhiteSpace(EditCustomName) ? null : EditCustomName.Trim(),
            CustomCategory = EditCategory,
            IsPinned = EditIsPinned,
            IsHidden = EditIsHidden,
            LowBatteryThreshold = threshold,
            MuteLowBatteryNotification = EditMuteNotification,
            MuteFullBatteryNotification = EditMuteFullNotification,
            SortOrder = SelectedDevice.Entity.Preference.SortOrder,
            MergeMode = (MergeMode)EditMergeMode,
            DeviceGroupId = !CanEditGroup || string.IsNullOrWhiteSpace(EditDeviceGroupId) ? null : EditDeviceGroupId.Trim()
        };

        await _registry.UpdateDevicePreferenceAsync(pref);
        _drafts.Items.Remove(pref.DeviceId);
        if (SelectedDevice?.DeviceId != pref.DeviceId) return;
        _baseline = savedDraft;
        StatusMessage = $"已保存设备“{pref.CustomName ?? SelectedDevice.RawName}”的个性化与三模合并设置。";
    }

    [RelayCommand]
    private async Task ClearSelectedHistoryAsync()
    {
        if (SelectedDevice is null) return;
        var name = SelectedDevice.DisplayName;
        var id = SelectedDevice.DeviceId;
        if (System.Windows.MessageBox.Show($"清除“{name}”的全部电量历史？别名、分组和提醒设置将保留。",
            "清除电量历史", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes) return;
        await _registry.ClearHistoryAsync(id);
        StatusMessage = $"已清除设备“{name}”的历史记录。";
    }

    [RelayCommand]
    private async Task ToggleExtensionAsync(ExtensionItemViewModel? item)
    {
        if (item is null) return;
        await _extensions.SetExtensionEnabledAsync(item.Id, item.IsEnabled);
        StatusMessage = $"扩展“{item.Name}”已{(item.IsEnabled ? "启用" : "禁用")}。";
    }

    [RelayCommand]
    private async Task ReloadExtensionsAsync()
    {
        await _extensions.ReloadAllAsync();
        RefreshExtensionsList();
        StatusMessage = "已重新扫描并热加载全部规则与插件。";
    }

    [RelayCommand]
    private void OpenDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private async Task ScanHardwareProbeAsync()
    {
        IsProbing = true;
        StatusMessage = "正在扫描本机 USB HID 与蓝牙设备…";
        try
        {
            _rawHidCache = await Task.Run(() => _probe.ScanHidDevices());
            if (_lifetime.IsCancellationRequested) return;
            ApplyHidFilter();

            var bt = await _probe.ScanBluetoothDevicesAsync(_lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            BluetoothDevices.Clear();
            foreach (var b in bt)
            {
                BluetoothDevices.Add(b);
            }

            StatusMessage = $"扫描完成：发现 {_rawHidCache.Count} 个 HID 接口、{bt.Count} 个蓝牙设备。";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            IsProbing = false;
        }
    }

    private static readonly HashSet<int> BuiltInSystemVendorIds = new()
    {
        0x06CB, // Synaptics 触控板
        0x04F3, // ELAN 触控板/指纹
        0x048D, // ITE 主板内置灯光/EC 控制器
        0x8086, // Intel 内置传感器/控制器
        0x045E  // Microsoft 系统虚拟 HID 节点（保留 Xbox 手柄在 XInput）
    };

    private void ApplyHidFilter()
    {
        var prevPath = SelectedHidDevice?.DevicePath;
        HidDevices.Clear();
        var keyword = ProbeFilterText.Trim();
        var dedupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in _rawHidCache)
        {
            if (ProbeOnlyVendorPeripherals)
            {
                if (!d.CanOpenShared) continue;

                // 屏蔽笔记本内置触控板/主板控制器等非外设节点
                if (BuiltInSystemVendorIds.Contains(d.VendorId)) continue;
                if (d.ProductName.Contains("HIDI2C", StringComparison.OrdinalIgnoreCase) ||
                    d.ProductName.Contains("ITE Device", StringComparison.OrdinalIgnoreCase) ||
                    d.ProductName.Contains("Touchpad", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 仅保留真正用于读取电量的外设私有通道（UsagePage >= 0xFF00）或游戏手柄（0x0001:0x0005）
                var isVendorChannel = d.UsagePage >= 0xFF00;
                var isGamepadChannel = d.UsagePage == 0x0001 && d.Usage == 0x0005;
                if (!isVendorChannel && !isGamepadChannel) continue;

                // 过滤既不能读 Input 也不能读 Feature 的纯单向输出空接口
                if (d.MaxInputReportLength == 0 && d.MaxFeatureReportLength == 0) continue;

                // 对同一设备特征完全相同的重复端点去重
                var dedupKey = $"{d.VendorId:X4}:{d.ProductId:X4}:{d.UsagePage:X4}:{d.Usage:X4}:{d.MaxInputReportLength}:{d.MaxOutputReportLength}:{d.MaxFeatureReportLength}";
                if (!dedupKeys.Add(dedupKey)) continue;
            }

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                var hit = d.ProductName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                          d.Manufacturer.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                          d.VendorIdHex.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                          d.ProductIdHex.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                          d.UsagePageHex.Contains(keyword, StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
            }

            HidDevices.Add(d);
        }

        ProbeCountSummary = _rawHidCache.Count == 0
            ? string.Empty
            : (ProbeOnlyVendorPeripherals
                ? $"已精简为 {HidDevices.Count} 个外设通信接口（已隐藏 {_rawHidCache.Count - HidDevices.Count} 个系统/重复端点）"
                : $"共显示全部 {HidDevices.Count} / {_rawHidCache.Count} 个原始 HID 接口");

        // 保持先前选中项，或自动默认选中第一个 Vendor HID 接口（UsagePage >= 0xFF00）
        SelectedHidDevice = (!string.IsNullOrWhiteSpace(prevPath)
                ? HidDevices.FirstOrDefault(d => string.Equals(d.DevicePath, prevPath, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? HidDevices.FirstOrDefault(d => d.UsagePage >= 0xFF00 && d.CanOpenShared)
            ?? HidDevices.FirstOrDefault();
    }

    [RelayCommand]
    private async Task SendHidProbeAsync()
    {
        if (SelectedHidDevice is null)
        {
            ProbeOutputText = "请先在上方左侧 HID 列表中单击选中一个接口。";
            return;
        }

        IsProbing = true;
        try
        {
            var req = new HidProbeRequest
            {
                DevicePath = SelectedHidDevice.DevicePath,
                Mode = ProbeMode,
                HexPayload = ProbeHexPayload,
                TimeoutMs = Math.Clamp(ProbeTimeoutMs, 100, 10000)
            };

            var res = await _probe.SendHidProbeAsync(req, _lifetime.Token);
            _lastProbeResult = res;

            if (res.Success)
            {
                // 同时打印带字节下标的对齐视图，方便用户直接找到电量字节索引
                var indexed = string.Join("  ", res.ResponseBytes.Take(64).Select((b, i) => $"[{i:D2}]={b:X2}({b})"));
                ProbeOutputText = $"{res.Message}\n\nHEX 原始回包：\n{res.ResponseHex}\n\n按字节下标展开（前 64 字节）：\n{indexed}";
            }
            else
            {
                ProbeOutputText = res.Message;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            IsProbing = false;
        }
    }

    [RelayCommand]
    private void GenerateDraftRule()
    {
        if (SelectedHidDevice is null)
        {
            StatusMessage = "请先在左侧 HID 列表中单击选中一个接口再生成规则草稿。";
            return;
        }

        var req = new HidProbeRequest
        {
            DevicePath = SelectedHidDevice.DevicePath,
            Mode = ProbeMode,
            HexPayload = ProbeHexPayload,
            TimeoutMs = Math.Clamp(ProbeTimeoutMs, 100, 10000)
        };

        GeneratedRuleDraft = _probe.GenerateRuleDraftJson(SelectedHidDevice, req, _lastProbeResult);
        StatusMessage = $"已为“{SelectedHidDevice.ProductName}”生成 L1 JSON 规则草稿，确认 batteryByteIndex 后可点击右侧绿色按钮保存。";
    }

    [RelayCommand]
    private async Task SaveDraftRuleToDirectoryAsync()
    {
        if (SelectedHidDevice is null)
        {
            StatusMessage = "请先在左侧 HID 列表中单击选中一个设备。";
            return;
        }

        if (string.IsNullOrWhiteSpace(GeneratedRuleDraft))
        {
            GenerateDraftRule();
        }

        var fileName = $"custom_{SelectedHidDevice.VendorId:x4}_{SelectedHidDevice.ProductId:x4}.json";
        var fullPath = Path.Combine(_extensions.RulesDirectory, fileName);
        await File.WriteAllTextAsync(fullPath, GeneratedRuleDraft);
        await _extensions.ReloadAllAsync();
        await _registry.RefreshNowAsync();
        StatusMessage = $"已保存到 data/rules/{fileName} 并完成热重载与刷新！";
    }

    [RelayCommand]
    private async Task SaveGlobalSettingsAsync()
    {
        var updated = new AppSettings
        {
            EnableLowBatteryNotifications = EnableLowBatteryNotifications,
            EnableFullBatteryNotifications = EnableFullBatteryNotifications,
            GlobalLowBatteryThreshold = Math.Clamp(GlobalLowBatteryThreshold, 5, 80),
            NotificationCooldownMinutes = Math.Clamp(NotificationCooldownMinutes, 5, 1440),
            PollingIntervalSeconds = Math.Clamp(PollingIntervalSeconds, 10, 3600),
            StartWithWindows = StartWithWindows,
            TrayDisplayMode = TrayDisplayMode,
            TrayPinnedDeviceId = _registry.Settings.TrayPinnedDeviceId,
            ShowOfflineDevicesInFlyout = ShowOfflineDevicesInFlyout,
            BleBroadcastMinRssi = Math.Clamp(BleBroadcastMinRssi, -100, -30),
            Theme = SelectedTheme,
            OfflineRetentionDays = _registry.Settings.OfflineRetentionDays,
            DisabledExtensionIds = _registry.Settings.DisabledExtensionIds
        };

        await _registry.UpdateSettingsAsync(updated);
        ThemeApplyRequested?.Invoke(this, updated.Theme);
        StatusMessage = "全局设置已保存并立即生效。";
    }
}
