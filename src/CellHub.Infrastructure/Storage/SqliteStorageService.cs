using System.Text.Json;
using CellHub.Core.Abstractions;
using CellHub.Core.Models;
using Microsoft.Data.Sqlite;

namespace CellHub.Infrastructure.Storage;

/// <summary>
/// 基于 SQLite + JSON 配置的持久化存储服务
/// </summary>
public sealed class SqliteStorageService : IStorageService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly AppPaths _paths;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string ConnectionString => $"Data Source={_paths.DatabaseFilePath};Cache=Shared;Default Timeout=5";

    public SqliteStorageService(AppPaths paths)
    {
        _paths = paths;
    }

    private async Task<T> RunDbAsync<T>(Func<SqliteConnection, T> action, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var conn = new SqliteConnection(ConnectionString);
                conn.Open();
                return action(conn);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task RunDbAsync(Action<SqliteConnection> action, CancellationToken cancellationToken)
    {
        return RunDbAsync(conn =>
        {
            action(conn);
            return true;
        }, cancellationToken);
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _paths.EnsureDirectories();

        return RunDbAsync(conn =>
        {
            const string sql = """
                PRAGMA journal_mode=WAL;
                PRAGMA busy_timeout=5000;
                CREATE TABLE IF NOT EXISTS devices (
                    device_id TEXT PRIMARY KEY,
                    provider_id TEXT NOT NULL,
                    raw_name TEXT NOT NULL,
                    vendor_name TEXT,
                    detected_category INTEGER NOT NULL DEFAULT 0,
                    transport INTEGER NOT NULL DEFAULT 0,
                    components_json TEXT NOT NULL,
                    metadata_json TEXT,
                    last_seen_utc TEXT NOT NULL,
                    last_updated_utc TEXT
                );

                CREATE TABLE IF NOT EXISTS device_preferences (
                    device_id TEXT PRIMARY KEY,
                    custom_name TEXT,
                    custom_category INTEGER,
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    is_hidden INTEGER NOT NULL DEFAULT 0,
                    low_battery_threshold INTEGER,
                    mute_notification INTEGER NOT NULL DEFAULT 0,
                    sort_order INTEGER NOT NULL DEFAULT 100,
                    device_group_id TEXT
                );

                CREATE TABLE IF NOT EXISTS battery_history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    device_id TEXT NOT NULL,
                    percentage INTEGER NOT NULL,
                    charging_state INTEGER NOT NULL,
                    timestamp_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_history_device_time
                    ON battery_history(device_id, timestamp_utc);
                """;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();

            cmd.CommandText = "SELECT name FROM pragma_table_info('device_preferences')";
            var columns = new HashSet<string>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) columns.Add(reader.GetString(0));
            if (columns.Contains("merge_mode") && columns.Contains("mute_full_notification")) return;

            // 通过 SQLite 在线备份包含 WAL 的数据，再在同一事务中升级旧偏好。
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM devices) OR EXISTS(SELECT 1 FROM device_preferences) OR EXISTS(SELECT 1 FROM battery_history)";
            if (Convert.ToInt64(cmd.ExecuteScalar()) != 0)
            {
                var path = _paths.DatabaseFilePath + $".before-v12-{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak";
                using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                backup.Open();
                conn.BackupDatabase(backup);
            }
            using var transaction = conn.BeginTransaction();
            cmd.Transaction = transaction;
            foreach (var column in new[] { "mute_full_notification", "merge_mode" })
            {
                if (columns.Contains(column)) continue;
                cmd.CommandText = $"ALTER TABLE device_preferences ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0";
                cmd.ExecuteNonQuery();
                if (column == "merge_mode")
                {
                    cmd.CommandText = "UPDATE device_preferences SET merge_mode=1 WHERE trim(device_group_id) <> ''";
                    cmd.ExecuteNonQuery();
                }
            }
            transaction.Commit();
        }, cancellationToken);
    }

    public async Task<AppSettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        _paths.EnsureDirectories();
        if (!File.Exists(_paths.SettingsFilePath))
        {
            var defaults = new AppSettings();
            await SaveSettingsAsync(defaults, cancellationToken);
            return defaults;
        }

        try
        {
            var json = await File.ReadAllTextAsync(_paths.SettingsFilePath, cancellationToken);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        _paths.EnsureDirectories();
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var tempFile = _paths.SettingsFilePath + ".tmp";
        await File.WriteAllTextAsync(tempFile, json, cancellationToken);
        File.Move(tempFile, _paths.SettingsFilePath, overwrite: true);
    }

    public Task<IReadOnlyDictionary<string, DevicePreference>> LoadAllPreferencesAsync(CancellationToken cancellationToken = default)
    {
        return RunDbAsync<IReadOnlyDictionary<string, DevicePreference>>(ReadPreferencesInternal, cancellationToken);
    }

    public Task<IReadOnlyList<DeviceEntity>> LoadAllDevicesAsync(CancellationToken cancellationToken = default)
    {
        return RunDbAsync<IReadOnlyList<DeviceEntity>>(conn =>
        {
            var prefMap = ReadPreferencesInternal(conn);
            var list = new List<DeviceEntity>();
            using var devCmd = conn.CreateCommand();
            devCmd.CommandText = """
                SELECT device_id, provider_id, raw_name, vendor_name, detected_category,
                       transport, components_json, metadata_json, last_seen_utc, last_updated_utc
                FROM devices;
                """;

            using var reader = devCmd.ExecuteReader();
            while (reader.Read())
            {
                var deviceId = reader.GetString(0);
                var componentsJson = reader.GetString(6);
                var metadataJson = reader.IsDBNull(7) ? null : reader.GetString(7);

                var components = JsonSerializer.Deserialize<List<BatteryComponent>>(componentsJson, JsonOptions)
                    ?? new List<BatteryComponent>();
                var metadata = string.IsNullOrWhiteSpace(metadataJson)
                    ? null
                    : JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson, JsonOptions);

                if (!prefMap.TryGetValue(deviceId, out var pref))
                {
                    pref = new DevicePreference { DeviceId = deviceId };
                }

                list.Add(new DeviceEntity
                {
                    DeviceId = deviceId,
                    ProviderId = reader.GetString(1),
                    RawName = reader.GetString(2),
                    VendorName = reader.IsDBNull(3) ? null : reader.GetString(3),
                    DetectedCategory = (DeviceCategory)reader.GetInt32(4),
                    Transport = (TransportType)reader.GetInt32(5),
                    Components = components,
                    Metadata = metadata,
                    IsOnline = false,
                    LastSeenUtc = DateTimeOffset.Parse(reader.GetString(8)),
                    LastUpdatedUtc = reader.IsDBNull(9) ? null : DateTimeOffset.Parse(reader.GetString(9)),
                    Preference = pref
                });
            }

            return list;
        }, cancellationToken);
    }

    private static Dictionary<string, DevicePreference> ReadPreferencesInternal(SqliteConnection conn)
    {
        var prefMap = new Dictionary<string, DevicePreference>(StringComparer.OrdinalIgnoreCase);
        using var prefCmd = conn.CreateCommand();
        prefCmd.CommandText = """
            SELECT device_id, custom_name, custom_category, is_pinned, is_hidden,
                   low_battery_threshold, mute_notification, sort_order, device_group_id,
                   mute_full_notification, merge_mode
            FROM device_preferences;
            """;

        using var reader = prefCmd.ExecuteReader();
        while (reader.Read())
        {
            var pref = new DevicePreference
            {
                DeviceId = reader.GetString(0),
                CustomName = reader.IsDBNull(1) ? null : reader.GetString(1),
                CustomCategory = reader.IsDBNull(2) ? null : (DeviceCategory)reader.GetInt32(2),
                IsPinned = reader.GetInt32(3) != 0,
                IsHidden = reader.GetInt32(4) != 0,
                LowBatteryThreshold = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                MuteLowBatteryNotification = reader.GetInt32(6) != 0,
                SortOrder = reader.GetInt32(7),
                DeviceGroupId = reader.IsDBNull(8) ? null : reader.GetString(8),
                MergeMode = (MergeMode)reader.GetInt32(10),
                MuteFullBatteryNotification = reader.FieldCount > 9 && !reader.IsDBNull(9) && reader.GetInt32(9) != 0
            };
            prefMap[pref.DeviceId] = pref;
        }

        return prefMap;
    }

    public Task UpsertDeviceStateAsync(DeviceEntity device, CancellationToken cancellationToken = default)
    {
        return RunDbAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO devices (
                    device_id, provider_id, raw_name, vendor_name, detected_category,
                    transport, components_json, metadata_json, last_seen_utc, last_updated_utc
                ) VALUES (
                    $id, $provider, $name, $vendor, $category,
                    $transport, $components, $metadata, $lastSeen, $lastUpdated
                )
                ON CONFLICT(device_id) DO UPDATE SET
                    provider_id = excluded.provider_id,
                    raw_name = excluded.raw_name,
                    vendor_name = excluded.vendor_name,
                    detected_category = excluded.detected_category,
                    transport = excluded.transport,
                    components_json = excluded.components_json,
                    metadata_json = excluded.metadata_json,
                    last_seen_utc = excluded.last_seen_utc,
                    last_updated_utc = excluded.last_updated_utc;
                """;

            cmd.Parameters.AddWithValue("$id", device.DeviceId);
            cmd.Parameters.AddWithValue("$provider", device.ProviderId);
            cmd.Parameters.AddWithValue("$name", device.RawName);
            cmd.Parameters.AddWithValue("$vendor", (object?)device.VendorName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$category", (int)device.DetectedCategory);
            cmd.Parameters.AddWithValue("$transport", (int)device.Transport);
            cmd.Parameters.AddWithValue("$components", JsonSerializer.Serialize(device.Components, JsonOptions));
            cmd.Parameters.AddWithValue("$metadata", device.Metadata is null ? DBNull.Value : JsonSerializer.Serialize(device.Metadata, JsonOptions));
            cmd.Parameters.AddWithValue("$lastSeen", device.LastSeenUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$lastUpdated", device.LastUpdatedUtc?.ToString("O") ?? (object)DBNull.Value);

            cmd.ExecuteNonQuery();
        }, cancellationToken);
    }

    public Task SaveDevicePreferenceAsync(DevicePreference preference, CancellationToken cancellationToken = default)
    {
        return RunDbAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO device_preferences (
                    device_id, custom_name, custom_category, is_pinned, is_hidden,
                    low_battery_threshold, mute_notification, sort_order, device_group_id,
                    mute_full_notification, merge_mode
                ) VALUES (
                    $id, $name, $category, $pinned, $hidden,
                    $threshold, $mute, $sort, $groupId, $muteFull, $mode
                )
                ON CONFLICT(device_id) DO UPDATE SET
                    custom_name = excluded.custom_name,
                    custom_category = excluded.custom_category,
                    is_pinned = excluded.is_pinned,
                    is_hidden = excluded.is_hidden,
                    low_battery_threshold = excluded.low_battery_threshold,
                    mute_notification = excluded.mute_notification,
                    sort_order = excluded.sort_order,
                    device_group_id = excluded.device_group_id,
                    mute_full_notification = excluded.mute_full_notification,
                    merge_mode = excluded.merge_mode;
                """;

            cmd.Parameters.AddWithValue("$id", preference.DeviceId);
            cmd.Parameters.AddWithValue("$name", (object?)preference.CustomName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$category", preference.CustomCategory.HasValue ? (int)preference.CustomCategory.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$pinned", preference.IsPinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$hidden", preference.IsHidden ? 1 : 0);
            cmd.Parameters.AddWithValue("$threshold", preference.LowBatteryThreshold.HasValue ? preference.LowBatteryThreshold.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$mute", preference.MuteLowBatteryNotification ? 1 : 0);
            cmd.Parameters.AddWithValue("$sort", preference.SortOrder);
            cmd.Parameters.AddWithValue("$groupId", (object?)preference.DeviceGroupId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$mode", (int)preference.MergeMode);
            cmd.Parameters.AddWithValue("$muteFull", preference.MuteFullBatteryNotification ? 1 : 0);

            cmd.ExecuteNonQuery();
        }, cancellationToken);
    }

    public Task ClearHistoryAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        return RunDbAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM battery_history WHERE device_id = $id;";
            cmd.Parameters.AddWithValue("$id", deviceId);
            cmd.ExecuteNonQuery();
        }, cancellationToken);
    }

    public Task AppendHistoryPointAsync(
        string deviceId,
        int percentage,
        ChargingState chargingState,
        DateTimeOffset timestampUtc,
        CancellationToken cancellationToken = default)
    {
        return RunDbAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO battery_history (device_id, percentage, charging_state, timestamp_utc)
                VALUES ($id, $pct, $state, $ts);
                """;
            cmd.Parameters.AddWithValue("$id", deviceId);
            cmd.Parameters.AddWithValue("$pct", Math.Clamp(percentage, 0, 100));
            cmd.Parameters.AddWithValue("$state", (int)chargingState);
            cmd.Parameters.AddWithValue("$ts", timestampUtc.ToString("O"));
            cmd.ExecuteNonQuery();
        }, cancellationToken);
    }

    public Task<IReadOnlyList<BatteryHistoryPoint>> QueryHistoryAsync(
        IEnumerable<string> deviceIds,
        DateTimeOffset fromUtc,
        CancellationToken cancellationToken = default)
    {
        var ids = deviceIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<BatteryHistoryPoint>>(Array.Empty<BatteryHistoryPoint>());
        }

        return RunDbAsync<IReadOnlyList<BatteryHistoryPoint>>(conn =>
        {
            var results = new List<BatteryHistoryPoint>();
            var paramNames = ids.Select((_, i) => $"$id{i}").ToList();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id, device_id, percentage, charging_state, timestamp_utc
                FROM battery_history
                WHERE device_id IN ({string.Join(", ", paramNames)})
                  AND timestamp_utc >= $fromUtc
                ORDER BY timestamp_utc ASC;
                """;

            for (var i = 0; i < ids.Count; i++)
            {
                cmd.Parameters.AddWithValue(paramNames[i], ids[i]);
            }

            cmd.Parameters.AddWithValue("$fromUtc", fromUtc.ToString("O"));

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add(new BatteryHistoryPoint(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetInt32(2),
                    (ChargingState)reader.GetInt32(3),
                    DateTimeOffset.Parse(reader.GetString(4))));
            }

            return results;
        }, cancellationToken);
    }

    public Task PruneStaleDevicesAsync(int retentionDays, CancellationToken cancellationToken = default)
    {
        if (retentionDays <= 0)
        {
            return Task.CompletedTask;
        }

        return RunDbAsync(conn =>
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToString("O");
            var historyCutoff = DateTimeOffset.UtcNow.AddDays(-90).ToString("O");
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM devices
                WHERE last_seen_utc < $cutoff
                  AND device_id NOT IN (
                      SELECT device_id FROM device_preferences WHERE is_pinned = 1
                  );
                DELETE FROM battery_history WHERE timestamp_utc < $historyCutoff;
                """;
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            cmd.Parameters.AddWithValue("$historyCutoff", historyCutoff);
            cmd.ExecuteNonQuery();
        }, cancellationToken);
    }
}
