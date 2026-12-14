using System.Windows.Forms;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;

namespace CellHub.App.Services;

/// <summary>
/// Windows 原生系统通知服务（基于托盘操作中心通知卡片，便携模式无需注册安装快捷方式即可稳定弹出）
/// </summary>
public sealed class ToastNotificationService : INotificationService
{
    private readonly TrayIconService _tray;

    public ToastNotificationService(TrayIconService tray)
    {
        _tray = tray;
    }

    public void NotifyLowBattery(DeviceEntity device, int percentage, int threshold)
    {
        var title = $"外设电量偏低：{device.DisplayName}";
        var message = $"当前剩余电量 {percentage}%（已低于告警阈值 {threshold}%），请及时充电。";
        _tray.ShowBalloon(title, message, ToolTipIcon.Warning);
    }

    public void NotifyInfo(string title, string message)
    {
        _tray.ShowBalloon(title, message, ToolTipIcon.Info);
    }
}
