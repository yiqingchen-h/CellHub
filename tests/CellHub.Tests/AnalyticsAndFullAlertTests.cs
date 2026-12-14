using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Extensions.Analytics;
using CellHub.Extensions.Engine;
using CellHub.Infrastructure.Storage;
using Xunit;

namespace CellHub.Tests;

public sealed class AnalyticsAndFullAlertTests
{
    [Fact]
    public void Analytics_EstimatesRemainingDischargeTime_IgnoringSleepGaps()
    {
        var now = DateTimeOffset.UtcNow;
        // 第一段活跃放电 2 小时掉 10% (5%/h)，接着 10 小时夜间休眠，接着活跃 2 小时掉 10% (5%/h)
        var history = new List<BatteryHistoryPoint>
        {
            new(1, "dev:m1", 100, ChargingState.Discharging, now.AddHours(-14)),
            new(2, "dev:m1", 90, ChargingState.Discharging, now.AddHours(-12)),
            new(3, "dev:m1", 90, ChargingState.Discharging, now.AddHours(-2)),
            new(4, "dev:m1", 80, ChargingState.Discharging, now)
        };

        var result = BatteryAnalyticsCalculator.Analyze(history, 80, isCurrentlyCharging: false, now);

        Assert.True(result.HasReliableEstimate);
        Assert.NotNull(result.AverageDrainRatePerHour);
        Assert.InRange(result.AverageDrainRatePerHour!.Value, 4.5, 5.5);
        Assert.NotNull(result.EstimatedRemaining);
        // 80% / (5%/h) = 16h
        Assert.InRange(result.EstimatedRemaining!.Value.TotalHours, 14.5, 17.5);
        Assert.NotNull(result.ShortEstimateText);
        Assert.Contains("小时", result.ShortEstimateText!);
    }

    [Fact]
    public void Analytics_EstimatesChargingTimeRemaining_AndCountsCycles()
    {
        var now = DateTimeOffset.UtcNow;
        // 30 分钟充入 30%（60%/h），当前 70%，距充满还需 30% -> 约 30 分钟
        var history = new List<BatteryHistoryPoint>
        {
            new(1, "dev:k1", 40, ChargingState.Charging, now.AddMinutes(-30)),
            new(2, "dev:k1", 55, ChargingState.Charging, now.AddMinutes(-15)),
            new(3, "dev:k1", 70, ChargingState.Charging, now)
        };

        var result = BatteryAnalyticsCalculator.Analyze(history, 70, isCurrentlyCharging: true, now);

        Assert.True(result.HasReliableEstimate);
        Assert.True(result.IsChargingEstimate);
        Assert.Equal(1, result.ChargeCycleCount);
        Assert.NotNull(result.EstimatedRemaining);
        Assert.InRange(result.EstimatedRemaining!.Value.TotalMinutes, 25, 35);
        Assert.Contains("充满", result.ShortEstimateText!);
    }

    [Fact]
    public void Analytics_InsufficientSamples_ReturnsLearningState()
    {
        var now = DateTimeOffset.UtcNow;
        var history = new List<BatteryHistoryPoint>
        {
            new(1, "dev:m2", 95, ChargingState.Discharging, now.AddMinutes(-5)),
            new(2, "dev:m2", 94, ChargingState.Discharging, now)
        };

        var result = BatteryAnalyticsCalculator.Analyze(history, 94, isCurrentlyCharging: false, now);

        Assert.False(result.HasReliableEstimate);
        Assert.Null(result.ShortEstimateText);
        Assert.Equal("续航学习中", result.EstimateDisplayText);
    }

