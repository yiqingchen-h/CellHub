using CellHub.Core.Models;

namespace CellHub.Infrastructure.Hardware;

/// <summary>
/// 基于名称关键词与 HID Usage 自动推断外设图标品类
/// </summary>
public static class DeviceCategoryGuesser
{
    public static DeviceCategory Guess(string? name, int usagePage = 0, int usage = 0)
    {
        if (usagePage == 0x01)
        {
            if (usage == 0x02) return DeviceCategory.Mouse;
            if (usage == 0x06) return DeviceCategory.Keyboard;
            if (usage is 0x04 or 0x05) return DeviceCategory.Gamepad;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return DeviceCategory.Unknown;
        }

        var lower = name.ToLowerInvariant();

        if (lower.Contains("airpods") || lower.Contains("buds") || lower.Contains("earbud") ||
            lower.Contains("freebuds") || lower.Contains("freeclip") || lower.Contains("freelace") ||
            lower.Contains("wf-1000") || lower.Contains("tws") || lower.Contains("openfit") ||
            lower.Contains("耳塞") || lower.Contains("耳夹") || lower.Contains("真无线"))
        {
            return DeviceCategory.Earbuds;
        }

        if (lower.Contains("headset") || lower.Contains("headphone") || lower.Contains("wh-1000") ||
            lower.Contains("barracuda") || lower.Contains("arctis") || lower.Contains("cloud") ||
            lower.Contains("耳机") || lower.Contains("耳麦") || lower.Contains("audio"))
        {
            return DeviceCategory.Headset;
        }

        if (lower.Contains("mouse") || lower.Contains("superlight") || lower.Contains("mx master") ||
            lower.Contains("mx anywhere") || lower.Contains("viper") || lower.Contains("deathadder") ||
            lower.Contains("basilisk") || lower.Contains("g304") || lower.Contains("g502") ||
            lower.Contains("dragonfly") || lower.Contains("harpe") || lower.Contains("gladius") ||
            lower.Contains("keris") || lower.Contains("chakram") || lower.Contains("lamzu") ||
            lower.Contains("pulsar") || lower.Contains("finalmouse") || lower.Contains("鼠标"))
        {
            return DeviceCategory.Mouse;
        }

        if (lower.Contains("keyboard") || lower.Contains("keychron") || lower.Contains("mx keys") ||
            lower.Contains("mx mechanical") || lower.Contains("blackwidow") || lower.Contains("huntsman") ||
            lower.Contains("rainy75") || lower.Contains("nut75") || lower.Contains("weikav") ||
            lower.Contains("键盘"))
        {
            return DeviceCategory.Keyboard;
        }

        if (lower.Contains("xbox") || lower.Contains("dualsense") || lower.Contains("dualshock") ||
            lower.Contains("controller") || lower.Contains("gamepad") || lower.Contains("pro controller") ||
            lower.Contains("joy-con") || lower.Contains("flydigi") || lower.Contains("apex") ||
            lower.Contains("vader") || lower.Contains("八爪鱼") || lower.Contains("黑武士") ||
            lower.Contains("手柄"))
        {
            return DeviceCategory.Gamepad;
        }

        if (lower.Contains("trackpad") || lower.Contains("触控板"))
        {
            return DeviceCategory.Trackpad;
        }

        if (lower.Contains("speaker") || lower.Contains("soundbar") || lower.Contains("音箱") || lower.Contains("音响"))
        {
            return DeviceCategory.Speaker;
        }

        if (lower.Contains("pen") || lower.Contains("pencil") || lower.Contains("stylus") || lower.Contains("触控笔"))
        {
            return DeviceCategory.Stylus;
        }

        return DeviceCategory.Other;
    }
}
