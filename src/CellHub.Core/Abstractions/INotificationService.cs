using CellHub.Core.Models;

namespace CellHub.Core.Abstractions;

/// <summary>
/// 系统通知服务
/// </summary>
public interface INotificationService
{
    /// <summary>发送低电量通知</summary>
    void NotifyLowBattery(DeviceEntity device, int percentage, int threshold);

    /// <summary>发送满电完成通知</summary>
    void NotifyFullBattery(DeviceEntity device);

    /// <summary>发送一般状态提示</summary>
    void NotifyInfo(string title, string message);
}

/// <summary>
/// 扩展（规则与插件）生命周期及热重载管理接口
/// </summary>
public interface IExtensionManager : IDisposable
{
    /// <summary>规则目录完整路径（data/rules）</summary>
    string RulesDirectory { get; }

    /// <summary>插件目录完整路径（data/plugins）</summary>
    string PluginsDirectory { get; }

    /// <summary>当前已注册的所有驱动（内置 + 扩展）</summary>
    IReadOnlyList<IDeviceBatteryProvider> ActiveProviders { get; }

    /// <summary>所有扩展与内置驱动的元信息及诊断状态</summary>
    IReadOnlyList<ExtensionInfo> Extensions { get; }

    /// <summary>最近的扩展诊断日志</summary>
    IReadOnlyList<ExtensionLogEntry> RecentLogs { get; }

    /// <summary>扩展列表变化或热重载完成时触发</summary>
    event EventHandler? ExtensionsChanged;

    /// <summary>初始化、释放内置模板并加载全部扩展</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>手动或自动热重载所有规则与外部插件</summary>
    Task ReloadAllAsync(CancellationToken cancellationToken = default);

    /// <summary>启用或禁用某个扩展</summary>
    Task SetExtensionEnabledAsync(string extensionId, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>记录一条扩展诊断日志</summary>
    void AppendLog(string sourceId, string level, string message);

    /// <summary>更新某个扩展的运行结果统计</summary>
    void ReportRunResult(string extensionId, int matchedDevices, string? error);
}

/// <summary>
/// 内置设备探针服务（用于发现本机 HID/蓝牙接口、手工收发包并生成规则草稿）
/// </summary>
public interface IDeviceProbeService
{
    /// <summary>扫描当前所有 USB HID 接口</summary>
    IReadOnlyList<HidDeviceDescriptor> ScanHidDevices();

    /// <summary>扫描当前所有标准蓝牙设备（BLE + PnP）</summary>
    Task<IReadOnlyList<BluetoothDeviceDescriptor>> ScanBluetoothDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>对选定 HID 接口执行一次手工探询发包</summary>
    Task<HidProbeResult> SendHidProbeAsync(HidProbeRequest request, CancellationToken cancellationToken = default);

    /// <summary>根据探针上下文一键生成 L1 JSON 规则草稿文本</summary>
    string GenerateRuleDraftJson(HidDeviceDescriptor device, HidProbeRequest request, HidProbeResult? lastResult);
}
