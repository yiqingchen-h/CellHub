using System.Text.RegularExpressions;

namespace CellHub.Core.Models;

/// <summary>
/// 合并后的逻辑设备视图（将同一台三模外设的 2.4G / 蓝牙 / 有线通道聚合成单一展示单元）
/// </summary>
public sealed record MergedDeviceGroup(
    string GroupKey,
    DeviceEntity Primary,
    IReadOnlyList<DeviceEntity> Members)
{
    /// <summary>组内所有成员是否有自定义别名（优先取主设备，其次取任意成员）</summary>
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Primary.Preference.CustomName))
            {
                return Primary.Preference.CustomName!;
            }

            var custom = Members.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Preference.CustomName))?.Preference.CustomName;
            if (!string.IsNullOrWhiteSpace(custom))
            {
                return custom!;
            }

            // 如果手动设置了可读分组名，优先使用该分组名
            var explicitGroup = Members.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Preference.DeviceGroupId))?.Preference.DeviceGroupId;
            if (!string.IsNullOrWhiteSpace(explicitGroup))
            {
                return explicitGroup!;
            }

            // 如果主通道名称只是通用接收器（如 ROG OMNI RECEIVER），优先借用组内真实型号名（如 ROG HARPE ACE MINI）
            if (Primary.RawName.Contains("RECEIVER", StringComparison.OrdinalIgnoreCase))
            {
                var modelMember = Members.FirstOrDefault(m => !m.RawName.Contains("RECEIVER", StringComparison.OrdinalIgnoreCase));
                if (modelMember is not null)
                {
                    return modelMember.DisplayName;
                }
            }

            return Primary.DisplayName;
        }
    }

    public bool IsPinned => Members.Any(m => m.Preference.IsPinned);
    public bool IsOnline => Members.Any(m => m.IsOnline);
    public int ChannelCount => Members.Count;

    /// <summary>优先取组内明确的硬件分类（避免某通道未识别为 Other 覆盖掉已知的鼠标/键盘图标）</summary>
    public DeviceCategory ResolvedCategory
    {
        get
        {
            if (Primary.DisplayCategory is not (DeviceCategory.Unknown or DeviceCategory.Other))
            {
                return Primary.DisplayCategory;
            }

            return Members
                .Select(m => m.DisplayCategory)
                .FirstOrDefault(c => c is not (DeviceCategory.Unknown or DeviceCategory.Other));
        }
    }
}

/// <summary>
/// 三模 / 多通道外设合并工具（支持手动指定 DeviceGroupId 以及基于型号名的智能自动归并）
/// </summary>
public static partial class DeviceGroupingHelper
{
    [GeneratedRegex(@"(\s*[-_]\s*)?(2\.4g(hz)?|bt\s*[1-5]?|ble|wireless|wired|usb|receiver|dongle)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingModeSuffixRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    /// <summary>
    /// 清洗设备名称中的连接模式后缀（如 "Rainy75 V2 - 2.4G" / "Rainy75 V2 BT1" -> "rainy75 v2"），用于三模自动归并
    /// </summary>
    public static string NormalizeModelName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return string.Empty;
        }

        var current = rawName.Trim();
        // 连续剥离末尾模式后缀（如 "NUT75 Wireless 2.4G"）
        for (var i = 0; i < 3; i++)
        {
            var stripped = TrailingModeSuffixRegex().Replace(current, string.Empty).Trim(' ', '-', '_');
            if (stripped.Length == current.Length || string.IsNullOrWhiteSpace(stripped))
            {
                break;
            }

            current = stripped;
        }

        return MultiSpaceRegex().Replace(current, " ").ToLowerInvariant();
    }

    /// <summary>
    /// 计算设备的逻辑合并键：优先使用用户手动指定的 DeviceGroupId；其次若设备名清晰则按归一化型号自动合并
    /// </summary>
    public static string ResolveGroupKey(DeviceEntity device)
    {
        if (device.Preference.MergeMode == MergeMode.Independent) return "single:" + device.DeviceId.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(device.Preference.DeviceGroupId))
        {
            return "group:" + device.Preference.DeviceGroupId.Trim().ToLowerInvariant();
        }

        // 若用户给多个通道起了完全相同的自定义别名，也自动合并为同一张卡片
        if (!string.IsNullOrWhiteSpace(device.Preference.CustomName))
        {
            return "alias:" + device.Preference.CustomName.Trim().ToLowerInvariant();
        }

        var normalized = NormalizeModelName(device.RawName);
        if (!string.IsNullOrWhiteSpace(normalized) && normalized.Length >= 3)
        {
            return $"auto:{normalized}";
        }

        return "single:" + device.DeviceId.ToLowerInvariant();
    }

    /// <summary>
    /// 将多个物理通道设备按逻辑设备组合并，每组智能选出当前最活跃的主通道
    /// </summary>
    public static IReadOnlyList<MergedDeviceGroup> MergeDevices(IEnumerable<DeviceEntity> devices)
    {
        var list = devices.ToList();
        var keyOverrides = BuildBrandReceiverAutoMatchOverrides(list.Where(d => d.Preference.MergeMode == MergeMode.Automatic).ToList());
        var groups = new List<MergedDeviceGroup>();

        foreach (var bucket in list.GroupBy(d => keyOverrides.GetValueOrDefault(d.DeviceId) ?? ResolveGroupKey(d), StringComparer.OrdinalIgnoreCase))
        {
            var members = bucket
                .OrderByDescending(d => d.IsOnline)
                .ThenByDescending(d => d.PrimaryPercentage.HasValue)
                .ThenByDescending(d => d.LastSeenUtc)
                .ToList();

            var primary = members[0];
            groups.Add(new MergedDeviceGroup(bucket.Key, primary, members));
        }

        return groups
            .OrderByDescending(g => g.IsPinned)
            .ThenByDescending(g => g.IsOnline)
            .ThenBy(g => g.Primary.Preference.SortOrder)
            .ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 智能兜底：如存在唯一的 ROG OMNI 2.4G 鼠标接收器与唯一的 ROG 蓝牙鼠标且均未手动分组，自动归为同一逻辑设备
    /// </summary>
    private static Dictionary<string, string> BuildBrandReceiverAutoMatchOverrides(IReadOnlyList<DeviceEntity> devices)
    {
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var rogReceivers = devices
            .Where(d => string.IsNullOrWhiteSpace(d.Preference.DeviceGroupId) &&
                        d.RawName.Contains("ROG OMNI", StringComparison.OrdinalIgnoreCase) &&
                        d.DisplayCategory == DeviceCategory.Mouse)
            .ToList();

        var rogBtMice = devices
            .Where(d => string.IsNullOrWhiteSpace(d.Preference.DeviceGroupId) &&
                        !d.RawName.Contains("ROG OMNI", StringComparison.OrdinalIgnoreCase) &&
                        d.RawName.Contains("ROG", StringComparison.OrdinalIgnoreCase) &&
                        d.DisplayCategory == DeviceCategory.Mouse &&
                        d.Transport is TransportType.BluetoothBle or TransportType.BluetoothClassic)
            .ToList();

        if (rogReceivers.Count == 1 && rogBtMice.Count == 1)
        {
            var sharedKey = ResolveGroupKey(rogBtMice[0]);
            overrides[rogReceivers[0].DeviceId] = sharedKey;
            overrides[rogBtMice[0].DeviceId] = sharedKey;
        }

        return overrides;
    }
}
