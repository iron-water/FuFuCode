using System.Text.RegularExpressions;

namespace FuFuCode.Core.Backend;

/// <summary>团队成员工作区形态：从零文件系统到隔离副本与直写父工作区。</summary>
public enum MemberWorkspace
{
    None,
    SharedRo,
    SharedRw,
    Worktree,
}

[Flags]
public enum MemberWorkspaceFlags
{
    Empty = 0,
    None = 1,
    SharedRo = 2,
    SharedRw = 4,
    Worktree = 8,
    All = None | SharedRo | SharedRw | Worktree,
}

/// <summary>结构化输出校验严格度：permissive 保留原文并附警告（默认），strict 校验失败即判失败。</summary>
public enum MemberSchemaMode
{
    Permissive,
    Strict,
}

public static class MemberWorkspaceExtensions
{
    public static string ToWireName(this MemberWorkspace workspace) => workspace switch
    {
        MemberWorkspace.None => "none",
        MemberWorkspace.SharedRo => "shared_ro",
        MemberWorkspace.SharedRw => "shared_rw",
        MemberWorkspace.Worktree => "fork",
        _ => "shared_ro",
    };

    public static MemberWorkspaceFlags ToFlag(this MemberWorkspace workspace) => workspace switch
    {
        MemberWorkspace.None => MemberWorkspaceFlags.None,
        MemberWorkspace.SharedRo => MemberWorkspaceFlags.SharedRo,
        MemberWorkspace.SharedRw => MemberWorkspaceFlags.SharedRw,
        MemberWorkspace.Worktree => MemberWorkspaceFlags.Worktree,
        _ => MemberWorkspaceFlags.Empty,
    };

    public static bool Allows(this MemberWorkspaceFlags flags, MemberWorkspace workspace) =>
        (flags & workspace.ToFlag()) != 0;

    /// <summary>解析 workspace（或 .md frontmatter 里的 mode 别名 read/patch）。</summary>
    public static MemberWorkspace? TryParse(string? raw, bool acceptModeAliases = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "none" => MemberWorkspace.None,
            "shared_ro" or "ro" or "readonly" => MemberWorkspace.SharedRo,
            "shared_rw" or "rw" => MemberWorkspace.SharedRw,
            "fork" or "worktree" or "isolated" => MemberWorkspace.Worktree,
            "read" when acceptModeAliases => MemberWorkspace.SharedRo,
            "patch" when acceptModeAliases => MemberWorkspace.Worktree,
            _ => null,
        };
    }

    public static IReadOnlyList<string> WireNames(this MemberWorkspaceFlags flags)
    {
        var list = new List<string>(4);
        if (flags.HasFlag(MemberWorkspaceFlags.None)) list.Add("none");
        if (flags.HasFlag(MemberWorkspaceFlags.SharedRo)) list.Add("shared_ro");
        if (flags.HasFlag(MemberWorkspaceFlags.SharedRw)) list.Add("shared_rw");
        if (flags.HasFlag(MemberWorkspaceFlags.Worktree)) list.Add("fork");
        return list;
    }
}

/// <summary>
/// 宿主签发的派发边界和成员预填值共用此结构。未锁项可在授权范围内双向调整。
/// 默认贴合 FUMO 极客定位：并发、嵌套深度与批跑任务数均无限制（null = 无上限），按需由用户或宿主收紧。
/// </summary>
public sealed record DispatchPolicy
{
    public static readonly IReadOnlyList<string> ValidEfforts = Backend.ThinkingLevels.KnownOrder;

    public static DispatchPolicy Default { get; } = new();

