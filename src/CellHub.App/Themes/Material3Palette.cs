using System.Windows;
using System.Windows.Media;

namespace CellHub.App.Themes;

/// <summary>
/// Google Material Design 3 极简中性黑白灰配色令牌（动态注入 Application.Resources，支持浅/深色实时热切换）
/// </summary>
public static class Material3Palette
{
    public static void Apply(bool isDark)
    {
        var res = Application.Current?.Resources;
        if (res is null) return;

        if (isDark)
        {
            SetBrush(res, "M3SurfaceBrush", 0x14, 0x14, 0x16);         // 主底面（柔和深炭）
            SetBrush(res, "M3SurfaceAltBrush", 0x1B, 0x1B, 0x1F);      // 侧边栏/次级底面
            SetBrush(res, "M3CardBrush", 0x20, 0x20, 0x25);            // 主卡片
            SetBrush(res, "M3CardHoverBrush", 0x28, 0x28, 0x2F);       // 卡片/条目悬浮
            SetBrush(res, "M3BorderBrush", 0x2E, 0x2E, 0x36);          // 极细分割与描边
            SetBrush(res, "M3TextPrimaryBrush", 0xFA, 0xFA, 0xFA);     // 主文字
            SetBrush(res, "M3TextSecondaryBrush", 0xA1, 0xA1, 0xAA);   // 次级文字
            SetBrush(res, "M3TextMutedBrush", 0x71, 0x71, 0x7A);       // 弱文字
            SetBrush(res, "M3PillBgBrush", 0x2C, 0x2C, 0x33);          // 胶囊标签底
            SetBrush(res, "M3PillActiveBgBrush", 0xFA, 0xFA, 0xFA);    // 选中导航胶囊底（极简反色高对比）
            SetBrush(res, "M3PillActiveFgBrush", 0x18, 0x18, 0x1B);    // 选中导航胶囊字
            SetBrush(res, "M3TrackBrush", 0x32, 0x32, 0x3A);           // 进度条轨道
            SetBrush(res, "M3IconContainerBrush", 0x2A, 0x2A, 0x32);   // 圆形图标容器底
            SetBrush(res, "M3AccentBtnBgBrush", 0xFA, 0xFA, 0xFA);     // 主按钮底
            SetBrush(res, "M3AccentBtnFgBrush", 0x18, 0x18, 0x1B);     // 主按钮字
            SetBrush(res, "M3InputBgBrush", 0x18, 0x18, 0x1C);         // 输入框底
        }
        else
        {
            SetBrush(res, "M3SurfaceBrush", 0xF4, 0xF4, 0xF6);         // 主底面（柔和浅灰）
            SetBrush(res, "M3SurfaceAltBrush", 0xEC, 0xED, 0xF0);      // 侧边栏/次级底面
            SetBrush(res, "M3CardBrush", 0xFF, 0xFF, 0xFF);            // 纯白主卡片
            SetBrush(res, "M3CardHoverBrush", 0xF0, 0xF1, 0xF4);       // 卡片/条目悬浮
            SetBrush(res, "M3BorderBrush", 0xE4, 0xE4, 0xE7);          // 极细分割与描边
            SetBrush(res, "M3TextPrimaryBrush", 0x18, 0x18, 0x1B);     // 主文字
            SetBrush(res, "M3TextSecondaryBrush", 0x62, 0x62, 0x6B);   // 次级文字
            SetBrush(res, "M3TextMutedBrush", 0x8C, 0x8C, 0x96);       // 弱文字
            SetBrush(res, "M3PillBgBrush", 0xEC, 0xEC, 0xF0);          // 胶囊标签底
            SetBrush(res, "M3PillActiveBgBrush", 0x18, 0x18, 0x1B);    // 选中导航胶囊底（极简黑胶囊）
            SetBrush(res, "M3PillActiveFgBrush", 0xFF, 0xFF, 0xFF);    // 选中导航胶囊字
            SetBrush(res, "M3TrackBrush", 0xE4, 0xE4, 0xE8);           // 进度条轨道
            SetBrush(res, "M3IconContainerBrush", 0xF2, 0xF3, 0xF5);   // 圆形图标容器底
            SetBrush(res, "M3AccentBtnBgBrush", 0x18, 0x18, 0x1B);     // 主按钮底
            SetBrush(res, "M3AccentBtnFgBrush", 0xFF, 0xFF, 0xFF);     // 主按钮字
            SetBrush(res, "M3InputBgBrush", 0xFF, 0xFF, 0xFF);         // 输入框底
        }
    }

    private static void SetBrush(ResourceDictionary res, string key, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        res[key] = brush;
    }
}
