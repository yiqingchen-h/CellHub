namespace CellHub.Core.Models;

/// <summary>
/// 应用全局设置
/// </summary>
public sealed class AppSettings
{
    /// <summary>是否启用低电量系统通知</summary>
    public bool EnableLowBatteryNotifications { get; set; } = true;

    /// <summary>是否启用充电完成（100%）系统通知（仅真实从 &lt;95% 充至 100% 时触发一次，长期插线不误报）</summary>
    public bool EnableFullBatteryNotifications { get; set; } = true;

    /// <summary>全局默认低电量阈值（百分比）</summary>
    public int GlobalLowBatteryThreshold { get; set; } = 20;

    /// <summary>同一设备低电量通知最小冷却间隔（分钟），防止重复轰炸</summary>
    public int NotificationCooldownMinutes { get; set; } = 60;

    /// <summary>后台自动轮询周期（秒），默认 60 秒，可在常规设置中自由调整（10~3600 秒）</summary>
    public int PollingIntervalSeconds { get; set; } = 60;

    /// <summary>离线/休眠设备保留天数（超过则自动清理未置顶的历史记忆）</summary>
    public int OfflineRetentionDays { get; set; } = 30;

    /// <summary>是否开机静默自启</summary>
    public bool StartWithWindows { get; set; } = false;

    /// <summary>托盘图标展示模式</summary>
    public TrayDisplayMode TrayDisplayMode { get; set; } = TrayDisplayMode.DefaultIcon;

    /// <summary>托盘钉选显示的设备 ID（当 TrayDisplayMode = PinnedDeviceNumber 时生效）</summary>
    public string? TrayPinnedDeviceId { get; set; }

    /// <summary>是否在快捷弹窗中显示离线/休眠设备</summary>
    public bool ShowOfflineDevicesInFlyout { get; set; } = true;

    /// <summary>主题模式：System / Light / Dark</summary>
    public string Theme { get; set; } = "System";

    /// <summary>AirPods 等 BLE 广播设备的最低信号强度阈值（dBm），过滤邻居设备</summary>
    public int BleBroadcastMinRssi { get; set; } = -75;

    /// <summary>已禁用的扩展 ID 列表（规则或插件）</summary>
    public List<string> DisabledExtensionIds { get; set; } = new();
}
