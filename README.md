# CellHub（电芯中枢）

面向 Windows 的轻量级、可扩展外设统一电量监控中心。常驻系统托盘，点击即看所有蓝牙、2.4GHz 接收器、有线 USB 及多组件无线外设（如 AirPods 左/右耳/充电盒）电量，并支持**无需重编主程序**的双层热扩展架构。

## 核心特性（V1.2）

- **按需加载**。静默启动仅运行托盘与采集服务。关闭管理中心后释放窗口，未保存的设备表单暂存在当前进程内，可通过“取消编辑”恢复。
- **事件刷新**。USB 或蓝牙连接变化后等待 500 毫秒合并事件，刷新对应驱动。默认全量轮询间隔仍为 60 秒，事件监听不可用时继续轮询。
- **同型号设备**。在设备管理中选择“自动合并”“指定分组”或“独立显示”。可按设备编号末六位识别不同容器。没有稳定标识时沿用原有去重逻辑。切换蓝牙和 2.4G 时保留自动合并。
- **异常读数复核**。在线设备 5 分钟内突变超过 30 个百分点或从正数跳到 0 时等待下一次有效采样确认。轮询驱动遇到 0% 会优先重查一次。电量稳定时每 5 分钟更新一次持久化状态，内存中的在线时间仍实时刷新。
- **驱动诊断**。扩展与规则页面显示最近耗时、最近 64 次平均耗时、本次运行累计成功率、最近成功时间及连续失败次数。没有匹配硬件的跳过项不计入采集总数。成功率指采集调用完成，不保证读到电量。
- **数据升级**。旧库首次升级前，会在数据目录保留 SQLite 备份 `cellhub.db.before-v12-*.bak`。清除电量历史会保留设备偏好。

- **Google Material Design 3 极简中性界面**：原生 Win11 DWM 无棱角硬件圆角弹窗、休眠/离线设备折叠收纳、左侧胶囊导航管理中心、4× 矢量超采样抗锯齿托盘数字图标（浅/深色自动适配）。
- **电量历史曲线与自适应续航估算（V1.1 新增）**：
  - 管理中心内置 **“电量分析”** 工作台：原生高清矢量折线/面积趋势图（24 小时 / 7 天 / 30 天切换、充/放电分段着色、低电量参考线、鼠标悬停精确查看任意时刻电量与状态）；
  - 4 张核心统计指标卡（预估剩余续航/充满时间、活跃平均耗电速率 `%/h`、上次充满距今时长、周期充电次数与最低电量）；
  - 托盘快捷面板卡片直接显示精简续航估算，点击卡片一键直达该设备的历史曲线。
- **智能提醒与三重防误报**：Windows 原生低电量通知（全局 + 单设备独立阈值与冷却防抖）+ **满电完成（100%）通知**（全局开关 + 单设备静音开关 + 严格 `<95% 充电中 → 100%` 跃迁检测，长期插线外设零误报）。
- **三模 / 多通道合并**：自动按型号归一化或手动分组，将同一台外设的 2.4G / 蓝牙 / 有线通道合一展示。
- **与原厂驱动和平共存**：普通用户权限静默运行，共享读写打开 Vendor HID 接口，不抢占 G HUB / 雷云 / iCUE。
- **便携优先**：配置、SQLite 历史库（90 天自动滚存）、规则与插件默认全部放在程序同级 `data/` 目录。
- **内置首批采集驱动与规则**：
  - 通用蓝牙外设（Windows PnP + WinRT 经典蓝牙真实在线校验 + BLE GATT `0x180F`）
  - Xbox / 兼容游戏手柄（XInput 1.4 + 真实名称识别）
  - 罗技 Logitech HID++ 2.0（Lightspeed / Bolt / Unifying 与有线直连）
  - 雷蛇 Razer Barracuda X (2022) 2.4G（Macronix `0x0552` / YS-Tech `0x0550`）
  - Apple AirPods / Beats（BLE 被动广播左/右耳/充电盒独立电量）
  - 内置 L1 JSON 规则：华硕 ROG OMNI 2.4G 鼠标、飞智八爪鱼 5、WOB 雨75 V2、唯咖 NUT75、Sony DualSense / DualShock 4
- **内置设备探针助手**：支持“精简模式（仅外设私有通道并去重）”、手工测试报文与一键生成保存 L1 JSON 规则。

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
