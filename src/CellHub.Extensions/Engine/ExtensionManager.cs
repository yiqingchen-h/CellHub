using System.Collections.Concurrent;
using System.Text.Json;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using CellHub.Core.Rules;
using CellHub.Extensions.NativePlugins;
using CellHub.Extensions.Rules;
using CellHub.Extensions.Scripting;

namespace CellHub.Extensions.Engine;

/// <summary>
/// 扩展（L1 JSON 规则 + L2 JS/DLL 插件 + 内置驱动）全生命周期管理器与目录热重载中心
/// </summary>
public sealed class ExtensionManager : IExtensionManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly IReadOnlyList<IDeviceBatteryProvider> _builtInProviders;
    private readonly IHidTransport _hid;
    private readonly IBluetoothTransport _bluetooth;
    private readonly IStorageService _storage;
    private readonly string? _builtInRulesSeedDir;
    private readonly string? _builtInPluginsSeedDir;
    private readonly DotNetPluginLoader _dotNetLoader = new();

    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private readonly ConcurrentQueue<ExtensionLogEntry> _logs = new();
    private readonly List<IDeviceBatteryProvider> _loadedExternalProviders = new();
    private readonly Dictionary<string, ExtensionInfo> _extensionMap = new(StringComparer.OrdinalIgnoreCase);

    private List<IDeviceBatteryProvider> _activeProviders = new();
    private HashSet<string> _disabledIds = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _rulesWatcher;
    private FileSystemWatcher? _pluginsWatcher;
    private Timer? _debounceTimer;
    private bool _disposed;

    public string RulesDirectory { get; }
    public string PluginsDirectory { get; }

    public IReadOnlyList<IDeviceBatteryProvider> ActiveProviders => _activeProviders;

    public IReadOnlyList<ExtensionInfo> Extensions
    {
        get
        {
            lock (_extensionMap)
            {
                return _extensionMap.Values
                    .OrderBy(e => e.Kind)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
    }

    public IReadOnlyList<ExtensionLogEntry> RecentLogs => _logs.Reverse().ToList();

    public event EventHandler? ExtensionsChanged;

    public ExtensionManager(
        string rulesDirectory,
        string pluginsDirectory,
        IEnumerable<IDeviceBatteryProvider> builtInProviders,
        IHidTransport hid,
        IBluetoothTransport bluetooth,
        IStorageService storage,
        string? builtInRulesSeedDir = null,
        string? builtInPluginsSeedDir = null)
    {
        RulesDirectory = rulesDirectory;
        PluginsDirectory = pluginsDirectory;
        _builtInProviders = builtInProviders.ToList();
        _hid = hid;
        _bluetooth = bluetooth;
        _storage = storage;
        _builtInRulesSeedDir = builtInRulesSeedDir;
        _builtInPluginsSeedDir = builtInPluginsSeedDir;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(RulesDirectory);
        Directory.CreateDirectory(PluginsDirectory);

        EnsureSchemaAndSeedFiles();

        var settings = await _storage.LoadSettingsAsync(cancellationToken);
        _disabledIds = new HashSet<string>(settings.DisabledExtensionIds, StringComparer.OrdinalIgnoreCase);

        await ReloadAllAsync(cancellationToken);
        SetupFileWatchers();
    }

    public async Task ReloadAllAsync(CancellationToken cancellationToken = default)
    {
        await _reloadGate.WaitAsync(cancellationToken);
        try
        {
            // 释放旧的外部插件实例
            foreach (var old in _loadedExternalProviders)
            {
                try
                {
                    await old.StopListeningAsync();
                    old.Dispose();
                }
                catch
                {
                    // 忽略单个插件销毁异常
                }
            }

            _loadedExternalProviders.Clear();
            _dotNetLoader.UnloadAll();

            var newMap = new Dictionary<string, ExtensionInfo>(StringComparer.OrdinalIgnoreCase);
            var newActive = new List<IDeviceBatteryProvider>();

            // 1) 注册内置驱动
            foreach (var provider in _builtInProviders)
            {
                var enabled = !_disabledIds.Contains(provider.Id);
                newMap[provider.Id] = new ExtensionInfo
                {
                    Id = provider.Id,
                    Name = provider.Name,
                    Description = provider.Description,
                    Version = provider.Version,
                    Author = provider.Author,
                    Kind = ExtensionKind.BuiltIn,
                    IsEnabled = enabled
                };

                if (enabled)
                {
                    newActive.Add(provider);
                }
            }

            // 2) 加载 L1 声明式 JSON 规则（data/rules/*.json）
            LoadJsonRules(newMap, newActive);

            // 3) 加载 L2 JS 脚本插件（data/plugins/*.js）
            LoadJsPlugins(newMap, newActive);

            // 4) 加载 L2 原生 .NET DLL 插件（data/plugins/*.dll）
            LoadDotNetPlugins(newMap, newActive);

            lock (_extensionMap)
            {
                // 同一驱动热重载后保留本次运行的统计，不持久化到数据库。
                foreach (var (id, info) in newMap)
                    if (_extensionMap.TryGetValue(id, out var old)) info.Stats = old.Stats;
                _extensionMap.Clear();
                foreach (var kv in newMap)
                {
                    _extensionMap[kv.Key] = kv.Value;
                }
            }

            _activeProviders = newActive;
            AppendLog("ExtensionManager", "INFO", $"热加载完成：共发现 {newMap.Count} 个驱动/扩展，已启用 {newActive.Count} 个。");
        }
        finally
        {
            _reloadGate.Release();
        }

        ExtensionsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetExtensionEnabledAsync(string extensionId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (enabled)
        {
            _disabledIds.Remove(extensionId);
        }
        else
        {
            _disabledIds.Add(extensionId);
        }

        var settings = await _storage.LoadSettingsAsync(cancellationToken);
        settings.DisabledExtensionIds = _disabledIds.ToList();
        await _storage.SaveSettingsAsync(settings, cancellationToken);

        await ReloadAllAsync(cancellationToken);
    }

    public void AppendLog(string sourceId, string level, string message)
    {
        _logs.Enqueue(new ExtensionLogEntry(DateTimeOffset.UtcNow, sourceId, level, message));
        while (_logs.Count > 300)
        {
            _logs.TryDequeue(out _);
        }
    }

    public void ReportRunResult(string extensionId, int matchedDevices, string? error)
    {
        lock (_extensionMap)
        {
            if (_extensionMap.TryGetValue(extensionId, out var info))
            {
                info.MatchedDeviceCount = matchedDevices;
                info.LastRunUtc = DateTimeOffset.UtcNow;
                info.HasError = !string.IsNullOrWhiteSpace(error);
                info.LastError = error;
            }
        }
    }

    private void LoadJsonRules(
        Dictionary<string, ExtensionInfo> map,
        List<IDeviceBatteryProvider> active)
    {
        if (!Directory.Exists(RulesDirectory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(RulesDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Equals(HidRuleSchemaProvider.SchemaFileName, StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".schema.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var json = File.ReadAllText(file);
                var rule = JsonSerializer.Deserialize<HidRuleDefinition>(json, JsonOptions);
                if (rule is null)
                {
                    throw new InvalidOperationException("JSON 反序列化结果为空");
                }

                var validationErrors = HidRuleValidator.Validate(rule);
                if (validationErrors.Count > 0)
                {
                    var errText = string.Join("；", validationErrors);
                    var brokenId = string.IsNullOrWhiteSpace(rule.Id) ? $"rule.invalid.{fileName}" : rule.Id;
                    map[brokenId] = new ExtensionInfo
                    {
                        Id = brokenId,
                        Name = string.IsNullOrWhiteSpace(rule.Name) ? fileName : rule.Name,
                        Description = rule.Description,
                        Version = rule.Version,
                        Author = rule.Author,
                        Kind = ExtensionKind.JsonRule,
                        SourcePath = file,
                        IsEnabled = false,
                        HasError = true,
                        LastError = errText
                    };
                    AppendLog(fileName, "WARN", $"规则校验未通过：{errText}");
                    continue;
                }

                var enabled = rule.Enabled && !_disabledIds.Contains(rule.Id);
                var provider = new JsonRuleDeviceProvider(rule, file, _hid);
                _loadedExternalProviders.Add(provider);

                map[rule.Id] = new ExtensionInfo
                {
                    Id = rule.Id,
                    Name = rule.Name,
                    Description = rule.Description,
                    Version = rule.Version,
                    Author = rule.Author,
                    Kind = ExtensionKind.JsonRule,
                    SourcePath = file,
                    IsEnabled = enabled
                };

                if (enabled)
                {
                    active.Add(provider);
                }
            }
            catch (Exception ex)
            {
                var errId = $"rule.error.{fileName}";
                map[errId] = new ExtensionInfo
                {
                    Id = errId,
                    Name = fileName,
                    Kind = ExtensionKind.JsonRule,
                    SourcePath = file,
                    IsEnabled = false,
                    HasError = true,
                    LastError = ex.Message
                };
                AppendLog(fileName, "ERROR", $"解析 JSON 规则失败：{ex.Message}");
            }
        }
    }

    private void LoadJsPlugins(
        Dictionary<string, ExtensionInfo> map,
        List<IDeviceBatteryProvider> active)
    {
        if (!Directory.Exists(PluginsDirectory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(PluginsDirectory, "*.js", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(file);
            // 以 .sample.js 或 .disabled.js 结尾的模板文件默认不执行，方便用户参考
            if (fileName.EndsWith(".sample.js", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".disabled.js", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var source = File.ReadAllText(file);
                var provider = JsPluginProvider.LoadFromSource(file, source, _hid, _bluetooth, AppendLog);
                _loadedExternalProviders.Add(provider);

                var enabled = !_disabledIds.Contains(provider.Id);
                map[provider.Id] = new ExtensionInfo
                {
                    Id = provider.Id,
                    Name = provider.Name,
                    Description = provider.Description,
                    Version = provider.Version,
                    Author = provider.Author,
                    Kind = ExtensionKind.JsPlugin,
                    SourcePath = file,
                    IsEnabled = enabled
                };

                if (enabled)
                {
                    active.Add(provider);
                }
            }
            catch (Exception ex)
            {
                var errId = $"plugin.js.error.{fileName}";
                map[errId] = new ExtensionInfo
                {
                    Id = errId,
                    Name = fileName,
                    Kind = ExtensionKind.JsPlugin,
                    SourcePath = file,
                    IsEnabled = false,
                    HasError = true,
                    LastError = ex.Message
                };
                AppendLog(fileName, "ERROR", $"加载 JS 插件失败：{ex.Message}");
            }
        }
    }

    private void LoadDotNetPlugins(
        Dictionary<string, ExtensionInfo> map,
        List<IDeviceBatteryProvider> active)
    {
        var loaded = _dotNetLoader.LoadFromDirectory(PluginsDirectory, _hid, _bluetooth, AppendLog);
        foreach (var (provider, path) in loaded)
        {
            _loadedExternalProviders.Add(provider);
            var enabled = !_disabledIds.Contains(provider.Id);

            map[provider.Id] = new ExtensionInfo
            {
                Id = provider.Id,
                Name = provider.Name,
                Description = provider.Description,
                Version = provider.Version,
                Author = provider.Author,
                Kind = ExtensionKind.DotNetPlugin,
                SourcePath = path,
                IsEnabled = enabled
            };

            if (enabled)
            {
                active.Add(provider);
            }
        }
    }

    private void EnsureSchemaAndSeedFiles()
    {
        try
        {
            var schemaPath = Path.Combine(RulesDirectory, HidRuleSchemaProvider.SchemaFileName);
            File.WriteAllText(schemaPath, HidRuleSchemaProvider.SchemaJson);

            CopySeedDirectory(_builtInRulesSeedDir, RulesDirectory);
            CopySeedDirectory(_builtInPluginsSeedDir, PluginsDirectory);
        }
        catch (Exception ex)
        {
            AppendLog("ExtensionManager", "WARN", $"释放内置规则/插件模板时发生警告：{ex.Message}");
        }
    }

    private static void CopySeedDirectory(string? sourceDir, string targetDir)
    {
        if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
        {
            return;
        }

        foreach (var srcFile in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(targetDir, Path.GetFileName(srcFile));
            if (!File.Exists(destFile))
            {
                File.Copy(srcFile, destFile, overwrite: false);
            }
        }
    }

    private void SetupFileWatchers()
    {
        _rulesWatcher = CreateWatcher(RulesDirectory, "*.json");
        _pluginsWatcher = CreateWatcher(PluginsDirectory, "*.*");
    }

    private FileSystemWatcher CreateWatcher(string path, string filter)
    {
        var watcher = new FileSystemWatcher(path, filter)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };

        FileSystemEventHandler onChanged = (_, e) =>
        {
            if (e.Name?.Equals(HidRuleSchemaProvider.SchemaFileName, StringComparison.OrdinalIgnoreCase) == true)
            {
                return;
            }

            ScheduleDebouncedReload();
        };

        watcher.Created += onChanged;
        watcher.Changed += onChanged;
        watcher.Deleted += onChanged;
        watcher.Renamed += (_, _) => ScheduleDebouncedReload();
        return watcher;
    }

    private void ScheduleDebouncedReload()
    {
        if (_disposed) return;

        _debounceTimer?.Dispose();
        _debounceTimer = new Timer(_ =>
        {
            if (!_disposed)
            {
                _ = Task.Run(() => ReloadAllAsync(CancellationToken.None));
            }
        }, null, 800, Timeout.Infinite);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _debounceTimer?.Dispose();
        _rulesWatcher?.Dispose();
        _pluginsWatcher?.Dispose();

        foreach (var provider in _loadedExternalProviders)
        {
            try { provider.Dispose(); } catch { }
        }

        _dotNetLoader.Dispose();
        _reloadGate.Dispose();
    }
}
