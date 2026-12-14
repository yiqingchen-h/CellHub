using System.Globalization;
using System.Text.Json.Serialization;
using CellHub.Core.Models;

namespace CellHub.Core.Rules;

/// <summary>
/// L1 声明式 JSON HID 电量规则定义
/// </summary>
public sealed class HidRuleDefinition
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    /// <summary>规则唯一 ID（如 rule.sony.dualsense）</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>规则显示名称</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>厂商名称</summary>
    [JsonPropertyName("vendor")]
    public string Vendor { get; set; } = string.Empty;

    /// <summary>规则描述</summary>
    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    /// <summary>版本号</summary>
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    /// <summary>作者</summary>
    [JsonPropertyName("author")]
    public string Author { get; set; } = "Community";

    /// <summary>是否默认启用</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>设备品类（Mouse / Keyboard / Headset / Earbuds / Gamepad / Other）</summary>
    [JsonPropertyName("category")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DeviceCategory Category { get; set; } = DeviceCategory.Unknown;

    /// <summary>传输通道标注（默认 UsbReceiver24G）</summary>
    [JsonPropertyName("transport")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TransportType Transport { get; set; } = TransportType.UsbReceiver24G;

    /// <summary>设备匹配条件</summary>
    [JsonPropertyName("match")]
    public HidMatchCriteria Match { get; set; } = new();

    /// <summary>报文收发协议配置</summary>
    [JsonPropertyName("protocol")]
    public HidProtocolSpec Protocol { get; set; } = new();

    /// <summary>回包电量解析规则（支持多组件）</summary>
    [JsonPropertyName("components")]
    public List<HidComponentParserSpec> Components { get; set; } = new();
}

/// <summary>
/// HID 设备匹配条件
/// </summary>
public sealed class HidMatchCriteria
{
    /// <summary>十六进制或十进制 VID（如 "0x054C"）</summary>
    [JsonPropertyName("vid")]
    public string Vid { get; set; } = string.Empty;

    /// <summary>支持的 PID 列表（如 ["0x0CE6", "0x0DF2"]）</summary>
    [JsonPropertyName("pids")]
    public List<string> Pids { get; set; } = new();

    /// <summary>可选：限定 UsagePage（如 "0xFF00"）</summary>
    [JsonPropertyName("usagePage")]
    public string? UsagePage { get; set; }

    /// <summary>可选：限定 Usage（如 "0x0001"）</summary>
    [JsonPropertyName("usage")]
    public string? Usage { get; set; }

    /// <summary>可选：最小 Input Report 长度</summary>
    [JsonPropertyName("minInputReportLength")]
    public int? MinInputReportLength { get; set; }

    /// <summary>可选：最小 Output Report 长度</summary>
    [JsonPropertyName("minOutputReportLength")]
    public int? MinOutputReportLength { get; set; }

    /// <summary>可选：最小 Feature Report 长度</summary>
    [JsonPropertyName("minFeatureReportLength")]
    public int? MinFeatureReportLength { get; set; }

    /// <summary>可选：产品名关键词过滤</summary>
    [JsonPropertyName("productNameContains")]
    public string? ProductNameContains { get; set; }
}

/// <summary>
/// HID 报文收发规范
/// </summary>
public sealed class HidProtocolSpec
{
    /// <summary>收发模式：OutputRead / FeatureGet / FeatureSetThenGet / InputReadOnly</summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "OutputRead";

    /// <summary>发送的十六进制报文（空格分隔，首字节为 Report ID）</summary>
    [JsonPropertyName("requestHex")]
    public string? RequestHex { get; set; }

    /// <summary>Feature 模式读取的 Report ID（如 "0x05"）</summary>
    [JsonPropertyName("featureReportId")]
    public string? FeatureReportId { get; set; }

    /// <summary>Feature 模式读取长度（0 表示自动使用设备最大 Feature 长度）</summary>
    [JsonPropertyName("featureReportLength")]
    public int FeatureReportLength { get; set; } = 0;

    /// <summary>期望回包的前缀字节（空格分隔十六进制），用于过滤无关输入帧</summary>
    [JsonPropertyName("expectedResponsePrefixHex")]
    public string? ExpectedResponsePrefixHex { get; set; }

    /// <summary>读取超时（毫秒）</summary>
    [JsonPropertyName("timeoutMs")]
    public int TimeoutMs { get; set; } = 500;

    /// <summary>SetFeature 与 GetFeature 之间的等待毫秒数</summary>
    [JsonPropertyName("delayMs")]
    public int DelayMs { get; set; } = 40;
}

/// <summary>
/// 单个电池组件的字节提取与换算规范
/// </summary>
public sealed class HidComponentParserSpec
{
    [JsonPropertyName("role")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public BatteryComponentRole Role { get; set; } = BatteryComponentRole.Main;

    [JsonPropertyName("label")]
    public string Label { get; set; } = "主电池";

    /// <summary>电量字节在回包中的下标（0 通常是 Report ID）</summary>
    [JsonPropertyName("batteryByteIndex")]
    public int BatteryByteIndex { get; set; }

    /// <summary>位掩码（十六进制或十进制，默认 "0xFF"）</summary>
    [JsonPropertyName("batteryBitMask")]
    public string BatteryBitMask { get; set; } = "0xFF";

    /// <summary>位掩码后再右移的位数（默认 0）</summary>
    [JsonPropertyName("batteryBitShift")]
    public int BatteryBitShift { get; set; } = 0;

    /// <summary>原始满电刻度最大值（默认 100；例如 0~10 档则填 10）</summary>
    [JsonPropertyName("scaleMax")]
    public double ScaleMax { get; set; } = 100.0;

    /// <summary>偏移量（换算公式：(raw + offset) * 100 / scaleMax）</summary>
    [JsonPropertyName("offset")]
    public double Offset { get; set; } = 0.0;

    /// <summary>可选：表示组件离线/休眠的原始值（如 "0xFF"）</summary>
    [JsonPropertyName("offlineRawValue")]
    public string? OfflineRawValue { get; set; }

    /// <summary>可选：充电状态字节下标</summary>
    [JsonPropertyName("chargingByteIndex")]
    public int? ChargingByteIndex { get; set; }

    /// <summary>可选：充电状态位掩码</summary>
    [JsonPropertyName("chargingBitMask")]
    public string ChargingBitMask { get; set; } = "0xFF";

    /// <summary>可选：充电状态右移位数</summary>
    [JsonPropertyName("chargingBitShift")]
    public int ChargingBitShift { get; set; } = 0;

    /// <summary>提取后的值等于此值时判定为正在充电</summary>
    [JsonPropertyName("chargingEquals")]
    public string? ChargingEquals { get; set; }

    /// <summary>提取后的值等于此值时判定为已充满</summary>
    [JsonPropertyName("fullEquals")]
    public string? FullEquals { get; set; }
}

/// <summary>
/// 十六进制与字节解析辅助工具
/// </summary>
public static class HexParser
{
    public static bool TryParseNumber(string? text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    public static byte[] ParseHexBytes(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return Array.Empty<byte>();
        }

        var tokens = hex.Split(new[] { ' ', ',', '-', ':', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var result = new byte[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? tokens[i][2..]
                : tokens[i];
            result[i] = byte.Parse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        return result;
    }

    public static string ToHexString(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        var parts = new string[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
        {
            parts[i] = bytes[i].ToString("X2", CultureInfo.InvariantCulture);
        }

        return string.Join(' ', parts);
    }
}
