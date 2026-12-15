using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using CellHub.App.ViewModels;

namespace CellHub.App.Views;

public partial class FlyoutWindow : Window
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private DateTime _lastDeactivatedHiddenAt = DateTime.MinValue;

    public FlyoutWindow(FlyoutViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        IsVisibleChanged += (_, _) => viewModel.IsWindowVisible = IsVisible;
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        ApplyWin11RoundedCorners();
    }

    private void ApplyWin11RoundedCorners()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                var pref = DwmwcpRound;
                _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref pref, sizeof(int));
            }
        }
        catch
        {
            // 非 Win11 系统静默忽略
        }
    }

    public void ToggleNearTray()
    {
        if (IsVisible)
        {
            // 若弹窗可见但已被其他窗口遮挡/失焦，点托盘应直接拉回前台，而不是反手隐藏造成“点不动”错觉
            if (!IsActive)
            {
                BringToFront();
                return;
            }

            HideFlyout(fromDeactivate: false);
            return;
        }

        if ((DateTime.UtcNow - _lastDeactivatedHiddenAt).TotalMilliseconds < 180)
        {
            return;
        }

        if (DataContext is FlyoutViewModel vm)
        {
            vm.RebuildList();
            vm.TriggerAutoRefreshIfStale();
        }

        Show();
        ApplyWin11RoundedCorners();
        UpdateLayout();
        PositionNearTaskbar();
        BringToFront();
    }

    public void HideFlyout(bool fromDeactivate = false)
    {
        if (!IsVisible) return;
        if (fromDeactivate)
        {
            _lastDeactivatedHiddenAt = DateTime.UtcNow;
        }

        Hide();
    }

    private void BringToFront()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                _ = SetForegroundWindow(hwnd);
            }
        }
        catch
        {
            // 忽略焦点切换异常
        }

        Activate();
    }

    private void PositionNearTaskbar()
    {
        var workArea = SystemParameters.WorkArea;
        Left = Math.Max(workArea.Left + 12, workArea.Right - ActualWidth - 12);
        Top = Math.Max(workArea.Top + 12, workArea.Bottom - ActualHeight - 12);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 展开/收起休眠折叠区时，弹窗自动锚定在任务栏右下角向上伸缩
        if (IsVisible)
        {
            PositionNearTaskbar();
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        HideFlyout(fromDeactivate: true);
    }
}
