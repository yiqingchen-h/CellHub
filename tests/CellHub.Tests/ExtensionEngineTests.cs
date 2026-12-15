using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Core.Rules;
using CellHub.Extensions.Rules;
using CellHub.Extensions.Scripting;
using Xunit;

namespace CellHub.Tests;

public sealed class ExtensionEngineTests
{
    [Fact]
    public void HidRuleParser_DualSense_ParsesBitmaskScaleAndCharging()
    {
        var rule = new HidRuleDefinition
        {
            Id = "rule.sony.dualsense.test",
            Name = "DualSense",
            Match = new HidMatchCriteria { Vid = "0x054C", Pids = new List<string> { "0x0CE6" } },
            Protocol = new HidProtocolSpec { Mode = "InputReadOnly" },
            Components = new List<HidComponentParserSpec>
            {
                new()
                {
                    Role = BatteryComponentRole.Main,
                    Label = "手柄电池",
                    BatteryByteIndex = 53,
                    BatteryBitMask = "0x0F",
                    ScaleMax = 10,
                    ChargingByteIndex = 53,
                    ChargingBitMask = "0xF0",
                    ChargingBitShift = 4,
                    ChargingEquals = "0x01",
                    FullEquals = "0x02"
                }
            }
        };

        Assert.Empty(HidRuleValidator.Validate(rule));

        var packet = new byte[64];
        packet[0] = 0x01;
        packet[53] = 0x17; // 高4位=1(充电中), 低4位=7(70%)

        var components = HidRuleParser.ParseComponents(rule, packet);
        Assert.Single(components);
        Assert.Equal(70, components[0].Percentage);
        Assert.Equal(ChargingState.Charging, components[0].ChargingState);
    }

    [Fact]
    public void HidRuleParser_FlydigiApex5_ParsesSamplePacket()
    {
        var rule = new HidRuleDefinition
        {
            Id = "rule.flydigi.v2.wireless",
            Name = "飞智八爪鱼 5",
            Match = new HidMatchCriteria { Vid = "0x37D7", Pids = new List<string> { "0x2501" } },
            Protocol = new HidProtocolSpec { Mode = "OutputRead", RequestHex = "03 5A A5 01 02 00 00 00" },
            Components = new List<HidComponentParserSpec>
            {
                new()
                {
                    Role = BatteryComponentRole.Main,
                    Label = "手柄电池",
                    BatteryByteIndex = 12,
                    BatteryBitMask = "0x0F",
                    ScaleMax = 5,
                    ChargingByteIndex = 12,
                    ChargingBitMask = "0xF0",
                    ChargingBitShift = 4,
                    ChargingEquals = "0x01",
                    FullEquals = "0x02"
                }
            }
        };

        var samplePacket = HexParser.ParseHexBytes("04 5A A5 01 00 00 00 00 00 00 00 00 05");
        var comps = HidRuleParser.ParseComponents(rule, samplePacket);

        Assert.Single(comps);
        Assert.Equal(100, comps[0].Percentage);
        Assert.Equal(ChargingState.Discharging, comps[0].ChargingState);
    }

    [Fact]
    public void HidRuleParser_WobRainy75V2_ParsesPassiveBbPacket()
    {
        var rule = new HidRuleDefinition
        {
            Id = "rule.wob.rainy75v2",
            Name = "WOB 雨75 V2",
            Match = new HidMatchCriteria { Vid = "0x36B0", Pids = new List<string> { "0x3071", "0x3075" } },
            Protocol = new HidProtocolSpec { Mode = "InputReadOnly", ExpectedResponsePrefixHex = "00 BE BB", TimeoutMs = 6500 },
            Components = new List<HidComponentParserSpec>
            {
                new()
                {
                    Role = BatteryComponentRole.Main,
                    Label = "键盘电池",
                    BatteryByteIndex = 4,
                    BatteryBitMask = "0xFF",
                    ScaleMax = 100,
                    ChargingByteIndex = 5,
                    ChargingBitMask = "0xFF",
                    ChargingEquals = "0x01",
                    FullEquals = "0x02"
                }
            }
        };

        var samplePacket = HexParser.ParseHexBytes("00 BE BB 06 64 01");
        var comps = HidRuleParser.ParseComponents(rule, samplePacket);

        Assert.Single(comps);
        Assert.Equal(100, comps[0].Percentage);
        Assert.Equal(ChargingState.Charging, comps[0].ChargingState);
    }

