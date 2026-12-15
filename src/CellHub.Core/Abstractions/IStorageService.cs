using CellHub.Core.Models;

namespace CellHub.Core.Abstractions;

/// <summary>
/// 历史电量采样点（V1.0 自动落盘，供 V1.1 历史曲线与续航估算使用）
/// </summary>
public sealed record BatteryHistoryPoint(
    long Id,
    string DeviceId,
    int Percentage,
    ChargingState ChargingState,
    DateTimeOffset TimestampUtc);

/// <summary>
/// 持久化存储服务（配置、设备缓存记忆、历史采样点）
/// </summary>
public interface IStorageService
{
    /// <summary>初始化数据库与数据目录</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>加载全局设置</summary>
    Task<AppSettings> LoadSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>保存全局设置</summary>
    Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default);

    /// <summary>加载所有已记住的设备（包含历史离线设备及用户个性化设置）</summary>
    Task<IReadOnlyList<DeviceEntity>> LoadAllDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>加载所有已保存的设备个性化偏好（包括尚未在当前会话上线的设备）</summary>
    Task<IReadOnlyDictionary<string, DevicePreference>> LoadAllPreferencesAsync(CancellationToken cancellationToken = default);

    /// <summary>更新或保存单个设备的最新状态缓存</summary>
    Task UpsertDeviceStateAsync(DeviceEntity device, CancellationToken cancellationToken = default);

    /// <summary>更新或保存单设备个性化设置</summary>
    Task SaveDevicePreferenceAsync(DevicePreference preference, CancellationToken cancellationToken = default);

    /// <summary>只清除电量历史，保留设备状态和个性化设置</summary>
    Task ClearHistoryAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>追加一条电量历史采样点</summary>
    Task AppendHistoryPointAsync(string deviceId, int percentage, ChargingState chargingState, DateTimeOffset timestampUtc, CancellationToken cancellationToken = default);

    /// <summary>按一组逻辑设备通道 ID 联合查询指定起始时间后的历史电量采样点（按时间升序）</summary>
    Task<IReadOnlyList<BatteryHistoryPoint>> QueryHistoryAsync(
        IEnumerable<string> deviceIds,
        DateTimeOffset fromUtc,
        CancellationToken cancellationToken = default);

    /// <summary>清理超出保留天数的未置顶离线设备及过期历史点</summary>
    Task PruneStaleDevicesAsync(int retentionDays, CancellationToken cancellationToken = default);
}
