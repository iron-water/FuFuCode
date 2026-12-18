using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Shell;

namespace FuFuCode.Fui;

internal sealed record FuiFumoSettingDefinition(
    string Key,
    string Label,
    FuiSettingKind Kind,
    IReadOnlyList<FuiSettingOption> Options,
    string Detail,
    Func<FumoSettings, string> Read,
    Func<FumoSettings, string, FumoSettings> Apply,
    Func<FumoSettings, string> FormatValue,
    string? InputHint = null);

/// <summary>
/// FUI /settings 对全局 settings.json 中 FumoSettings 的直连代理目录。
/// 所有读写均直接落到全局 settings.json 的 fumo 字段，绝不复制到 fui/settings.json。
/// </summary>
internal static class FuiFumoSettingsCatalog
{
    internal const string CategoryTitle = "FUMO 内核";

    private static readonly IReadOnlyDictionary<string, string> Aliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["checkpoints"] = SettingKeys.FumoCheckpoints,
            ["shadow-git"] = SettingKeys.FumoCheckpoints,
            ["shadowgit"] = SettingKeys.FumoCheckpoints,
            ["fumo.shadow-git"] = SettingKeys.FumoCheckpoints,
            ["fumoCheckpoints"] = SettingKeys.FumoCheckpoints,
            ["fumoShell"] = "fumo.shell",
            ["fumoShellProfile"] = "fumo.shell-profile",
            ["fumo.load-shell-profile"] = "fumo.shell-profile",
            ["fumoCommandTimeout"] = "fumo.command-timeout",
            ["fumo.timeout"] = "fumo.command-timeout",
            ["fumoAllowCommandTimeoutOverride"] = "fumo.allow-command-timeout-override",
            ["allowCommandTimeoutOverride"] = "fumo.allow-command-timeout-override",
            ["fumoNativeWebSearch"] = "fumo.native-web-search",
            ["fumo.web-search"] = "fumo.native-web-search"
        };

    internal static readonly IReadOnlyList<FuiFumoSettingDefinition> Definitions = Build();

    private static RegistryEntry? Reg(string key) =>
        CapabilityRegistry.TryResolve(key, out var e) ? e : null;

    private static string RegLabel(string key, string fallback) =>
        Reg(key)?.Title ?? fallback;

    private static IReadOnlyList<FuiSettingOption> RegOptions(string key, IReadOnlyList<FuiSettingOption> fallback) =>
        Reg(key)?.Ui?.ChoiceItems is { Count: > 0 } items
            ? items.Select(c => new FuiSettingOption(c.Value, c.Label)).ToArray()
            : fallback;

    internal static FuiFumoSettingDefinition? Find(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var trimmed = key.Trim();
        var canonical = CapabilityRegistry.TryCanonicalize(trimmed)
                        ?? (Aliases.TryGetValue(trimmed, out var mapped) ? mapped : trimmed);
        return Definitions.FirstOrDefault(d => string.Equals(d.Key, canonical, StringComparison.OrdinalIgnoreCase));
    }

    internal static string CategoryPreview(FumoSettings current)
    {
        var checkpoints = CheckpointsLabel(current.EffectiveCheckpoints);
        var shell = ShellLabel(current.Shell);
        return $"检查点 {checkpoints} · {shell} · 超时 {current.CommandTimeoutSeconds}s · 联网 {(current.NativeWebSearch ? "开" : "关")} · 约定 {current.ProjectDocMaxChars / 1000}k · 规则 {current.RulesMaxChars / 1000}k";
    }

    internal static string CheckpointsLabel(string mode) => mode switch
    {
        FumoSettings.CheckpointsOn => "开启",
        FumoSettings.CheckpointsOff => "关闭",
        _ => "自动"
    };

    internal static FuiChoice BuildChoice(FumoSettings current, FuiFumoSettingDefinition def)
    {
        var value = def.FormatValue(current);
        var editable = def.Kind == FuiSettingKind.Number ? " ✎" : "";
        return new FuiChoice(
            def.Key,
            $"{def.Label}  {value}{editable}",
            def.Detail,
            SearchText: $"{def.Key} {CategoryTitle} fumo kernel {def.Label} {value}")
        {
            Control = BuildControl(current, def)
        };
    }

    internal static FuiChoiceControl? BuildControl(FumoSettings current, FuiFumoSettingDefinition def) =>
        def.Kind switch
        {
            FuiSettingKind.Toggle => new(FuiChoiceControlKind.Toggle,
                BoolValue: string.Equals(def.Read(current), "true", StringComparison.Ordinal),
                SettingKey: def.Key),
            FuiSettingKind.Choice => new(FuiChoiceControlKind.Choice,
                ValueLabel: def.FormatValue(current),
                SettingKey: def.Key),
            FuiSettingKind.Number when def.Key == "fumo.command-timeout" => new(FuiChoiceControlKind.Slider,
                NumericValue: current.CommandTimeoutSeconds,
                Min: 30, Max: FumoSettings.MaxCommandTimeoutSeconds, Step: 30, CoarseStep: 120,
                ValueLabel: $"{current.CommandTimeoutSeconds}s",
                SettingKey: def.Key),
            FuiSettingKind.Number when def.Key == "fumo.project-doc-max-chars" => new(FuiChoiceControlKind.Slider,
                NumericValue: current.ProjectDocMaxChars,
                Min: 4_000, Max: 64_000, Step: 4_000, CoarseStep: 16_000,
                ValueLabel: $"{current.ProjectDocMaxChars / 1000}k",
                SettingKey: def.Key),
            FuiSettingKind.Number when def.Key == "fumo.rules-max-chars" => new(FuiChoiceControlKind.Slider,
                NumericValue: current.RulesMaxChars,
                Min: 1_000, Max: 16_000, Step: 1_000, CoarseStep: 4_000,
                ValueLabel: $"{current.RulesMaxChars / 1000}k",
                SettingKey: def.Key),
            _ => null
        };

    internal static FumoSettings Cycle(FumoSettings current, FuiFumoSettingDefinition def)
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

    private static IReadOnlyList<FuiFumoSettingDefinition> Build()
    {
        var defaultShellName = CommandShells.Find(CommandShells.DefaultId)?.DisplayName ?? CommandShells.DefaultId;
        var fallbackShellOptions = new List<FuiSettingOption> { new("auto", $"默认 ({defaultShellName})") };
        fallbackShellOptions.AddRange(CommandShells.All.Select(kind => new FuiSettingOption(kind.Id, kind.DisplayName)));

        return
        [
            new(
                SettingKeys.FumoCheckpoints,
                RegLabel(SettingKeys.FumoCheckpoints, "工作区检查点模式"),
                FuiSettingKind.Choice,
                RegOptions(SettingKeys.FumoCheckpoints,
                [
                    new(FumoSettings.CheckpointsAuto, "自动"),
                    new(FumoSettings.CheckpointsOn, "开启"),
                    new(FumoSettings.CheckpointsOff, "关闭")
                ]),
                "写入全局 settings.json（与桌面端和 CLI 共享）；新建或重新打开会话生效。\nauto：自动护栏与规模熔断 · on：绕过默认规模熔断 · off：关闭检查点。\n项目 .fumo/workspace.json 与启动参数（--no-checkpoints / --checkpoints）优先级更高。",
                s => s.EffectiveCheckpoints,
                (s, v) =>
                {
                    var mode = string.Equals(v.Trim(), "null", StringComparison.OrdinalIgnoreCase)
                        ? FumoSettings.CheckpointsAuto
                        : FumoSettings.NormalizeCheckpointsMode(v);
                    return s with { Checkpoints = mode };
                },
                s => $"{CheckpointsLabel(s.EffectiveCheckpoints)} ({s.EffectiveCheckpoints})"),
            new(
                "fumo.shell",
                RegLabel("fumo.shell", "命令解释器"),
                FuiSettingKind.Choice,
                RegOptions("fumo.shell", fallbackShellOptions),
                Reg("fumo.shell")?.Description ?? "FUMO run_command 使用的命令解释器（写入全局 settings.json，下一次命令调用生效）。",
                s => s.Shell ?? "auto",
                (s, v) =>
                {
                    var trimmed = v.Trim();
                    if (trimmed.Length == 0 ||
                        string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
                        return s with { Shell = null };
                    var found = CommandShells.Find(trimmed)
                        ?? throw new ArgumentException($"未知命令解释器：{v}。可选：auto、{string.Join("、", CommandShells.All.Select(k => k.Id))}。");
                    return s with { Shell = found.Id };
                },
                s => ShellLabel(s.Shell)),
            new(
                "fumo.shell-profile",
                RegLabel("fumo.shell-profile", "加载 shell 配置文件"),
                FuiSettingKind.Toggle,
                [new("false", "关"), new("true", "开")],
                Reg("fumo.shell-profile")?.Description ?? "执行命令时是否加载解释器的用户配置文件。",
                s => s.LoadShellProfile ? "true" : "false",
                (s, v) => s with { LoadShellProfile = ParseBool(v, "fumo.shell-profile") },
                s => s.LoadShellProfile ? "开" : "关"),
            new(
                "fumo.command-timeout",
                RegLabel("fumo.command-timeout", "命令默认超时（秒）"),
                FuiSettingKind.Number,
                [],
                $"run_command 未显式传 timeout_seconds 时的默认超时（1..{FumoSettings.MaxCommandTimeoutSeconds} 秒，写入全局 settings.json）。",
                s => s.CommandTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
                (s, v) =>
                {
                    if (!int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ||
                        seconds is < 1 or > FumoSettings.MaxCommandTimeoutSeconds)
                        throw new ArgumentException($"超时秒数必须在 1..{FumoSettings.MaxCommandTimeoutSeconds} 之间。");
                    return s with { CommandTimeoutSeconds = seconds };
                },
                s => $"{s.CommandTimeoutSeconds}s",
                InputHint: $"输入 1..{FumoSettings.MaxCommandTimeoutSeconds} 秒，Enter 保存 · Esc 取消"),
            new(
                "fumo.allow-command-timeout-override",
                RegLabel("fumo.allow-command-timeout-override", "允许模型覆写命令超时"),
                FuiSettingKind.Toggle,
                [new("true", "开"), new("false", "关")],
                Reg("fumo.allow-command-timeout-override")?.Description ?? "是否向会话开放 run_command.timeout_seconds 参数。",
                s => s.AllowCommandTimeoutOverride ? "true" : "false",
                (s, v) => s with { AllowCommandTimeoutOverride = ParseBool(v, "fumo.allow-command-timeout-override") },
                s => s.AllowCommandTimeoutOverride ? "开" : "关"),
            new(
                "fumo.native-web-search",
                RegLabel("fumo.native-web-search", "模型原生联网搜索"),
                FuiSettingKind.Toggle,
                [new("true", "开"), new("false", "关")],
                Reg("fumo.native-web-search")?.Description ?? "允许模型通过线协议使用服务端原生联网搜索。",
                s => s.NativeWebSearch ? "true" : "false",
                (s, v) => s with { NativeWebSearch = ParseBool(v, "fumo.native-web-search") },
                s => s.NativeWebSearch ? "开" : "关"),
            new(
                "fumo.project-doc-max-chars",
                RegLabel("fumo.project-doc-max-chars", "项目约定字符预算"),
                FuiSettingKind.Number,
                [],
                $"AGENTS.md 等项目约定注入系统提示的总字符预算（1..{FumoSettings.MaxProjectDocMaxChars}，写入全局 settings.json；项目 .fumo/kernel.json 可覆盖）。",
                s => s.ProjectDocMaxChars.ToString(CultureInfo.InvariantCulture),
                (s, v) =>
                {
                    if (!int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chars) ||
                        chars is < 1 or > FumoSettings.MaxProjectDocMaxChars)
                        throw new ArgumentException($"预算必须在 1..{FumoSettings.MaxProjectDocMaxChars} 之间。");
                    return s with { ProjectDocMaxChars = chars };
                },
                s => $"{s.ProjectDocMaxChars / 1000}k",
                InputHint: $"输入 1..{FumoSettings.MaxProjectDocMaxChars} 字符，Enter 保存 · Esc 取消"),
            new(
                "fumo.rules-max-chars",
                RegLabel("fumo.rules-max-chars", "RULES.md 字符预算"),
                FuiSettingKind.Number,
                [],
                $"RULES.md 恒定生效规则正文的总字符预算（1..{FumoSettings.MaxRulesMaxChars}，写入全局 settings.json；项目 .fumo/kernel.json 可覆盖）。",
                s => s.RulesMaxChars.ToString(CultureInfo.InvariantCulture),
                (s, v) =>
                {
                    if (!int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chars) ||
                        chars is < 1 or > FumoSettings.MaxRulesMaxChars)
                        throw new ArgumentException($"预算必须在 1..{FumoSettings.MaxRulesMaxChars} 之间。");
                    return s with { RulesMaxChars = chars };
                },
                s => $"{s.RulesMaxChars / 1000}k",
                InputHint: $"输入 1..{FumoSettings.MaxRulesMaxChars} 字符，Enter 保存 · Esc 取消")
        ];
    }

    private static string ShellLabel(string? shell) =>
        string.IsNullOrWhiteSpace(shell)
            ? "默认"
            : CommandShells.Find(shell)?.DisplayName ?? shell;

    private static bool ParseBool(string raw, string key) => raw.Trim().ToLowerInvariant() switch
    {
        "true" or "on" or "1" or "yes" or "开" => true,
        "false" or "off" or "0" or "no" or "关" => false,
        _ => throw new ArgumentException($"{key} 必须为 true/false（或 on/off）。")
    };
}
