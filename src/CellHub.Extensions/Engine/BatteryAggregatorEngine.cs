using System.Collections.Concurrent;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;

namespace CellHub.Extensions.Engine;

/// <summary>
/// CellHub 核心状态聚合与调度引擎：
/// - 从 SQLite 恢复离线/休眠设备记忆
/// - 驱动被动推送监听 + 低频兜底轮询（避免频繁唤醒无线外设）
/// - 低电量防抖提醒状态机（支持全局阈值 + 单设备独立阈值 + 冷却防轰炸）
/// - 自动节流写入电量历史采样点（为 V1.1 历史曲线与续航估算积累数据）
/// </summary>
public sealed class BatteryAggregatorEngine : IDeviceRegistry
{
    private readonly IStorageService _storage;
    private readonly IExtensionManager _extensionManager;
    private readonly INotificationService _notification;
    private readonly Action<bool>? _startupSetter;

    private readonly ConcurrentDictionary<string, DeviceEntity> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DevicePreference> _savedPreferences = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (int Percentage, ChargingState State, DateTimeOffset RecordedUtc)> _lastHistoryRecorded = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastLowBatteryNotifiedUtc = new(StringComparer.OrdinalIgnoreCase);
    // 满电防误报状态机：仅记录在当前运行会话中确实观测到“电量 <= 94% 且处于充电中”的设备
    private readonly ConcurrentDictionary<string, byte> _observedChargingBelowFull = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly SemaphoreSlim _pushRebindGate = new(1, 1);

    private readonly List<IDeviceBatteryProvider> _subscribedPushProviders = new();
    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _delayCts;
    private Task? _loopTask;
    private DateTimeOffset _lastRefreshCompletedUtc = DateTimeOffset.MinValue;
    private bool _isRefreshing;
    private bool _disposed;

    public AppSettings Settings { get; private set; } = new();
    public bool IsRefreshing => _isRefreshing;

    public IReadOnlyList<DeviceEntity> Devices => _devices.Values
        .OrderByDescending(d => d.Preference.IsPinned)
        .ThenByDescending(d => d.IsOnline)
        .ThenBy(d => d.Preference.SortOrder)
        .ThenBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
        .ToList();

    public event EventHandler? DevicesChanged;
    public event EventHandler<AppSettings>? SettingsChanged;
    public event EventHandler<bool>? RefreshStateChanged;

    public BatteryAggregatorEngine(
        IStorageService storage,
        IExtensionManager extensionManager,
        INotificationService notification,
        Action<bool>? startupSetter = null)
    {
        _storage = storage;
        _extensionManager = extensionManager;
        _notification = notification;
        _startupSetter = startupSetter;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _storage.InitializeAsync(cancellationToken).ConfigureAwait(false);
        Settings = await _storage.LoadSettingsAsync(cancellationToken).ConfigureAwait(false);

        // 预加载全部持久化偏好（即使新设备首次上线也能立刻应用已有的别名与三模合并分组）
        var savedPrefs = await _storage.LoadAllPreferencesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var kv in savedPrefs)
        {
            _savedPreferences[kv.Key] = kv.Value;
        }

