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

    private DateTime _lastHiddenAt = DateTime.MinValue;

    public FlyoutWindow(FlyoutViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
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
            HideFlyout();
            return;
        }

        if ((DateTime.UtcNow - _lastHiddenAt).TotalMilliseconds < 220)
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
        Activate();
    }

    public void HideFlyout()
    {
        if (!IsVisible) return;
        _lastHiddenAt = DateTime.UtcNow;
        Hide();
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
        HideFlyout();
    }
}
