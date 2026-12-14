namespace CellHub.Core.Models;

/// <summary>
/// 外设硬件品类（用于图标展示与分类）
/// </summary>
public enum DeviceCategory
{
    Unknown = 0,
    Mouse = 1,
    Keyboard = 2,
    Headset = 3,
    Earbuds = 4,
    Gamepad = 5,
    Speaker = 6,
    Trackpad = 7,
    Stylus = 8,
    Other = 99
}

/// <summary>
/// 设备连接传输通道类型
/// </summary>
public enum TransportType
{
    Unknown = 0,
    BluetoothBle = 1,
    BluetoothClassic = 2,
    BluetoothBroadcast = 3,
    UsbReceiver24G = 4,
    UsbWired = 5,
    XInput = 6
}

/// <summary>
/// 充电状态
/// </summary>
public enum ChargingState
{
    Unknown = 0,
    Discharging = 1,
    Charging = 2,
    Full = 3
}

/// <summary>
/// 多组件电池角色（兼容单电池设备、TWS 耳机左/右/盒、无线底座等）
/// </summary>
public enum BatteryComponentRole
{
    Main = 0,
    Left = 1,
    Right = 2,
    Case = 3,
    Dock = 4,
    Secondary = 5
}

/// <summary>
/// 系统托盘图标展示模式
/// </summary>
public enum TrayDisplayMode
{
    /// <summary>默认统一图标（低电量时显示红色警示角标）</summary>
    DefaultIcon = 0,
    /// <summary>在托盘图标上动态绘制最低电量设备的数字</summary>
    LowestBatteryNumber = 1,
    /// <summary>在托盘图标上动态绘制指定钉选设备的电量数字</summary>
    PinnedDeviceNumber = 2
}

/// <summary>
/// 扩展类型
/// </summary>
public enum ExtensionKind
{
    BuiltIn = 0,
    JsonRule = 1,
    JsPlugin = 2,
    DotNetPlugin = 3
}
