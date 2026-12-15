using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace CellHub.Infrastructure.Hardware;

/// <summary>
/// Windows 原生蓝牙统一通道：
/// 1. SetupAPI PnP 属性读取 DEVPKEY_Bluetooth_Battery（覆盖经典蓝牙 HFP 耳机与系统已识别蓝牙外设）
/// 2. WinRT BLE GATT Battery Service (0x180F / 0x2A19) 精准读取
/// 3. WinRT BLE 被动广播监听（BluetoothLEAdvertisementWatcher，供 AirPods 与外部插件使用）
/// </summary>
public sealed class WindowsBluetoothService : IBluetoothTransport
{
    private static readonly Guid BatteryServiceUuid = GattServiceUuids.Battery;
    private static readonly Guid BatteryLevelCharUuid = GattCharacteristicUuids.BatteryLevel;

    private readonly ConcurrentDictionary<string, BleAdvertisementFrame> _recentAdverts = new();
    private BluetoothLEAdvertisementWatcher? _watcher;
    private bool _disposed;

    public event EventHandler<BleAdvertisementFrame>? AdvertisementReceived;

    public void StartAdvertisementWatcher()
    {
        if (_disposed || _watcher is not null)
        {
            return;
        }

        try
        {
            var watcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Passive
            };
            watcher.Received += OnAdvertisementReceived;
            watcher.Start();
            _watcher = watcher;
        }
        catch
        {
            // 若主机无蓝牙适配器或蓝牙已关闭，保持静默降级
        }
    }

    public void StopAdvertisementWatcher()
    {
        var watcher = Interlocked.Exchange(ref _watcher, null);
        if (watcher is null)
        {
            return;
        }

        try
        {
            watcher.Received -= OnAdvertisementReceived;
            watcher.Stop();
        }
        catch
        {
            // 忽略停止时的适配器异常
        }
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        try
        {
            var manufacturers = args.Advertisement.ManufacturerData;
            if (manufacturers is null || manufacturers.Count == 0)
            {
                return;
            }

            var localName = args.Advertisement.LocalName ?? string.Empty;
            var now = DateTimeOffset.UtcNow;

            foreach (var mfg in manufacturers)
            {
                var data = ReadBufferBytes(mfg.Data);
                var frame = new BleAdvertisementFrame(
                    args.BluetoothAddress,
                    args.RawSignalStrengthInDBm,
                    mfg.CompanyId,
                    data,
                    localName,
                    now);

                var key = $"{args.BluetoothAddress:X12}:{mfg.CompanyId:X4}";
                _recentAdverts[key] = frame;
                AdvertisementReceived?.Invoke(this, frame);
            }

            // 定期清理过期广播帧避免内存增长
            if (_recentAdverts.Count > 256)
            {
                var cutoff = now.AddMinutes(-5);
                foreach (var kv in _recentAdverts)
                {
                    if (kv.Value.TimestampUtc < cutoff)
                    {
                        _recentAdverts.TryRemove(kv.Key, out _);
                    }
                }
            }
        }
        catch
        {
            // 忽略单帧解析异常
        }
    }

    public IReadOnlyList<BleAdvertisementFrame> GetRecentAdvertisements(ushort? companyId = null, int maxAgeSeconds = 120)
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-Math.Max(5, maxAgeSeconds));
        return _recentAdverts.Values
            .Where(f => f.TimestampUtc >= cutoff && (!companyId.HasValue || f.CompanyId == companyId.Value))
            .OrderByDescending(f => f.TimestampUtc)
            .ToList();
    }

    // 容器不同的同名设备必须保留至物理通道层；缺少标识时仅合并唯一候选。
    internal static string? FindBluetoothChannel(IReadOnlyDictionary<string, BluetoothDeviceDescriptor> devices,
        string address, string? container, string? name)
    {
        if (devices.ContainsKey(address)) return address;
        if (container is not null)
        {
            var exact = devices.FirstOrDefault(pair => pair.Value.ContainerId == container).Key;
            if (exact is not null) return exact;
        }
        if (string.IsNullOrWhiteSpace(name)) return null;
        var matches = devices.Where(pair =>
            (container is null || pair.Value.ContainerId is null) &&
            string.Equals(pair.Value.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return matches.Count == 1 ? matches[0].Key : null;
    }

    public async Task<IReadOnlyList<BluetoothDeviceDescriptor>> EnumerateBluetoothDevicesAsync(CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, BluetoothDeviceDescriptor>(StringComparer.OrdinalIgnoreCase);

        // 1) 先查 Windows PnP 蓝牙设备电量属性（系统缓存，零唤醒、支持经典蓝牙 HFP 与部分 BLE）
        foreach (var pnpDevice in ReadPnpBluetoothBatteryDevices())
        {
            var key = !string.IsNullOrWhiteSpace(pnpDevice.Address) ? pnpDevice.Address : pnpDevice.Id;
            merged[key] = pnpDevice;
        }

        // 1.5) 用 WinRT 经典蓝牙 BluetoothDevice 查询真实连接状态与干净名称
        // （HFP 子节点的 DEVPKEY_Device_IsConnected 在非通话期间常误报 false，需以父设备 ConnectionStatus 为准）
        try
        {
            var classicSelector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var classicInfos = await DeviceInformation.FindAllAsync(classicSelector, new[] { DeviceContainer.Property }).AsTask(cancellationToken);
            foreach (var info in classicInfos)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var classic = await BluetoothDevice.FromIdAsync(info.Id).AsTask(cancellationToken);
                    if (classic is null) continue;

                    var addr = FormatBluetoothAddress(classic.BluetoothAddress);
                    var isConnected = classic.ConnectionStatus == BluetoothConnectionStatus.Connected;
                    var cleanName = string.IsNullOrWhiteSpace(classic.Name) ? info.Name : classic.Name;

                    if (merged.TryGetValue(addr, out var existing))
                    {
                        merged[addr] = existing with
                        {
                            ContainerId = DeviceContainer.FromInfo(info) ?? existing.ContainerId,
                            Name = string.IsNullOrWhiteSpace(cleanName) ? existing.Name : CleanBluetoothDeviceName(cleanName),
                            IsConnected = isConnected
                        };
                    }
                }
                catch
                {
                    // 单个经典蓝牙查询异常时跳过
                }
            }
        }
        catch
        {
            // 蓝牙适配器未开启时忽略
        }

        // 2) 再查已配对且已连接的 BLE 设备标准 GATT Battery Service (0x180F)
        try
        {
            var selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
            var infos = await DeviceInformation.FindAllAsync(selector, new[] { DeviceContainer.Property }).AsTask(cancellationToken);

            foreach (var info in infos)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var ble = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask(cancellationToken);
                    if (ble is null)
                    {
                        continue;
                    }

                    var addr = FormatBluetoothAddress(ble.BluetoothAddress);
                    var isConnected = ble.ConnectionStatus == BluetoothConnectionStatus.Connected;
                    int? battery = null;

                    if (isConnected)
                    {
                        battery = await TryReadBleBatteryLevelAsync(ble, cancellationToken);
                    }

                    var resolvedName = string.IsNullOrWhiteSpace(ble.Name) ? info.Name : ble.Name;
                    var container = DeviceContainer.FromInfo(info);
                    var existingKey = FindBluetoothChannel(merged, addr, container, resolvedName);

                    if (!string.IsNullOrWhiteSpace(existingKey) && merged.TryGetValue(existingKey, out var existing))
                    {
                        // BLE 隐私随机地址变更时，优先合并到同一设备并采用实时 BLE GATT 读数
                        merged[existingKey] = existing with
                        {
                            ContainerId = container ?? existing.ContainerId,
                            Name = string.IsNullOrWhiteSpace(resolvedName) ? existing.Name : resolvedName,
                            Address = isConnected ? addr : existing.Address,
                            IsConnected = isConnected || existing.IsConnected,
                            BatteryPercentage = battery ?? existing.BatteryPercentage,
                            Channel = battery.HasValue ? "BLE GATT 0x180F" : existing.Channel
                        };
                    }
                    else if (isConnected || battery.HasValue)
                    {
                        merged[addr] = new BluetoothDeviceDescriptor
                        {
                            Id = $"ble:{addr}",
                            ContainerId = container,
                            Name = string.IsNullOrWhiteSpace(ble.Name) ? info.Name : ble.Name,
                            Address = addr,
                            Channel = "BLE GATT 0x180F",
                            IsConnected = isConnected,
                            BatteryPercentage = battery
                        };
                    }
                }
                catch
                {
                    // 单个蓝牙设备不可达时跳过
                }
            }
        }
        catch
        {
            // 蓝牙未开启或系统不支持 WinRT BLE 时忽略
        }

        // 对开启 BLE 随机隐私地址导致同一设备出现多条记录的情况，按设备名合并（优先在线与 BLE GATT 实时读数）
        return merged.Values
            .GroupBy(d => d.ContainerId ?? d.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g
                .OrderByDescending(d => d.IsConnected)
                .ThenByDescending(d => d.Channel.Contains("BLE GATT", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(d => d.BatteryPercentage.HasValue)
                .First())
            .ToList();
    }

    public async Task<byte[]?> ReadBleCharacteristicAsync(
        ulong bluetoothAddress,
        Guid serviceUuid,
        Guid characteristicUuid,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var ble = await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress).AsTask(cancellationToken);
            if (ble is null || ble.ConnectionStatus != BluetoothConnectionStatus.Connected)
            {
                return null;
            }

            var servicesResult = await ble.GetGattServicesForUuidAsync(serviceUuid, BluetoothCacheMode.Cached).AsTask(cancellationToken);
            if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
            {
                return null;
            }

            using var service = servicesResult.Services[0];
            var charsResult = await service.GetCharacteristicsForUuidAsync(characteristicUuid, BluetoothCacheMode.Cached).AsTask(cancellationToken);
            if (charsResult.Status != GattCommunicationStatus.Success || charsResult.Characteristics.Count == 0)
            {
                return null;
            }

            var readResult = await charsResult.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
            if (readResult.Status != GattCommunicationStatus.Success)
            {
                return null;
            }

            return ReadBufferBytes(readResult.Value);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<int?> TryReadBleBatteryLevelAsync(BluetoothLEDevice ble, CancellationToken cancellationToken)
    {
        try
        {
            var servicesResult = await ble.GetGattServicesForUuidAsync(BatteryServiceUuid, BluetoothCacheMode.Cached).AsTask(cancellationToken);
            if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
            {
                return null;
            }

            using var service = servicesResult.Services[0];
            var charsResult = await service.GetCharacteristicsForUuidAsync(BatteryLevelCharUuid, BluetoothCacheMode.Cached).AsTask(cancellationToken);
            if (charsResult.Status != GattCommunicationStatus.Success || charsResult.Characteristics.Count == 0)
            {
                return null;
            }

            var readResult = await charsResult.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
            if (readResult.Status != GattCommunicationStatus.Success)
            {
                return null;
            }

            var bytes = ReadBufferBytes(readResult.Value);
            return bytes.Length > 0 && bytes[0] <= 100 ? bytes[0] : null;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] ReadBufferBytes(IBuffer buffer)
    {
        if (buffer.Length == 0)
        {
            return Array.Empty<byte>();
        }

        var data = new byte[buffer.Length];
        using var reader = DataReader.FromBuffer(buffer);
        reader.ReadBytes(data);
        return data;
    }

    public static string FormatBluetoothAddress(ulong address)
    {
        var hex = address.ToString("X12");
        return $"{hex[0..2]}:{hex[2..4]}:{hex[4..6]}:{hex[6..8]}:{hex[8..10]}:{hex[10..12]}";
    }

    #region Windows SetupAPI 读取 PnP 蓝牙电量 (DEVPKEY_Bluetooth_Battery)

    private static readonly DEVPROPKEY DevpkeyBluetoothBattery = new(
        new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), 2);

    private static readonly DEVPROPKEY DevpkeyDeviceFriendlyName = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    private static readonly DEVPROPKEY DevpkeyDeviceDesc = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 2);

    private static readonly DEVPROPKEY DevpkeyBluetoothDeviceAddress = new(
        new Guid("2BD67D8B-8BEB-48D5-87E0-6CDA3428040A"), 1);

    private static readonly DEVPROPKEY DevpkeyDeviceIsConnected = new(
        new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), 15);

    private const uint DigcfAllclasses = 0x00000004;
    private const uint DigcfPresent = 0x00000002;
    private const uint DevproptypeByte = 0x00000003;
    private const uint DevproptypeBoolean = 0x00000011;
    private const uint DevproptypeString = 0x00000012;

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;

        public DEVPROPKEY(Guid fmtid, uint pid)
        {
            this.fmtid = fmtid;
            this.pid = pid;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(
        IntPtr classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet,
        uint memberIndex,
        ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize,
        uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceId(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        StringBuilder deviceInstanceId,
        int deviceInstanceIdSize,
        out int requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    private static IReadOnlyList<BluetoothDeviceDescriptor> ReadPnpBluetoothBatteryDevices()
    {
        var results = new List<BluetoothDeviceDescriptor>();
        string[] enumerators = { "BTHENUM", "BTHLE", "BTHLEDEVICE" };

        foreach (var enumerator in enumerators)
        {
            var devInfoSet = SetupDiGetClassDevs(IntPtr.Zero, enumerator, IntPtr.Zero, DigcfAllclasses | DigcfPresent);
            if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
            {
                continue;
            }

            try
            {
                uint index = 0;
                while (true)
                {
                    var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    if (!SetupDiEnumDeviceInfo(devInfoSet, index++, ref devData))
                    {
                        break;
                    }

                    var battery = TryGetByteProperty(devInfoSet, ref devData, DevpkeyBluetoothBattery);
                    if (!battery.HasValue || battery.Value > 100)
                    {
                        continue;
                    }

                    var name = TryGetStringProperty(devInfoSet, ref devData, DevpkeyDeviceFriendlyName)
                        ?? TryGetStringProperty(devInfoSet, ref devData, DevpkeyDeviceDesc)
                        ?? "蓝牙外设";

                    // 清理 Windows HFP 设备名常见后缀，保持卡片整洁
                    name = CleanBluetoothDeviceName(name);

                    var rawAddr = TryGetStringProperty(devInfoSet, ref devData, DevpkeyBluetoothDeviceAddress);
                    var formattedAddr = NormalizeAddressString(rawAddr);
                    var instanceId = TryGetInstanceId(devInfoSet, ref devData);
                    if (string.IsNullOrWhiteSpace(formattedAddr))
                    {
                        formattedAddr = ExtractMacFromInstanceId(instanceId);
                    }

                    var isConnected = TryGetBoolProperty(devInfoSet, ref devData, DevpkeyDeviceIsConnected) ?? true;

                    results.Add(new BluetoothDeviceDescriptor
                    {
                        Id = !string.IsNullOrWhiteSpace(formattedAddr) ? $"bt:{formattedAddr}" : $"bt:{instanceId}",
                        Name = name,
                        ContainerId = DeviceContainer.FromNode(devData.DevInst),
                        Address = formattedAddr,
                        Channel = $"Windows PnP ({enumerator})",
                        IsConnected = isConnected,
                        BatteryPercentage = battery.Value,
                        ExtraInfo = instanceId
                    });
                }
            }
            catch
            {
                // 忽略单个枚举器异常
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfoSet);
            }
        }

        return results;
    }

    private static string CleanBluetoothDeviceName(string name)
    {
        string[] suffixes =
        {
            " Hands-Free AG Audio",
            " Hands-Free AG",
            " Hands-Free",
            " Stereo",
            " Avrcp Transport",
            " Avrcp 传输",
            " 免提"
        };
        var cleaned = name.Trim();
        foreach (var suffix in suffixes)
        {
            if (cleaned.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned[..^suffix.Length].Trim();
            }
        }

        return string.IsNullOrWhiteSpace(cleaned) ? name : cleaned;
    }

    private static string NormalizeAddressString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var hex = new string(raw.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length != 12)
        {
            return string.Empty;
        }

        return $"{hex[0..2]}:{hex[2..4]}:{hex[4..6]}:{hex[6..8]}:{hex[8..10]}:{hex[10..12]}";
    }

    private static string ExtractMacFromInstanceId(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return string.Empty;
        }

        // BTHENUM 实例 ID 中常见格式如 DEV_AABBCCDDEEFF 或 _AABBCCDDEEFF
        var idx = instanceId.IndexOf("DEV_", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0 && idx + 16 <= instanceId.Length)
        {
            var candidate = instanceId.Substring(idx + 4, 12);
            var normalized = NormalizeAddressString(candidate);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }
        }

        var parts = instanceId.Split(new[] { '\\', '&', '_' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part.Length == 12 && part.All(Uri.IsHexDigit))
            {
                var normalized = NormalizeAddressString(part);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    return normalized;
                }
            }
        }

        return string.Empty;
    }

    private static byte? TryGetByteProperty(IntPtr devInfoSet, ref SP_DEVINFO_DATA devData, DEVPROPKEY key)
    {
        var buffer = new byte[4];
        if (!SetupDiGetDeviceProperty(devInfoSet, ref devData, ref key, out var propType, buffer, (uint)buffer.Length, out var reqSize, 0))
        {
            return null;
        }

        if (propType == DevproptypeByte && reqSize >= 1)
        {
            return buffer[0];
        }

        return null;
    }

    private static bool? TryGetBoolProperty(IntPtr devInfoSet, ref SP_DEVINFO_DATA devData, DEVPROPKEY key)
    {
        var buffer = new byte[4];
        if (!SetupDiGetDeviceProperty(devInfoSet, ref devData, ref key, out var propType, buffer, (uint)buffer.Length, out var reqSize, 0))
        {
            return null;
        }

        if (propType == DevproptypeBoolean && reqSize >= 1)
        {
            return buffer[0] != 0;
        }

        return null;
    }

    private static string? TryGetStringProperty(IntPtr devInfoSet, ref SP_DEVINFO_DATA devData, DEVPROPKEY key)
    {
        SetupDiGetDeviceProperty(devInfoSet, ref devData, ref key, out var propType, null, 0, out var reqSize, 0);
        if (reqSize == 0 || propType != DevproptypeString)
        {
            return null;
        }

        var buffer = new byte[reqSize];
        if (!SetupDiGetDeviceProperty(devInfoSet, ref devData, ref key, out propType, buffer, reqSize, out _, 0))
        {
            return null;
        }

        return Encoding.Unicode.GetString(buffer).TrimEnd('\0');
    }

    private static string TryGetInstanceId(IntPtr devInfoSet, ref SP_DEVINFO_DATA devData)
    {
        var sb = new StringBuilder(512);
        return SetupDiGetDeviceInstanceId(devInfoSet, ref devData, sb, sb.Capacity, out _)
            ? sb.ToString()
            : string.Empty;
    }

    #endregion

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopAdvertisementWatcher();
    }
}
