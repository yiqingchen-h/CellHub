using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Extensions.Engine;
using CellHub.Infrastructure.Storage;
using Xunit;
using CellHub.Infrastructure.Hardware;
using CellHub.App.Views;
using CellHub.App.ViewModels;

namespace CellHub.Tests;

public sealed class AggregatorAndStorageTests : IDisposable
{
    private readonly List<DirectoryInfo> _directories = new();
    private AppPaths NewPaths()
    {
        var dir = Directory.CreateTempSubdirectory("cellhub_regression_");
        _directories.Add(dir);
        return new AppPaths(dir.FullName);
    }

    public void Dispose()
    {
        foreach (var dir in _directories)
        {
            using var db = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={Path.Combine(dir.FullName, "cellhub.db")};Cache=Shared;Default Timeout=5");
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(db);
            try { dir.Delete(true); } catch (IOException) { }
        }
    }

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

    [Fact]
    public async Task StablePolls_ThrottleWrites_AndOfflineCacheNeverChangesHistory()
    {
        var dir = Directory.CreateTempSubdirectory("cellhub_io_");
        try
        {
            var paths = new AppPaths(dir.FullName);
            var storage = new SqliteStorageService(paths);
            await storage.InitializeAsync();
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={paths.DatabaseFilePath};Pooling=False");
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE writes(n INTEGER);
                INSERT INTO writes VALUES(0);
                CREATE TRIGGER inserted AFTER INSERT ON devices BEGIN UPDATE writes SET n=n+1; END;
                CREATE TRIGGER updated AFTER UPDATE ON devices BEGIN UPDATE writes SET n=n+1; END;
                """;
            cmd.ExecuteNonQuery();
            var provider = new DynamicMockProvider();
            using var engine = new BatteryAggregatorEngine(storage, new StubExtensionManager("", "", provider), new RecordingNotificationService());
            var sample = CreateSnapshot("mouse", "鼠标", 55, ChargingState.Discharging);
            for (var minute = 0; minute < 60; minute++)
            {
                provider.NextSnapshots = new[] { sample with { TimestampUtc = sample.TimestampUtc.AddMinutes(minute) } };
                await engine.RefreshNowAsync();
            }
            cmd.CommandText = "SELECT n FROM writes";
            Assert.Equal(12L, cmd.ExecuteScalar());
            var ids = new[] { sample.DeviceId };
            Assert.Equal(6, (await storage.QueryHistoryAsync(ids, DateTimeOffset.MinValue)).Count);
            provider.NextSnapshots = new[] { CreateSnapshot("mouse", "鼠标", 30, ChargingState.Unknown)
                with { IsOnline = false, TimestampUtc = sample.TimestampUtc.AddHours(1) } };
            await engine.RefreshNowAsync();
            var device = Assert.Single(engine.Devices);
            Assert.False(device.IsOnline);
            Assert.Equal(55, device.PrimaryPercentage);
            Assert.Equal(sample.TimestampUtc.AddMinutes(59), device.LastSeenUtc);
            Assert.Equal(6, (await storage.QueryHistoryAsync(ids, DateTimeOffset.MinValue)).Count);
            await engine.UpdateDevicePreferenceAsync(new DevicePreference { DeviceId = "mouse", CustomName = "主力" });
            await engine.ClearHistoryAsync("mouse");
            Assert.Empty(await storage.QueryHistoryAsync(ids, DateTimeOffset.MinValue));
            Assert.Equal("主力", Assert.Single(await storage.LoadAllDevicesAsync()).DisplayName);
            provider.NextSnapshots = new[] { sample with { TimestampUtc = sample.TimestampUtc.AddMinutes(61) } };
            await engine.RefreshNowAsync();
            Assert.Single(await storage.QueryHistoryAsync(ids, DateTimeOffset.MinValue));
        }
        finally
        {
            try { dir.Delete(true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SynchronousBlock_TimesOutWithoutStartingAnotherCopy()
    {
        var dir = Directory.CreateTempSubdirectory("cellhub_timeout_");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var provider = new DynamicMockProvider
        {
            BeforePoll = () =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(5));
                exited.TrySetResult();
            }
        };
        try
        {
            using var engine = new BatteryAggregatorEngine(new SqliteStorageService(new AppPaths(dir.FullName)),
                new StubExtensionManager("", "", provider), new RecordingNotificationService(),
                pollTimeout: TimeSpan.FromMilliseconds(400));
            var refresh = engine.RefreshNowAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            await engine.RefreshNowAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(engine.IsRefreshing);
            Assert.Equal(1, calls);
        }
        finally
        {
            release.Set();
            if (entered.Task.IsCompleted) await exited.Task.WaitAsync(TimeSpan.FromSeconds(2));
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task DeviceEvents_CoalesceAndIgnoreOtherDrivers()
    {
        var signal = new TaskCompletionSource<RefreshScope>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var monitor = new HardwareChangeMonitor((s, _) =>
        {
            Interlocked.Increment(ref calls);
            signal.TrySetResult(s);
            return Task.CompletedTask;
        }, e => signal.TrySetException(e));
        monitor.Signal(RefreshScope.Usb);
        monitor.Signal(RefreshScope.Bluetooth);
        monitor.Signal(RefreshScope.Usb);
        Assert.Equal(RefreshScope.Usb | RefreshScope.Bluetooth, await signal.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, calls);
        var paths = NewPaths();
        var storage = new SqliteStorageService(paths);
        await storage.InitializeAsync();
        var usb = new DynamicMockProvider { Id = "builtin.logitech.hidpp" };
        var bt = new DynamicMockProvider { Id = "builtin.bluetooth.standard" };
        var present = true;
        var reads = 0;
        usb.BeforePoll = () => reads++;
        using var engine = new BatteryAggregatorEngine(storage, new StubExtensionManager("", "", usb, bt),
            new RecordingNotificationService(), hardwarePresent: (_, _) => present);
        usb.NextSnapshots = new[] { CreateSnapshot("usb","鼠标",70,ChargingState.Unknown) with { ProviderId = usb.Id } };
        bt.NextSnapshots = new[] { CreateSnapshot("bt","鼠标",75,ChargingState.Unknown) with { ProviderId = bt.Id } };
        await engine.RefreshNowAsync();
        Assert.All(engine.Devices, d => Assert.True(d.IsOnline));
        present = false;
        bt.NextSnapshots = Array.Empty<BatterySnapshot>();
        await engine.RefreshScopeAsync(RefreshScope.Usb);
        Assert.Equal(1, reads);
        Assert.False(engine.Devices.Single(d => d.DeviceId == "usb").IsOnline);
        Assert.True(engine.Devices.Single(d => d.DeviceId == "bt").IsOnline);
        await engine.RefreshScopeAsync(RefreshScope.Bluetooth);
        Assert.All(engine.Devices, d => Assert.False(d.IsOnline));
    }

    [Fact]
    public async Task EventsDuringPoll_QueueOneCombinedRefresh()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<RefreshScope>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var monitor = new HardwareChangeMonitor(async (scope, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            else result.TrySetResult(scope);
        }, e => result.TrySetException(e));
        monitor.Signal(RefreshScope.Usb);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        monitor.Signal(RefreshScope.Bluetooth);
        monitor.Signal(RefreshScope.Usb);
        await Task.Delay(650);
        Assert.Equal(1, calls);
        release.TrySetResult();
        Assert.Equal(RefreshScope.Usb | RefreshScope.Bluetooth, await result.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Containers_PreserveLegacyAndAllowSplitAfterAddressRotation()
    {
        var storage = new SqliteStorageService(NewPaths());
        await storage.InitializeAsync();
        var provider = new DynamicMockProvider();
        using var engine = new BatteryAggregatorEngine(storage, new StubExtensionManager("", "", provider), new RecordingNotificationService());
        BatterySnapshot Mouse(string container, string address) => CreateSnapshot("same","鼠标ABC",80,ChargingState.Unknown) with
        {
            Metadata = new Dictionary<string,string> { ["ContainerId"] = container, ["BluetoothAddress"] = address }
        };
        provider.NextSnapshots = new[] { Mouse("old","00") with { IsOnline = false } };
        await engine.RefreshNowAsync();
        Assert.Empty(engine.Devices);
        provider.NextSnapshots = new[] { Mouse("A","01"), Mouse("B","02") };
        await engine.RefreshNowAsync();
        provider.NextSnapshots = new[] { Mouse("B","03"), Mouse("A","04") };
        await engine.RefreshNowAsync();
        Assert.Equal(2, engine.Devices.Count);
        Assert.Equal("A", engine.Devices.Single(d => d.DeviceId == "same").Metadata!["ContainerId"]);
        Assert.Single(DeviceGroupingHelper.MergeDevices(engine.Devices));
        await engine.UpdateDevicePreferenceAsync(new DevicePreference { DeviceId = "same", MergeMode = MergeMode.Independent });
        Assert.Equal(2, DeviceGroupingHelper.MergeDevices(await storage.LoadAllDevicesAsync()).Count);
    }

    [Fact]
    public async Task OutliersAndCharging_RequireFreshConfirmation()
    {
        var storage = new SqliteStorageService(NewPaths());
        await storage.InitializeAsync();
        var mock = new DynamicMockProvider();
        var notifications = new RecordingNotificationService();
        using var engine = new BatteryAggregatorEngine(storage, new StubExtensionManager("", "", mock), notifications);
        var reads = 0;
        mock.BeforePoll = () => reads++;
        async Task Sample(int percentage, ChargingState state = ChargingState.Discharging)
        {
            mock.NextSnapshots = new[] { CreateSnapshot("a","鼠标",percentage,state) };
            await engine.RefreshNowAsync();
        }
        await Sample(80);
        await Sample(0);
        Assert.Equal(3, reads);
        Assert.Equal(80, engine.Devices[0].PrimaryPercentage);
        Assert.Empty(notifications.Alerts);
        await Sample(79);
        await Sample(21);
        Assert.Equal(79, engine.Devices[0].PrimaryPercentage);
        await Sample(21);
        Assert.Equal(21, engine.Devices[0].PrimaryPercentage);
        await Sample(22, ChargingState.Charging);
        Assert.False(engine.Devices[0].IsCharging);
        await Sample(23, ChargingState.Charging);
        Assert.True(engine.Devices[0].IsCharging);
    }

    [Fact]
    public async Task Migration_BacksUpLegacyDataAndPreservesNamedGroup()
    {
        var paths = NewPaths();
        var storage = new SqliteStorageService(paths);
        await storage.InitializeAsync();
        await storage.SaveDevicePreferenceAsync(new DevicePreference { DeviceId = "legacy", DeviceGroupId = "主力", CustomName = "旧设备" });
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={paths.DatabaseFilePath};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "ALTER TABLE device_preferences DROP COLUMN merge_mode";
            cmd.ExecuteNonQuery();
        }
        await storage.InitializeAsync();
        await storage.InitializeAsync();
        var pref = (await storage.LoadAllPreferencesAsync())["legacy"];
        Assert.Equal(MergeMode.Named, pref.MergeMode);
        Assert.Equal("旧设备", pref.CustomName);
        Assert.Single(Directory.GetFiles(paths.DataDirectory, "*.bak"));
    }

    [Fact]
    public void Diagnostics_KeepOnly64Durations()
    {
        var stats = new DriverStats();
        stats.Record(1000, false);
        for (var i = 0; i < 64; i++) stats.Record(10, true);
        Assert.Equal(10, stats.AverageMs);
        Assert.Equal(0, stats.FailuresInRow);
        stats.Record(20, false);
        Assert.Equal(66, stats.Total);
        Assert.Equal(64, stats.Successes);
        Assert.Equal(1, stats.FailuresInRow);
        Assert.NotNull(stats.LastSuccess);
    }

    [Fact]
    public async Task ManagementWindow_RepeatOpenRestoresDraftAndCancelClearsIt()
    {
        var paths = NewPaths();
        var storage = new SqliteStorageService(paths);
        await storage.InitializeAsync();
        var mock = new DynamicMockProvider { NextSnapshots = new[] { CreateSnapshot("a","鼠标",75,ChargingState.Unknown) } };
        var extensions = new StubExtensionManager("", "", mock);
        using var engine = new BatteryAggregatorEngine(storage, extensions, new RecordingNotificationService());
        await engine.RefreshNowAsync();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                app.Resources = new System.Windows.ResourceDictionary { Source = new Uri("/CellHub;component/UiResources.xaml", UriKind.Relative) };
                var drafts = new DeviceDraftCache();
                var probe = new EmptyProbe();
                var windows = new List<WeakReference>();
                var models = new List<WeakReference>();
                void OpenAndClose(int i)
                {
                    var vm = new ManagementViewModel(engine, extensions, probe, storage, paths, drafts);
                    var window = new ManagementWindow(vm) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
                    windows.Add(new WeakReference(window));
                    models.Add(new WeakReference(vm));
                    window.Closed += (_, _) =>
                    {
                        vm.Release();
                        if (app.MainWindow == window) app.MainWindow = null;
                        window.DataContext = null;
                    };
                    window.Show();
                    window.UpdateLayout();
                    // 等待标题栏完成首次渲染再关闭窗口，模拟实际交互。
                    app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    if (i == 0)
                    {
                        vm.SelectedDevice = Assert.Single(vm.AllDevices);
                        vm.EditCustomName = "草稿";
                    }
                    else Assert.Equal("草稿", vm.EditCustomName);
                    vm.RefreshDeviceList();
                    Assert.Equal("草稿", vm.EditCustomName);
                    if (i == 9)
                    {
                        vm.CancelEditCommand.Execute(null);
                        foreach (var index in new[] { 1, 2, 3, 4, 0 })
                        {
                            vm.SelectedTabIndex = index;
                            window.UpdateLayout();
                        }
                    }
                    window.Close();
                }
                for (int i = 0; i < 10; i++) OpenAndClose(i);
                Assert.Empty(drafts.Items);
                Assert.Empty(app.Windows.Cast<System.Windows.Window>());
                // 仅在隔离测试进程检查是否有长期强引用，不作用于运行中的客户端。
                for (var pass = 0; pass < 4; pass++)
                {
                    app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
                Assert.DoesNotContain(models, w => w.IsAlive);
                Assert.DoesNotContain(windows, w => w.IsAlive);
                app.Shutdown();
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(40));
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

    // 窗口测试只验证布局和生命周期，禁止主动访问真实外设。
    private sealed class EmptyProbe : IDeviceProbeService
    {
        public IReadOnlyList<HidDeviceDescriptor> ScanHidDevices() => Array.Empty<HidDeviceDescriptor>();
        public Task<IReadOnlyList<BluetoothDeviceDescriptor>> ScanBluetoothDevicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<BluetoothDeviceDescriptor>>(Array.Empty<BluetoothDeviceDescriptor>());
        public Task<HidProbeResult> SendHidProbeAsync(HidProbeRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public string GenerateRuleDraftJson(HidDeviceDescriptor device, HidProbeRequest request, HidProbeResult? lastResult)
            => throw new NotSupportedException();
    }

    private sealed class DynamicMockProvider : IDeviceBatteryProvider
    {
        public IReadOnlyList<BatterySnapshot> NextSnapshots { get; set; } = Array.Empty<BatterySnapshot>();
        public string Id { get; init; } = "mock.provider";
        public string Name => "Mock";
        public string Description => "Mock";
        public string Version => "1.0.0";
        public string Author => "Test";
        public ExtensionKind Kind => ExtensionKind.BuiltIn;
        public event EventHandler<BatterySnapshot>? SnapshotPushed { add { } remove { } }
        public Action? BeforePoll { get; set; }
        public Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken)
        {
            BeforePoll?.Invoke();
            return Task.FromResult(NextSnapshots);
        }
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