    [Fact]
    public void HidRuleParser_WeikavNut75_ParsesSampleStatusPacket()
    {
        var rule = new HidRuleDefinition
        {
            Id = "rule.weikav.nut75",
            Name = "唯咖 NUT75",
            Match = new HidMatchCriteria { Vid = "0x0C45", Pids = new List<string> { "0xFEF9" } },
            Protocol = new HidProtocolSpec { Mode = "OutputRead", RequestHex = "00 AA 10 30 00 00 00 01", ExpectedResponsePrefixHex = "00 55 10 30" },
            Components = new List<HidComponentParserSpec>
            {
                new()
                {
                    Role = BatteryComponentRole.Main,
                    Label = "键盘电池",
                    BatteryByteIndex = 26,
                    BatteryBitMask = "0xFF",
                    ScaleMax = 100
                }
            }
        };

        var samplePacket = HexParser.ParseHexBytes("00 55 10 30 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 5A");
        var comps = HidRuleParser.ParseComponents(rule, samplePacket);

        Assert.Single(comps);
        Assert.Equal(90, comps[0].Percentage);
    }

    [Fact]
    public void HidRuleParser_AsusRogOmniMouse_ParsesSamplePacket()
    {
        var rule = new HidRuleDefinition
        {
            Id = "rule.asus.rog.omni.mouse",
            Name = "ROG OMNI 2.4G",
            Match = new HidMatchCriteria { Vid = "0x0B05", Pids = new List<string> { "0x1ACE" } },
            Protocol = new HidProtocolSpec { Mode = "OutputRead", RequestHex = "03 12 07", ExpectedResponsePrefixHex = "03 12 07 00" },
            Components = new List<HidComponentParserSpec>
            {
                new()
                {
                    Role = BatteryComponentRole.Main,
                    Label = "鼠标电池",
                    BatteryByteIndex = 5,
                    BatteryBitMask = "0xFF",
                    ScaleMax = 100,
                    ChargingByteIndex = 4,
                    ChargingBitMask = "0xFF",
                    ChargingEquals = "0x01",
                    FullEquals = "0x02"
                }
            }
        };

        var samplePacket = HexParser.ParseHexBytes("03 12 07 00 00 40");
        var comps = HidRuleParser.ParseComponents(rule, samplePacket);

        Assert.Single(comps);
        Assert.Equal(64, comps[0].Percentage);
        Assert.Equal(ChargingState.Discharging, comps[0].ChargingState);
    }

    [Fact]
    public void Bluetooth_ContainerIdentityPrecedesNameForRotatingAddresses()
    {
        var devices = new Dictionary<string, BluetoothDeviceDescriptor>
        {
            ["01"] = new() { Id = "01", Name = "同款", ContainerId = "A" }
        };
        Assert.Null(CellHub.Infrastructure.Hardware.WindowsBluetoothService.FindBluetoothChannel(devices, "02", "B", "同款"));
        devices["02"] = new() { Id = "02", Name = "同款", ContainerId = "B" };
        Assert.Equal("02", CellHub.Infrastructure.Hardware.WindowsBluetoothService.FindBluetoothChannel(devices, "03", "B", "同款"));
        Assert.Null(CellHub.Infrastructure.Hardware.WindowsBluetoothService.FindBluetoothChannel(devices, "03", null, "同款"));
    }

