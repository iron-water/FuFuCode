using System.Globalization;
using System.Numerics;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core.Security;

/// <summary>
/// App、FUI 与 CLI 共享的 <see cref="SecuritySettings"/> 键值解析与修改器（单一事实源）。
/// 所有变更都写入同一个 <c>&lt;dataRoot&gt;/security.json</c>。
/// </summary>
public static class SecurityPolicyKeys
{
    public const string WriteIsolation = "fumo.write-isolation";
    public const string DisableIsolationInFull = "fumo.disable-isolation-in-full";
    public const string WritableRoots = "fumo.writable-roots";
    public const string ModelGrants = "fumo.model-grants";
    public const string DispatchEnabled = "fumo.dispatch.enabled";
    public const string DispatchWorkspaces = "fumo.dispatch.workspaces";
    public const string DispatchEffects = "fumo.dispatch.effects";
    public const string DispatchMaxConcurrency = "fumo.dispatch.max-concurrency";
    public const string DispatchMaxDepth = "fumo.dispatch.max-depth";
    public const string DispatchMaxBatchSize = "fumo.dispatch.max-batch-size";
    public const string DispatchAllowAttach = "fumo.dispatch.allow-attach";
    public const string DispatchAllowFork = "fumo.dispatch.allow-fork";
    public const string DispatchAllowModelOverride = "fumo.dispatch.allow-model-override";
    public const string DispatchAllowMaxDepthOverride = "fumo.dispatch.allow-max-depth-override";
    public const string DispatchAllowApprovalOverride = "fumo.dispatch.allow-approval-override";
    public const string DispatchDefaultModel = "fumo.dispatch.default-model";
    public const string DispatchDefaultEffort = "fumo.dispatch.default-effort";
    public const string DispatchAllowedModels = "fumo.dispatch.allowed-models";
    public const string DispatchAllowSkills = "fumo.dispatch.allow-skills";
    public const string DispatchAllowMcp = "fumo.dispatch.allow-mcp";
    public const string DispatchAllowScripts = "fumo.dispatch.allow-scripts";
    public const string DispatchAllowExtensions = "fumo.dispatch.allow-extensions";
    public const string DispatchMaxTurns = "fumo.dispatch.max-turns";

    public const string SecurityEnabled = "security.enabled";
    public const string SecurityHighRiskCommand = "security.high-risk-command";
    public const string SecurityInjectionProtection = "security.injection-protection";
    public const string SecuritySensitiveData = "security.sensitive-data";
    public const string SecurityAudit = "security.audit";
    public const string SecurityRemoteHttp = "security.remote-http";
    public const string SecurityLocalHttp = "security.local-http";

    public static readonly IReadOnlyList<string> AllKeys =
    [
        WriteIsolation, DisableIsolationInFull, WritableRoots, ModelGrants,
        DispatchEnabled, DispatchWorkspaces, DispatchEffects, DispatchMaxConcurrency, DispatchMaxDepth,
        DispatchMaxBatchSize, DispatchAllowFork, DispatchAllowAttach,
        DispatchAllowModelOverride,
        DispatchAllowMaxDepthOverride, DispatchAllowApprovalOverride,
        DispatchDefaultModel, DispatchDefaultEffort, DispatchAllowedModels,
        DispatchAllowSkills, DispatchAllowMcp, DispatchAllowScripts, DispatchAllowExtensions,
        DispatchMaxTurns,
        SecurityEnabled, SecurityHighRiskCommand, SecurityInjectionProtection,
        SecuritySensitiveData, SecurityAudit, SecurityRemoteHttp, SecurityLocalHttp
    ];

    private static readonly HashSet<string> KeySet = new(AllKeys, StringComparer.OrdinalIgnoreCase);

    public static bool IsKnown(string key) => !string.IsNullOrWhiteSpace(key) &&
        (KeySet.Contains(key.Trim()) || TryParseModelGrantKey(key.Trim(), out _));

    public static bool TryParseModelGrantKey(string key, out ModelGrant flag)
    {
        flag = ModelGrant.None;
        const string prefix = "fumo.model-grant.";
        if (string.IsNullOrWhiteSpace(key)) return false;
        var trimmed = key.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var suffix = trimmed[prefix.Length..];
        if (Enum.TryParse<ModelGrant>(suffix, ignoreCase: true, out var parsed) &&
            parsed != ModelGrant.None && parsed != ModelGrant.All && (parsed & ~ModelGrant.All) == 0 &&
            BitOperations.PopCount((uint)parsed) == 1)
        {
            flag = parsed;
            return true;
        }
        return false;
    }

