# CellHub 电芯中枢 · V1.2.0

CellHub 是 Windows 托盘外设电量监控工具。左键点击托盘图标查看支持的蓝牙、2.4 GHz 接收器和有线 USB 外设，右键进入管理中心。部分耳机支持分别显示左右耳和充电盒电量。

## 快速开始

1. 在 Windows 10 版本 2004（内部版本 19041）或更高版本的 x64 系统上，解压完整便携包，运行 `CellHub.exe`。如果拿到的是源码，请先按文末说明构建。
2. 首次运行后等待设备扫描完成。连接方式不同，同一外设可能有多条通道记录。要合并它们，在「设备管理」中为各通道指定相同组名并分别保存。
3. 如果找不到设备，先检查「扩展与规则」中的驱动状态，再用「设备探针」检查接口。设备需要提供可读取的电量数据。

后台启动可使用 `CellHub.exe --silent`。要完全退出，请使用托盘右键菜单中的「退出 CellHub」。

## 升级和数据

升级前先退出旧版并备份整个 `data/` 目录，再更新程序文件。保留原有配置、数据库、规则和插件。默认使用程序目录下的 `data/`，目录不可写或存在 `.use-appdata` 标记时使用 `%APPDATA%\CellHub`。

V1.2 对已有数据的旧库执行结构迁移前，会在数据目录创建 `cellhub.db.before-v12-*.bak`。清除电量历史会保留设备偏好。分享程序或提交问题时，请排除数据库、备份、配置及未脱敏的诊断日志。

## 核心特性（V1.2）

- **按需加载**。静默启动仅运行托盘与采集服务。关闭管理中心后释放窗口，未保存的设备表单暂存在当前进程内，可通过“取消编辑”恢复。
- **事件刷新**。USB 或蓝牙连接变化后等待 500 毫秒合并事件，刷新对应驱动。默认全量轮询间隔仍为 60 秒，事件监听不可用时继续轮询。
- **同型号设备**。在设备管理中选择“自动合并”“指定分组”或“独立显示”。可按设备编号末六位识别不同容器。没有稳定标识时沿用原有去重逻辑。切换蓝牙和 2.4G 时保留自动合并。
- **异常读数复核**。在线设备 5 分钟内突变超过 30 个百分点或从正数跳到 0 时等待下一次有效采样确认。轮询驱动遇到 0% 会优先重查一次。电量稳定时每 5 分钟更新一次持久化状态，内存中的在线时间仍实时刷新。
- **驱动诊断**。扩展与规则页面显示最近耗时、最近 64 次平均耗时、本次运行累计成功率、最近成功时间及连续失败次数。没有匹配硬件的跳过项不计入采集总数。成功率指采集调用完成，不保证读到电量。
- **界面**。支持浅色和深色主题、离线设备折叠及托盘数字电量显示。
- **电量历史曲线与续航估算**。
  - 管理中心内置 **“电量分析”** 工作台：原生高清矢量折线/面积趋势图（24 小时 / 7 天 / 30 天切换、充/放电分段着色、低电量参考线、鼠标悬停精确查看任意时刻电量与状态）；
  - 4 张核心统计指标卡（预估剩余续航/充满时间、活跃平均耗电速率 `%/h`、上次充满距今时长、周期充电次数与最低电量）；
  - 托盘快捷面板卡片直接显示精简续航估算，点击卡片一键直达该设备的历史曲线。
- **电量提醒**。支持全局和单设备低电量阈值、通知冷却及单设备静音。满电通知要求本次运行中曾观察到设备在 94% 或以下充电。
- **共享访问**。使用普通用户权限和共享 HID 访问。原厂软件独占接口时可能无法读取电量。

## 内置驱动与规则

- 通用蓝牙外设（Windows PnP、WinRT 连接状态、BLE GATT `0x180F`）
- Xbox 及兼容 XInput 1.4 的游戏手柄
- 罗技 HID++ 2.0（Lightspeed、Bolt、Unifying 与有线直连）
- 雷蛇 Razer Barracuda X (2022) 2.4G（Macronix `0x0552`、YS-Tech `0x0550`）
- Apple AirPods 和 Beats（BLE 广播，支持部分型号的多组件电量）
- JSON 规则覆盖华硕 ROG OMNI 2.4G 鼠标、飞智八爪鱼 5、WOB 雨75 V2、唯咖 NUT75、Sony DualSense 和 DualShock 4

设备探针支持筛选和去重外设私有通道、手动测试报文及生成 JSON 规则草稿。

---

## 双层热扩展指南

仅加载可信来源的规则和插件。规则可向设备发送指令，原生 DLL 会在 CellHub 进程内执行。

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
# 生成自包含的 Windows x64 便携包
pwsh -File .\build.ps1 -Action Publish
```

发布目录为 `dist/CellHub-win-x64/`。分发时保留完整的程序文件和 `Assets/`，不要打包本地运行产生的 `data/`。开发与验证记录见 [progress.md](progress.md)。
