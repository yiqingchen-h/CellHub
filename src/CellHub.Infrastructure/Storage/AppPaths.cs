namespace CellHub.Infrastructure.Storage;

/// <summary>
/// 应用数据路径管理（便携模式优先：默认使用程序目录同级 data/，若目录只读或存在 .use-appdata 标记则切回 %AppData%\CellHub）
/// </summary>
public sealed class AppPaths
{
    public string BaseDirectory { get; }
    public string DataDirectory { get; }
    public string RulesDirectory { get; }
    public string PluginsDirectory { get; }
    public string LogsDirectory { get; }
    public string SettingsFilePath { get; }
    public string DatabaseFilePath { get; }
    public bool IsPortableMode { get; }

    public AppPaths(string? customDataDirectory = null)
    {
        BaseDirectory = AppContext.BaseDirectory;

        if (!string.IsNullOrWhiteSpace(customDataDirectory))
        {
            DataDirectory = Path.GetFullPath(customDataDirectory);
            IsPortableMode = true;
        }
        else
        {
            var useAppDataMarker = Path.Combine(BaseDirectory, ".use-appdata");
            var portableDir = Path.Combine(BaseDirectory, "data");

            if (!File.Exists(useAppDataMarker) && CanWriteDirectory(portableDir))
            {
                DataDirectory = portableDir;
                IsPortableMode = true;
            }
            else
            {
                DataDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "CellHub");
                IsPortableMode = false;
            }
        }

        RulesDirectory = Path.Combine(DataDirectory, "rules");
        PluginsDirectory = Path.Combine(DataDirectory, "plugins");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        SettingsFilePath = Path.Combine(DataDirectory, "appsettings.json");
        DatabaseFilePath = Path.Combine(DataDirectory, "cellhub.db");
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(RulesDirectory);
        Directory.CreateDirectory(PluginsDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    private static bool CanWriteDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write_test_{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
