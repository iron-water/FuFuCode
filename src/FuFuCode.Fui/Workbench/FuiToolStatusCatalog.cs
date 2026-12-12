using System.Globalization;
using FuFuCode.Core;

namespace FuFuCode.Fui;

/// <summary>FUI 全局纯单色非 Emoji 图标集，避免 DirectWrite / Windows Terminal 将符号回退为彩色 Emoji。</summary>
internal static class FuiGlyphs
{
    internal const string Model = "⬢";
    internal const string Permission = "▣";
    internal const string Tools = "❖";
    // U+26ED GEAR WITHOUT HUB：纯单色齿轮轮廓，Segoe UI Emoji 不包含该码位，绝不会误渲染为彩色 Emoji。
    internal const string Settings = "⛭";
}

internal sealed record FuiStatusToolBadge(string ToolId, string Text, Ink Ink, string Action);

internal sealed record FuiToolBadgeDefinition(
    string Id,
    string Icon,
    string Title,
    bool DefaultPinned,
    string Action,
    string FormatSpec,
    string Description);

internal sealed record FuiToolBadgeContext(
    long? ContextTokens,
    long? ContextWindow,
    double CompactionThreshold,
    string CurrentVersion,
    string? LatestVersionSummary,
    string? PendingLocalVersion,
    string? LatestRemoteVersion,
    bool? UpdateAvailable,
    int PlanCompleted,
    int PlanTotal,
    int AgentsRunning,
    int AgentsTotal,
    int JobsActive,
    int JobsTotal,
    ChangeRangeReport? Changes,
    bool Busy,
    bool ClientElevated,
    bool? HostElevated);

internal static class FuiToolStatusCatalog
{
    internal static readonly FuiToolBadgeDefinition[] All =
    [
        new("context", "◈", "上下文", true, "context",
            "已用 / 压缩点（无前缀直出，如 142.3k/850k）",
            "实时显示本轮上下文占用与自动压缩点；接近压缩点时自动黄/红预警，点击直达上下文面板。"),
        new("info", "ⓘ", "信息", false, "info",
            "v当前版本（有新版本或待切入时显示 v当前→最新）",
            "实时显示 FUI 当前语义版本及更新提示，点击打开当前会话与版本信息。"),
        new("plan", "≡", "计划", false, "plan",
            "计划 已完成/总数（无计划时 计划 -）",
            "显示当前会话 update_plan 步骤完成度，点击直达计划面板。"),
        new("agents", "◆", "代理", false, "agents",
            "代理 运行数/总数（空闲时 代理 总数）",
            "显示子代理实时并发与累计任务数，点击直达代理面板。"),
        new("jobs", "▸", "作业", false, "jobs",
            "作业 活跃数/总数",
            "显示后台命令与异步子代理活跃计数，点击直达作业面板。"),
        new("changes", "⌗", "变更", false, "changes",
            "变更 文件数（干净时 变更 ✓）",
            "显示当前工作区 Git 变更文件概览，点击查看完整 diff。"),
        new("doctor", "✚", "实时诊断", false, "doctor",
            "诊断 状态（正常 / 运行中 / 权限不一致）",
            "显示当前终端与宿主运行健康状态，点击立即执行完整 /doctor 诊断。")
    ];

    internal static readonly IReadOnlyList<string> DefaultPinnedIds =
        Array.AsReadOnly(All.Where(item => item.DefaultPinned).Select(item => item.Id).ToArray());

