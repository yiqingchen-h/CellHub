using System.Globalization;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using Jint;
using Jint.Native;
using Jint.Native.Array;
using Jint.Native.Object;

namespace CellHub.Extensions.Scripting;

/// <summary>
/// L2 内置 JavaScript 插件驱动（基于 Jint，沙箱隔离、超时与语句数保护、零外部运行环境依赖）
/// </summary>
public sealed class JsPluginProvider : IDeviceBatteryProvider
{
    private readonly string _scriptSource;
    private readonly IHidTransport _hid;
    private readonly IBluetoothTransport _bluetooth;
    private readonly Action<string, string, string> _logger;

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public string Version { get; }
    public string Author { get; }
    public ExtensionKind Kind => ExtensionKind.JsPlugin;
    public string SourceFilePath { get; }

    public event EventHandler<BatterySnapshot>? SnapshotPushed
    {
        add { }
        remove { }
    }

    private JsPluginProvider(
        string sourceFilePath,
        string scriptSource,
        string id,
        string name,
        string description,
        string version,
        string author,
        IHidTransport hid,
        IBluetoothTransport bluetooth,
        Action<string, string, string> logger)
    {
        SourceFilePath = sourceFilePath;
        _scriptSource = scriptSource;
        Id = id;
        Name = name;
        Description = description;
        Version = version;
        Author = author;
        _hid = hid;
        _bluetooth = bluetooth;
        _logger = logger;
    }

    /// <summary>
    /// 从源码编译并读取插件 manifest 元信息
    /// </summary>
    public static JsPluginProvider LoadFromSource(
        string sourceFilePath,
        string scriptSource,
        IHidTransport hid,
        IBluetoothTransport bluetooth,
        Action<string, string, string> logger)
    {
        using var engine = CreateSandboxedEngine(TimeSpan.FromSeconds(2));
        engine.Execute(scriptSource);

        // 兼容 const / let / var 声明的全局 manifest 与 poll（ES6 词法作用域）
        var manifestVal = engine.Evaluate("typeof manifest !== 'undefined' ? manifest : undefined");
        if (manifestVal is not ObjectInstance manifestObj)
        {
            throw new InvalidOperationException("JS 插件必须定义全局对象 const manifest = { id, name, ... }");
        }

        var pollVal = engine.Evaluate("typeof poll === 'function' ? poll : undefined");
        if (!pollVal.IsObject())
        {
            throw new InvalidOperationException("JS 插件必须定义 function poll(api) 函数");
        }

        var fallbackId = "plugin.js." + Path.GetFileNameWithoutExtension(sourceFilePath);
        var id = GetStringProp(manifestObj, "id", fallbackId);
        var name = GetStringProp(manifestObj, "name", Path.GetFileNameWithoutExtension(sourceFilePath));
        var desc = GetStringProp(manifestObj, "description", string.Empty);
        var version = GetStringProp(manifestObj, "version", "1.0.0");
        var author = GetStringProp(manifestObj, "author", "Community");

        return new JsPluginProvider(sourceFilePath, scriptSource, id, name, desc, version, author, hid, bluetooth, logger);
    }

