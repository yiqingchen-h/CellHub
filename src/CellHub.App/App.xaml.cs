using System.IO;
using System.Windows;
using CellHub.App.Services;
using CellHub.App.Themes;
using CellHub.App.ViewModels;
using CellHub.App.Views;
using CellHub.Core.Abstractions;
using CellHub.Extensions.Engine;
using CellHub.Infrastructure.Hardware;
using CellHub.Infrastructure.Providers;
using CellHub.Infrastructure.Services;
using CellHub.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Wpf.Ui.Appearance;

namespace CellHub.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private ServiceProvider? _services;
    private TrayIconService? _tray;
    private FlyoutWindow? _flyout;
    private ManagementWindow? _management;
    private IDeviceRegistry? _registry;
    private AppPaths? _paths;
    private int _trayUpdateQueued;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrashLog("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrashLog("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        // 单实例保护，防止重复启动多个托盘进程
        _singleInstanceMutex = new Mutex(true, "Local\\CellHub_SingleInstance_Mutex", out var createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        var isSilentStart = e.Args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));

        try
        {
            ConfigureServices();

            _paths = _services!.GetRequiredService<AppPaths>();
            _registry = _services!.GetRequiredService<IDeviceRegistry>();
            _tray = _services!.GetRequiredService<TrayIconService>();
            _flyout = _services!.GetRequiredService<FlyoutWindow>();
            _management = _services!.GetRequiredService<ManagementWindow>();

            var flyoutVm = _services!.GetRequiredService<FlyoutViewModel>();
            var managementVm = _services!.GetRequiredService<ManagementViewModel>();

            flyoutVm.RequestOpenManagementTab += (_, tab) =>
            {
                _flyout.HideFlyout();
                _management.OpenTab(tab);
            };

            flyoutVm.RequestOpenAnalyticsForGroup += (_, groupKey) =>
            {
                _flyout.HideFlyout();
                _management.OpenAnalyticsForGroup(groupKey);
            };

            managementVm.ThemeApplyRequested += (_, theme) => ApplyTheme(theme);

            // 全部使用非阻塞 BeginInvoke，杜绝 WinForms NotifyIcon 回调重入或与后台线程形成 Dispatcher 死锁
            _tray.LeftClick += (_, _) => Dispatcher.BeginInvoke(() => _flyout.ToggleNearTray());
            _tray.RefreshRequested += (_, _) => _ = Task.Run(() => _registry.RefreshNowAsync());
            _tray.OpenManagementRequested += (_, _) => Dispatcher.BeginInvoke(() => _management.OpenTab(0));
            _tray.OpenProbeRequested += (_, _) => Dispatcher.BeginInvoke(() => _management.OpenTab(2));
            _tray.ExitRequested += (_, _) => Dispatcher.BeginInvoke(ShutdownApplication);

            _registry.DevicesChanged += (_, _) => ScheduleTrayUpdate();
            _registry.SettingsChanged += (_, _) => ScheduleTrayUpdate();

            // 将数据库恢复与插件加载放到后台线程池执行，绝不阻塞 UI 消息泵
            await Task.Run(() => _registry.InitializeAsync());
            ApplyTheme(_registry.Settings.Theme);
            _tray.UpdateState(_registry.Devices, _registry.Settings);

            if (!isSilentStart)
            {
                _flyout.ToggleNearTray();
            }
        }
        catch (Exception ex)
        {
            WriteCrashLog("OnStartup", ex);
            System.Windows.MessageBox.Show(
                $"CellHub 启动失败：{ex.Message}",
                "CellHub 电芯中枢",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            ShutdownApplication();
        }
    }

    private void ScheduleTrayUpdate()
    {
        if (Interlocked.Exchange(ref _trayUpdateQueued, 1) != 0)
        {
            return;
        }

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _trayUpdateQueued, 0);
            if (_tray is not null && _registry is not null)
            {
                _tray.UpdateState(_registry.Devices, _registry.Settings);
            }
        });
    }

    private void WriteCrashLog(string stage, Exception ex)
    {
        try
        {
            var logDir = _paths?.LogsDirectory ?? Path.Combine(AppContext.BaseDirectory, "data", "logs");
            Directory.CreateDirectory(logDir);
            var logFile = Path.Combine(logDir, "app-error.log");
            File.AppendAllText(logFile, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [{stage}] {ex}\n\n");
        }
        catch
        {
            // 忽略写日志失败
        }
    }

    private void ConfigureServices()
    {
        var sc = new ServiceCollection();

        var paths = new AppPaths();
        paths.EnsureDirectories();
        sc.AddSingleton(paths);

        sc.AddSingleton<IStorageService, SqliteStorageService>();
        sc.AddSingleton<IHidTransport, HidTransport>();
        sc.AddSingleton<IBluetoothTransport, WindowsBluetoothService>();
        sc.AddSingleton<IDeviceProbeService, DeviceProbeService>();

        sc.AddSingleton<TrayIconService>();
        sc.AddSingleton<INotificationService, ToastNotificationService>();

        // 注册首批内置核心采集驱动
        sc.AddSingleton<IDeviceBatteryProvider, StandardBluetoothProvider>();
        sc.AddSingleton<IDeviceBatteryProvider, XInputControllerProvider>();
        sc.AddSingleton<IDeviceBatteryProvider, LogitechHidppProvider>();
        sc.AddSingleton<IDeviceBatteryProvider, RazerBarracudaXProvider>();
        sc.AddSingleton<IDeviceBatteryProvider>(sp =>
        {
            var bt = sp.GetRequiredService<IBluetoothTransport>();
            return new AirPodsBleProvider(bt, () => sp.GetService<IDeviceRegistry>()?.Settings.BleBroadcastMinRssi ?? -75);
        });

        // 注册双层热扩展管理器（自动释出内置规则与 JS 插件模板）
        sc.AddSingleton<IExtensionManager>(sp =>
        {
            var p = sp.GetRequiredService<AppPaths>();
            var builtIns = sp.GetServices<IDeviceBatteryProvider>();
            var hid = sp.GetRequiredService<IHidTransport>();
            var bt = sp.GetRequiredService<IBluetoothTransport>();
            var storage = sp.GetRequiredService<IStorageService>();
            var seedRules = Path.Combine(AppContext.BaseDirectory, "Assets", "BuiltInRules");
            var seedPlugins = Path.Combine(AppContext.BaseDirectory, "Assets", "BuiltInPlugins");
            return new ExtensionManager(p.RulesDirectory, p.PluginsDirectory, builtIns, hid, bt, storage, seedRules, seedPlugins);
        });

        // 注册核心聚合与调度引擎
        sc.AddSingleton<IDeviceRegistry>(sp => new BatteryAggregatorEngine(
            sp.GetRequiredService<IStorageService>(),
            sp.GetRequiredService<IExtensionManager>(),
            sp.GetRequiredService<INotificationService>(),
            StartupManager.SetEnabled));

        sc.AddSingleton<FlyoutViewModel>();
        sc.AddSingleton<ManagementViewModel>();
        sc.AddSingleton<FlyoutWindow>();
        sc.AddSingleton<ManagementWindow>();

        _services = sc.BuildServiceProvider();
    }

    private static void ApplyTheme(string themeSetting)
    {
        var isDark = themeSetting?.ToLowerInvariant() switch
        {
            "light" => false,
            "dark" => true,
            _ => !IsSystemLightTheme()
        };

        ApplicationThemeManager.Apply(isDark ? ApplicationTheme.Dark : ApplicationTheme.Light);
        Material3Palette.Apply(isDark);
    }

    private static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            return val is int i && i != 0;
        }
        catch
        {
            return false;
        }
    }

    private void ShutdownApplication()
    {
        try { _management?.ForceClose(); } catch { }
        try { _flyout?.Close(); } catch { }
        try { _registry?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _services?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }

        Shutdown();
    }
}
