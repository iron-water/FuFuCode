using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.Fui;

internal sealed record FuiSecuritySettingDefinition(
    string Key,
    string Section,
    string Label,
    FuiSettingKind Kind,
    IReadOnlyList<FuiSettingOption> Options,
    Func<SecuritySettings, string> Read,
    Func<SecuritySettings, string, SecuritySettings> Apply,
    Func<SecuritySettings, string> FormatValue,
    string? InputHint = null);

/// <summary>
/// FUI /settings 对全局 security.json（写入隔离、模型授权与安全策略）的直连代理目录。
/// 所有读写均直接落到全局 security.json，绝不复制到 fui/settings.json。
/// </summary>
internal static class FuiSecuritySettingsCatalog
{
    internal const string SecurityCategoryId = "security";
    internal const string SecurityCategoryTitle = "安全策略";
    internal const string ActionPrefix = "sec-action:";

    internal static readonly IReadOnlyList<FuiSecuritySettingDefinition> KernelDefinitions = BuildKernel();
    internal static readonly IReadOnlyList<FuiSecuritySettingDefinition> SecurityDefinitions = BuildSecurity();
    internal static readonly IReadOnlyList<FuiSecuritySettingDefinition> AllDefinitions =
        KernelDefinitions.Concat(SecurityDefinitions).ToArray();

    private static readonly IReadOnlyDictionary<string, string> Aliases = BuildAliases();