    [Fact]
    public void DeviceGroupingHelper_AutoAndManualMergesTriModeChannels()
    {
        var kb24g = new DeviceEntity
        {
            DeviceId = "rule:rainy75:24g",
            ProviderId = "rule.wob.rainy75v2",
            RawName = "Rainy75 V2 - 2.4G",
            DetectedCategory = DeviceCategory.Keyboard,
            Transport = TransportType.UsbReceiver24G,
            IsOnline = true,
            Components = new[] { new BatteryComponent { Percentage = 95, IsAvailable = true } }
        };

        var kbBle = new DeviceEntity
        {
            DeviceId = "bt:name:rainy75 v2",
            ProviderId = "builtin.bluetooth.standard",
            RawName = "Rainy75 V2 BT1",
            DetectedCategory = DeviceCategory.Keyboard,
            Transport = TransportType.BluetoothBle,
            IsOnline = false,
            Components = new[] { new BatteryComponent { Percentage = 80, IsAvailable = true } }
        };

        var rog24g = new DeviceEntity
        {
            DeviceId = "rule:rog:omni",
            ProviderId = "rule.asus.rog.omni.mouse",
            RawName = "ROG OMNI RECEIVER",
            DetectedCategory = DeviceCategory.Mouse,
            Transport = TransportType.UsbReceiver24G,
            IsOnline = true,
            Components = new[] { new BatteryComponent { Percentage = 64, IsAvailable = true } },
            Preference = new DevicePreference { DeviceId = "rule:rog:omni", DeviceGroupId = "ROG HARPE ACE MINI" }
        };

        var rogBle = new DeviceEntity
        {
            DeviceId = "bt:name:rog harpe ace mini",
            ProviderId = "builtin.bluetooth.standard",
            RawName = "ROG HARPE ACE MINI",
            DetectedCategory = DeviceCategory.Mouse,
            Transport = TransportType.BluetoothBle,
            IsOnline = false,
            Components = new[] { new BatteryComponent { Percentage = 66, IsAvailable = true } },
            Preference = new DevicePreference { DeviceId = "bt:name:rog harpe ace mini", DeviceGroupId = "ROG HARPE ACE MINI" }
        };

        var merged = DeviceGroupingHelper.MergeDevices(new[] { kb24g, kbBle, rog24g, rogBle });

        Assert.Equal(2, merged.Count);

        var kbGroup = merged.Single(g => g.Primary.DetectedCategory == DeviceCategory.Keyboard);
        Assert.Equal(2, kbGroup.ChannelCount);
        Assert.Equal(95, kbGroup.Primary.PrimaryPercentage);
        Assert.Equal(TransportType.UsbReceiver24G, kbGroup.Primary.Transport);
        kbBle.IsOnline = true;
        kbBle.LastSeenUtc = kb24g.LastSeenUtc.AddSeconds(2);
        var simultaneous = Assert.Single(DeviceGroupingHelper.MergeDevices(new[] { kb24g, kbBle }));
        Assert.Equal(2, simultaneous.ChannelCount);
        Assert.Same(kbBle, simultaneous.Primary);

        var rogGroup = merged.Single(g => g.Primary.DetectedCategory == DeviceCategory.Mouse);
        Assert.Equal(2, rogGroup.ChannelCount);
        Assert.Equal("ROG HARPE ACE MINI", rogGroup.DisplayName);
        Assert.Equal(64, rogGroup.Primary.PrimaryPercentage);
    }