    internal static FuiToolBadgeDefinition? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var norm = id.Trim();
        return All.FirstOrDefault(item => string.Equals(item.Id, norm, StringComparison.OrdinalIgnoreCase));
    }

    internal static FuiSettings TogglePinned(FuiSettings settings, string id, bool? pinned = null)
    {
        if (Find(id) is not { } def) return settings;
        var current = settings.StatusTools.Contains(def.Id, StringComparer.Ordinal);
        var nextState = pinned ?? !current;
        if (nextState == current) return settings;
        var nextIds = new List<string>(All.Length);
        foreach (var item in All)
        {
            if (item.Id == def.Id ? nextState : settings.StatusTools.Contains(item.Id, StringComparer.Ordinal))
                nextIds.Add(item.Id);
        }
        return settings with { StatusTools = nextIds };
    }

    internal static IReadOnlyList<FuiStatusToolBadge> RenderPinnedBadges(FuiSettings settings, FuiToolBadgeContext ctx)
    {
        var badges = new List<FuiStatusToolBadge>(settings.StatusTools.Count);
        foreach (var def in All)
        {
            if (!settings.StatusTools.Contains(def.Id, StringComparer.Ordinal)) continue;
            badges.Add(RenderBadge(def.Id, ctx));
        }
        return badges;
    }

    internal static FuiStatusToolBadge RenderBadge(string toolId, FuiToolBadgeContext ctx)
    {
        switch (toolId)
        {
            case "context":
            {
                var threshold = ctx.CompactionThreshold is > 0 and <= 1 ? ctx.CompactionThreshold : 0.85;
                long? compactionPoint = ctx.ContextWindow is > 0
                    ? Math.Max(1L, (long)Math.Floor(ctx.ContextWindow.Value * threshold))
                    : null;
                var usedText = ctx.ContextTokens is >= 0 ? FormatTokens(ctx.ContextTokens.Value) : "-";
                var targetText = compactionPoint is > 0 ? FormatTokens(compactionPoint.Value) : "?";
                var text = $"{usedText}/{targetText}";
                var ink = Ink.Quiet;
                if (ctx.ContextTokens is >= 0 && compactionPoint is > 0)
                {
                    var ratio = ctx.ContextTokens.Value / (double)compactionPoint.Value;
                    if (ratio >= 1.0) ink = Ink.Error;
                    else if (ratio >= 0.85) ink = Ink.ToolWarn;
                }
                return new("context", text, ink, "context");
            }
            case "info":
            {
                var ver = NormalizeVer(ctx.CurrentVersion);
                var newer = !string.IsNullOrWhiteSpace(ctx.PendingLocalVersion)
                    ? NormalizeVer(ctx.PendingLocalVersion!)
                    : ctx.UpdateAvailable == true && !string.IsNullOrWhiteSpace(ctx.LatestRemoteVersion)
                        ? NormalizeVer(ctx.LatestRemoteVersion!)
                        : null;
                var text = newer is not null && !string.Equals(newer, ver, StringComparison.OrdinalIgnoreCase)
                    ? $"v{ver}→{newer}"
                    : $"v{ver}";
                var ink = newer is not null ? Ink.ToolWarn : Ink.Quiet;
                return new("info", text, ink, "info");
            }
            case "plan":
            {
                var text = ctx.PlanTotal > 0 ? $"计划 {ctx.PlanCompleted}/{ctx.PlanTotal}" : "计划 -";
                var ink = ctx.PlanTotal > 0 && ctx.PlanCompleted == ctx.PlanTotal ? Ink.ToolSuccess : Ink.Quiet;
                return new("plan", text, ink, "plan");
            }
            case "agents":
            {
                var text = ctx.AgentsRunning > 0
                    ? $"代理 {ctx.AgentsRunning}/{ctx.AgentsTotal}"
                    : $"代理 {ctx.AgentsTotal}";
                var ink = ctx.AgentsRunning > 0 ? Ink.ToolRunning : Ink.Quiet;
                return new("agents", text, ink, "agents");
            }
            case "jobs":
            {
                var text = ctx.JobsActive > 0
                    ? $"作业 {ctx.JobsActive}/{ctx.JobsTotal}"
                    : $"作业 {ctx.JobsTotal}";
                var ink = ctx.JobsActive > 0 ? Ink.ToolRunning : Ink.Quiet;
                return new("jobs", text, ink, "jobs");
            }
            case "changes":
            {
                if (ctx.Changes is not { Available: true } report)
                    return new("changes", "变更 -", Ink.Quiet, "changes");
                if (report.Files.Count == 0)
                    return new("changes", "变更 ✓", Ink.ToolSuccess, "changes");
                return new("changes", $"变更 {report.Files.Count}", Ink.ToolWarn, "changes");
            }
            case "doctor":
            {
                if (ctx.HostElevated is { } hostElev && hostElev != ctx.ClientElevated)
                    return new("doctor", "诊断 权限不一致", Ink.ToolWarn, "doctor");
                if (ctx.Busy)
                    return new("doctor", "诊断 运行中", Ink.ToolRunning, "doctor");
                return new("doctor", "诊断 ✓", Ink.Quiet, "doctor");
            }
            default:
                return new(toolId, toolId, Ink.Quiet, toolId);
        }
    }

    internal static long? ComputeCompactionPoint(long? window, double? threshold)
    {
        if (window is not > 0) return null;
        var ratio = threshold is > 0 and <= 1 ? threshold.Value : 0.85;
        return Math.Max(1L, (long)Math.Floor(window.Value * ratio));
    }

    internal static string FormatTokens(long value)
    {
        if (value >= 1_000_000)
        {
            var m = value / 1_000_000.0;
            return m >= 100 || value % 1_000_000 == 0
                ? m.ToString("0", CultureInfo.InvariantCulture) + "M"
                : m.ToString("0.0", CultureInfo.InvariantCulture) + "M";
        }
        if (value >= 1_000)
        {
            return value % 1_000 == 0
                ? (value / 1_000).ToString(CultureInfo.InvariantCulture) + "k"
                : (value / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k";
        }
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static string NormalizeVer(string raw) => raw.Trim().TrimStart('v', 'V');
}
