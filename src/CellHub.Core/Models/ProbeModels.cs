namespace CellHub.Core.Models;

/// <summary>
/// 设备探针枚举到的 USB HID 接口信息
/// </summary>
public sealed record HidDeviceDescriptor
{
    public string? ContainerId { get; init; }
    public required string DevicePath { get; init; }
    public int VendorId { get; init; }
    public int ProductId { get; init; }
    public string VendorIdHex => $"0x{VendorId:X4}";
    public string ProductIdHex => $"0x{ProductId:X4}";
    public string ProductName { get; init; } = string.Empty;
    public string Manufacturer { get; init; } = string.Empty;
    public int UsagePage { get; init; }
    public int Usage { get; init; }
    public string UsagePageHex => $"0x{UsagePage:X4}";
    public string UsageHex => $"0x{Usage:X4}";
    public int MaxInputReportLength { get; init; }
    public int MaxOutputReportLength { get; init; }
    public int MaxFeatureReportLength { get; init; }
    public bool CanOpenShared { get; init; }
    public string? OpenError { get; init; }
}

/// <summary>
/// 设备探针枚举到的蓝牙设备信息
/// </summary>
public sealed record BluetoothDeviceDescriptor
{
    public string? ContainerId { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Address { get; init; } = string.Empty;
    public string Channel { get; init; } = string.Empty;
    public bool IsConnected { get; init; }
    public int? BatteryPercentage { get; init; }
    public string? ExtraInfo { get; init; }
}

/// <summary>
/// 探针手工发包请求
/// </summary>
public sealed record HidProbeRequest
{
    public required string DevicePath { get; init; }
    /// <summary>传输模式：OutputRead / FeatureGet / FeatureSetThenGet / InputReadOnly</summary>
    public string Mode { get; init; } = "OutputRead";
    /// <summary>十六进制报文（空格分隔，首字节为 Report ID）</summary>
    public string HexPayload { get; init; } = string.Empty;
    /// <summary>读取超时（毫秒）</summary>
    public int TimeoutMs { get; init; } = 600;
}

/// <summary>
/// 探针手工发包结果
/// </summary>
public sealed record HidProbeResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public byte[] ResponseBytes { get; init; } = Array.Empty<byte>();
    public string ResponseHex => ResponseBytes.Length == 0
        ? string.Empty
        : string.Join(" ", ResponseBytes.Select(b => b.ToString("X2")));
}