    public static string CanonicalKey(string key)
    {
        var trimmed = key.Trim();
        if (TryParseModelGrantKey(trimmed, out var flag))
            return "fumo.model-grant." + flag.ToString().ToLowerInvariant();
        return AllKeys.FirstOrDefault(k => string.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? trimmed.ToLowerInvariant();
    }

    public static bool IsLocked(SecuritySettings s, string key) => s.IsLocked(CanonicalKey(key));

    public static SecuritySettings WithLocked(SecuritySettings s, string key, bool locked)
    {
        var canonical = CanonicalKey(key);
        if (!IsKnown(canonical)) throw new ArgumentException($"未知策略键：{key}");
        return s.WithLocked(canonical, locked);
    }

    public static object? Read(SecuritySettings s, string key)
    {
        if (TryParseModelGrantKey(key, out var grantFlag))
            return s.ModelGrants.HasFlag(grantFlag);
        return key.Trim().ToLowerInvariant() switch
    {
        WriteIsolation => s.WriteIsolation,
        DisableIsolationInFull => s.DisableIsolationInFullMode,
        WritableRoots => s.WritableRoots,
        ModelGrants => FormatModelGrants(s.ModelGrants),
        DispatchEnabled => s.Dispatch.Enabled,
        DispatchWorkspaces => FormatWorkspaces(s.Dispatch.AllowedWorkspaces),
        DispatchEffects => FormatEffects(s.Dispatch.AllowedEffects),
        DispatchMaxConcurrency => s.Dispatch.MaxConcurrency,
        DispatchMaxDepth => s.Dispatch.MaxDepth,
        DispatchMaxBatchSize => s.Dispatch.MaxBatchSize,
        DispatchAllowAttach => s.Dispatch.AllowAttach,
        DispatchAllowFork => s.Dispatch.AllowFork,
        DispatchAllowModelOverride => s.Dispatch.AllowModelOverride,
        DispatchAllowMaxDepthOverride => s.Dispatch.AllowMaxDepthOverride,
        DispatchAllowApprovalOverride => s.Dispatch.AllowApprovalOverride,
        DispatchDefaultModel => s.Dispatch.DefaultModel,
        DispatchDefaultEffort => s.Dispatch.DefaultEffort,
        DispatchAllowedModels => s.Dispatch.AllowedModels,
        DispatchAllowSkills => s.Dispatch.AllowSkills,
        DispatchAllowMcp => s.Dispatch.AllowMcp,
        DispatchAllowScripts => s.Dispatch.AllowScripts,
        DispatchAllowExtensions => s.Dispatch.AllowExtensions,
        DispatchMaxTurns => s.Dispatch.MaxTurnsCeiling,
        SecurityEnabled => s.Enabled,
        SecurityHighRiskCommand => s.BehaviorReviewEnabled,
        SecurityInjectionProtection => s.InjectionProtectionEnabled,
        SecuritySensitiveData => s.SensitiveDataProtectionEnabled,
        SecurityAudit => s.AuditEnabled,
        SecurityRemoteHttp => s.RemoteHttpAction.ToString().ToLowerInvariant(),
        SecurityLocalHttp => s.LocalHttpAction.ToString().ToLowerInvariant(),
        _ => throw new ArgumentException($"未知策略键：{key}")
    };
    }

    /// <summary>OS 写入隔离（fumo.write-isolation）当前仅支持 Windows；Linux 3.0 暂时标记不支持。</summary>
    public static bool IsWriteIsolationSupported => OperatingSystem.IsWindows();

    public static SecuritySettings Apply(SecuritySettings s, string key, string rawValue)
    {
        if (TryParseModelGrantKey(key, out var grantFlag))
        {
            var enabled = ParseBool(rawValue, key);
            var nextGrants = enabled ? (s.ModelGrants | grantFlag) : (s.ModelGrants & ~grantFlag);
            return s with { ModelGrants = nextGrants };
        }
        return key.Trim().ToLowerInvariant() switch
    {
        WriteIsolation => ApplyWriteIsolation(s, rawValue, key),
        DisableIsolationInFull => s with { DisableIsolationInFullMode = ParseBool(rawValue, key) },
        WritableRoots => s with { WritableRoots = ParseWritableRoots(rawValue) },
        ModelGrants => s with { ModelGrants = ParseModelGrants(rawValue) },
        DispatchEnabled => s with { Dispatch = s.Dispatch with { Enabled = ParseBool(rawValue, key) } },
        DispatchWorkspaces => s with { Dispatch = s.Dispatch with { AllowedWorkspaces = ParseWorkspaces(rawValue) } },
        DispatchEffects => s with { Dispatch = s.Dispatch with { AllowedEffects = ParseEffects(rawValue) } },
        DispatchMaxConcurrency => s with { Dispatch = s.Dispatch with { MaxConcurrency = ParseOptionalPositiveInt(rawValue, key) } },
        DispatchMaxDepth => s with { Dispatch = s.Dispatch with { MaxDepth = ParseOptionalNonNegativeInt(rawValue, key) } },
        DispatchMaxBatchSize => s with { Dispatch = s.Dispatch with { MaxBatchSize = ParseOptionalPositiveInt(rawValue, key) } },
        DispatchAllowAttach => s with { Dispatch = s.Dispatch with { AllowAttach = ParseBool(rawValue, key) } },
        DispatchAllowFork => s with { Dispatch = s.Dispatch with { AllowFork = ParseBool(rawValue, key) } },
        DispatchAllowModelOverride => s with { Dispatch = s.Dispatch with { AllowModelOverride = ParseBool(rawValue, key) } },
        DispatchAllowMaxDepthOverride => s with { Dispatch = s.Dispatch with { AllowMaxDepthOverride = ParseBool(rawValue, key) } },
        DispatchAllowApprovalOverride => s with { Dispatch = s.Dispatch with { AllowApprovalOverride = ParseBool(rawValue, key) } },
        DispatchDefaultModel => s with { Dispatch = s.Dispatch with { DefaultModel = ParseOptionalString(rawValue) } },
        DispatchDefaultEffort => s with { Dispatch = s.Dispatch with { DefaultEffort = ParseOptionalEffort(rawValue, key) } },
        DispatchAllowedModels => s with { Dispatch = s.Dispatch with { AllowedModels = ParseAllowedModels(rawValue) } },
        DispatchAllowSkills => s with { Dispatch = s.Dispatch with { AllowSkills = ParseBool(rawValue, key) } },
        DispatchAllowMcp => s with { Dispatch = s.Dispatch with { AllowMcp = ParseBool(rawValue, key) } },
        DispatchAllowScripts => s with { Dispatch = s.Dispatch with { AllowScripts = ParseBool(rawValue, key) } },
        DispatchAllowExtensions => s with { Dispatch = s.Dispatch with { AllowExtensions = ParseBool(rawValue, key) } },
        DispatchMaxTurns => s with { Dispatch = s.Dispatch with { MaxTurnsCeiling = ParseOptionalPositiveInt(rawValue, key) } },
        SecurityEnabled => s with { Enabled = ParseBool(rawValue, key) },
        SecurityHighRiskCommand => s with { BehaviorReviewEnabled = ParseBool(rawValue, key) },
        SecurityInjectionProtection => s with { InjectionProtectionEnabled = ParseBool(rawValue, key) },
        SecuritySensitiveData => s with { SensitiveDataProtectionEnabled = ParseBool(rawValue, key) },
        SecurityAudit => s with { AuditEnabled = ParseBool(rawValue, key) },
        SecurityRemoteHttp => s with { RemoteHttpAction = ParseAction(rawValue, key) },
        SecurityLocalHttp => s with { LocalHttpAction = ParseAction(rawValue, key) },
        _ => throw new ArgumentException($"未知策略键：{key}")
    };
    }

    private static SecuritySettings ApplyWriteIsolation(SecuritySettings s, string rawValue, string key)
    {
        var enabled = ParseBool(rawValue, key);
        if (enabled && !IsWriteIsolationSupported)
            throw new ArgumentException("Linux 3.0 暂不支持写入隔离（fumo.write-isolation 仅支持 Windows）。");
        return s with { WriteIsolation = enabled };
    }

    public static string FormatModelGrants(ModelGrant grants)
    {
        if (grants == ModelGrant.None) return "none";
        if (grants == ModelGrant.All) return "all";
        var names = ModelAuthority.Labels.Keys.Where(flag => grants.HasFlag(flag)).Select(flag => flag.ToString());
        return string.Join(',', names);
    }

    public static ModelGrant ParseModelGrants(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
            return ModelGrant.None;
        if (trimmed.Equals("defaults", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
            return ModelGrant.Defaults;
        if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase))
            return ModelGrant.All;
        var result = ModelGrant.None;
        foreach (var token in trimmed.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<ModelGrant>(token, ignoreCase: true, out var parsed) && (parsed & ~ModelGrant.All) == 0)
            {
                result |= parsed;
                continue;
            }
            throw new ArgumentException($"未知模型授权项：{token}。可选：none、defaults、all 或 {string.Join("、", ModelAuthority.Labels.Keys)}。");
        }
        return result;
    }

