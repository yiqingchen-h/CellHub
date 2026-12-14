using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using CellHub.Core.Models;
using Microsoft.Win32;

namespace CellHub.App.Services;

/// <summary>
/// 系统托盘图标管理与像素级 DPI 对齐渲染服务：
/// - 读取任务栏真实 DPI 尺寸，避免系统二次缩放导致的发虚模糊
/// - 数字模式采用无底色大号锐利数字，自动适配浅色/深色任务栏（纯黑/纯白高对比），低电变红，充电底部带细绿指示条
/// </summary>
public sealed class TrayIconService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    private readonly NotifyIcon _notifyIcon;
    private Icon? _currentIcon;
    private string? _lastIconRenderKey;
    private string? _lastTooltip;
    private bool _disposed;

    public event EventHandler? LeftClick;
    public event EventHandler? RefreshRequested;
    public event EventHandler? OpenManagementRequested;
    public event EventHandler? OpenProbeRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开电量面板", null, (_, _) => LeftClick?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("立即刷新电量", null, (_, _) => RefreshRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("管理中心与扩展...", null, (_, _) => OpenManagementRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add("设备探针 / 抓包助手...", null, (_, _) => OpenProbeRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出 CellHub", null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        _notifyIcon = new NotifyIcon
        {
            Text = "CellHub 电芯中枢",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.MouseUp += (_, args) =>
        {
            if (args.Button == MouseButtons.Left)
            {
                LeftClick?.Invoke(this, EventArgs.Empty);
            }
        };

        UpdateState(Array.Empty<DeviceEntity>(), new AppSettings());
    }

    public void UpdateState(IReadOnlyList<DeviceEntity> devices, AppSettings settings)
    {
        if (_disposed) return;

        var mergedGroups = DeviceGroupingHelper.MergeDevices(devices.Where(d => !d.Preference.IsHidden));
        var visibleOnline = mergedGroups
            .Where(g => g.IsOnline && g.Primary.PrimaryPercentage.HasValue)
            .ToList();

        var hasLowBattery = visibleOnline.Any(g =>
        {
            var d = g.Primary;
            var threshold = d.Preference.LowBatteryThreshold ?? settings.GlobalLowBatteryThreshold;
            return !d.IsCharging && d.PrimaryPercentage!.Value <= threshold;
        });

        int? badgeNumber = null;
        bool isCharging = false;

        if (settings.TrayDisplayMode == TrayDisplayMode.LowestBatteryNumber && visibleOnline.Count > 0)
        {
            var lowest = visibleOnline.OrderBy(g => g.Primary.PrimaryPercentage!.Value).First().Primary;
            badgeNumber = lowest.PrimaryPercentage;
            isCharging = lowest.IsCharging;
        }
        else if (settings.TrayDisplayMode == TrayDisplayMode.PinnedDeviceNumber)
        {
            var pinned = visibleOnline.FirstOrDefault(g =>
                    g.Members.Any(m => string.Equals(m.DeviceId, settings.TrayPinnedDeviceId, StringComparison.OrdinalIgnoreCase)))
                ?? visibleOnline.FirstOrDefault(g => g.IsPinned)
                ?? visibleOnline.FirstOrDefault();

            if (pinned is not null)
            {
                badgeNumber = pinned.Primary.PrimaryPercentage;
                isCharging = pinned.Primary.IsCharging;
            }
        }

        var iconSize = ResolveTrayIconPixelSize();
        var lightTaskbar = IsTaskbarLightTheme();

        // 仅当视觉状态真实变化时才重绘与调用 Shell_NotifyIconW，避免高频刷新导致任务栏吞掉左键点击
        var renderKey = $"{badgeNumber?.ToString() ?? "icon"}|{(isCharging ? 1 : 0)}|{(hasLowBattery ? 1 : 0)}|{(visibleOnline.Count > 0 ? 1 : 0)}|{settings.GlobalLowBatteryThreshold}|{iconSize}|{(lightTaskbar ? 1 : 0)}";
        if (!string.Equals(_lastIconRenderKey, renderKey, StringComparison.Ordinal))
        {
            var nextIcon = badgeNumber.HasValue
                ? RenderCrispNumberIcon(badgeNumber.Value, isCharging, settings.GlobalLowBatteryThreshold, iconSize, lightTaskbar)
                : RenderMinimalBatteryIcon(hasLowBattery, visibleOnline.Count > 0, iconSize, lightTaskbar);

            var oldIcon = _currentIcon;
            _currentIcon = nextIcon;
            _notifyIcon.Icon = nextIcon;
            oldIcon?.Dispose();
            _lastIconRenderKey = renderKey;
        }

        var tooltip = BuildTooltip(visibleOnline);
        var trimmedTooltip = tooltip.Length > 63 ? tooltip[..62] + "…" : tooltip;
        if (!string.Equals(_lastTooltip, trimmedTooltip, StringComparison.Ordinal))
        {
            _notifyIcon.Text = trimmedTooltip;
            _lastTooltip = trimmedTooltip;
        }
    }

    public void ShowBalloon(string title, string message, ToolTipIcon icon = ToolTipIcon.Info)
    {
        if (_disposed) return;

        // 后台轮询线程触发低电/满电提醒时，必须异步切回 UI 线程操作 WinForms NotifyIcon，严禁跨线程阻塞
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    _notifyIcon.ShowBalloonTip(5000, title, message, icon);
                }
            });
            return;
        }

        _notifyIcon.ShowBalloonTip(5000, title, message, icon);
    }

    private static int ResolveTrayIconPixelSize()
    {
        try
        {
            var dpi = GetDpiForSystem();
            if (dpi >= 96)
            {
                // 按系统真实缩放计算小图标物理像素（125%=20, 150%=24, 200%=32），至少 24px 保证完整抗锯齿细节
                var scaled = (int)Math.Round(16.0 * dpi / 96.0);
                return Math.Clamp(Math.Max(scaled, 24), 24, 64);
            }
        }
        catch
        {
            // 旧系统回退
        }

        return 32;
    }

    private static bool IsTaskbarLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("SystemUsesLightTheme");
            return val is int i && i != 0;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildTooltip(IReadOnlyList<MergedDeviceGroup> online)
    {
        if (online.Count == 0)
        {
            return "CellHub 电芯中枢 - 暂无在线外设";
        }

        var parts = online.Take(2).Select(g => $"{ShortName(g.DisplayName)} {g.Primary.PrimaryPercentage}%");
        var summary = string.Join(" | ", parts);
        if (online.Count > 2)
        {
            summary += $" (+{online.Count - 2})";
        }

        return $"CellHub: {summary}";
    }

    private static string ShortName(string name) => name.Length <= 12 ? name : name[..11] + "…";

    /// <summary>
    /// 无底色大号丝滑数字托盘图标（4× 矢量路径超采样 + HighQualityBicubic 降采样，彻底消除透明背景像素锯齿）
    /// </summary>
    private static Icon RenderCrispNumberIcon(int percentage, bool isCharging, int lowThreshold, int size, bool lightTaskbar)
    {
        var hiSize = size * 4;
        using var hiBmp = new Bitmap(hiSize, hiSize, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(hiBmp))
        {
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            var isLow = !isCharging && percentage <= lowThreshold;
            var textColor = isLow
                ? Color.FromArgb(239, 68, 68)
                : (lightTaskbar ? Color.FromArgb(24, 24, 27) : Color.FromArgb(250, 250, 250));

            var text = percentage >= 100 ? "100" : percentage.ToString();
            var isThreeDigits = percentage >= 100;

            // 使用矢量路径精确居中并自动适配留白，避免 GDI+ DrawString 在透明底上的像素 Hinting 锯齿
            using var family = ResolveModernFontFamily();
            using var path = new GraphicsPath();
            using var sf = new StringFormat(StringFormatFlags.NoClip | StringFormatFlags.NoWrap);

            var emSize = hiSize * (isThreeDigits ? 0.60f : 0.72f);
            path.AddString(text, family, (int)FontStyle.Bold, emSize, PointF.Empty, sf);

            var bounds = path.GetBounds();
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                var targetTop = isCharging ? hiSize * 0.06f : hiSize * 0.12f;
                var targetHeight = isCharging ? hiSize * 0.68f : hiSize * 0.76f;
                var targetWidth = hiSize * 0.90f;

                var scaleY = targetHeight / bounds.Height;
                var scaleX = Math.Min(scaleY, targetWidth / bounds.Width);
                if (!isThreeDigits)
                {
                    // 两位数保持自然等比字形不变形
                    var uniform = Math.Min(scaleX, scaleY);
                    scaleX = uniform;
                    scaleY = uniform;
                }

                var finalW = bounds.Width * scaleX;
                var finalH = bounds.Height * scaleY;
                var offsetX = (hiSize - finalW) / 2f - bounds.Left * scaleX;
                var offsetY = targetTop + (targetHeight - finalH) / 2f - bounds.Top * scaleY;

                using var matrix = new Matrix();
                matrix.Scale(scaleX, scaleY, MatrixOrder.Append);
                matrix.Translate(offsetX, offsetY, MatrixOrder.Append);
                path.Transform(matrix);

                using var brush = new SolidBrush(textColor);
                g.FillPath(brush, path);
            }

            // 充电中：在底部绘制一条丝滑圆角翡翠绿指示条
            if (isCharging)
            {
                var barH = hiSize * 0.10f;
                var barMargin = hiSize * 0.10f;
                using var barBrush = new SolidBrush(Color.FromArgb(16, 185, 129));
                using var barPath = CreateRoundedRect(new RectangleF(barMargin, hiSize - barH - hiSize * 0.03f, hiSize - barMargin * 2, barH), barH / 2f);
                g.FillPath(barBrush, barPath);
            }
        }

        // 高质量双三次抗锯齿降采样到目标任务栏物理像素尺寸
        using var finalBmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var fg = Graphics.FromImage(finalBmp))
        {
            fg.SmoothingMode = SmoothingMode.HighQuality;
            fg.CompositingQuality = CompositingQuality.HighQuality;
            fg.InterpolationMode = InterpolationMode.HighQualityBicubic;
            fg.PixelOffsetMode = PixelOffsetMode.HighQuality;
            fg.Clear(Color.Transparent);
            fg.DrawImage(hiBmp, new Rectangle(0, 0, size, size), new Rectangle(0, 0, hiSize, hiSize), GraphicsUnit.Pixel);
        }

        return BitmapToOwnedIcon(finalBmp);
    }

    private static FontFamily ResolveModernFontFamily()
    {
        foreach (var name in new[] { "Segoe UI Variable Display", "Segoe UI", "Microsoft YaHei UI" })
        {
            try
            {
                return new FontFamily(name);
            }
            catch
            {
                // 回退下一个字体
            }
        }

        return FontFamily.GenericSansSerif;
    }

    /// <summary>
    /// 极简像素对齐线条电池图标（浅/深色任务栏自适应中性黑/白，低电量加醒目红点）
    /// </summary>
    private static Icon RenderMinimalBatteryIcon(bool hasLowBattery, bool hasOnline, int size, bool lightTaskbar)
    {
        using var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        var strokeColor = hasLowBattery
            ? Color.FromArgb(239, 68, 68)
            : (lightTaskbar ? Color.FromArgb(24, 24, 27) : Color.FromArgb(244, 244, 246));

        if (!hasOnline && !hasLowBattery)
        {
            strokeColor = Color.FromArgb(150, strokeColor);
        }

        var strokeW = Math.Max(1.5f, size * 0.085f);
        var bodyX = size * 0.08f;
        var bodyY = size * 0.24f;
        var bodyW = size * 0.74f;
        var bodyH = size * 0.52f;
        var radius = Math.Max(2f, size * 0.13f);

        using (var pen = new Pen(strokeColor, strokeW))
        using (var bodyPath = CreateRoundedRect(new RectangleF(bodyX, bodyY, bodyW, bodyH), radius))
        {
            g.DrawPath(pen, bodyPath);
        }

        // 右侧电池正极帽
        using (var capBrush = new SolidBrush(strokeColor))
        {
            var capW = Math.Max(2f, size * 0.10f);
            var capH = bodyH * 0.44f;
            var capX = bodyX + bodyW + strokeW * 0.7f;
            var capY = bodyY + (bodyH - capH) / 2f;
            g.FillRectangle(capBrush, capX, capY, capW, capH);
        }

        // 内部电芯填充块
        var pad = strokeW * 1.45f;
        var fillColor = hasLowBattery
            ? Color.FromArgb(239, 68, 68)
            : (hasOnline ? Color.FromArgb(22, 163, 74) : Color.FromArgb(148, 163, 184));
        using (var fillBrush = new SolidBrush(fillColor))
        {
            var fillW = Math.Max(2f, (bodyW - pad * 2) * (hasLowBattery ? 0.28f : 0.78f));
            var fillH = Math.Max(2f, bodyH - pad * 2);
            using var fillPath = CreateRoundedRect(new RectangleF(bodyX + pad, bodyY + pad, fillW, fillH), Math.Max(1f, radius * 0.45f));
            g.FillPath(fillBrush, fillPath);
        }

        // 低电量右上角红点警示
        if (hasLowBattery)
        {
            var dot = Math.Max(5f, size * 0.30f);
            using var alertBrush = new SolidBrush(Color.FromArgb(239, 68, 68));
            g.FillEllipse(alertBrush, size - dot - 0.5f, 0.5f, dot, dot);
        }

        return BitmapToOwnedIcon(bmp);
    }

    private static GraphicsPath CreateRoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        if (d <= 0.1f)
        {
            path.AddRectangle(rect);
            return path;
        }

        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Icon BitmapToOwnedIcon(Bitmap bmp)
    {
        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
    }
}
