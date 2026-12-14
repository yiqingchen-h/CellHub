/**
 * CellHub L2 JavaScript 外设插件模板
 *
 * 使用说明：
 * 1. 复制本文件并改名为 my_device.js（去掉 .sample.js 后缀），CellHub 会自动热加载！
 * 2. 必须定义全局对象 manifest 与 function poll(api)。
 * 3. 可用宿主 API：
 *    - api.log(msg, level?)                          记录诊断日志到扩展中心
 *    - api.hid.list(vid?, pid?)                      枚举 USB HID 接口
 *    - api.hid.sendAndRead(path, hex, timeout?, prefixHex?)
 *    - api.hid.readInput(path, timeout?, prefixHex?)
 *    - api.hid.getFeature(path, reportId, len?)
 *    - api.hid.setAndGetFeature(path, hex, getReportId, len?, delayMs?)
 *    - api.ble.listAdverts(companyId?, maxAgeSec?)   读取最近收到的 BLE 广播帧
 *    - api.ble.readChar(addrHex, serviceUuid, charUuid)
 *    - api.bytes.fromHex / toHex / u16be / u16le
 */

const manifest = {
    id: "plugin.sample.custom_mouse",
    name: "自定义私有协议外设模板 (示例)",
    description: "演示如何用 JS 插件处理需要自定义校验和或多步握手的 2.4GHz 外设。",
    version: "1.0.0",
    author: "CellHub"
};

function poll(api) {
    // 示例：查找指定 VID/PID 的 Vendor HID 接口
    const devices = api.hid.list(0x1234, 0x5678);
    const results = [];

    for (const dev of devices) {
        if (!dev.canOpen || dev.usagePage !== 0xFF00) {
            continue;
        }

        // 示例：发送查询电量命令并读取回包
        const resp = api.hid.sendAndRead(dev.path, "08 04 00 00 00 00 00 00", 400, "08 04");
        if (!resp || resp.length < 6) {
            continue;
        }

        const pct = Math.max(0, Math.min(100, resp[4]));
        const isCharging = resp[5] === 1;

        results.push({
            deviceId: `custom_${dev.vidHex}_${dev.pidHex}`,
            name: dev.productName || "自定义无线鼠标",
            vendor: dev.manufacturer || "Custom",
            category: "Mouse", // Mouse / Keyboard / Headset / Earbuds / Gamepad / Other
            transport: "UsbReceiver24G",
            isOnline: true,
            components: [
                {
                    role: "Main",
                    label: "主电池",
                    percentage: pct,
                    charging: isCharging ? "Charging" : "Discharging",
                    isAvailable: true
                }
            ]
        });
    }

    return results;
}
