namespace FuFuCode.Core.Backend;

/// <summary>标量各有一个锁位。集合型权限按各自的标志逐位锁定。</summary>
[Flags]
public enum AgentPolicyField
{
    None = 0,
    Approval = 1 << 0, RequirePublishCheck = 1 << 1, Tools = 1 << 2,
    Enabled = 1 << 3, AllowAttach = 1 << 4, AllowFork = 1 << 5,
    AllowMcp = 1 << 6, AllowSkills = 1 << 7, AllowScripts = 1 << 8, AllowExtensions = 1 << 9,
    MaxDepth = 1 << 10, MaxConcurrency = 1 << 11, MaxBatchSize = 1 << 12,
    AllowModelOverride = 1 << 13, DefaultModel = 1 << 14, DefaultEffort = 1 << 15, AllowedModels = 1 << 16,
    AllowMaxDepthOverride = 1 << 21, AllowApprovalOverride = 1 << 22,
    MaxTurnsCeiling = 1 << 25, Transferable = 1 << 29,
    All = ((1 << 17) - 1) | AllowMaxDepthOverride | AllowApprovalOverride | MaxTurnsCeiling | Transferable,
}

/// <summary>锁与不可传递项各用独立的同形掩码。默认均为空；锁定 0 和锁定 1 使用同一条变更检查。</summary>
public readonly record struct AgentPolicyLocks(
    AgentPolicyField Fields = AgentPolicyField.None,
    AgentGrants Grants = AgentGrants.None,
    AgentEdges Edges = AgentEdges.None,
    ToolEffect Effects = ToolEffect.None,
    MemberWorkspaceFlags Workspaces = MemberWorkspaceFlags.Empty,
    ModelGrant ModelGrants = ModelGrant.None)
{
    public void Validate()
    {
        if ((Fields & ~AgentPolicyField.All) != 0 || (Grants & ~AgentGrants.All) != 0 ||
            (Edges & ~AgentEdges.All) != 0 || (Effects & ~ToolEffect.All) != 0 ||
            (Workspaces & ~MemberWorkspaceFlags.All) != 0 || (ModelGrants & ~ModelGrant.All) != 0)
            throw new ArgumentException("含未知权限掩码。");
    }

    public AgentPolicyLocks Union(AgentPolicyLocks other) => new(Fields | other.Fields, Grants | other.Grants,
        Edges | other.Edges, Effects | other.Effects, Workspaces | other.Workspaces, ModelGrants | other.ModelGrants);

    public bool Has(AgentPolicyField field) => (Fields & field) != 0;

    public void DemandUnchanged(AgentPermissions before, AgentPermissions after,
        IReadOnlyList<string>? previousTools = null, IReadOnlyList<string>? tools = null)
    {
        if (this == default) return;
        var a = before.Dispatch;
        var b = after.Dispatch;
        if (((before.Grants ^ after.Grants) & Grants) != 0 || ((before.Edges ^ after.Edges) & Edges) != 0 ||
            ((before.ModelGrants ^ after.ModelGrants) & ModelGrants) != 0 ||
            ((a.AllowedEffects ^ b.AllowedEffects) & Effects) != 0 ||
            ((a.AllowedWorkspaces ^ b.AllowedWorkspaces) & Workspaces) != 0)
            throw new UnauthorizedAccessException("不能更改已锁定的授权位。");

        if (Fields == AgentPolicyField.None) return;
        Check(AgentPolicyField.Approval, before.Approval != after.Approval);
        Check(AgentPolicyField.RequirePublishCheck, before.RequirePublishCheck != after.RequirePublishCheck);
        Check(AgentPolicyField.Transferable, before.Transferable != after.Transferable || before.NonTransferable != after.NonTransferable);
        if (Has(AgentPolicyField.Tools)) Check(AgentPolicyField.Tools, !SameSet(previousTools, tools, StringComparer.Ordinal));
        Check(AgentPolicyField.Enabled, a.Enabled != b.Enabled);
        Check(AgentPolicyField.AllowAttach, a.AllowAttach != b.AllowAttach);
        Check(AgentPolicyField.AllowFork, a.AllowFork != b.AllowFork);
        Check(AgentPolicyField.AllowMcp, a.AllowMcp != b.AllowMcp);
        Check(AgentPolicyField.AllowSkills, a.AllowSkills != b.AllowSkills);
        Check(AgentPolicyField.AllowScripts, a.AllowScripts != b.AllowScripts);
        Check(AgentPolicyField.AllowExtensions, a.AllowExtensions != b.AllowExtensions);
        Check(AgentPolicyField.MaxDepth, a.MaxDepth != b.MaxDepth);
        Check(AgentPolicyField.MaxConcurrency, a.MaxConcurrency != b.MaxConcurrency);
        Check(AgentPolicyField.MaxBatchSize, a.MaxBatchSize != b.MaxBatchSize);
        Check(AgentPolicyField.AllowModelOverride, a.AllowModelOverride != b.AllowModelOverride);
        Check(AgentPolicyField.DefaultModel, a.DefaultModel != b.DefaultModel);
        Check(AgentPolicyField.DefaultEffort, a.DefaultEffort != b.DefaultEffort);
        if (Has(AgentPolicyField.AllowedModels)) Check(AgentPolicyField.AllowedModels, !SameSet(a.AllowedModels, b.AllowedModels, StringComparer.OrdinalIgnoreCase));
        Check(AgentPolicyField.AllowMaxDepthOverride, a.AllowMaxDepthOverride != b.AllowMaxDepthOverride);
        Check(AgentPolicyField.AllowApprovalOverride, a.AllowApprovalOverride != b.AllowApprovalOverride);
        Check(AgentPolicyField.MaxTurnsCeiling, a.MaxTurnsCeiling != b.MaxTurnsCeiling);
    }

    private void Check(AgentPolicyField field, bool changed)
    {
        if (changed && Has(field)) throw new UnauthorizedAccessException($"不能更改已锁定的权限 {field}。");
    }

    private static bool SameSet(IReadOnlyList<string>? left, IReadOnlyList<string>? right, StringComparer comparer) =>
        ReferenceEquals(left, right) || left is not null && right is not null && left.ToHashSet(comparer).SetEquals(right);
}