    public Task<IReadOnlyList<BatterySnapshot>> PollAsync(CancellationToken cancellationToken)
    {
        return Task.Run<IReadOnlyList<BatterySnapshot>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var engine = CreateSandboxedEngine(TimeSpan.FromSeconds(5), cancellationToken);
            var hostApi = new JsPluginHostApi(Id, _hid, _bluetooth, _logger);
            engine.SetValue("cellhub", hostApi);
            engine.Execute(_scriptSource);

            var pollFn = engine.Evaluate("poll");
            var resultVal = engine.Invoke(pollFn, hostApi);
            return ConvertJsResult(resultVal);
        }, cancellationToken);
    }

    private IReadOnlyList<BatterySnapshot> ConvertJsResult(JsValue resultVal)
    {
        var list = new List<BatterySnapshot>();
        if (resultVal.IsNull() || resultVal.IsUndefined())
        {
            return list;
        }

        IEnumerable<JsValue> items;
        if (resultVal is JsArray arr)
        {
            items = arr;
        }
        else if (resultVal is ObjectInstance single)
        {
            items = new JsValue[] { single };
        }
        else
        {
            return list;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var item in items)
        {
            if (item is not ObjectInstance obj)
            {
                continue;
            }

            var rawDeviceId = GetStringProp(obj, "deviceId", string.Empty);
            var rawName = GetStringProp(obj, "name", Name);
            if (string.IsNullOrWhiteSpace(rawDeviceId))
            {
                rawDeviceId = $"{Id}:{rawName}";
            }

            var vendor = GetNullableStringProp(obj, "vendor");
            var category = ParseEnum(GetStringProp(obj, "category", "Other"), DeviceCategory.Other);
            var transport = ParseEnum(GetStringProp(obj, "transport", "UsbReceiver24G"), TransportType.UsbReceiver24G);
            var isOnline = GetBoolProp(obj, "isOnline", true);

            var components = ParseComponents(obj);
            if (components.Count == 0)
            {
                continue;
            }

            list.Add(new BatterySnapshot
            {
                DeviceId = rawDeviceId.StartsWith("js:", StringComparison.OrdinalIgnoreCase) ? rawDeviceId : $"js:{rawDeviceId}",
                ProviderId = Id,
                RawName = rawName,
                VendorName = vendor,
                Category = category,
                Transport = transport,
                IsOnline = isOnline,
                TimestampUtc = now,
                Components = components
            });
        }

        return list;
    }

    private static List<BatteryComponent> ParseComponents(ObjectInstance deviceObj)
    {
        var components = new List<BatteryComponent>();
        var compProp = deviceObj.Get("components");

        if (compProp is JsArray compArr)
        {
            foreach (var elem in compArr)
            {
                if (elem is not ObjectInstance cObj)
                {
                    continue;
                }

                var role = ParseEnum(GetStringProp(cObj, "role", "Main"), BatteryComponentRole.Main);
                var label = GetStringProp(cObj, "label", "主电池");
                var pct = GetNullableIntProp(cObj, "percentage");
                var mv = GetNullableIntProp(cObj, "voltageMv");
                var charging = ParseEnum(GetStringProp(cObj, "charging", "Unknown"), ChargingState.Unknown);
                var available = GetBoolProp(cObj, "isAvailable", pct.HasValue);

                components.Add(new BatteryComponent
                {
                    Role = role,
                    Label = label,
                    Percentage = pct.HasValue ? Math.Clamp(pct.Value, 0, 100) : null,
                    VoltageMillivolts = mv,
                    ChargingState = charging,
                    IsAvailable = available
                });
            }
        }
        else
        {
            // 简写兼容：直接在设备对象上返回 percentage / charging
            var simplePct = GetNullableIntProp(deviceObj, "percentage");
            if (simplePct.HasValue)
            {
                var charging = ParseEnum(GetStringProp(deviceObj, "charging", "Unknown"), ChargingState.Unknown);
                components.Add(new BatteryComponent
                {
                    Role = BatteryComponentRole.Main,
                    Label = "主电池",
                    Percentage = Math.Clamp(simplePct.Value, 0, 100),
                    ChargingState = charging,
                    IsAvailable = true
                });
            }
        }

        return components;
    }

    private static Jint.Engine CreateSandboxedEngine(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return new Jint.Engine(options =>
        {
            options.TimeoutInterval(timeout);
            options.MaxStatements(50_000);
            options.LimitMemory(16 * 1024 * 1024);
            options.LimitRecursion(64);
            if (cancellationToken.CanBeCanceled)
            {
                options.CancellationToken(cancellationToken);
            }
        });
    }

    private static string GetStringProp(ObjectInstance obj, string key, string fallback)
    {
        var val = obj.Get(key);
        return val.IsNull() || val.IsUndefined() ? fallback : val.ToString();
    }

    private static string? GetNullableStringProp(ObjectInstance obj, string key)
    {
        var val = obj.Get(key);
        return val.IsNull() || val.IsUndefined() ? null : val.ToString();
    }

    private static bool GetBoolProp(ObjectInstance obj, string key, bool fallback)
    {
        var val = obj.Get(key);
        if (val.IsBoolean()) return val.AsBoolean();
        return fallback;
    }

    private static int? GetNullableIntProp(ObjectInstance obj, string key)
    {
        var val = obj.Get(key);
        if (val.IsNumber())
        {
            return (int)Math.Round(val.AsNumber(), MidpointRounding.AwayFromZero);
        }

        if (val.IsString() && int.TryParse(val.AsString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static TEnum ParseEnum<TEnum>(string text, TEnum fallback) where TEnum : struct, Enum
    {
        return Enum.TryParse<TEnum>(text, ignoreCase: true, out var parsed) ? parsed : fallback;
    }

    public void Dispose()
    {
    }
}