        // 先恢复历史记住的设备（初始标记离线，待首次轮询点亮在线设备）
        var savedDevices = await _storage.LoadAllDevicesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var dev in savedDevices)
        {
            _devices[dev.DeviceId] = dev;
        }

        await _storage.PruneStaleDevicesAsync(Settings.OfflineRetentionDays, cancellationToken).ConfigureAwait(false);

        // 先完成初次扩展加载与推送监听绑定，再订阅后续热重载事件，避免启动瞬间触发并发双刷竞态
        await _extensionManager.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await RebindPushProvidersAsync(cancellationToken).ConfigureAwait(false);
        _extensionManager.ExtensionsChanged += OnExtensionsChanged;

        DevicesChanged?.Invoke(this, EventArgs.Empty);

        // 后台启动首次探测与低频周期轮询
        _loopCts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunPollingLoopAsync(_loopCts.Token), CancellationToken.None);
    }

    public Task RefreshNowAsync(CancellationToken cancellationToken = default)
    {
        return RefreshInternalAsync(waitIfBusy: true, cancellationToken);
    }

    private async Task RefreshInternalAsync(bool waitIfBusy, CancellationToken cancellationToken)
    {
        if (_disposed) return;

        if (waitIfBusy)
        {
            await _pollGate.WaitAsync(cancellationToken);
        }
        else if (!await _pollGate.WaitAsync(0, cancellationToken))
        {
            return;
        }

        SetRefreshing(true);
        try
        {
            var providers = _extensionManager.ActiveProviders.ToList();
            var onlineIdsThisRound = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

            // 真并行流式刷新：每个驱动从一开始就在独立后台任务运行，单个慢驱动绝不堵住其他驱动起跑，完成一个即刻点亮一个
            var tasks = providers.Select(p => Task.Run(async () =>
            {
                var snapshots = await PollSingleProviderSafeAsync(p, cancellationToken).ConfigureAwait(false);
                if (snapshots.Count == 0)
                {
                    return;
                }

                foreach (var snap in snapshots)
                {
                    if (snap.IsOnline)
                    {
                        onlineIdsThisRound[snap.DeviceId] = 1;
                    }

                    await ApplySnapshotAsync(snap, cancellationToken).ConfigureAwait(false);
                }

                DevicesChanged?.Invoke(this, EventArgs.Empty);
            }, cancellationToken)).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);

            // 将本轮未在线且近期没有推送更新的设备标记为离线/休眠（保留上次电量记忆）
            var pushGraceCutoff = DateTimeOffset.UtcNow.AddMinutes(-3);
            foreach (var device in _devices.Values)
            {
                if (onlineIdsThisRound.ContainsKey(device.DeviceId))
                {
                    continue;
                }

                if (device.Transport == TransportType.BluetoothBroadcast && device.LastSeenUtc >= pushGraceCutoff)
                {
                    continue;
                }

                if (device.IsOnline)
                {
                    device.IsOnline = false;
                }
            }

            _lastRefreshCompletedUtc = DateTimeOffset.UtcNow;
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            SetRefreshing(false);
            _pollGate.Release();
        }
    }

    public async Task UpdateSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        var intervalChanged = Settings.PollingIntervalSeconds != settings.PollingIntervalSeconds;
        Settings = settings;
        await _storage.SaveSettingsAsync(settings, cancellationToken);
        _startupSetter?.Invoke(settings.StartWithWindows);
        SettingsChanged?.Invoke(this, settings);
        DevicesChanged?.Invoke(this, EventArgs.Empty);

        // 修改轮询周期后立刻打断旧等待，让新频率马上生效
        if (intervalChanged)
        {
            try { _delayCts?.Cancel(); } catch { }
        }
    }

    public async Task UpdateDevicePreferenceAsync(DevicePreference preference, CancellationToken cancellationToken = default)
    {
        await _storage.SaveDevicePreferenceAsync(preference, cancellationToken);
        _savedPreferences[preference.DeviceId] = preference;
        if (_devices.TryGetValue(preference.DeviceId, out var entity))
        {
            entity.Preference = preference;
        }

        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RemoveDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        _devices.TryRemove(deviceId, out _);
        _lastLowBatteryNotifiedUtc.TryRemove(deviceId, out _);
        await _storage.DeleteDeviceAsync(deviceId, cancellationToken);
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<IReadOnlyList<BatterySnapshot>> PollSingleProviderSafeAsync(
        IDeviceBatteryProvider provider,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            // 使用 WaitAsync 实现真正硬超时放行：即便第三方插件或底层 IO 同步阻塞，也不会让整轮刷新与刷新按钮卡死
            var pollTask = provider.PollAsync(timeoutCts.Token);
            var snapshots = await pollTask.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            _extensionManager.ReportRunResult(provider.Id, snapshots.Count, null);
            return snapshots;
        }
        catch (TimeoutException)
        {
            const string msg = "采集硬超时（超过 10 秒已自动放行）";
            _extensionManager.ReportRunResult(provider.Id, 0, msg);
            _extensionManager.AppendLog(provider.Id, "WARN", msg);
            return Array.Empty<BatterySnapshot>();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            const string msg = "采集超时（超过 10 秒）";
            _extensionManager.ReportRunResult(provider.Id, 0, msg);
            _extensionManager.AppendLog(provider.Id, "WARN", msg);
            return Array.Empty<BatterySnapshot>();
        }
        catch (Exception ex)
        {
            _extensionManager.ReportRunResult(provider.Id, 0, ex.Message);
            _extensionManager.AppendLog(provider.Id, "ERROR", $"采集异常：{ex.Message}");
            return Array.Empty<BatterySnapshot>();
        }
    }

    private async Task ApplySnapshotAsync(BatterySnapshot snapshot, CancellationToken cancellationToken)
    {
        var entity = _devices.AddOrUpdate(
            snapshot.DeviceId,
            id => new DeviceEntity
            {
                DeviceId = id,
                ProviderId = snapshot.ProviderId,
                RawName = snapshot.RawName,
                VendorName = snapshot.VendorName,
                DetectedCategory = snapshot.Category,
                Transport = snapshot.Transport,
                Components = snapshot.Components,
                IsOnline = snapshot.IsOnline,
                LastSeenUtc = snapshot.TimestampUtc,
                LastUpdatedUtc = snapshot.TimestampUtc,
                Metadata = snapshot.Metadata,
                Preference = _savedPreferences.TryGetValue(id, out var existingPref)
                    ? existingPref
                    : new DevicePreference { DeviceId = id }
            },
            (_, existing) =>
            {
                existing.ProviderId = snapshot.ProviderId;
                existing.RawName = snapshot.RawName;
                if (!string.IsNullOrWhiteSpace(snapshot.VendorName))
                {
                    existing.VendorName = snapshot.VendorName;
                }

                if (snapshot.Category != DeviceCategory.Unknown)
                {
                    existing.DetectedCategory = snapshot.Category;
                }

                existing.Transport = snapshot.Transport;
                existing.Components = snapshot.Components;
                existing.IsOnline = snapshot.IsOnline;
                existing.LastSeenUtc = snapshot.TimestampUtc;
                existing.LastUpdatedUtc = snapshot.TimestampUtc;
                existing.Metadata = snapshot.Metadata;
                return existing;
            });

        await _storage.UpsertDeviceStateAsync(entity, cancellationToken);

        // 节流记录历史电量点（电量变化、充电状态变化，或间隔 >= 10 分钟时记录）
        var primaryPct = entity.PrimaryPercentage;
        if (primaryPct.HasValue)
        {
            var chargingState = entity.IsCharging
                ? ChargingState.Charging
                : (entity.IsFull ? ChargingState.Full : ChargingState.Discharging);

            var shouldRecord = !_lastHistoryRecorded.TryGetValue(entity.DeviceId, out var prev) ||
                               prev.Percentage != primaryPct.Value ||
                               prev.State != chargingState ||
                               (snapshot.TimestampUtc - prev.RecordedUtc) >= TimeSpan.FromMinutes(10);

            if (shouldRecord)
            {
                _lastHistoryRecorded[entity.DeviceId] = (primaryPct.Value, chargingState, snapshot.TimestampUtc);
                await _storage.AppendHistoryPointAsync(entity.DeviceId, primaryPct.Value, chargingState, snapshot.TimestampUtc, cancellationToken);
            }

            EvaluateLowBatteryAlert(entity, primaryPct.Value);
            EvaluateFullBatteryAlert(entity, primaryPct.Value);
        }
    }

    private void EvaluateFullBatteryAlert(DeviceEntity device, int percentage)
    {
        if (!device.IsOnline || device.Preference.IsHidden)
        {
            return;
        }

        // 若未开启满电提醒或该设备被静音，清除追踪状态并不发通知
        if (!Settings.EnableFullBatteryNotifications || device.Preference.MuteFullBatteryNotification)
        {
            _observedChargingBelowFull.TryRemove(device.DeviceId, out _);
            return;
        }

        // 严格防误报：仅当亲眼观测到设备在 <=94% 时处于充电态，才记为一次真实充电过程
        if (device.IsCharging && percentage <= 94)
        {
            _observedChargingBelowFull[device.DeviceId] = 1;
            return;
        }

        // 若拔线放电，取消待触发的满电追踪
        if (!device.IsCharging && !device.IsFull && percentage < 99)
        {
            _observedChargingBelowFull.TryRemove(device.DeviceId, out _);
            return;
        }

        // 从真实充电过程跃迁至 100% / Full，且之前确实经历过 <=94% 充电，则精准触发一次满电通知
        if ((percentage >= 100 || device.IsFull) &&
            (device.IsCharging || device.IsFull) &&
            _observedChargingBelowFull.TryRemove(device.DeviceId, out _))
        {
            _notification.NotifyFullBattery(device);
        }
    }

    private void EvaluateLowBatteryAlert(DeviceEntity device, int percentage)
    {
        if (!Settings.EnableLowBatteryNotifications ||
            !device.IsOnline ||
            device.Preference.IsHidden ||
            device.Preference.MuteLowBatteryNotification)
        {
            return;
        }

        var threshold = device.Preference.LowBatteryThreshold ?? Settings.GlobalLowBatteryThreshold;

        // 若正在充电或电量明显回升，重置冷却记录
        if (device.IsCharging || percentage >= threshold + 5)
        {
            _lastLowBatteryNotifiedUtc.TryRemove(device.DeviceId, out _);
            return;
        }

        if (percentage > threshold)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var cooldown = TimeSpan.FromMinutes(Math.Max(5, Settings.NotificationCooldownMinutes));
        if (_lastLowBatteryNotifiedUtc.TryGetValue(device.DeviceId, out var lastUtc) && (now - lastUtc) < cooldown)
        {
            return;
        }

        _lastLowBatteryNotifiedUtc[device.DeviceId] = now;
        _notification.NotifyLowBattery(device, percentage, threshold);
    }

    private async Task RebindPushProvidersAsync(CancellationToken cancellationToken)
    {
        await _pushRebindGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var old in _subscribedPushProviders)
            {
                old.SnapshotPushed -= OnProviderSnapshotPushed;
                try { await old.StopListeningAsync().ConfigureAwait(false); } catch { }
            }

            _subscribedPushProviders.Clear();

            foreach (var provider in _extensionManager.ActiveProviders.Where(p => p.SupportsPushEvents))
            {
                provider.SnapshotPushed += OnProviderSnapshotPushed;
                _subscribedPushProviders.Add(provider);
                try
                {
                    await provider.StartListeningAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _extensionManager.AppendLog(provider.Id, "WARN", $"启动推送监听失败：{ex.Message}");
                }
            }
        }
        finally
        {
            _pushRebindGate.Release();
        }
    }

    private void OnProviderSnapshotPushed(object? sender, BatterySnapshot snapshot)
    {
        if (_disposed) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await ApplySnapshotAsync(snapshot, CancellationToken.None);
                _extensionManager.ReportRunResult(snapshot.ProviderId, 1, null);
                DevicesChanged?.Invoke(this, EventArgs.Empty);
            }
            catch
            {
                // 忽略后台推送落盘异常
            }
        });
    }

    private void OnExtensionsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await RebindPushProvidersAsync(CancellationToken.None);
                await RefreshNowAsync(CancellationToken.None);
            }
            catch
            {
                // 忽略热重载后即时刷新异常
            }
        });
    }

    private async Task RunPollingLoopAsync(CancellationToken cancellationToken)
    {
        // 启动后立即执行一次全量采集
        try
        {
            await RefreshInternalAsync(waitIfBusy: false, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            var intervalSec = Math.Clamp(Settings.PollingIntervalSeconds, 10, 3600);
            try
            {
                _delayCts?.Dispose();
                _delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), _delayCts.Token);
                await RefreshInternalAsync(waitIfBusy: false, cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 用户修改了轮询频率，立即按新周期触发一次刷新并重新计时
                try { await RefreshInternalAsync(waitIfBusy: false, cancellationToken); } catch { }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // 保持调度循环韧性
            }
        }
    }

    private void SetRefreshing(bool refreshing)
    {
        _isRefreshing = refreshing;
        RefreshStateChanged?.Invoke(this, refreshing);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _extensionManager.ExtensionsChanged -= OnExtensionsChanged;
        _delayCts?.Cancel();
        _delayCts?.Dispose();
        _loopCts?.Cancel();
        _loopCts?.Dispose();

        foreach (var provider in _subscribedPushProviders)
        {
            provider.SnapshotPushed -= OnProviderSnapshotPushed;
        }

        _pollGate.Dispose();
        _pushRebindGate.Dispose();
    }
}
