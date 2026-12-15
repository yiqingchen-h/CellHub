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
    private readonly Func<IDisposable>? _beginScan;
    private readonly TimeSpan _pollTimeout;
    private readonly Func<int, IReadOnlyCollection<int>, bool>? _hardwarePresent;
    private readonly ConcurrentDictionary<string, string> _containers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BatterySnapshot> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BatterySnapshot> _charging = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<IReadOnlyList<BatterySnapshot>>> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset Retry)> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BatterySnapshot> _persisted = new(StringComparer.OrdinalIgnoreCase);
    private long _lastRefreshTicks;
    public DateTimeOffset LastRefreshUtc => new(Interlocked.Read(ref _lastRefreshTicks), TimeSpan.Zero);
    private volatile bool _isRefreshing;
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
        Action<bool>? startupSetter = null,
        Func<IDisposable>? beginScan = null,
        TimeSpan? pollTimeout = null,
        Func<int, IReadOnlyCollection<int>, bool>? hardwarePresent = null)
    {
        _storage = storage;
        _extensionManager = extensionManager;
        _notification = notification;
        _startupSetter = startupSetter;
        _beginScan = beginScan;
        _hardwarePresent = hardwarePresent;
        _pollTimeout = pollTimeout ?? TimeSpan.FromSeconds(10);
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
        await _storage.PruneStaleDevicesAsync(Settings.OfflineRetentionDays, cancellationToken).ConfigureAwait(false);
        var savedDevices = await _storage.LoadAllDevicesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var dev in savedDevices)
        {
            _devices[dev.DeviceId] = dev;
            if (!dev.DeviceId.Contains(":container:", StringComparison.OrdinalIgnoreCase) &&
                dev.Metadata?.GetValueOrDefault("ContainerId") is { Length: > 0 } key)
                _containers[dev.DeviceId] = key;
        }

        // 先完成初次扩展加载与推送监听绑定，再订阅后续热重载事件，避免启动瞬间触发并发双刷竞态
        await _extensionManager.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await RebindPushProvidersAsync(cancellationToken).ConfigureAwait(false);
        _extensionManager.ExtensionsChanged += OnExtensionsChanged;

        DevicesChanged?.Invoke(this, EventArgs.Empty);

        // 后台启动首次探测与低频周期轮询
        _loopCts = new CancellationTokenSource();
        var loopToken = _loopCts.Token;
        _loopTask = Task.Run(() => RunPollingLoopAsync(loopToken), CancellationToken.None);
    }

    public Task RefreshNowAsync(CancellationToken cancellationToken = default)
    {
        return RefreshInternalAsync(waitIfBusy: true, cancellationToken);
    }

    public Task RefreshScopeAsync(RefreshScope scope, CancellationToken cancellationToken = default)
        => RefreshInternalAsync(true, cancellationToken, scope);

    private static bool MatchesScope(IDeviceBatteryProvider provider, RefreshScope scope)
    {
        if (scope == RefreshScope.All) return true;
        if (provider.Kind == ExtensionKind.JsonRule) return scope.HasFlag(RefreshScope.Usb);
        if (provider.Kind != ExtensionKind.BuiltIn) return false;
        return provider.Id switch
        {
            "builtin.bluetooth.standard" or "builtin.apple.airpods" => scope.HasFlag(RefreshScope.Bluetooth),
            "builtin.logitech.hidpp" or "builtin.razer.barracudax" => scope.HasFlag(RefreshScope.Usb),
            "builtin.xinput.xbox" => true,
            _ => false
        };
    }

    private bool IsPresent(IDeviceBatteryProvider provider)
    {
        if (_hardwarePresent is null) return true;
        if (provider is Rules.JsonRuleDeviceProvider rule) return rule.HasHardware(_hardwarePresent);
        return provider.Id switch
        {
            "builtin.logitech.hidpp" => _hardwarePresent(0x046D, Array.Empty<int>()),
            "builtin.razer.barracudax" => _hardwarePresent(0x1532, new[] { 0x0550, 0x0552 }),
            _ => true
        };
    }

    // 第一个稳定容器沿用旧设备 ID，后续同型号设备使用独立后缀，保留原有历史和偏好。
    private BatterySnapshot Identify(BatterySnapshot sample)
    {
        if (sample.Metadata?.GetValueOrDefault("ContainerId") is not { Length: > 0 } container)
            return sample;
        // 首次升级时不让已断开、仅有缓存的旧配对记录占用原 ID。
        if (!sample.IsOnline && !_containers.ContainsKey(sample.DeviceId)) return sample;
        var alternateId = $"{sample.DeviceId}:container:{container}";
        if (_devices.ContainsKey(alternateId) || _savedPreferences.ContainsKey(alternateId))
            return sample with { DeviceId = alternateId };
        if (_containers.GetOrAdd(sample.DeviceId, container) == container) return sample;
        return sample with { DeviceId = alternateId };
    }

    private async Task RefreshInternalAsync(bool waitIfBusy, CancellationToken cancellationToken, RefreshScope scope = RefreshScope.All)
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
            using var scan = _beginScan?.Invoke();
            var providers = _extensionManager.ActiveProviders.Where(p => MatchesScope(p, scope)).ToList();
            var diagnostics = _extensionManager.Extensions.ToDictionary(e => e.Id, e => e.Stats, StringComparer.OrdinalIgnoreCase);
            var affected = providers.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var onlineIdsThisRound = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

            // 真并行流式刷新：每个驱动从一开始就在独立后台任务运行，单个慢驱动绝不堵住其他驱动起跑，完成一个即刻点亮一个
            var tasks = providers.Select(async p =>
            {
                // 只对异常驱动退避，手动刷新和成功返回空列表的设备保持原有行为
                if (!waitIfBusy && _failures.TryGetValue(p.Id, out var failure) && failure.Retry > DateTimeOffset.UtcNow)
                    return;
                var stats = diagnostics.GetValueOrDefault(p.Id);
                var snapshots = await PollSingleProviderSafeAsync(p, stats, cancellationToken).ConfigureAwait(false);
                if (snapshots.Count == 0)
                {
                    return;
                }

                var confirm = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in snapshots)
                {
                    var snap = Identify(raw);
                    if (snap.IsOnline) onlineIdsThisRound[snap.DeviceId] = 1;
                    await ApplySnapshotAsync(snap, cancellationToken).ConfigureAwait(false);
                    if (snap.PrimaryPercentage == 0 && _pending.ContainsKey(snap.DeviceId))
                        confirm.Add(snap.DeviceId);
                }
                // 每轮每驱动最多重查一次，避免对异常读数无限重试。
                if (confirm.Count > 0 && p.Id != "builtin.apple.airpods")
                {
                    var retry = await PollSingleProviderSafeAsync(p, stats, cancellationToken).ConfigureAwait(false);
                    foreach (var fresh in retry.Select(Identify).Where(s => confirm.Contains(s.DeviceId)))
                        await ApplySnapshotAsync(fresh, cancellationToken).ConfigureAwait(false);
                }

                DevicesChanged?.Invoke(this, EventArgs.Empty);
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            // 将本轮未在线且近期没有推送更新的设备标记为离线/休眠（保留上次电量记忆）
            var pushGraceCutoff = DateTimeOffset.UtcNow.AddMinutes(-3);
            foreach (var device in _devices.Values)
            {
                if (scope != RefreshScope.All && !affected.Contains(device.ProviderId)) continue;
                if (onlineIdsThisRound.ContainsKey(device.DeviceId))
                {
                    continue;
                }

                if (device.Transport == TransportType.BluetoothBroadcast && device.LastSeenUtc >= pushGraceCutoff)
                {
                    continue;
                }

                // 一次异常不代表断开连接，连续两次异常才切换到离线
                if (_failures.TryGetValue(device.ProviderId, out var failed) && failed.Count == 1)
                    continue;

                if (device.IsOnline)
                {
                    device.IsOnline = false;
                }
            }

            if (scope == RefreshScope.All) Interlocked.Exchange(ref _lastRefreshTicks, DateTimeOffset.UtcNow.UtcTicks);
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

    public async Task ClearHistoryAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await _storage.ClearHistoryAsync(deviceId, cancellationToken).ConfigureAwait(false);
        _lastHistoryRecorded.TryRemove(deviceId, out _);
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<IReadOnlyList<BatterySnapshot>> PollSingleProviderSafeAsync(
        IDeviceBatteryProvider provider,
        DriverStats? stats,
        CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (_running.TryGetValue(provider.Id, out var previous) && !previous.IsCompleted)
            {
                if (_failures.TryGetValue(provider.Id, out var stalled) && stalled.Count == 1)
                    _failures[provider.Id] = (2, stalled.Retry);
                return Array.Empty<BatterySnapshot>();
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_pollTimeout);
            var token = timeoutCts.Token;

            // 将首次 await 前的同步代码也置于超时预算内。底层调用未退出前禁止重入。
            if (stats is not null) stats.State = "采集中";
            var missing = false;
            var pollTask = Task.Run(async () =>
            {
                if (IsPresent(provider)) return await provider.PollAsync(token).ConfigureAwait(false);
                missing = true;
                return (IReadOnlyList<BatterySnapshot>)Array.Empty<BatterySnapshot>();
            }, token);
            _running[provider.Id] = pollTask;
            _ = pollTask.ContinueWith(completed =>
            {
                _ = completed.Exception;
                _running.TryRemove(new KeyValuePair<string, Task<IReadOnlyList<BatterySnapshot>>>(provider.Id, completed));
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var snapshots = await pollTask.WaitAsync(token).ConfigureAwait(false);
            _failures.TryRemove(provider.Id, out _);
            if (missing && stats is not null) stats.State = "未接入硬件";
            else stats?.Record(clock.Elapsed.TotalMilliseconds, true);
            _extensionManager.ReportRunResult(provider.Id, snapshots.Count, null);
            return snapshots;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            stats?.Record(clock.Elapsed.TotalMilliseconds, false);
            var count = _failures.TryGetValue(provider.Id, out var last) ? Math.Min(5, last.Count + 1) : 1;
            var delay = Math.Min(600, Math.Clamp(Settings.PollingIntervalSeconds, 10, 3600) * (1 << (count - 1)));
            _failures[provider.Id] = (count, DateTimeOffset.UtcNow.AddSeconds(delay));
            var msg = ex is OperationCanceledException ? $"采集超时（{_pollTimeout.TotalSeconds} 秒）" : ex.Message;
            _extensionManager.ReportRunResult(provider.Id, 0, msg);
            _extensionManager.AppendLog(provider.Id, "WARN", $"采集异常：{msg}");
            return Array.Empty<BatterySnapshot>();
        }
    }

    private async Task ApplySnapshotAsync(BatterySnapshot snapshot, CancellationToken cancellationToken)
    {
        // 系统可能为已断开的蓝牙设备返回旧电量，不能据此更新最后在线时间或历史。
        if (!snapshot.IsOnline)
        {
            _pending.TryRemove(snapshot.DeviceId, out _);
            _charging.TryRemove(snapshot.DeviceId, out _);
            if (_devices.TryGetValue(snapshot.DeviceId, out var known) && snapshot.TimestampUtc >= known.LastSeenUtc)
                known.IsOnline = false;
            return;
        }

        if (_devices.TryGetValue(snapshot.DeviceId, out var current) && current.LastSeenUtc > snapshot.TimestampUtc)
            return;

        var id = snapshot.DeviceId;
        if (current is { IsOnline: true } && snapshot.TimestampUtc - current.LastSeenUtc < TimeSpan.FromMinutes(5))
        {
            // 变化同时出现时并行确认，缓存的同一帧不算第二次采样。
            var hold = false;
            if (current.PrimaryPercentage is int old && snapshot.PrimaryPercentage is int next &&
                (Math.Abs(old - next) > 30 || (old > 0 && next == 0)))
            {
                hold = !_pending.TryGetValue(id, out var previous) || previous.PrimaryPercentage != next ||
                    previous.TimestampUtc >= snapshot.TimestampUtc ||
                    snapshot.TimestampUtc - previous.TimestampUtc > TimeSpan.FromMinutes(5);
                _pending[id] = snapshot;
            }
            else _pending.TryRemove(id, out _);

            if (current.IsCharging != snapshot.IsAnyCharging &&
                !snapshot.Components.Any(c => c.ChargingState == ChargingState.Full))
            {
                hold |= !_charging.TryGetValue(id, out var candidate) ||
                    candidate.IsAnyCharging != snapshot.IsAnyCharging || candidate.TimestampUtc >= snapshot.TimestampUtc;
                _charging[id] = snapshot;
            }
            else _charging.TryRemove(id, out _);
            if (hold) return;
        }
        _pending.TryRemove(id, out _);
        _charging.TryRemove(id, out _);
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

        // 实时状态留在内存，读数变化立即落盘，稳定时每五分钟持久化一次在线时间。
        if (!_persisted.TryGetValue(entity.DeviceId, out var saved) ||
            snapshot.TimestampUtc - saved.TimestampUtc >= TimeSpan.FromMinutes(5) ||
            saved.RawName != snapshot.RawName || saved.Transport != snapshot.Transport ||
            saved.VendorName != snapshot.VendorName || saved.Category != snapshot.Category ||
            saved.ProviderId != snapshot.ProviderId || !saved.Components.SequenceEqual(snapshot.Components))
        {
            await _storage.UpsertDeviceStateAsync(entity, cancellationToken).ConfigureAwait(false);
            _persisted[entity.DeviceId] = snapshot;
        }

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
                await _storage.AppendHistoryPointAsync(entity.DeviceId, primaryPct.Value, chargingState, snapshot.TimestampUtc, cancellationToken);
                _lastHistoryRecorded[entity.DeviceId] = (primaryPct.Value, chargingState, snapshot.TimestampUtc);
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
        catch (Exception ex)
        {
            _extensionManager.AppendLog("engine", "ERROR", $"首次刷新失败：{ex.Message}");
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

        // 在途采集仍会释放信号量，交由 GC 随引擎回收。
    }
}
