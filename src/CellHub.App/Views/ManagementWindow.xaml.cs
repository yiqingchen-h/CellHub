using System.ComponentModel;
using CellHub.App.ViewModels;
using Wpf.Ui.Controls;

namespace CellHub.App.Views;

public partial class ManagementWindow : FluentWindow
{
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
            vm.SelectedTabIndex = tabIndex;
            vm.RefreshDeviceList();
            vm.RefreshExtensionsList();
            if (tabIndex == 4)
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
