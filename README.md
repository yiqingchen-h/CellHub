# CellHub（电芯中枢）

面向 Windows 的轻量级、可扩展外设统一电量监控中心。常驻系统托盘，点击即看所有蓝牙、2.4GHz 接收器、有线 USB 及多组件无线外设（如 AirPods 左/右耳/充电盒）电量，并支持**无需重编主程序**的双层热扩展架构。

## 核心特性（V1.0）

- **统一系统托盘体验**：Windows 11 Fluent 快捷弹窗面板、动态托盘图标（统一电芯 / 最低电量数字 / 钉选设备数字 + 低电量红色角标）、Windows 原生低电量通知（带冷却防轰炸）。
- **离线/休眠记忆与个性化**：无线外设休眠时灰显保留上次电量与更新时间；支持自定义别名、图标分类、置顶、隐藏及单设备独立阈值。
- **与原厂驱动和平共存**：普通用户权限静默运行，共享读写打开 Vendor HID 接口，不抢占 G HUB / 雷云 / iCUE。
- **便携优先**：配置、SQLite 数据库（已自动记录电量历史采样点，供 V1.1 曲线使用）、规则与插件默认全部放在程序同级 `data/` 目录。
- **内置首批采集驱动**：
  - 通用蓝牙外设（自动融合 Windows PnP `DEVPKEY_Bluetooth_Battery` 与 BLE GATT `0x180F`）
  - Xbox 系列游戏手柄（Windows 原生 XInput 1.4）
  - 罗技 Logitech HID++ 2.0（Lightspeed / Bolt / Unifying 与有线直连，自动探测 `0x1004` / `0x1000` / `0x1001`）
  - Apple AirPods / Beats（BLE 被动广播解析左耳、右耳、充电盒独立电量与充电位）
  - Sony DualSense / DualShock 4（作为内置 L1 JSON 规则示例释放到 `data/rules/`）
- **内置设备探针助手**：扫描本机 USB HID（VID/PID/UsagePage/Report 长度）与蓝牙设备、手工发十六进制报文测试回包、一键生成 L1 JSON 规则草稿并热加载。

---

## 双层热扩展指南

### L1：声明式 JSON 规则（`data/rules/*.json`）
适合绝大部分结构规整的 2.4GHz / USB 私有 HID 外设，零代码、保存即热重载（目录内自动附带 `rule.schema.json` 智能提示）：

```json
{
  "$schema": "./rule.schema.json",
  "id": "rule.example.mouse",
  "name": "示例无线鼠标",
  "vendor": "Example",
  "category": "Mouse",
  "transport": "UsbReceiver24G",
  "match": {
    "vid": "0x1234",
    "pids": ["0x5678"],
    "usagePage": "0xFF00"
  },
  "protocol": {
    "mode": "OutputRead",
    "requestHex": "08 04 00 00",
    "expectedResponsePrefixHex": "08 04",
    "timeoutMs": 500
  },
  "components": [
    {
      "role": "Main",
      "label": "主电池",
      "batteryByteIndex": 4,
      "batteryBitMask": "0xFF",
      "scaleMax": 100,
      "chargingByteIndex": 5,
      "chargingEquals": "0x01"
    }
  ]
}
```

### L2：JavaScript 插件（`data/plugins/*.js`）与 .NET 插件（`data/plugins/*.dll`）
适合需要多步握手、CRC 校验或解析自定义 BLE 广播的复杂外设：

- **JS 插件**：基于内置 Jint 引擎，零外部环境依赖。参考 `data/plugins/custom_hid_template.sample.js`，定义 `const manifest = { ... }` 和 `function poll(api)` 即可调用 `api.hid`、`api.ble`、`api.bytes`、`api.log`。
- **.NET DLL 插件**：新建类库引用 `CellHub.Core`，实现 `IDeviceBatteryProvider` 接口后将编译产物 `.dll` 放入 `data/plugins/` 即可自动热加载（内存流加载不锁文件）。

---

## 本地构建与运行

```powershell
# 使用 PowerShell 7 和 .NET 8 SDK。非标准安装可在 .dotnet-root.local 中填写 SDK 根目录。
pwsh -File .\build.ps1 -Action Build
pwsh -File .\build.ps1 -Action Test
pwsh -File .\build.ps1 -Action Run
```
