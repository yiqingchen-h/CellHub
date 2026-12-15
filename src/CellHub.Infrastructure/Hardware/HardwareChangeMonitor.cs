using CellHub.Core.Abstractions;
using HidSharp;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace CellHub.Infrastructure.Hardware;

public sealed class HardwareChangeMonitor : IDisposable
{
    private readonly List<DeviceWatcher> _watchers = new();
    private readonly Func<RefreshScope, CancellationToken, Task> _refresh;
    private readonly Action<Exception> _error;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Timer _timer;
    private RefreshScope _pending;
    private bool _hid;
    private bool _refreshing;

    public HardwareChangeMonitor(Func<RefreshScope, CancellationToken, Task> refresh, Action<Exception> error)
    {
        _refresh = refresh;
        _error = error;
        _timer = new Timer(Flush);
    }

    public void Start()
    {
        try { DeviceList.Local.Changed += UsbChanged; _hid = true; }
        catch (Exception ex) { _error(ex); }
        Watch(() => BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected));
        Watch(() => BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected));
    }

    private void Watch(Func<string> selector)
    {
        try
        {
            var watcher = DeviceInformation.CreateWatcher(selector());
            // 忽略初始清单，连接状态筛选器会将后续连接变化转为增删事件。
            watcher.Added += (w, _) => { if (w.Status == DeviceWatcherStatus.EnumerationCompleted) Signal(RefreshScope.Bluetooth); };
            watcher.Removed += (_, _) => Signal(RefreshScope.Bluetooth);
            watcher.Updated += (_, _) => { };
            watcher.Start();
            _watchers.Add(watcher);
        }
        catch (Exception ex) { _error(ex); }
    }

    private void UsbChanged(object? sender, EventArgs e) => Signal(RefreshScope.Usb);
    public void Signal(RefreshScope scope)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            _pending |= scope;
            _timer.Change(500, Timeout.Infinite);
        }
    }

    private async void Flush(object? state)
    {
        RefreshScope scope;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || _pending == 0 || _refreshing) return;
            _refreshing = true;
            scope = _pending;
            _pending = 0;
        }
        try { await _refresh(scope, _stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { _error(ex); }
        finally
        {
            lock (_gate)
            {
                _refreshing = false;
                if (_pending != 0 && !_stop.IsCancellationRequested) _timer.Change(500, Timeout.Infinite);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate) { _stop.Cancel(); _timer.Dispose(); }
        if (_hid) DeviceList.Local.Changed -= UsbChanged;
        foreach (var watcher in _watchers)
            try { watcher.Stop(); } catch (Exception ex) { _error(ex); }
    }
}