    internal static bool IsSecurityCategoryAlias(string? idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias)) return false;
        return idOrAlias.Trim().ToLowerInvariant() switch
        {
            "security" or "safety" or "安全" or "安全中心" or "安全策略" => true,
            _ => false
        };
    }

    internal static FuiSecuritySettingDefinition? Find(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var trimmed = key.Trim();
        var canonical = Aliases.TryGetValue(trimmed, out var mapped) ? mapped : trimmed;
        return AllDefinitions.FirstOrDefault(d => string.Equals(d.Key, canonical, StringComparison.OrdinalIgnoreCase));
    }

    internal static string SecurityCategoryPreview(SecuritySettings s, int alwaysAllowCount)
    {
        var state = s.Enabled ? "开" : "关";
        return $"总开关 {state} · 规则 {s.FileRules.Count + s.CommandRules.Count + s.NetworkRules.Count} · 放行表 {alwaysAllowCount}";
    }

    internal static string KernelExtrasPreview(SecuritySettings s) =>
        !SecurityPolicyKeys.IsWriteIsolationSupported
            ? "写入隔离（Linux 暂不支持）"
            : (s.WriteIsolation ? "写入隔离开" : "写入隔离关");

    internal static FuiChoice BuildChoice(SecuritySettings current, FuiSecuritySettingDefinition def)
    {
        var value = def.FormatValue(current);
        var editable = def.Kind is FuiSettingKind.Number or FuiSettingKind.Text ? " ✎" : "";
        return new FuiChoice(
            def.Key,
            $"{def.Label}  {value}{editable}",
            SearchText: $"{def.Key} {def.Section} {def.Label} {value}")
        {
            Control = BuildControl(current, def)
        };
    }

    internal static FuiChoiceControl? BuildControl(SecuritySettings current, FuiSecuritySettingDefinition def) =>
        def.Kind switch
        {
            FuiSettingKind.Toggle => new(FuiChoiceControlKind.Toggle,
                BoolValue: string.Equals(def.Read(current), "true", StringComparison.Ordinal),
                SettingKey: def.Key),
            FuiSettingKind.Choice => new(FuiChoiceControlKind.Choice,
                ValueLabel: def.FormatValue(current),
                SettingKey: def.Key),
            _ => null
        };

    internal static SecuritySettings Cycle(SecuritySettings current, FuiSecuritySettingDefinition def)
    {
        switch (def.Kind)
        {
            case FuiSettingKind.Toggle:
                var now = string.Equals(def.Read(current), "true", StringComparison.Ordinal);
                return def.Apply(current, now ? "false" : "true");
            case FuiSettingKind.Choice when def.Options.Count > 0:
                var cur = def.Read(current);
                var idx = 0;
                for (var i = 0; i < def.Options.Count; i++)
                {
                    if (string.Equals(def.Options[i].Value, cur, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                return def.Apply(current, def.Options[(idx + 1) % def.Options.Count].Value);
            default:
                return current;
        }
    }

    private static IReadOnlyList<FuiSecuritySettingDefinition> BuildKernel()
    {
        var list = new List<FuiSecuritySettingDefinition>
        {
            new(SecurityPolicyKeys.WriteIsolation, "写入隔离",
                SecurityPolicyKeys.IsWriteIsolationSupported ? "Windows 写入隔离" : "写入隔离（仅 Windows，Linux 暂不支持）",
                FuiSettingKind.Toggle,
                [new("false", "关"), new("true", "开")],
                s => s.WriteIsolation ? "true" : "false",
                (s, raw) => SecurityPolicyKeys.Apply(s, SecurityPolicyKeys.WriteIsolation, raw),
                s => !SecurityPolicyKeys.IsWriteIsolationSupported
                    ? (s.WriteIsolation ? "不支持（请关闭）" : "不支持")
                    : (s.WriteIsolation ? "开" : "关")),
            Toggle(SecurityPolicyKeys.DisableIsolationInFull, "写入隔离", "完全权限时关闭隔离",
                s => s.DisableIsolationInFullMode, (s, v) => s with { DisableIsolationInFullMode = v }),
            new(SecurityPolicyKeys.WritableRoots, "写入隔离", "额外可写目录", FuiSettingKind.Text, [],
                s => string.Join("; ", s.WritableRoots),
                (s, raw) => s with { WritableRoots = SecurityPolicyKeys.ParseWritableRoots(raw) },
                s => s.WritableRoots.Count == 0 ? "仅工作区" : $"{s.WritableRoots.Count} 项",
                InputHint: "分号分隔完整路径；清空输入 null"),
        };

        foreach (var pair in ModelAuthority.Labels)
        {
            var flag = pair.Key;
            var key = "fumo.model-grant." + flag.ToString().ToLowerInvariant();
            list.Add(Toggle(key, "模型授权", pair.Value,
                s => s.ModelGrants.HasFlag(flag),
                (s, v) => s with { ModelGrants = v ? s.ModelGrants | flag : s.ModelGrants & ~flag }));
        }

        return list;
    }

    private static IReadOnlyList<FuiSecuritySettingDefinition> BuildSecurity()
    {
        IReadOnlyList<FuiSettingOption> actionOptions =
        [
            new("allow", "允许"),
            new("ask", "询问"),
            new("deny", "拒绝")
        ];
        return
        [
            Toggle(SecurityPolicyKeys.SecurityEnabled, "总控", "启用安全策略",
                s => s.Enabled, (s, v) => s with { Enabled = v }),
            Toggle(SecurityPolicyKeys.SecurityHighRiskCommand, "访问拦截", "高危命令风险检测",
                s => s.BehaviorReviewEnabled, (s, v) => s with { BehaviorReviewEnabled = v }),
            new(SecurityPolicyKeys.SecurityRemoteHttp, "访问拦截", "明文 HTTP 远程连接", FuiSettingKind.Choice, actionOptions,
                s => s.RemoteHttpAction.ToString().ToLowerInvariant(),
                (s, raw) => s with { RemoteHttpAction = SecurityPolicyKeys.ParseAction(raw, SecurityPolicyKeys.SecurityRemoteHttp) },
                s => FormatAction(s.RemoteHttpAction)),
            new(SecurityPolicyKeys.SecurityLocalHttp, "访问拦截", "明文 HTTP 本地连接", FuiSettingKind.Choice, actionOptions,
                s => s.LocalHttpAction.ToString().ToLowerInvariant(),
                (s, raw) => s with { LocalHttpAction = SecurityPolicyKeys.ParseAction(raw, SecurityPolicyKeys.SecurityLocalHttp) },
                s => FormatAction(s.LocalHttpAction)),
            Toggle(SecurityPolicyKeys.SecuritySensitiveData, "内容防护", "敏感信息保护",
                s => s.SensitiveDataProtectionEnabled, (s, v) => s with { SensitiveDataProtectionEnabled = v }),
            Toggle(SecurityPolicyKeys.SecurityInjectionProtection, "内容防护", "注入特征拦截",
                s => s.InjectionProtectionEnabled, (s, v) => s with { InjectionProtectionEnabled = v }),
            Toggle(SecurityPolicyKeys.SecurityAudit, "审计", "记录安全事件",
                s => s.AuditEnabled, (s, v) => s with { AuditEnabled = v })
        ];
    }

    private static FuiSecuritySettingDefinition Toggle(string key, string section, string label,
        Func<SecuritySettings, bool> read, Func<SecuritySettings, bool, SecuritySettings> apply) =>
        new(key, section, label, FuiSettingKind.Toggle,
            [new("false", "关"), new("true", "开")],
            s => read(s) ? "true" : "false",
            (s, raw) => apply(s, SecurityPolicyKeys.ParseBool(raw, key)),
            s => read(s) ? "开" : "关");

    private static string FormatAction(SecurityAction action) => action switch
    {
        SecurityAction.Allow => "允许",
        SecurityAction.Ask => "询问",
        _ => "拒绝"
    };

    private static IReadOnlyDictionary<string, string> BuildAliases() =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["write-isolation"] = SecurityPolicyKeys.WriteIsolation,
            ["sandbox"] = SecurityPolicyKeys.WriteIsolation,
            ["writable-roots"] = SecurityPolicyKeys.WritableRoots,
            ["security"] = SecurityPolicyKeys.SecurityEnabled,
            ["high-risk-command"] = SecurityPolicyKeys.SecurityHighRiskCommand,
            ["behavior-review"] = SecurityPolicyKeys.SecurityHighRiskCommand,
            ["injection"] = SecurityPolicyKeys.SecurityInjectionProtection,
            ["sensitive"] = SecurityPolicyKeys.SecuritySensitiveData,
            ["audit"] = SecurityPolicyKeys.SecurityAudit
        };
}
