using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using CellHub.App.ViewModels;
using Wpf.Ui.Controls;

namespace CellHub.App.Views;

public partial class ManagementWindow : FluentWindow
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private bool _allowClose;

    public ManagementWindow(ManagementViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    public void OpenTab(int tabIndex)
    {
        if (DataContext is ManagementViewModel vm)
        {
            var wasSameTab = vm.SelectedTabIndex == tabIndex;
            vm.RefreshDeviceList();
            vm.RefreshExtensionsList();
            vm.SelectedTabIndex = tabIndex;
            if (tabIndex == 4 && wasSameTab)
            {
                _ = vm.LoadAnalyticsAsync();
            }
        }

        ShowAndActivate();
    }

    public void OpenAnalyticsForGroup(string groupKey)
    {
        if (DataContext is ManagementViewModel vm)
        {
            vm.RefreshDeviceList();
            vm.SelectAnalyticsGroupAndOpen(groupKey);
        }

        ShowAndActivate();
    }

    private void ShowAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == System.Windows.WindowState.Minimized)
        {
            WindowState = System.Windows.WindowState.Normal;
        }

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

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        // 关闭管理窗口时仅隐藏回后台托盘，不中断电量监控
        e.Cancel = true;
        Hide();
    }
}
