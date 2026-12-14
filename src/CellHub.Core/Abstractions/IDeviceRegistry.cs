using CellHub.Core.Models;

namespace CellHub.Core.Abstractions;

/// <summary>
/// 核心设备注册表与聚合调度引擎接口
/// </summary>
public interface IDeviceRegistry : IDisposable
{
    /// <summary>当前全局应用设置</summary>
    AppSettings Settings { get; }

    /// <summary>当前所有已知设备（包含在线与离线记忆设备）</summary>
    IReadOnlyList<DeviceEntity> Devices { get; }

    /// <summary>是否正在执行一次刷新</summary>
    bool IsRefreshing { get; }

    /// <summary>设备集合或状态变化事件</summary>
    event EventHandler? DevicesChanged;

    /// <summary>全局设置变更事件</summary>
    event EventHandler<AppSettings>? SettingsChanged;

    /// <summary>刷新状态变更事件</summary>
    event EventHandler<bool>? RefreshStateChanged;

    /// <summary>初始化引擎（加载设置、历史设备缓存、启动扩展与调度器）</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>立即触发一次全量或按需刷新</summary>
    Task RefreshNowAsync(CancellationToken cancellationToken = default);

    /// <summary>保存全局设置并应用（如轮询周期、开机自启、托盘显示模式等）</summary>
    Task UpdateSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default);

    /// <summary>保存单个设备的个性化配置（别名、图标、置顶、隐藏、低电量阈值）</summary>
    Task UpdateDevicePreferenceAsync(DevicePreference preference, CancellationToken cancellationToken = default);

    /// <summary>移除指定离线设备的历史记忆</summary>
    Task RemoveDeviceAsync(string deviceId, CancellationToken cancellationToken = default);
}
