namespace CellHub.Extensions.Rules;

/// <summary>
/// 提供 L1 声明式 HID 规则的 JSON Schema（自动释放到 data/rules/rule.schema.json 供编辑器智能补全与校验）
/// </summary>
public static class HidRuleSchemaProvider
{
    public const string SchemaFileName = "rule.schema.json";

    public const string SchemaJson = """
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "title": "CellHub HID 电量规则定义",
  "description": "通过声明式 JSON 配置快速接入支持私有 HID 协议的无线/有线外设，无需重新编译主程序。",
  "type": "object",
  "required": ["id", "name", "match", "protocol", "components"],
  "properties": {
    "$schema": { "type": "string" },
    "id": { "type": "string", "description": "规则全局唯一标识，如 rule.vendor.model" },
    "name": { "type": "string", "description": "规则或设备显示名称" },
    "vendor": { "type": "string", "description": "厂商名称" },
    "description": { "type": "string", "description": "规则说明" },
    "version": { "type": "string", "default": "1.0.0" },
    "author": { "type": "string", "default": "Community" },
    "enabled": { "type": "boolean", "default": true },
    "category": {
      "type": "string",
      "enum": ["Unknown", "Mouse", "Keyboard", "Headset", "Earbuds", "Gamepad", "Speaker", "Trackpad", "Stylus", "Other"]
    },
    "transport": {
      "type": "string",
      "enum": ["Unknown", "BluetoothBle", "BluetoothClassic", "BluetoothBroadcast", "UsbReceiver24G", "UsbWired", "XInput"]
    },
    "match": {
      "type": "object",
      "required": ["vid", "pids"],
      "properties": {
        "vid": { "type": "string", "description": "十六进制 VID，如 0x054C" },
        "pids": {
          "type": "array",
          "items": { "type": "string" },
          "minItems": 1,
          "description": "十六进制 PID 列表，如 [\"0x0CE6\"]"
        },
        "usagePage": { "type": ["string", "null"], "description": "可选：限定 HID UsagePage，如 0xFF00" },
        "usage": { "type": ["string", "null"], "description": "可选：限定 HID Usage，如 0x0001" },
        "minInputReportLength": { "type": ["integer", "null"] },
        "minOutputReportLength": { "type": ["integer", "null"] },
        "minFeatureReportLength": { "type": ["integer", "null"] },
        "productNameContains": { "type": ["string", "null"] }
      }
    },
    "protocol": {
      "type": "object",
      "required": ["mode"],
      "properties": {
        "mode": {
          "type": "string",
          "enum": ["OutputRead", "FeatureGet", "FeatureSetThenGet", "InputReadOnly"]
        },
        "requestHex": { "type": ["string", "null"], "description": "发送报文（空格分隔十六进制，首字节为 Report ID）" },
        "featureReportId": { "type": ["string", "null"] },
        "featureReportLength": { "type": "integer", "default": 0 },
        "expectedResponsePrefixHex": { "type": ["string", "null"], "description": "期望回包前缀（过滤无关报文）" },
        "timeoutMs": { "type": "integer", "default": 500 },
        "delayMs": { "type": "integer", "default": 40 }
      }
    },
    "components": {
      "type": "array",
      "minItems": 1,
      "items": {
        "type": "object",
        "required": ["batteryByteIndex"],
        "properties": {
          "role": { "type": "string", "enum": ["Main", "Left", "Right", "Case", "Dock", "Secondary"], "default": "Main" },
          "label": { "type": "string", "default": "主电池" },
          "batteryByteIndex": { "type": "integer", "minimum": 0 },
          "batteryBitMask": { "type": "string", "default": "0xFF" },
          "batteryBitShift": { "type": "integer", "default": 0 },
          "scaleMax": { "type": "number", "default": 100 },
          "offset": { "type": "number", "default": 0 },
          "offlineRawValue": { "type": ["string", "null"] },
          "chargingByteIndex": { "type": ["integer", "null"] },
          "chargingBitMask": { "type": "string", "default": "0xFF" },
          "chargingBitShift": { "type": "integer", "default": 0 },
          "chargingEquals": { "type": ["string", "null"] },
          "fullEquals": { "type": ["string", "null"] }
        }
      }
    }
  }
}
""";
}
