using CellHub.Core.Models;

namespace CellHub.Core.Abstractions;

/// <summary>
/// USB HID 底层非独占共享读写通道抽象
/// </summary>
public interface IHidTransport
{
    /// <summary>枚举当前系统所有 HID 接口（可选按 VID/PID 过滤）</summary>
    IReadOnlyList<HidDeviceDescriptor> EnumerateDevices(int? vendorId = null, int? productId = null);

    /// <summary>向指定 HID 接口发送 Output 报文并读取匹配的 Input 回包</summary>
    Task<byte[]?> SendOutputAndReadAsync(
        string devicePath,
        byte[] payload,
        int timeoutMs = 500,
        byte[]? expectedPrefix = null,
        int maxReadAttempts = 8,
        CancellationToken cancellationToken = default);

    /// <summary>从指定 HID 接口直接读取 Input 报文</summary>
    Task<byte[]?> ReadInputAsync(
        string devicePath,
        int timeoutMs = 500,
        byte[]? expectedPrefix = null,
        int maxReadAttempts = 8,
        CancellationToken cancellationToken = default);

    /// <summary>读取 Feature Report（首字节为 Report ID）</summary>
    Task<byte[]?> GetFeatureReportAsync(
        string devicePath,
        byte reportId,
        int reportLength,
        CancellationToken cancellationToken = default);

    /// <summary>先写入 SetFeature 再读取 GetFeature</summary>
    Task<byte[]?> SetAndGetFeatureReportAsync(
        string devicePath,
        byte[] setPayload,
        byte getReportId,
        int getReportLength,
        int delayMs = 40,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// BLE 厂商广播帧数据（用于 AirPods / TWS 耳机等广播监听）
/// </summary>
public sealed record BleAdvertisementFrame(
    ulong BluetoothAddress,
    short Rssi,
    ushort CompanyId,
    byte[] ManufacturerData,
    string LocalName,
    DateTimeOffset TimestampUtc);

/// <summary>
/// 蓝牙通用通道抽象（BLE GATT + PnP 经典蓝牙 + BLE 广播监听）
/// </summary>
public interface IBluetoothTransport : IDisposable
{
    /// <summary>查询所有可获取电量的标准蓝牙设备（融合 PnP 经典蓝牙与 BLE GATT 0x180F）</summary>
    Task<IReadOnlyList<BluetoothDeviceDescriptor>> EnumerateBluetoothDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>读取指定已配对 BLE 设备的任意特征值（供 JS/DLL 插件调用）</summary>
    Task<byte[]?> ReadBleCharacteristicAsync(
        ulong bluetoothAddress,
        Guid serviceUuid,
        Guid characteristicUuid,
        CancellationToken cancellationToken = default);

    /// <summary>获取最近一段时间内监听到的 BLE 厂商广播帧</summary>
    IReadOnlyList<BleAdvertisementFrame> GetRecentAdvertisements(ushort? companyId = null, int maxAgeSeconds = 120);

    /// <summary>当收到 BLE 厂商广播时触发</summary>
    event EventHandler<BleAdvertisementFrame>? AdvertisementReceived;

    /// <summary>启动 BLE 广播被动监听</summary>
    void StartAdvertisementWatcher();

    /// <summary>停止 BLE 广播被动监听</summary>
    void StopAdvertisementWatcher();
}
