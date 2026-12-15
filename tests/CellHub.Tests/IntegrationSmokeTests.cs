using CellHub.Core.Abstractions;
using CellHub.Extensions.Engine;
using CellHub.Infrastructure.Hardware;
using CellHub.Infrastructure.Providers;
using CellHub.Infrastructure.Services;
using CellHub.Infrastructure.Storage;
using Xunit;
using Xunit.Abstractions;

namespace CellHub.Tests;

public sealed class IntegrationSmokeTests
{
    private readonly ITestOutputHelper _output;

    public IntegrationSmokeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task ExtensionManager_SeedsSchemaAndBuiltInRules_AndLoadsCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cellhub_ext_{Guid.NewGuid():N}");
        try
        {
            var paths = new AppPaths(tempDir);
            var storage = new SqliteStorageService(paths);
            await storage.InitializeAsync();

            var hid = new HidTransport();
            using var bt = new WindowsBluetoothService();
            var builtIns = new IDeviceBatteryProvider[]
            {
                new StandardBluetoothProvider(bt),
                new XInputControllerProvider(hid),
                new LogitechHidppProvider(hid),
                new RazerBarracudaXProvider(),
                new AirPodsBleProvider(bt)
            };

            var seedRules = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "CellHub.App", "Assets", "BuiltInRules"));
            var seedPlugins = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "CellHub.App", "Assets", "BuiltInPlugins"));

            using var mgr = new ExtensionManager(paths.RulesDirectory, paths.PluginsDirectory, builtIns, hid, bt, storage, seedRules, seedPlugins);
            await mgr.InitializeAsync();

            Assert.True(File.Exists(Path.Combine(paths.RulesDirectory, "rule.schema.json")));
            Assert.True(File.Exists(Path.Combine(paths.RulesDirectory, "sony_dualsense_usb.json")));
            Assert.True(File.Exists(Path.Combine(paths.RulesDirectory, "sony_dualshock4_usb.json")));
            Assert.True(File.Exists(Path.Combine(paths.RulesDirectory, "flydigi_v2_wireless.json")));
            Assert.True(File.Exists(Path.Combine(paths.RulesDirectory, "wob_rainy75_v2.json")));
            Assert.True(File.Exists(Path.Combine(paths.RulesDirectory, "weikav_nut75.json")));
            Assert.True(File.Exists(Path.Combine(paths.RulesDirectory, "asus_rog_omni_mouse.json")));
            Assert.True(File.Exists(Path.Combine(paths.PluginsDirectory, "custom_hid_template.sample.js")));

            // 5 个内置驱动 + 6 个内置 JSON 规则全部合法加载且无错误
            Assert.Equal(11, mgr.Extensions.Count);
            Assert.All(mgr.Extensions, ext => Assert.False(ext.HasError));
            Assert.Equal(11, mgr.ActiveProviders.Count);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task HidScan_ParallelLookupsShareDescriptorsOnlyWithinOneRound()
    {
        var hid = new HidTransport();
        var vendors = new[] { 0x046D, 0x054C, 0x054C, 0x37D7, 0x36B0, 0x0C45, 0x0B05 };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var vendor in vendors) hid.EnumerateDevices(vendor);
        clock.Restart();
        for (var i = 0; i < 10; i++)
            foreach (var vendor in vendors) hid.EnumerateDevices(vendor);
        var baseline = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        for (var i = 0; i < 10; i++)
        {
            using var scope = HidTransport.BeginScan();
            foreach (var vendor in vendors) hid.EnumerateDevices(vendor);
        }
        _output.WriteLine($"预热后 10 轮，每轮 7 次按厂商查询。独立枚举 {baseline:F1} ms，共享枚举 {clock.Elapsed.TotalMilliseconds:F1} ms");

        using var round = HidTransport.BeginScan();
        var first = hid.EnumerateDevices();
        var second = await Task.Run(() => hid.EnumerateDevices());
        Assert.Equal(first.Count, second.Count);
        for (var i = 0; i < first.Count; i++) Assert.Same(first[i], second[i]);
        using var next = HidTransport.BeginScan();
        var newer = hid.EnumerateDevices();
        foreach (var item in newer)
            Assert.DoesNotContain(first, old => ReferenceEquals(old, item));
        _output.WriteLine($"本轮共享接口数 {first.Count}");
    }

    [Fact]
    public async Task HardwareProbe_LiveLocalScan_CompletesWithoutException()
    {
        var hid = new HidTransport();
        using var bt = new WindowsBluetoothService();
        var probe = new DeviceProbeService(hid, bt);

        var hidDevices = probe.ScanHidDevices();
        var btDevices = await probe.ScanBluetoothDevicesAsync();

        // 不向测试日志输出外设名称、地址或电量。
        Assert.NotNull(hidDevices);
        Assert.NotNull(btDevices);
    }
}
