using System.Runtime.InteropServices;
using System.Windows.Interop;
using CellHub.App.ViewModels;
using Wpf.Ui.Controls;

namespace CellHub.App.Views;

public partial class ManagementWindow : FluentWindow
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);



    public ManagementWindow(ManagementViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        IsVisibleChanged += (_, _) => viewModel.IsWindowVisible = IsVisible;
    }

    public void OpenTab(int tabIndex)
    {
        if (DataContext is ManagementViewModel vm)
        {
            var wasSameTab = vm.SelectedTabIndex == tabIndex;
            vm.RefreshDeviceList();
            if (tabIndex == 1 && wasSameTab) vm.RefreshExtensionsList();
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

    public void ForceClose() => Close();
}
