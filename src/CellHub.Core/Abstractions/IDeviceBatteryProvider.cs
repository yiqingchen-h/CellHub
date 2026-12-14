using CellHub.Core.Models;

namespace CellHub.Core.Abstractions;

/// <summary>
/// 统一外设电量采集驱动接口（内置驱动、JSON 规则引擎、JS 插件、.NET DLL 插件均实现此契约）
/// </summary>
public interface IDeviceBatteryProvider : IDisposable
{
    /// <summary>驱动/扩展唯一标识</summary>
    string Id { get; }

    /// <summary>显示名称</summary>
    string Name { get; }

    /// <summary>描述说明</summary>
    string Description { get; }

    /// <summary>版本号</summary>
    string Version { get; }

    /// <summary>作者</summary>
    string Author { get; }

    /// <summary>扩展来源类型</summary>
    ExtensionKind Kind { get; }

    /// <summary>是否支持主动事件推送（如 BLE Notify / 广播监听）</summary>
    bool SupportsPushEvents => false;

    /// <summary>当驱动收到被动广播或推送更新时触发</summary>
    event EventHandler<BatterySnapshot>? SnapshotPushed;

    /// <summary>启动后台被动监听（如 BLE 广播、通知订阅）；不支持推送的驱动可为空操作</summary>
    Task StartListeningAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>停止后台被动监听</summary>
    Task StopListeningAsync() => Task.CompletedTask;

    /// <summary>执行一次主动电量探测，返回当前发现的所有设备快照</summary>
    Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken);
}