    [Fact]
    public async Task JsPluginProvider_ExecutesWithHostHidBridge_ReturnsSnapshot()
    {
        var fakeHid = new FakeHidTransport(
            new[]
            {
                new HidDeviceDescriptor
                {
                    DevicePath = @"\\?\hid#vid_1234&pid_5678",
                    VendorId = 0x1234,
                    ProductId = 0x5678,
                    ProductName = "Mock 2.4G Mouse",
                    Manufacturer = "MockVendor",
                    UsagePage = 0xFF00,
                    Usage = 0x0001,
                    MaxInputReportLength = 16,
                    MaxOutputReportLength = 16,
                    CanOpenShared = true
                }
            },
            new byte[] { 0x08, 0x04, 0x00, 0x00, 84, 0x01 });

        var fakeBt = new FakeBluetoothTransport();
        var logs = new List<string>();

        const string js = """
            const manifest = {
                id: "plugin.test.mock_mouse",
                name: "Mock Mouse JS Plugin",
                version: "1.0.0",
                author: "Tester"
            };
            function poll(api) {
                const devs = api.hid.list(0x1234, 0x5678);
                api.log("found " + devs.length);
                const out = [];
                for (const d of devs) {
                    const r = api.hid.sendAndRead(d.path, "08 04 00 00", 300, "08 04");
                    if (r && r.length >= 6) {
                        out.push({
                            deviceId: "mock_" + d.pidHex,
                            name: d.productName,
                            category: "Mouse",
                            transport: "UsbReceiver24G",
                            components: [{ role: "Main", label: "主电池", percentage: r[4], charging: r[5] === 1 ? "Charging" : "Discharging" }]
                        });
                    }
                }
                return out;
            }
            """;

        var provider = JsPluginProvider.LoadFromSource("mock.js", js, fakeHid, fakeBt, (_, _, m) => logs.Add(m));
        var snapshots = await provider.PollAsync(CancellationToken.None);

        Assert.Single(snapshots);
        Assert.Equal("Mock 2.4G Mouse", snapshots[0].RawName);
        Assert.Equal(84, snapshots[0].PrimaryPercentage);
        Assert.True(snapshots[0].IsAnyCharging);
        Assert.Contains(logs, l => l.Contains("found 1"));
    }

    private sealed class FakeHidTransport : IHidTransport
    {
        private readonly IReadOnlyList<HidDeviceDescriptor> _devices;
        private readonly byte[] _response;

        public FakeHidTransport(IReadOnlyList<HidDeviceDescriptor> devices, byte[] response)
        {
            _devices = devices;
            _response = response;
        }

        public IReadOnlyList<HidDeviceDescriptor> EnumerateDevices(int? vendorId = null, int? productId = null) =>
            _devices.Where(d => (!vendorId.HasValue || d.VendorId == vendorId) && (!productId.HasValue || d.ProductId == productId)).ToList();

        public Task<byte[]?> SendOutputAndReadAsync(string devicePath, byte[] payload, int timeoutMs = 500, byte[]? expectedPrefix = null, int maxReadAttempts = 8, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(_response);

        public Task<byte[]?> ReadInputAsync(string devicePath, int timeoutMs = 500, byte[]? expectedPrefix = null, int maxReadAttempts = 8, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(_response);

        public Task<byte[]?> GetFeatureReportAsync(string devicePath, byte reportId, int reportLength, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(_response);

        public Task<byte[]?> SetAndGetFeatureReportAsync(string devicePath, byte[] setPayload, byte getReportId, int getReportLength, int delayMs = 40, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(_response);
    }

    private sealed class FakeBluetoothTransport : IBluetoothTransport
    {
        public event EventHandler<BleAdvertisementFrame>? AdvertisementReceived
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<BluetoothDeviceDescriptor>> EnumerateBluetoothDevicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<BluetoothDeviceDescriptor>>(Array.Empty<BluetoothDeviceDescriptor>());

        public Task<byte[]?> ReadBleCharacteristicAsync(ulong bluetoothAddress, Guid serviceUuid, Guid characteristicUuid, CancellationToken cancellationToken = default)
            => Task.FromResult<byte[]?>(null);

        public IReadOnlyList<BleAdvertisementFrame> GetRecentAdvertisements(ushort? companyId = null, int maxAgeSeconds = 120)
            => Array.Empty<BleAdvertisementFrame>();

        public void StartAdvertisementWatcher() { }
        public void StopAdvertisementWatcher() { }
        public void Dispose() { }
    }
}
