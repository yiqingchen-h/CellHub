using System.Globalization;
using CellHub.Core.Abstractions;
using CellHub.Core.Rules;

namespace CellHub.Extensions.Scripting;

/// <summary>
/// 暴露给 Jint JavaScript 插件的安全宿主 API（全局对象 cellhub / poll(api) 参数）
/// </summary>
public sealed class JsPluginHostApi
{
    private readonly string _pluginId;
    private readonly Action<string, string, string> _logger;

    public JsHidBridge hid { get; }
    public JsBleBridge ble { get; }
    public JsBytesHelper bytes { get; }

    public JsPluginHostApi(
        string pluginId,
        IHidTransport hidTransport,
        IBluetoothTransport bluetoothTransport,
        Action<string, string, string> logger)
    {
        _pluginId = pluginId;
        _logger = logger;
        hid = new JsHidBridge(hidTransport);
        ble = new JsBleBridge(bluetoothTransport);
        bytes = new JsBytesHelper();
    }

    public void log(string message, string level = "INFO")
    {
        _logger(_pluginId, level.ToUpperInvariant(), message ?? string.Empty);
    }
}

public sealed class JsHidBridge
{
    private readonly IHidTransport _hid;

    public JsHidBridge(IHidTransport hid)
    {
        _hid = hid;
    }

    public object[] list(int? vid = null, int? pid = null)
    {
        return _hid.EnumerateDevices(vid, pid)
            .Select(d => (object)new
            {
                path = d.DevicePath,
                vid = d.VendorId,
                pid = d.ProductId,
                vidHex = d.VendorIdHex,
                pidHex = d.ProductIdHex,
                productName = d.ProductName,
                manufacturer = d.Manufacturer,
                usagePage = d.UsagePage,
                usage = d.Usage,
                maxIn = d.MaxInputReportLength,
                maxOut = d.MaxOutputReportLength,
                maxFeature = d.MaxFeatureReportLength,
                canOpen = d.CanOpenShared
            })
            .ToArray();
    }

    public int[]? sendAndRead(string path, object payload, int timeoutMs = 500, string? expectedPrefixHex = null)
    {
        var req = ToByteArray(payload);
        var prefix = string.IsNullOrWhiteSpace(expectedPrefixHex) ? null : HexParser.ParseHexBytes(expectedPrefixHex);
        var res = _hid.SendOutputAndReadAsync(path, req, timeoutMs, prefix).GetAwaiter().GetResult();
        return res?.Select(b => (int)b).ToArray();
    }

    public int[]? readInput(string path, int timeoutMs = 500, string? expectedPrefixHex = null)
    {
        var prefix = string.IsNullOrWhiteSpace(expectedPrefixHex) ? null : HexParser.ParseHexBytes(expectedPrefixHex);
        var res = _hid.ReadInputAsync(path, timeoutMs, prefix).GetAwaiter().GetResult();
        return res?.Select(b => (int)b).ToArray();
    }

    public int[]? getFeature(string path, int reportId, int reportLength = 0)
    {
        var res = _hid.GetFeatureReportAsync(path, (byte)reportId, reportLength).GetAwaiter().GetResult();
        return res?.Select(b => (int)b).ToArray();
    }

    public int[]? setAndGetFeature(string path, object setPayload, int getReportId, int getReportLength = 0, int delayMs = 40)
    {
        var req = ToByteArray(setPayload);
        var res = _hid.SetAndGetFeatureReportAsync(path, req, (byte)getReportId, getReportLength, delayMs).GetAwaiter().GetResult();
        return res?.Select(b => (int)b).ToArray();
    }

    private static byte[] ToByteArray(object payload)
    {
        if (payload is string hex)
        {
            return HexParser.ParseHexBytes(hex);
        }

        if (payload is object[] arr)
        {
            var result = new byte[arr.Length];
            for (var i = 0; i < arr.Length; i++)
            {
                result[i] = Convert.ToByte(arr[i], CultureInfo.InvariantCulture);
            }

            return result;
        }

        if (payload is IEnumerable<object> seq)
        {
            return seq.Select(v => Convert.ToByte(v, CultureInfo.InvariantCulture)).ToArray();
        }

        return Array.Empty<byte>();
    }
}

public sealed class JsBleBridge
{
    private readonly IBluetoothTransport _bluetooth;

    public JsBleBridge(IBluetoothTransport bluetooth)
    {
        _bluetooth = bluetooth;
    }

    public object[] listAdverts(int? companyId = null, int maxAgeSeconds = 120)
    {
        ushort? cid = companyId.HasValue ? (ushort)companyId.Value : null;
        return _bluetooth.GetRecentAdvertisements(cid, maxAgeSeconds)
            .Select(f => (object)new
            {
                address = f.BluetoothAddress.ToString("X12"),
                rssi = f.Rssi,
                companyId = f.CompanyId,
                localName = f.LocalName,
                data = f.ManufacturerData.Select(b => (int)b).ToArray(),
                timestampUtc = f.TimestampUtc.ToString("O")
            })
            .ToArray();
    }

    public int[]? readChar(string addressHex, string serviceUuid, string characteristicUuid)
    {
        var clean = new string(addressHex.Where(Uri.IsHexDigit).ToArray());
        if (!ulong.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var addr))
        {
            return null;
        }

        if (!Guid.TryParse(serviceUuid, out var svc) || !Guid.TryParse(characteristicUuid, out var chr))
        {
            return null;
        }

        var res = _bluetooth.ReadBleCharacteristicAsync(addr, svc, chr).GetAwaiter().GetResult();
        return res?.Select(b => (int)b).ToArray();
    }
}

public sealed class JsBytesHelper
{
    public int[] fromHex(string hex) => HexParser.ParseHexBytes(hex).Select(b => (int)b).ToArray();

    public string toHex(object[] arr)
    {
        var bytes = arr.Select(v => Convert.ToByte(v, CultureInfo.InvariantCulture)).ToArray();
        return HexParser.ToHexString(bytes);
    }

    public int u16be(object[] arr, int offset)
    {
        if (offset < 0 || offset + 1 >= arr.Length) return 0;
        var hi = Convert.ToByte(arr[offset], CultureInfo.InvariantCulture);
        var lo = Convert.ToByte(arr[offset + 1], CultureInfo.InvariantCulture);
        return (hi << 8) | lo;
    }

    public int u16le(object[] arr, int offset)
    {
        if (offset < 0 || offset + 1 >= arr.Length) return 0;
        var lo = Convert.ToByte(arr[offset], CultureInfo.InvariantCulture);
        var hi = Convert.ToByte(arr[offset + 1], CultureInfo.InvariantCulture);
        return (hi << 8) | lo;
    }
}
