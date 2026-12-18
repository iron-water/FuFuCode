using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

/// <summary>团队上行汇报与提醒设置项（写入全局 settings.json → teamReports，与 FumoHost、桌面端和 CLI 共享）。</summary>
internal sealed record FuiTeamSettingDefinition(
    string Key,
    string Label,
    IReadOnlyList<FuiSettingOption> Options,
    string Detail,
    Func<TeamReportSettings, string> Read,
    Func<TeamReportSettings, string, TeamReportSettings> Apply,
    Func<TeamReportSettings, string> FormatValue);

internal static class FuiTeamSettingsCatalog
{
    internal const string SectionTitle = "团队协作回报";

    private static string RegLabel(string key, string fallback) =>
        CapabilityRegistry.TryResolve(key, out var e) ? e.Title : fallback;

    private static IReadOnlyList<FuiSettingOption> RegOptions(string key, IReadOnlyList<FuiSettingOption> fallback) =>
        CapabilityRegistry.TryResolve(key, out var e) && e.Ui?.ChoiceItems is { Count: > 0 } items
            ? items.Select(c => new FuiSettingOption(c.Value, c.Label)).ToArray()
            : fallback;

    internal static readonly IReadOnlyList<FuiTeamSettingDefinition> Definitions =
    [
        new(
            SettingKeys.TeamCompletionDelivery,
            RegLabel(SettingKeys.TeamCompletionDelivery, "子成员完成汇报"),
            RegOptions(SettingKeys.TeamCompletionDelivery,
            [
                new(TeamReportSettings.DeliveryPull, "按需拉取"),
                new(TeamReportSettings.DeliveryPassive, "全量被动"),
                new(TeamReportSettings.DeliveryFollowup, "主动唤醒")
            ]),
            "子成员回合结算后如何通知直接操作者（写入全局 settings.json，立即生效）。\npull：默认，经 wait/read_result 读过不重复，未读在下次自然回合给一条摘要 · passive：全文被动入队 · followup：空闲时自动唤醒（TeamSchedule.WakeSource 优先）。",
            s => s.EffectiveCompletionDelivery,
            (s, v) =>
            {
                var mode = string.Equals(v.Trim(), "null", StringComparison.OrdinalIgnoreCase)
                    ? TeamReportSettings.DeliveryPull
                    : TeamReportSettings.NormalizeCompletionDelivery(v);
                return s with { CompletionDelivery = mode };
            },
            s => s.EffectiveCompletionDelivery switch
            {
                TeamReportSettings.DeliveryPassive => "全量被动 (passive)",
                TeamReportSettings.DeliveryFollowup => "主动唤醒 (followup)",
                _ => "按需拉取 (pull)"
            }),
        new(
            SettingKeys.TeamBusyOperatorSend,
            RegLabel(SettingKeys.TeamBusyOperatorSend, "忙碌上级收成员消息"),
            RegOptions(SettingKeys.TeamBusyOperatorSend,
            [
                new(TeamReportSettings.SendInTurn, "当轮安全点"),
                new(TeamReportSettings.SendFollowup, "回合后跟进")
            ]),
            "子成员向正在运行中的上级发 msg(send) 时的消费时机（写入全局 settings.json，立即生效）。\nin_turn：默认，下一工具批间隙立即看到且不打断当前命令 · followup：等当前整轮结束再启新一轮。",
            s => s.EffectiveBusyOperatorSend,
            (s, v) =>
            {
                var mode = string.Equals(v.Trim(), "null", StringComparison.OrdinalIgnoreCase)
                    ? TeamReportSettings.SendInTurn
                    : TeamReportSettings.NormalizeBusyOperatorSend(v);
                return s with { BusyOperatorSend = mode };
            },
            s => s.EffectiveBusyOperatorSend == TeamReportSettings.SendFollowup
                ? "回合后跟进 (followup)"
                : "当轮安全点 (in_turn)"),
        new(
            SettingKeys.TeamIdleRootSend,
            RegLabel(SettingKeys.TeamIdleRootSend, "空闲主会话收成员消息"),
            RegOptions(SettingKeys.TeamIdleRootSend,
            [
                new(TeamReportSettings.IdleRootPassive, "被动待读"),
                new(TeamReportSettings.IdleRootWake, "自动唤醒")
            ]),
            "子成员向已空闲的根对话发 msg(send) 时是否自动唤醒（写入全局 settings.json，立即生效）。\npassive：默认，仅落盘待下次对话带入，需立刻拍板请用 msg(ask) · wake：自动拉起根对话处理。",
            s => s.EffectiveIdleRootSend,
            (s, v) =>
            {
                var mode = string.Equals(v.Trim(), "null", StringComparison.OrdinalIgnoreCase)
                    ? TeamReportSettings.IdleRootPassive
                    : TeamReportSettings.NormalizeIdleRootSend(v);
                return s with { IdleRootSend = mode };
            },
            s => s.EffectiveIdleRootSend == TeamReportSettings.IdleRootWake
                ? "自动唤醒 (wake)"
                : "被动待读 (passive)")
    ];

    internal static FuiTeamSettingDefinition? Find(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var norm = key.Trim().ToLowerInvariant();
        foreach (var def in Definitions)
        {
            if (def.Key.Equals(norm, StringComparison.OrdinalIgnoreCase))
                return def;
        }
        return null;
    }

    internal static FuiChoice BuildChoice(TeamReportSettings current, FuiTeamSettingDefinition def)
    {
        var formatted = def.FormatValue(current);
        return new(
            def.Key,
            $"{def.Label}  {formatted}",
            def.Detail,
            SearchText: $"{def.Key} 团队 协作 成员 汇报 labmen team {SectionTitle} {def.Label} {formatted}")
        {
            Control = BuildControl(current, def)
        };
    }

    internal static FuiChoiceControl BuildControl(TeamReportSettings current, FuiTeamSettingDefinition def) =>
        new(FuiChoiceControlKind.Choice, ValueLabel: def.FormatValue(current), SettingKey: def.Key);

    internal static TeamReportSettings Cycle(TeamReportSettings current, FuiTeamSettingDefinition def, int delta = 1)
    {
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
        var step = delta == 0 ? 1 : Math.Sign(delta);
        var nextIdx = (idx + step + def.Options.Count) % def.Options.Count;
        return def.Apply(current, def.Options[nextIdx].Value);
    }
}