    [Fact]
    public async Task FullBatteryAlert_PreventsFalseTriggersForAlwaysPlugged_AndFiresOnceOnRealCharge()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cellhub_full_{Guid.NewGuid():N}");
        try
        {
            var paths = new AppPaths(tempDir);
            var storage = new SqliteStorageService(paths);
            var notifier = new FullAlertRecorder();
            var mockProvider = new MutableProvider();
            var extMgr = new SingleProviderExtManager(paths.RulesDirectory, paths.PluginsDirectory, mockProvider);

            using var engine = new BatteryAggregatorEngine(storage, extMgr, notifier);
            await engine.InitializeAsync();

            // 场景 1：长期插着线的键盘开机就是 100% Charging -> 绝不误报
            mockProvider.Snapshots = new[] { MakeSnap("kb:wired", 100, ChargingState.Charging) };
            await engine.RefreshNowAsync();
            Assert.Empty(notifier.FullNotifiedIds);

            // 在 99% <-> 100% 抖动 -> 仍不误报
            mockProvider.Snapshots = new[] { MakeSnap("kb:wired", 99, ChargingState.Charging) };
            await engine.RefreshNowAsync();
            mockProvider.Snapshots = new[] { MakeSnap("kb:wired", 100, ChargingState.Charging) };
            await engine.RefreshNowAsync();
            Assert.Empty(notifier.FullNotifiedIds);

            // 场景 2：真实从 80% 充电 -> 100% -> 精准触发 1 次
            mockProvider.Snapshots = new[] { MakeSnap("mouse:1", 80, ChargingState.Charging) };
            await engine.RefreshNowAsync();
            mockProvider.Snapshots = new[] { MakeSnap("mouse:1", 100, ChargingState.Charging) };
            await engine.RefreshNowAsync();
            Assert.Single(notifier.FullNotifiedIds);

            // 再次读到 100% -> 不重复提醒
            await engine.RefreshNowAsync();
            Assert.Single(notifier.FullNotifiedIds);

            // 场景 3：单设备开启静音满电通知 -> 即使从 70% 充到 100% 也不提醒
            await engine.UpdateDevicePreferenceAsync(new DevicePreference
            {
                DeviceId = "mouse:muted",
                MuteFullBatteryNotification = true
            });
            mockProvider.Snapshots = new[] { MakeSnap("mouse:muted", 70, ChargingState.Charging) };
            await engine.RefreshNowAsync();
            mockProvider.Snapshots = new[] { MakeSnap("mouse:muted", 100, ChargingState.Charging) };
            await engine.RefreshNowAsync();
            Assert.Single(notifier.FullNotifiedIds);

            // 顺带验证多通道联合历史查询
            var now = DateTimeOffset.UtcNow;
            await storage.AppendHistoryPointAsync("ch:ble", 82, ChargingState.Discharging, now.AddMinutes(-20));
            await storage.AppendHistoryPointAsync("ch:24g", 80, ChargingState.Discharging, now.AddMinutes(-10));
            var mergedPts = await storage.QueryHistoryAsync(new[] { "ch:ble", "ch:24g" }, now.AddHours(-1));
            Assert.Equal(2, mergedPts.Count);
            Assert.Equal(82, mergedPts[0].Percentage);
            Assert.Equal(80, mergedPts[1].Percentage);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static BatterySnapshot MakeSnap(string id, int pct, ChargingState state) => new()
    {
        DeviceId = id,
        ProviderId = "mock",
        RawName = id,
        Category = DeviceCategory.Mouse,
        Transport = TransportType.UsbWired,
        IsOnline = true,
        Components = new[]
        {
            new BatteryComponent { Role = BatteryComponentRole.Main, Label = "主电池", Percentage = pct, ChargingState = state, IsAvailable = true }
        }
    };

    private sealed class MutableProvider : IDeviceBatteryProvider
    {
        public IReadOnlyList<BatterySnapshot> Snapshots { get; set; } = Array.Empty<BatterySnapshot>();
        public string Id => "mock";
        public string Name => "Mock";
        public string Description => "Mock";
        public string Version => "1.0.0";
        public string Author => "Test";
        public ExtensionKind Kind => ExtensionKind.BuiltIn;
        public event EventHandler<BatterySnapshot>? SnapshotPushed { add { } remove { } }
        public Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken) => Task.FromResult(Snapshots);
        public void Dispose() { }
    }

    private sealed class SingleProviderExtManager : IExtensionManager
    {
        public string RulesDirectory { get; }
        public string PluginsDirectory { get; }
        public IReadOnlyList<IDeviceBatteryProvider> ActiveProviders { get; }
        public IReadOnlyList<ExtensionInfo> Extensions => Array.Empty<ExtensionInfo>();
        public IReadOnlyList<ExtensionLogEntry> RecentLogs => Array.Empty<ExtensionLogEntry>();
        public event EventHandler? ExtensionsChanged { add { } remove { } }
        public SingleProviderExtManager(string r, string p, IDeviceBatteryProvider provider) { RulesDirectory = r; PluginsDirectory = p; ActiveProviders = new[] { provider }; }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReloadAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetExtensionEnabledAsync(string extensionId, bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void AppendLog(string sourceId, string level, string message) { }
        public void ReportRunResult(string extensionId, int matchedDevices, string? error) { }
        public void Dispose() { }
    }

    private sealed class FullAlertRecorder : INotificationService
    {
        public List<string> FullNotifiedIds { get; } = new();
        public void NotifyLowBattery(DeviceEntity device, int percentage, int threshold) { }
        public void NotifyFullBattery(DeviceEntity device) => FullNotifiedIds.Add(device.DeviceId);
        public void NotifyInfo(string title, string message) { }
    }
}
