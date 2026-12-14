using System.Runtime.InteropServices;

namespace CellHub.Infrastructure.Hardware;

/// <summary>
/// Windows 原生 XInput 1.4 电量读取封装（支持 Xbox 无线/有线手柄）
/// </summary>
public static class XInputNative
{
    public const byte BatteryDevtypeGamepad = 0x00;
    public const byte BatteryTypeDisconnected = 0x00;
    public const byte BatteryTypeWired = 0x01;
    public const byte BatteryTypeAlkaline = 0x02;
    public const byte BatteryTypeNimh = 0x03;
    public const byte BatteryTypeUnknown = 0xFF;

    public const byte BatteryLevelEmpty = 0x00;
    public const byte BatteryLevelLow = 0x01;
    public const byte BatteryLevelMedium = 0x02;
    public const byte BatteryLevelFull = 0x03;

    [StructLayout(LayoutKind.Sequential)]
    public struct XInputBatteryInformation
    {
        public byte BatteryType;
        public byte BatteryLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState14(uint dwUserIndex, out XInputState pState);

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")]
    private static extern uint XInputGetBatteryInformation14(uint dwUserIndex, byte devType, out XInputBatteryInformation pBatteryInformation);

    public static bool TryGetGamepadBattery(uint userIndex, out XInputBatteryInformation info)
    {
        info = default;
        try
        {
            if (XInputGetState14(userIndex, out _) != 0)
            {
                return false;
            }

            return XInputGetBatteryInformation14(userIndex, BatteryDevtypeGamepad, out info) == 0;
        }
        catch
        {
            return false;
        }
    }

    public static int MapBatteryLevelToPercentage(byte level) => level switch
    {
        BatteryLevelEmpty => 5,
        BatteryLevelLow => 25,
        BatteryLevelMedium => 65,
        BatteryLevelFull => 100,
        _ => 0
    };
}
