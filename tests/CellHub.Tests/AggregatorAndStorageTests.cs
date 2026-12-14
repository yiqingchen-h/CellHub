using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Extensions.Engine;
using CellHub.Infrastructure.Storage;
using Xunit;

namespace CellHub.Tests;

public sealed class AggregatorAndStorageTests
{
    [Fact]
    public async Task Aggregator_RemembersOfflineDevice_AndDeduplicatesLowBatteryAlerts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cellhub_test_{Guid.NewGuid():N}");
        try
        {
            var paths = new AppPaths(tempDir);
            var storage = new SqliteStorageService(paths);
            var notifier = new RecordingNotificationService();
            var dynamicProvider = new DynamicMockProvider();
            var extMgr = new StubExtensionManager(paths.RulesDirectory, paths.PluginsDirectory, dynamicProvider);

            using var engine = new BatteryAggregatorEngine(storage, extMgr, notifier);
            await engine.InitializeAsync();

            // 1) 设备上线且电量 15%（低于默认阈值 20%）-> 触发 1 次低电量通知
            dynamicProvider.NextSnapshots = new[]
            {
                CreateSnapshot("dev:mouse1", "Superlight 2", 15, ChargingState.Discharging)
            };
            await engine.RefreshNowAsync();

            Assert.Single(engine.Devices);
            Assert.True(engine.Devices[0].IsOnline);
            Assert.Equal(15, engine.Devices[0].PrimaryPercentage);
            Assert.Single(notifier.Alerts);

            // 2) 再次轮询仍为 14%（冷却期内）-> 不应重复轰炸通知
            dynamicProvider.NextSnapshots = new[]
            {
                CreateSnapshot("dev:mouse1", "Superlight 2", 14, ChargingState.Discharging)
            };
            await engine.RefreshNowAsync();
            Assert.Single(notifier.Alerts);

            // 3) 设备进入休眠/离线 -> 仍保留设备卡片及上次记忆电量 14%
            dynamicProvider.NextSnapshots = Array.Empty<BatterySnapshot>();
            await engine.RefreshNowAsync();
            Assert.Single(engine.Devices);
            Assert.False(engine.Devices[0].IsOnline);
            Assert.Equal(14, engine.Devices[0].PrimaryPercentage);

            // 4) 个性化改名与置顶持久化验证
            await engine.UpdateDevicePreferenceAsync(new DevicePreference
            {
                DeviceId = "dev:mouse1",
                CustomName = "主力游戏鼠标",
                IsPinned = true
            });

            var reloaded = await storage.LoadAllDevicesAsync();
            Assert.Single(reloaded);
            Assert.Equal("主力游戏鼠标", reloaded[0].DisplayName);
            Assert.True(reloaded[0].Preference.IsPinned);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static BatterySnapshot CreateSnapshot(string id, string name, int pct, ChargingState charging) => new()
    {
        DeviceId = id,
        ProviderId = "mock.provider",
        RawName = name,
        Category = DeviceCategory.Mouse,
        Transport = TransportType.UsbReceiver24G,
        IsOnline = true,
        Components = new[]
        {
            new BatteryComponent
            {
                Role = BatteryComponentRole.Main,
                Label = "主电池",
                Percentage = pct,
                ChargingState = charging,
                IsAvailable = true
            }
        }
    };

    private sealed class DynamicMockProvider : IDeviceBatteryProvider
    {
        public IReadOnlyList<BatterySnapshot> NextSnapshots { get; set; } = Array.Empty<BatterySnapshot>();
        public string Id => "mock.provider";
        public string Name => "Mock";
        public string Description => "Mock";
        public string Version => "1.0.0";
        public string Author => "Test";
        public ExtensionKind Kind => ExtensionKind.BuiltIn;
        public event EventHandler<BatterySnapshot>? SnapshotPushed { add { } remove { } }
        public Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken) => Task.FromResult(NextSnapshots);
        public void Dispose() { }
    }

    private sealed class StubExtensionManager : IExtensionManager
    {
        public string RulesDirectory { get; }
        public string PluginsDirectory { get; }
        public IReadOnlyList<IDeviceBatteryProvider> ActiveProviders { get; }
        public IReadOnlyList<ExtensionInfo> Extensions => Array.Empty<ExtensionInfo>();
        public IReadOnlyList<ExtensionLogEntry> RecentLogs => Array.Empty<ExtensionLogEntry>();
        public event EventHandler? ExtensionsChanged { add { } remove { } }

        public StubExtensionManager(string rulesDir, string pluginsDir, params IDeviceBatteryProvider[] providers)
        {
            RulesDirectory = rulesDir;
            PluginsDirectory = pluginsDir;
            ActiveProviders = providers;
        }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReloadAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetExtensionEnabledAsync(string extensionId, bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void AppendLog(string sourceId, string level, string message) { }
        public void ReportRunResult(string extensionId, int matchedDevices, string? error) { }
        public void Dispose() { }
    }

    private sealed class RecordingNotificationService : INotificationService
    {
        public List<(string DeviceId, int Pct)> Alerts { get; } = new();
        public List<string> FullAlerts { get; } = new();
        public void NotifyLowBattery(DeviceEntity device, int percentage, int threshold) => Alerts.Add((device.DeviceId, percentage));
        public void NotifyFullBattery(DeviceEntity device) => FullAlerts.Add(device.DeviceId);
        public void NotifyInfo(string title, string message) { }
    }
}
