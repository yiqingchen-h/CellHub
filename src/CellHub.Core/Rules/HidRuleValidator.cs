namespace CellHub.Core.Rules;

/// <summary>
/// L1 JSON HID 规则校验器
/// </summary>
public static class HidRuleValidator
{
    private static readonly HashSet<string> SupportedModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "OutputRead",
        "FeatureGet",
        "FeatureSetThenGet",
        "InputReadOnly"
    };

    public static IReadOnlyList<string> Validate(HidRuleDefinition rule)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(rule.Id))
        {
            errors.Add("缺少规则 id");
        }

        if (string.IsNullOrWhiteSpace(rule.Name))
        {
            errors.Add("缺少规则 name");
        }

        if (!HexParser.TryParseNumber(rule.Match.Vid, out var vid) || vid <= 0 || vid > 0xFFFF)
        {
            errors.Add($"match.vid 无效：{rule.Match.Vid}");
        }

        if (rule.Match.Pids.Count == 0)
        {
            errors.Add("match.pids 至少需要包含一个 PID");
        }
        else
        {
            foreach (var pidText in rule.Match.Pids)
            {
                if (!HexParser.TryParseNumber(pidText, out var pid) || pid < 0 || pid > 0xFFFF)
                {
                    errors.Add($"match.pids 中存在无效 PID：{pidText}");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(rule.Match.UsagePage) && !HexParser.TryParseNumber(rule.Match.UsagePage, out _))
        {
            errors.Add($"match.usagePage 无效：{rule.Match.UsagePage}");
        }

        if (!string.IsNullOrWhiteSpace(rule.Match.Usage) && !HexParser.TryParseNumber(rule.Match.Usage, out _))
        {
            errors.Add($"match.usage 无效：{rule.Match.Usage}");
        }

        if (!SupportedModes.Contains(rule.Protocol.Mode))
        {
            errors.Add($"protocol.mode 不支持：{rule.Protocol.Mode}");
        }

        if (rule.Protocol.Mode.Equals("OutputRead", StringComparison.OrdinalIgnoreCase) ||
            rule.Protocol.Mode.Equals("FeatureSetThenGet", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(rule.Protocol.RequestHex))
            {
                errors.Add($"模式 {rule.Protocol.Mode} 必须提供 protocol.requestHex");
            }
            else
            {
                try
                {
                    _ = HexParser.ParseHexBytes(rule.Protocol.RequestHex);
                }
                catch (Exception ex)
                {
                    errors.Add($"protocol.requestHex 十六进制格式错误：{ex.Message}");
                }
            }
        }

        if (rule.Components.Count == 0)
        {
            errors.Add("components 至少需要配置一个电量解析组件");
        }
        else
        {
            foreach (var comp in rule.Components)
            {
                if (comp.BatteryByteIndex < 0)
                {
                    errors.Add($"组件 {comp.Label} 的 batteryByteIndex 不能为负数");
                }

                if (comp.ScaleMax <= 0)
                {
                    errors.Add($"组件 {comp.Label} 的 scaleMax 必须大于 0");
                }
            }
        }

        return errors;
    }
}