    public static string FormatWorkspaces(MemberWorkspaceFlags flags)
    {
        if (flags == MemberWorkspaceFlags.Empty) return "empty";
        if (flags == MemberWorkspaceFlags.All) return "all";
        return string.Join(',', flags.WireNames());
    }

    public static MemberWorkspaceFlags ParseWorkspaces(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
            return MemberWorkspaceFlags.All;
        if (trimmed.Length == 0 || trimmed.Equals("empty", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
            return MemberWorkspaceFlags.Empty;
        var flags = MemberWorkspaceFlags.Empty;
        foreach (var token in trimmed.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (MemberWorkspaceExtensions.TryParse(token) is { } parsed)
            {
                flags |= parsed.ToFlag();
                continue;
            }
            throw new ArgumentException($"未知团队成员工作区形态：{token}。可选：all、none、shared_ro、shared_rw、worktree。");
        }
        return flags;
    }

    public static readonly IReadOnlyList<(ToolEffect Flag, string Name)> OrderedEffects =
    [
        (ToolEffect.Read, "read"),
        (ToolEffect.Write, "write"),
        (ToolEffect.Execute, "execute"),
        (ToolEffect.Network, "network"),
        (ToolEffect.Device, "device"),
        (ToolEffect.Session, "session"),
        (ToolEffect.Unknown, "unknown"),
    ];

    public static string FormatEffects(ToolEffect effects)
    {
        if (effects == ToolEffect.None) return "none";
        if (effects == ToolEffect.All) return "all";
        return string.Join(',', OrderedEffects.Where(item => effects.HasFlag(item.Flag)).Select(item => item.Name));
    }

    public static ToolEffect ParseEffects(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
            return ToolEffect.All;
        if (trimmed.Length == 0 || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("empty", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
            return ToolEffect.None;
        var effects = ToolEffect.None;
        foreach (var token in trimmed.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<ToolEffect>(token, ignoreCase: true, out var parsed) && (parsed & ~ToolEffect.All) == 0)
            {
                effects |= parsed;
                continue;
            }
            throw new ArgumentException($"未知团队成员工具效应：{token}。可选：all、none、read、write、execute、network、device、session、unknown。");
        }
        return effects;
    }

    public static string FormatAllowedModels(IReadOnlyList<string> models) =>
        models is { Count: > 0 } ? string.Join(", ", models) : "";

    public static IReadOnlyList<string> ParseAllowedModels(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed == "不限")
            return [];
        return trimmed.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<string> ParseWritableRoots(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
            return [];
        var list = trimmed.Split([';', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();
        return list;
    }

    public static bool ParseBool(string raw, string key) => raw.Trim().ToLowerInvariant() switch
    {
        "true" or "on" or "1" or "yes" or "开" => true,
        "false" or "off" or "0" or "no" or "关" => false,
        _ => throw new ArgumentException($"{key} 必须为 true/false（或 on/off）。")
    };

    public static SecurityAction ParseAction(string raw, string key) => raw.Trim().ToLowerInvariant() switch
    {
        "allow" or "允许" => SecurityAction.Allow,
        "ask" or "询问" => SecurityAction.Ask,
        "deny" or "拒绝" => SecurityAction.Deny,
        _ => throw new ArgumentException($"{key} 必须为 allow、ask 或 deny。")
    };

    public static int? ParseOptionalPositiveInt(string raw, string key, int? max = null)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("unlimited", StringComparison.OrdinalIgnoreCase) || trimmed == "无限制")
            return null;
        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n <= 0 || (max is { } limit && n > limit))
            throw new ArgumentException(max is { } upper ? $"{key} 必须为 1..{upper} 的正整数或 null。" : $"{key} 必须为正整数或 null。");
        return n;
    }

    public static int? ParseOptionalNonNegativeInt(string raw, string key)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("unlimited", StringComparison.OrdinalIgnoreCase) || trimmed == "无限制")
            return null;
        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 0)
            throw new ArgumentException($"{key} 必须为非负整数或 null。");
        return n;
    }

    public static string? ParseOptionalString(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
            return null;
        return trimmed;
    }

    public static string? ParseOptionalEffort(string raw, string key)
    {
        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed.Length == 0 || trimmed is "null" or "none" or "default" or "auto" or "默认" or "跟随")
            return null;
        var normalized = ThinkingLevels.Normalize(trimmed);
        if (DispatchPolicy.ValidEfforts.Contains(normalized, StringComparer.Ordinal))
            return normalized;
        throw new ArgumentException($"{key} 必须为 {string.Join(" / ", DispatchPolicy.ValidEfforts)} 或 null。");
    }

    public static int? ParseOptionalBoundedInt(string raw, string key, int min, int max)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("default", StringComparison.OrdinalIgnoreCase) || trimmed == "默认")
            return null;
        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
            throw new ArgumentException($"{key} 必须为 {min}..{max} 之间的整数或 null。");
        return n;
    }
}