    public bool Enabled { get; init; } = true;
    public MemberWorkspaceFlags AllowedWorkspaces { get; init; } = MemberWorkspaceFlags.All;
    public ToolEffect AllowedEffects { get; init; } = ToolEffect.All;
    /// <summary>最大并发数；null 表示无限制。</summary>
    public int? MaxConcurrency { get; init; }
    /// <summary>最大嵌套深度；null 表示无限制，0 表示禁止嵌套。</summary>
    public int? MaxDepth { get; init; }
    /// <summary>单次 tasks[] 批跑最大任务数；null 表示无限制。</summary>
    public int? MaxBatchSize { get; init; }
    public bool AllowFork { get; init; } = true;
    public bool AllowModelOverride { get; init; } = true;
    public bool AllowAttach { get; init; } = true;
    /// <summary>允许父代理按次收紧 maxDepth（默认开启；关闭后沿用预设或全局深度上限）。</summary>
    public bool AllowMaxDepthOverride { get; init; } = true;
    /// <summary>允许父代理按次收紧 approvalLevel（默认开启；只能严于父会话）。</summary>
    public bool AllowApprovalOverride { get; init; } = true;
    /// <summary>可选默认团队成员模型（如快模型）；调用与预设未指定时生效。</summary>
    public string? DefaultModel { get; init; }
    /// <summary>可选默认团队成员推理强度（off/low/medium/high/xhigh/max）；调用与预设未指定时生效。</summary>
    public string? DefaultEffort { get; init; }
    /// <summary>非空时仅允许匹配这些精确 ID 或 * 通配符的模型；不可用时直接拒绝，不静默替换。</summary>
    public IReadOnlyList<string> AllowedModels { get; init; } = [];
    public bool AllowSkills { get; init; } = true;
    public bool AllowMcp { get; init; } = true;
    public bool AllowScripts { get; init; } = true;
    public bool AllowExtensions { get; init; } = true;
    public int? MaxTurnsCeiling { get; init; }
    public DispatchPolicy Validate()
    {
        if ((AllowedWorkspaces & ~MemberWorkspaceFlags.All) != 0)
            throw new ArgumentException("团队成员允许的工作区形态无效。");
        if ((AllowedEffects & ~ToolEffect.All) != 0)
            throw new ArgumentException("团队成员允许的工具效应上限无效。");
        if (MaxConcurrency is <= 0)
            throw new ArgumentException("团队成员最大并发数必须大于 0。");
        if (MaxDepth is < 0)
            throw new ArgumentException("团队成员最大嵌套深度不能小于 0。");
        if (MaxBatchSize is <= 0)
            throw new ArgumentException("团队成员单批最大任务数必须大于 0。");
        if (MaxTurnsCeiling is <= 0)
            throw new ArgumentException("团队成员轮次上限必须大于 0。");
        if (AllowedModels is null || AllowedModels.Count > 64 ||
            AllowedModels.Any(m => string.IsNullOrWhiteSpace(m) || m.Length > 200))
            throw new ArgumentException("团队成员模型白名单无效（最多 64 项，每项不超过 200 字符）。");
        var defaultModel = string.IsNullOrWhiteSpace(DefaultModel) ? null : DefaultModel.Trim();
        if (defaultModel is { Length: > 200 })
            throw new ArgumentException("默认团队成员模型 ID 过长。");
        var defaultEffort = string.IsNullOrWhiteSpace(DefaultEffort) ? null : Backend.ThinkingLevels.Normalize(DefaultEffort);
        if (defaultEffort is not null && !Backend.ThinkingLevels.IsValidToken(defaultEffort))
            throw new ArgumentException($"默认团队成员推理强度 '{DefaultEffort}' 格式无效（支持 {string.Join(" / ", ValidEfforts)} 或自定义 ASCII 档位）。");
        return this with
        {
            DefaultModel = defaultModel,
            DefaultEffort = defaultEffort,
            AllowedModels = Array.AsReadOnly(AllowedModels.Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
        };
    }

    /// <summary>与另一策略求交集：所有布尔与数值只收紧、不放宽。</summary>
    public DispatchPolicy Intersect(DispatchPolicy? ceiling)
    {
        if (ceiling is null) return this;
        IReadOnlyList<string> models;
        if (AllowedModels.Count == 0) models = ceiling.AllowedModels;
        else if (ceiling.AllowedModels.Count == 0) models = AllowedModels;
        else
        {
            // 空名单代表不限。交集为空必须关闭派发，不能退回不限。仅保留能证明属于双方的模式。
            models = AllowedModels.Where(m => ceiling.AllowedModels.Contains(m, StringComparer.OrdinalIgnoreCase) ||
                    !m.Contains('*') && ceiling.IsModelAllowed(m))
                .Concat(ceiling.AllowedModels.Where(m => !m.Contains('*') && IsModelAllowed(m)))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        return new DispatchPolicy
        {
            Enabled = Enabled && ceiling.Enabled && (AllowedWorkspaces & ceiling.AllowedWorkspaces) != MemberWorkspaceFlags.Empty &&
                (models.Count > 0 || AllowedModels.Count == 0 && ceiling.AllowedModels.Count == 0),
            AllowedWorkspaces = AllowedWorkspaces & ceiling.AllowedWorkspaces,
            AllowedEffects = AllowedEffects & ceiling.AllowedEffects,
            MaxConcurrency = MinNullable(MaxConcurrency, ceiling.MaxConcurrency),
            MaxDepth = MinNullable(MaxDepth, ceiling.MaxDepth),
            MaxBatchSize = MinNullable(MaxBatchSize, ceiling.MaxBatchSize),
            AllowFork = AllowFork && ceiling.AllowFork,
            AllowModelOverride = AllowModelOverride && ceiling.AllowModelOverride,
            AllowAttach = AllowAttach && ceiling.AllowAttach,
            AllowMaxDepthOverride = AllowMaxDepthOverride && ceiling.AllowMaxDepthOverride,
            AllowApprovalOverride = AllowApprovalOverride && ceiling.AllowApprovalOverride,
            DefaultModel = DefaultModel ?? ceiling.DefaultModel,
            DefaultEffort = DefaultEffort ?? ceiling.DefaultEffort,
            AllowedModels = models,
            AllowSkills = AllowSkills && ceiling.AllowSkills,
            AllowMcp = AllowMcp && ceiling.AllowMcp,
            AllowScripts = AllowScripts && ceiling.AllowScripts,
            AllowExtensions = AllowExtensions && ceiling.AllowExtensions,
            MaxTurnsCeiling = MinNullable(MaxTurnsCeiling, ceiling.MaxTurnsCeiling),
        };
    }

    public bool IsModelAllowed(string modelId)
    {
        if (AllowedModels.Count == 0) return true;
        foreach (var pattern in AllowedModels)
        {
            if (MatchesGlob(modelId, pattern)) return true;
        }
        return false;
    }

    private static int? MinNullable(int? a, int? b) => (a, b) switch
    {
        (null, null) => null,
        ({ } x, null) => x,
        (null, { } y) => y,
        ({ } x, { } y) => Math.Min(x, y),
    };

    private static bool MatchesGlob(string value, string pattern)
    {
        if (!pattern.Contains('*'))
            return string.Equals(value, pattern, StringComparison.OrdinalIgnoreCase);
        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    }
}
