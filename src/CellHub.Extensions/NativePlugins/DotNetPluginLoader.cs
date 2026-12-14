using System.Reflection;
using System.Runtime.Loader;
using CellHub.Core.Abstractions;

namespace CellHub.Extensions.NativePlugins;

/// <summary>
/// 可卸载的 .NET 插件程序集加载上下文（内存流加载，不锁定磁盘上的 DLL，支持热更新）
/// </summary>
internal sealed class CollectiblePluginLoadContext : AssemblyLoadContext
{
    public CollectiblePluginLoadContext(string name) : base(name, isCollectible: true)
    {
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // CellHub.Core 等契约程序集回退到默认上下文，保证接口类型一致
        return null;
    }
}

/// <summary>
/// L2 原生 .NET DLL 插件加载器
/// </summary>
public sealed class DotNetPluginLoader : IDisposable
{
    private readonly List<CollectiblePluginLoadContext> _contexts = new();

    public IReadOnlyList<(IDeviceBatteryProvider Provider, string SourcePath)> LoadFromDirectory(
        string pluginsDirectory,
        IHidTransport hid,
        IBluetoothTransport bluetooth,
        Action<string, string, string> logger)
    {
        UnloadAll();
        var results = new List<(IDeviceBatteryProvider, string)>();

        if (!Directory.Exists(pluginsDirectory))
        {
            return results;
        }

        foreach (var dllPath in Directory.EnumerateFiles(pluginsDirectory, "*.dll", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var rawBytes = File.ReadAllBytes(dllPath);
                var ctx = new CollectiblePluginLoadContext(Path.GetFileNameWithoutExtension(dllPath));
                using var ms = new MemoryStream(rawBytes);
                var asm = ctx.LoadFromStream(ms);

                var providerTypes = asm.GetTypes()
                    .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IDeviceBatteryProvider).IsAssignableFrom(t))
                    .ToList();

                if (providerTypes.Count == 0)
                {
                    ctx.Unload();
                    continue;
                }

                _contexts.Add(ctx);

                foreach (var type in providerTypes)
                {
                    var instance = CreateProviderInstance(type, hid, bluetooth);
                    if (instance is not null)
                    {
                        results.Add((instance, dllPath));
                        logger(instance.Id, "INFO", $"成功加载 .NET 原生插件：{instance.Name} ({Path.GetFileName(dllPath)})");
                    }
                }
            }
            catch (Exception ex)
            {
                logger(Path.GetFileName(dllPath), "ERROR", $"加载 .NET DLL 插件失败：{ex.Message}");
            }
        }

        return results;
    }

    private static IDeviceBatteryProvider? CreateProviderInstance(
        Type type,
        IHidTransport hid,
        IBluetoothTransport bluetooth)
    {
        var ctorBoth = type.GetConstructor(new[] { typeof(IHidTransport), typeof(IBluetoothTransport) });
        if (ctorBoth is not null)
        {
            return (IDeviceBatteryProvider)ctorBoth.Invoke(new object[] { hid, bluetooth });
        }

        var ctorHid = type.GetConstructor(new[] { typeof(IHidTransport) });
        if (ctorHid is not null)
        {
            return (IDeviceBatteryProvider)ctorHid.Invoke(new object[] { hid });
        }

        var ctorBt = type.GetConstructor(new[] { typeof(IBluetoothTransport) });
        if (ctorBt is not null)
        {
            return (IDeviceBatteryProvider)ctorBt.Invoke(new object[] { bluetooth });
        }

        var ctorEmpty = type.GetConstructor(Type.EmptyTypes);
        if (ctorEmpty is not null)
        {
            return (IDeviceBatteryProvider)ctorEmpty.Invoke(Array.Empty<object>());
        }

        return null;
    }

    public void UnloadAll()
    {
        foreach (var ctx in _contexts)
        {
            try
            {
                ctx.Unload();
            }
            catch
            {
                // 忽略卸载异常
            }
        }

        _contexts.Clear();
    }

    public void Dispose()
    {
        UnloadAll();
    }
}
